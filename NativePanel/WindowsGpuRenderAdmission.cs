using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

[SupportedOSPlatform("windows")]
internal sealed class WindowsGpuRenderAdmission : IDisposable
{
    private const int Slots = 128;
    private const int RecordSize = 48;
    private const long HeaderSize = sizeof(long);
    private const int Waiting = 1, Active = 2, Idle = 3;
    // Older panels treat other nonzero states as waiting. This priority keeps
    // their active reservations interoperable without treating idle as a waiter.
    private const GpuWorkPriority IdlePriority = (GpuWorkPriority)3;
    private static readonly ConditionalWeakTable<Process, WorkerPin> Pinned = new();
    private static readonly Lazy<string> Scope = new(() =>
    {
        using var account = WindowsIdentity.GetCurrent();
        return @"Local\Spektrafilm.GpuAdmission.v1." +
            (account.User?.Value ?? throw new InvalidOperationException("The Windows account has no user identifier."));
    });

    private readonly Mutex gate;
    private readonly MemoryMappedFile mapping;
    private readonly MemoryMappedViewAccessor records;
    private readonly GpuRenderPlan plan;
    private readonly Guid workerMarker;
    private int slot = -1;
    private long sequence;
    private int disposed;
    private EventWaitHandle? reclaim;
    private RegisteredWaitHandle? reclaimWait;
    internal bool IsIdle { get; private set; }

    private WindowsGpuRenderAdmission(GpuRenderPlan plan, Process worker)
    {
        this.plan = plan;
        var name = FormattableString.Invariant($"{Scope.Value}.{plan.Heap.Adapter:N}.{plan.Heap.Heap}");
        gate = new Mutex(false, name + ".gate");
        try
        {
            mapping = MemoryMappedFile.CreateOrOpen(name + ".records", HeaderSize + Slots * RecordSize);
            try
            {
                // Keep the ledger alive in the worker even if its Capture One
                // process is terminated while a frame is executing.
                var pins = Pinned.GetOrCreateValue(worker);
                lock (pins)
                {
                    if (pins.Marker == Guid.Empty)
                    {
                        var marker = Guid.NewGuid();
                        using var alive = new EventWaitHandle(false, EventResetMode.ManualReset, WorkerName(marker));
                        Pin(alive.SafeWaitHandle, worker);
                        pins.Marker = marker;
                    }
                    if (!pins.Heaps.Contains(plan.Heap))
                    {
                        Pin(mapping.SafeMemoryMappedFileHandle, worker);
                        pins.Heaps.Add(plan.Heap);
                    }
                    workerMarker = pins.Marker;
                }
                records = mapping.CreateViewAccessor();
            }
            catch
            {
                mapping.Dispose();
                throw;
            }
        }
        catch
        {
            gate.Dispose();
            throw;
        }
    }

    internal static async Task<GpuRenderReservation> AcquireAsync(GpuRenderPlan plan, GpuWorkPriority priority,
        Process worker, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var lease = new WindowsGpuRenderAdmission(plan, worker);
        try
        {
            var queued = false;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (lease.TryEnter())
                {
                    try
                    {
                        if (lease.TryAdmit(priority, worker.HasExited))
                            return new(lease, queued);
                    }
                    finally { lease.gate.ReleaseMutex(); }
                }
                queued = true;
                await Task.Delay(16, token).ConfigureAwait(false);
            }
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private bool TryAdmit(GpuWorkPriority priority, bool workerExited)
    {
        if (workerExited)
            throw new IOException("The Spektrafilm renderer exited while waiting for the GPU.");
        var free = -1;
        var first = long.MaxValue;
        var firstPriority = GpuWorkPriority.Warmup;
        var limit = plan.PlanningBytes;
        var used = 0L;
        var active = 0;
        var retained = 0L;
        var ownIdle = -1;
        Entry largest = default;
        for (var i = 0; i < Slots; i++)
        {
            var offset = Offset(i);
            records.Read(offset, out Entry entry);
            if (entry.State == 0 || (entry.Worker != workerMarker && !WorkerAlive(entry.Worker)))
            {
                if (entry.State != 0) records.Write(offset, 0);
                if (free < 0) free = i;
                continue;
            }
            if (entry.State == Active)
            {
                limit = Math.Min(limit, entry.Planning);
                used += entry.Estimated;
                active++;
            }
            else if (entry.State == Idle)
            {
                if (entry.Worker == workerMarker)
                    ownIdle = i;
                else
                {
                    retained += entry.Estimated;
                    if (entry.Estimated > largest.Estimated)
                        largest = entry;
                }
            }
            else if (entry.State == Waiting
                && (entry.Priority < firstPriority || (entry.Priority == firstPriority && entry.Sequence < first)))
            {
                firstPriority = entry.Priority;
                first = entry.Sequence;
            }
        }
        if (ownIdle >= 0 && ObserveReclaim(workerMarker, signal: false))
            throw new GpuIdleWorkerRequestedException();
        if (slot < 0)
        {
            if (free < 0)
            {
                if (priority != GpuWorkPriority.Warmup && largest.State == Idle)
                    ObserveReclaim(largest.Worker, signal: true);
                return false;
            }
            slot = free;
            sequence = checked(records.ReadInt64(0) + 1);
            records.Write(0, sequence);
            // Publish the state last. An interrupted record write can only leave
            // an empty slot, and an interrupted grant still has a live worker ID.
            var entry = new Entry(0, priority, workerMarker, sequence, plan.PlanningBytes, plan.EstimatedBytes);
            var offset = Offset(slot);
            records.Write(offset, ref entry);
            records.Write(offset, Waiting);
        }
        if (firstPriority < priority || (firstPriority == priority && first < sequence))
            return false;
        if ((active > 0 || retained > 0) && plan.EstimatedBytes > limit - used - retained)
        {
            if (priority != GpuWorkPriority.Warmup && largest.State == Idle
                && (active == 0 || plan.EstimatedBytes <= limit - used))
                ObserveReclaim(largest.Worker, signal: true);
            return false;
        }
        records.Write(Offset(slot), Active);
        if (ownIdle >= 0)
            records.Write(Offset(ownIdle), 0);
        return true;
    }

    // The caller serializes promotion, transfer and disposal of this lease.
    // The notification itself only asks the owning controller to check its
    // request turn. A peer never terminates a process.
    internal bool TryRetainIdle(long bytes, Action<WindowsGpuRenderAdmission> requestRetirement)
    {
        if (!TryEnter())
            return false;
        try
        {
            var offset = Offset(slot);
            records.Read(offset, out Entry entry);
            if (entry.Sequence != sequence || entry.State != Active)
                throw new InvalidOperationException("The renderer no longer owns its GPU slot.");
            reclaim = new EventWaitHandle(false, EventResetMode.ManualReset, ReclaimName(workerMarker));
            reclaim.Reset();
            reclaimWait = ThreadPool.RegisterWaitForSingleObject(reclaim, (_, _) => requestRetirement(this), null,
                Timeout.Infinite, executeOnlyOnce: true);
            // Keep the active marker during the change. A dead controller
            // must not leave an empty slot while the worker still owns memory.
            records.Write(offset + sizeof(int), (int)IdlePriority);
            records.Write(offset + RecordSize - sizeof(long), bytes);
            records.Write(offset, Idle);
            IsIdle = true;
            return true;
        }
        finally { gate.ReleaseMutex(); }
    }

    private static string WorkerName(Guid marker) => Scope.Value + ".worker." + marker.ToString("N");
    private static string ReclaimName(Guid marker) => WorkerName(marker) + ".reclaim";

    private static bool ObserveReclaim(Guid worker, bool signal)
    {
        if (!EventWaitHandle.TryOpenExisting(ReclaimName(worker), out var request))
            return false;
        using (request) return signal ? request.Set() : request.WaitOne(0);
    }

    private static bool WorkerAlive(Guid marker)
    {
        if (!EventWaitHandle.TryOpenExisting(WorkerName(marker), out var alive))
            return false;
        alive.Dispose();
        return true;
    }

    private static long Offset(int position) => HeaderSize + position * RecordSize;

    private bool TryEnter()
    {
        try { return gate.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        if (slot < 0)
        {
            Close();
            return;
        }
        if (TryEnter())
            ClearAndClose();
        else
            _ = Task.Run(async () =>
            {
                while (!TryEnter())
                    await Task.Delay(16).ConfigureAwait(false);
                ClearAndClose();
            });
    }

    private void ClearAndClose()
    {
        try
        {
            records.Read(Offset(slot), out Entry entry);
            if (entry.Sequence == sequence)
                records.Write(Offset(slot), 0);
        }
        finally
        {
            gate.ReleaseMutex();
            Close();
        }
    }

    private void Close()
    {
        reclaimWait?.Unregister(null);
        reclaim?.Dispose();
        records.Dispose();
        mapping.Dispose();
        gate.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Entry(int state, GpuWorkPriority priority, Guid worker, long sequence, long planning, long estimated)
    {
        internal readonly int State = state;
        internal readonly GpuWorkPriority Priority = priority;
        internal readonly Guid Worker = worker;
        internal readonly long Sequence = sequence;
        internal readonly long Planning = planning;
        internal readonly long Estimated = estimated;
    }

    private sealed class WorkerPin
    {
        internal Guid Marker;
        internal readonly HashSet<GpuHeapIdentity> Heaps = new();
    }

    private static void Pin(SafeHandle handle, Process worker)
    {
        const uint DuplicateSameAccess = 2;
        if (!DuplicateHandle(new IntPtr(-1), handle, worker.SafeHandle, out _, 0, false, DuplicateSameAccess))
            throw new Win32Exception();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess, SafeHandle source,
        SafeProcessHandle targetProcess, out IntPtr target, uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags);
}
