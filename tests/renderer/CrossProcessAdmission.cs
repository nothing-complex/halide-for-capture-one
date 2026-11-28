using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;

internal static partial class Program
{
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
}
