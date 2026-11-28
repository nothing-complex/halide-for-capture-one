using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;

internal static partial class Program
{
    private static async Task RunPhysicalIdleViewerPeer(string root)
    {
        Environment.SetEnvironmentVariable("SPEKTRAFILM_ROOT", Path.GetFullPath(root));
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var viewer = new OpticalRenderer(nativePreview: true);
        var source = Pixels(3000 * 2000);
        do
        {
            var pixels = await viewer.RenderAsync(3000, 2000, source, AdmissionLook, stop.Token, displayPixels: true);
            Console.WriteLine(JsonSerializer.Serialize(new IdleViewerReply(viewer.LastRender!.Value.ProcessId,
                Convert.ToHexString(SHA256.HashData(pixels)))));
        } while (await Console.In.ReadLineAsync(stop.Token) == "render");
    }

    private sealed record IdleViewerReply(int Worker, string Digest);

    private static async Task CheckCrossProcessPhysicalIdle(string runtime, Guid adapter, int heap, string report)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var token = deadline.Token;
        using var peer = StartAdmissionPeer("--gpu-cross-process-idle-peer", Path.GetFullPath(runtime));
        try
        {
            var before = await ReadReply();
            using var original = Process.GetProcessById(before.Worker);
            await Contend("room", 32L * 1024 * 1024 * 1024);
            Check(!original.HasExited && !peer.HasExited, "same-heap headroom preserves the other host's physical Viewer worker");
            await Contend("pressure", 100);
            Check(original.HasExited && !peer.HasExited, "shared pressure retires only the other host's idle Vulkan worker before output starts");
            await peer.StandardInput.WriteLineAsync("render".AsMemory(), token);
            var after = await ReadReply();
            Check(after.Worker != before.Worker && after.Digest == before.Digest,
                "the other host recreates its worker and produces identical packed pixels");
            File.WriteAllText(report, JsonSerializer.Serialize(new { adapter, heap, before, after, syntheticPressure = true }));
            Console.WriteLine($"PASS: {checks} separate-process physical Viewer residency assertions.");
        }
        finally
        {
            try { if (!peer.HasExited) await peer.StandardInput.WriteLineAsync("stop"); }
            catch (IOException) { }
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            try { await peer.WaitForExitAsync(cleanup.Token); }
            catch (OperationCanceledException)
            {
                if (!peer.HasExited) peer.Kill(entireProcessTree: true);
                await peer.WaitForExitAsync();
            }
        }

        async Task<IdleViewerReply> ReadReply() =>
            JsonSerializer.Deserialize<IdleViewerReply>(await peer.StandardOutput.ReadLineAsync(token)
                ?? throw new IOException("The Viewer controller exited before publishing its frame."))!;

        async Task Contend(string name, long budget)
        {
            var root = Setup(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(report))!, name), "gpu-plan");
            File.WriteAllText(Path.Combine(root, "renderer", "gpu-target.txt"), $"{adapter:N}\n{heap}");
            File.WriteAllText(Path.Combine(root, "renderer", "gpu-budget.txt"), budget.ToString(CultureInfo.InvariantCulture));
            await using var output = new OpticalRenderer(export: true);
            var reply = await output.RenderAsync(1, 1, Pixels(1), [], token);
            Check(reply.Length == 16, name + " produces a complete output reply");
        }
    }

    private static async Task RunGpuExportPeer(string root, bool pressure)
    {
        Environment.SetEnvironmentVariable("SPEKTRAFILM_ROOT", Path.GetFullPath(root));
        var (width, height) = pressure ? (9504, 6336) : (6000, 4000);
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var controller = new OpticalRenderer(export: true)
        {
            ReportProgress = stage =>
            {
                if (stage != RendererStage.Vulkan) return;
                Console.WriteLine("vulkan");
                _ = Console.In.ReadLine();
            },
        };
        var pixels = await controller.RenderAsync(width, height, Pixels(width * height), AdmissionLook, stop.Token);
        Console.WriteLine(Convert.ToHexString(SHA256.HashData(pixels)));
    }

    private static Process StartAdmissionPeer(params string[] arguments)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        foreach (var value in arguments)
            start.ArgumentList.Add(value);
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start a GPU admission fixture process.");
    }

    [SupportedOSPlatform("windows")]
    private static async Task CheckCrossProcessGpuAdmission()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        using var incomingWorker = StartAdmissionPeer("--gpu-admission-worker");
        using var crashWorker = StartAdmissionPeer("--gpu-admission-worker");
        var heap = new GpuHeapIdentity(Guid.NewGuid(), 0);
        using var holder = StartAdmissionPeer("--gpu-admission-holder", heap.Adapter.ToString("N"),
            crashWorker.Id.ToString(CultureInfo.InvariantCulture));
        try
        {
            Check(await holder.StandardOutput.ReadLineAsync(token) == "held", "a separate host owns a 70-byte GPU reservation");
            holder.Kill();
            await holder.WaitForExitAsync(token);
            Check(!crashWorker.HasExited, "the abruptly stopped host's worker still exists before another host opens its heap");
            Task<GpuRenderReservation> Acquire(long bytes, GpuWorkPriority priority, CancellationToken stop) =>
                WindowsGpuRenderAdmission.AcquireAsync(new(heap, 100, bytes), priority, incomingWorker, stop);

            using (var fits = await Acquire(30, GpuWorkPriority.Interactive, token))
                Check(!fits.Queued, "another process may render concurrently if both estimates fit");
            using var otherHeap = await WindowsGpuRenderAdmission.AcquireAsync(new(heap with { Heap = 1 }, 100, 100),
                GpuWorkPriority.Output, incomingWorker, token);
            Check(!otherHeap.Queued, "a different heap is independent across processes");

            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var warmup = Acquire(40, GpuWorkPriority.Warmup, token);
            var cancelled = Acquire(41, GpuWorkPriority.Output, cancel.Token);
            var output = Acquire(100, GpuWorkPriority.Output, token);
            Check(!warmup.IsCompleted && !cancelled.IsCompleted && !output.IsCompleted,
                "requests exceeding the combined budget queue before sending GPU work");
            cancel.Cancel();
            try { using var unexpected = await cancelled; throw new InvalidOperationException("The pending export ignored cancellation."); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { checks++; }

            await Task.Delay(75, token);
            Check(!output.IsCompleted && !warmup.IsCompleted, "the departed host's active GPU lease lasts through worker exit");
            await crashWorker.StandardInput.WriteLineAsync("stop".AsMemory(), token);
            await crashWorker.WaitForExitAsync(token);
            using (var resumed = await output.WaitAsync(token))
                Check(resumed.Queued && !warmup.IsCompleted, "a queued export takes precedence over warmup after crash recovery");
            using var last = await warmup.WaitAsync(token);
            Check(last.Queued, "warmup resumes after the higher-priority reservation releases");
        }
        finally
        {
            foreach (var peer in new[] { holder, crashWorker, incomingWorker })
            {
                if (!peer.HasExited) peer.Kill();
                await peer.WaitForExitAsync();
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task CheckIdleOwnerReentry()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var viewerWorker = StartAdmissionPeer("--gpu-admission-worker");
        using var contender = StartAdmissionPeer("--gpu-admission-worker");
        var heap = new GpuHeapIdentity(Guid.NewGuid(), 0);
        var signaled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            using var active = await WindowsGpuRenderAdmission.AcquireAsync(new(heap, 100, 70),
                GpuWorkPriority.Interactive, viewerWorker, token);
            while (!((WindowsGpuRenderAdmission)active.Lease).TryRetainIdle(50, _ => signaled.TrySetResult()))
                await Task.Delay(16, token);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var warmup = WindowsGpuRenderAdmission.AcquireAsync(new(heap, 100, 80), GpuWorkPriority.Warmup, contender, cancel.Token);
            await Task.Delay(65, token);
            Check(!warmup.IsCompleted && !signaled.Task.IsCompleted, "a speculative warmup waits without reclaiming an idle Viewer");
            cancel.Cancel();
            await Throws<OperationCanceledException>(async () => { using var lease = await warmup; });

            var output = WindowsGpuRenderAdmission.AcquireAsync(new(heap, 100, 80), GpuWorkPriority.Output, contender, token);
            await signaled.Task.WaitAsync(token);
            Check(!output.IsCompleted && !viewerWorker.HasExited, "a reclaim request keeps the resident worker counted until it exits");
            await Throws<GpuIdleWorkerRequestedException>(async () =>
            {
                using var lease = await WindowsGpuRenderAdmission.AcquireAsync(new(heap, 100, 80),
                    GpuWorkPriority.Interactive, viewerWorker, token);
            });
            await viewerWorker.StandardInput.WriteLineAsync("stop".AsMemory(), token);
            await viewerWorker.WaitForExitAsync(token);
            using var result = await output.WaitAsync(token);
            Check(result.Queued, "an edit reentering on the retiring worker cannot deadlock a higher priority output");
        }
        finally
        {
            foreach (var peer in new[] { viewerWorker, contender })
            {
                if (!peer.HasExited) peer.Kill();
                await peer.WaitForExitAsync();
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task CheckCrashedIdleController()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        using var incoming = StartAdmissionPeer("--gpu-admission-worker");
        using var former = StartAdmissionPeer("--gpu-admission-worker");
        var heap = new GpuHeapIdentity(Guid.NewGuid(), 0);
        using var owner = StartAdmissionPeer("--gpu-admission-idle-holder", heap.Adapter.ToString("N"),
            former.Id.ToString(CultureInfo.InvariantCulture));
        try
        {
            Check(await owner.StandardOutput.ReadLineAsync(token) == "held", "a peer records 70 measured idle bytes");
            owner.Kill();
            await owner.WaitForExitAsync(token);
            var pending = WindowsGpuRenderAdmission.AcquireAsync(new(heap, 100, 80), GpuWorkPriority.Output, incoming, token);
            await Task.Delay(75, token);
            Check(!pending.IsCompleted && !former.HasExited, "a dead controller's idle memory stays accounted until renderer exit");
            await former.StandardInput.WriteLineAsync("stop".AsMemory(), token);
            await former.WaitForExitAsync(token);
            using var resumed = await pending.WaitAsync(token);
            Check(resumed.Queued, "the waiting peer resumes on actual renderer exit");
        }
        finally
        {
            foreach (var peer in new[] { owner, former, incoming })
            {
                if (!peer.HasExited) peer.Kill();
                await peer.WaitForExitAsync();
            }
        }
    }
}
