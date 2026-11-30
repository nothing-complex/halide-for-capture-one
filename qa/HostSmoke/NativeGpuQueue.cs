using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

public static partial class StartupHook
{
    private static async Task TestNativeGpuQueue(object bridge, object panel, object spatial, string destination)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = stop.Token;
        var picker = (ComboBox)Field(spatial, "previewSize")!;
        picker.SelectedItem = OpticalOption(picker, "1200");
        Call(spatial, "RequestRefresh");
        object? plan = null;
        while (plan is null)
        {
            if (Field(spatial, "frameCurrent") is true && Field(spatial, "renderer") is { } renderer
                && Field(renderer, "gpuAdmission") is { } lease)
                plan = Field(lease, "plan");
            if (plan is null) await Task.Delay(25, token);
        }
        var heap = Prop(plan, "Heap")!;
        await ((Task)Call(spatial, "DrainPreviewWorkersAsync", token)!).WaitAsync(token);
        var start = new ProcessStartInfo(File.ReadAllText(Path.Combine(folder, "gpu-queue-peer.txt")))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment.Remove("DOTNET_STARTUP_HOOKS");
        start.ArgumentList.Add("--hold-native-export-queue");
        start.ArgumentList.Add(((Guid)Prop(heap, "Adapter")!).ToString("N"));
        start.ArgumentList.Add(((int)Prop(heap, "Heap")!).ToString(CultureInfo.InvariantCulture));
        using var peer = Process.Start(start) ?? throw new InvalidOperationException("The GPU queue peer could not start.");
        try
        {
            var ready = await peer.StandardOutput.ReadLineAsync(token);
            if (ready != "held")
                throw new InvalidOperationException("GPU queue peer failed to acquire its reservation. "
                    + (ready ?? await peer.StandardError.ReadToEndAsync(token)));
            Check(true, "another process holds a reservation on the native Viewer GPU heap");
            var status = (TextBlock)Field(spatial, "exportStatus")!;
            var cancel = (Button)Field(spatial, "cancelExport")!;
            var jobs = Field(spatial, "exportJobs")!;
            ExecuteNativeExportCommand(Field(Field(bridge, "previous")!, "command")!);
            while (status.Text != "Waiting for GPU rendering capacity…") await Task.Delay(15, token);
            var pending = Call(jobs, "ReadLatest")!;
            Check(Prop(pending, "Stage")?.ToString() == "RenderingFilm" && cancel.IsEnabled
                && cancel.Visibility == Visibility.Visible && !File.Exists(destination),
                "native Previous Settings displays GPU waiting and leaves the accepted output cancelable before publication");
            cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, cancel));
            while (Prop(Field(spatial, "exportActivity")!, "Active") is not null) await Task.Delay(15, token);
            var final = Call(jobs, "ReadLatest")!;
            Check(Equals(Prop(pending, "JobId"), Prop(final, "JobId")) && Equals(Prop(final, "Destination"), destination)
                && Prop(final, "Stage")?.ToString() == "Canceled" && !File.Exists(destination) && !peer.HasExited,
                "canceling a queued native export keeps the other process running and writes no image");
            var viewerStatus = (TextBlock)Field(spatial, "status")!;
            var viewer = Field(spatial, "viewer")!;
            var previousFrame = Field(spatial, "viewerFrame");
            var exposure = Field(panel, "exposure")!;
            var value = exposure.GetType().GetProperty("Value", Flags)!;
            var target = (double)value.GetValue(exposure)! > 0 ? -.7d : .7d;
            value.SetValue(exposure, target);
            while (viewerStatus.Text != "Waiting for GPU rendering capacity…" ||
                Field(spatial, "renderer") is not { } worker || Prop(worker, "WaitingForGpu") is not true)
                await Task.Delay(15, token);
            Check(!peer.HasExited && Field(spatial, "frameCurrent") is false,
                "the settled Viewer identifies the GPU wait while the new slider edit is pending");
            peer.StandardInput.WriteLine();
            peer.StandardInput.Flush();
            while (Field(spatial, "frameCurrent") is not true || Field(spatial, "viewerFrame") is not { } frame
                || ReferenceEquals(previousFrame, frame) || Field(viewer, "attachment") is not { } attachment
                || !ReferenceEquals(Prop(attachment, "PaintedBitmap"), frame))
                await Task.Delay(15, token);
            var args = (string[])Field(spatial, "renderedArguments")!;
            var index = Array.IndexOf(args, "--film-exposure");
            Check(index >= 0 && double.Parse(args[index + 1], CultureInfo.InvariantCulture) == target
                && viewerStatus.Text != "Waiting for GPU rendering capacity…" && !File.Exists(destination),
                "releasing the peer paints the latest film exposure and clears the Viewer wait without another edit");
            File.WriteAllText(Path.Combine(folder, "native-gpu-queue.json"), JsonSerializer.Serialize(new
            {
                ExportCommand = "Export with Previous Settings", StatusWhileQueued = "Waiting for GPU rendering capacity…",
                TerminalStage = "Canceled", ImageFilesWritten = 0, ControlledPeerReservation = true,
                ViewerRecoveredExposureEv = target, ViewerPaintedAfterRelease = true,
            }));
        }
        finally
        {
            peer.StandardInput.Close();
            if (!peer.WaitForExit(3000))
            {
                peer.Kill();
                peer.WaitForExit();
            }
        }
        File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} native GPU queue assertions");
    }
}
