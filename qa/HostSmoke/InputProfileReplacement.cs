using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

public static partial class StartupHook
{
    private static async Task TestInputProfileReplacement(Type host, object window, object target, object spatial,
        bool verifyPicker = false, object? supportPanel = null)
    {
        var input = (ComboBox)Field(spatial, "inputSpace")!;
        var priorInput = input.SelectedItem;
        var quality = (ComboBox)Field(spatial, "previewSize")!;
        var priorQuality = quality.SelectedItem;
        var priorEnabled = Field(spatial, "enabled") is true;
        var selected = input.ItemsSource.Cast<object>().Single(item => Prop(item, "Id") is "prophoto");
        var fallback = input.ItemsSource.Cast<object>().Single(item => Prop(item, "Id") is "srgb");
        var encoding = Prop(selected, "Space")!;
        var viewer = Field(spatial, "viewer")!;
        var status = (TextBlock)Field(spatial, "status")!;
        var runtime = Path.GetFullPath(Environment.GetEnvironmentVariable("SPEKTRAFILM_ROOT")!);
        Check(Path.GetDirectoryName(runtime) == Path.GetFullPath(folder), "input-profile fault only touches an isolated runtime copy");
        var path = Path.Combine(runtime, "profiles", "preview", "ProPhoto RGB.icc");
        var original = File.ReadAllBytes(path);
        var digest = Convert.ToHexString(SHA256.HashData(original));
        var backup = Path.Combine(folder, "profile-backup-" + File.ReadAllText(Path.Combine(folder, "phase.txt")) + ".icc");
        File.WriteAllBytes(backup, original);
        Check(File.ReadAllBytes(backup).SequenceEqual(original), "backed up the exact input ICC before injecting the failure");
        object? Source() => Field(spatial, "source");
        bool HasVerifiedImage(object? except = null) => Source() is { } frame && !ReferenceEquals(frame, except)
            && Prop(frame, "Description") is { } description && Equals(Prop(Prop(description, "Source")!, "ProfileSha256"), digest)
            && Prop(frame, "BitDepth") is 16 && Field(spatial, "sourceSize") is "2048"
            && Field(spatial, "frameCurrent") is true && Prop(viewer, "HasPainted") is true;
        async Task WaitFor(Func<bool> predicate, string detail)
        {
            var started = Stopwatch.GetTimestamp();
            while (!predicate())
            {
                if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(18))
                    throw new TimeoutException(detail + " Last Viewer status was " + status.Text);
                await Task.Delay(60);
            }
        }
        async Task VerifyMenu(string? unavailable)
        {
            input.IsDropDownOpen = true;
            try
            {
                await WaitFor(() => input.ItemContainerGenerator.ContainerFromItem(selected) is ComboBoxItem,
                    "Native Capture One did not generate the input colour-space menu.");
                var choice = (ComboBoxItem)input.ItemContainerGenerator.ContainerFromItem(selected);
                var other = (ComboBoxItem)input.ItemContainerGenerator.ContainerFromItem(fallback);
                var reason = AutomationProperties.GetItemStatus(choice);
                Check(other.IsEnabled && choice.IsEnabled == (unavailable is null)
                    && (unavailable is null ? reason.Length == 0 : reason.Contains(unavailable, StringComparison.OrdinalIgnoreCase)),
                    unavailable is null ? "the input menu offers the verified sRGB and ProPhoto profiles"
                        : "the input menu disables only the unavailable profile and exposes the reason to accessibility clients");
            }
            finally { input.IsDropDownOpen = false; }
        }
        void VerifySupport(int? bitDepth, string? failure)
        {
            if (supportPanel is null) return;
            var text = (string)Call(supportPanel, "BuildSupportDetails")!;
            using var json = JsonDocument.Parse(text);
            var presentation = json.RootElement.GetProperty("ViewerPresentation");
            var bits = presentation.GetProperty("SourceBitDepth");
            int? actualBitDepth = bits.ValueKind == JsonValueKind.Null ? null : bits.GetInt32();
            Check(json.RootElement.GetProperty("SchemaVersion").GetInt32() == 7 && actualBitDepth == bitDepth
                && presentation.GetProperty("LastFailure").GetString() == failure
                && !text.Contains(Path.GetFileName(folder), StringComparison.Ordinal)
                && !text.Contains("ProPhoto RGB.icc", StringComparison.Ordinal),
                failure is null ? "support reports the native RGB16 source and no active failure"
                    : "support reports the profile failure category without the local profile path or a stale bit depth");
            File.AppendAllText(Path.Combine(folder, "viewer-support-health.jsonl"), JsonSerializer.Serialize(presentation) + Environment.NewLine);
        }
        var expanders = new System.Collections.Generic.List<(Expander Section, bool Expanded)>();
        try
        {
            if (verifyPicker)
            {
                for (DependencyObject? parent = input; parent is not null; parent = LogicalTreeHelper.GetParent(parent))
                    if (parent is Expander section) expanders.Add((section, section.IsExpanded));
                foreach (var (section, _) in expanders) section.IsExpanded = true;
                await VerifyMenu(null);
            }
            quality.SelectedItem = quality.ItemsSource.Cast<object>().Single(item => Prop(item, "Id") is "2048");
            input.SelectedItem = selected;
            Call(spatial, "SetEnabled", true);
            await WaitFor(() => HasVerifiedImage(), "A verified ProPhoto native Viewer frame did not paint before replacement.");
            VerifySupport(16, null);
            await WaitFor(() => Field(spatial, "pending") is null && Field(spatial, "pendingDraft") is null,
                "The native source did not finish its outstanding work before replacement.");
            var first = Source()!;
            var bitmap = Field(spatial, "viewerFrame");
            var captured = verifyPicker ? null
                : host.GetMethod("Capture", Flags)!.Invoke(null, new[] { window, target, encoding, false });
            var corrupt = (byte[])original.Clone();
            corrupt[^1] ^= 1;
            File.WriteAllBytes(path, corrupt);
            var replaced = Stopwatch.GetTimestamp();
            await WaitFor(() => Source() is null && Field(spatial, "viewerFrame") is null && Prop(viewer, "HasPainted") is false
                && status.Text.Contains("invalid", StringComparison.OrdinalIgnoreCase), "The live Viewer did not discard its cached result after the input ICC changed.");
            var detection = Stopwatch.GetElapsedTime(replaced).TotalMilliseconds;
            Check(ReferenceEquals(input.SelectedItem, selected) && !ReferenceEquals(bitmap, Field(spatial, "viewerFrame")),
                "an externally changed input ICC suspends pixels while preserving the selected input encoding");
            VerifySupport(null, "InputProfileUnavailable");
            if (captured is not null)
            {
                try
                {
                    await Task.Run(() => Call(captured, "RenderScaledPreview", 720, CancellationToken.None));
                    throw new InvalidOperationException("A captured source used the replacement ICC with the old profile fingerprint.");
                }
                catch (TargetInvocationException error) when (error.GetBaseException() is IOException failure
                    && failure.Message.Contains("profile changed", StringComparison.Ordinal))
                {
                    Check(true, "an already captured render refuses to develop with a replacement profile");
                }
            }
            if (verifyPicker)
            {
                await VerifyMenu("invalid");
                var saved = Call(spatial, "CaptureSettings")!;
                input.SelectedItem = fallback;
                input.SelectedItem = selected;
                Check(ReferenceEquals(input.SelectedItem, fallback), "an unavailable profile cannot replace an active choice");
                Call(spatial, "LoadSettings", saved);
                Check(ReferenceEquals(input.SelectedItem, selected), "loading a saved look still preserves its exact missing encoding");
                File.Delete(path);
                await VerifyMenu("missing");
            }
            File.WriteAllBytes(path, File.ReadAllBytes(backup));
            await WaitFor(() => HasVerifiedImage(first), "Restoring the original ICC did not automatically rebuild the preview.");
            Check(!ReferenceEquals(bitmap, Field(spatial, "viewerFrame")) && File.ReadAllBytes(path).SequenceEqual(original),
                "restoring the original profile automatically rebuilds a fresh matching 16-bit frame");
            VerifySupport(16, null);
            if (verifyPicker) await VerifyMenu(null);
            var restored = Source()!;
            var originalDescription = Prop(restored, "Description")!;
            var resampler = host.Assembly.GetType("ViewerDraftSource", true)!.GetMethod("Downsample", Flags)!;
            var reduced = (await Task.Run(() => resampler.Invoke(null, new[] { restored, (object)720, CancellationToken.None, encoding })))!;
            var draft = Prop(reduced, "Description")!;
            Check(ReferenceEquals(Prop(draft, "Source"), Prop(originalDescription, "Source"))
                && Prop(draft, "Sampling")!.ToString() == "LinearLightArea" && Prop(draft, "Width") is 720
                && Call(draft, "Describes", 720, Prop(reduced, "Height"), 16, ((byte[])Prop(reduced, "FloatBytes")!).Length) is true,
                "the real RGB16 draft preserves exact profile and host identity and describes its reduced pixels");
            File.AppendAllText(Path.Combine(folder, "host-smoke.log"),
                $"Input-profile replacement invalidation took {detection:F1} ms on the licensed Viewer.{Environment.NewLine}");
        }
        finally
        {
            if (!File.Exists(path) || !File.ReadAllBytes(path).SequenceEqual(original)) File.WriteAllBytes(path, File.ReadAllBytes(backup));
            foreach (var (section, expanded) in expanders) section.IsExpanded = expanded;
            input.SelectedItem = priorInput;
            quality.SelectedItem = priorQuality;
            Call(spatial, "SetEnabled", priorEnabled);
        }
    }
}
