using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

public static partial class StartupHook
{
    private sealed record IsolationProbe(string Catalog, string DocumentType, Guid DocumentId, string CatalogKey, Guid Variant,
        string Source, string SourceSha256, string LookPath, double Exposure, double PreviewMean, double ExportMean);

    private static async Task TestCrossCatalogLookClipboard(object panel, object store, string catalog)
    {
        var phase = File.ReadAllText(Path.Combine(folder, "phase.txt"));
        var copyPath = Path.Combine(folder, "Copied Spektrafilm settings.json");
        var sourceReceipt = Path.Combine(folder, "copy-source.json");
        var controls = PanelElements((DependencyObject)Field(panel, "fileControls")!).OfType<ContentControl>().ToArray();
        T Control<T>(string label) where T : ContentControl => controls.OfType<T>().Single(control => Equals(control.Content, label));
        var copy = Control<Button>("Copy selected settings");
        var apply = Control<Button>("Apply copied settings");
        var applyBatch = Control<Button>("Apply to selected variants…");
        var film = Control<CheckBox>("Film and print");
        var optics = Control<CheckBox>("Optics and colour spaces");
        var grain = Control<CheckBox>("Staged Capture One grain");
        var master = Control<CheckBox>("Master switch");
        var toggle = (CheckBox)Field(panel, "enableSpektraFilm")!;
        var exposure = Field(panel, "exposure")!;
        var selection = new FixtureSelection(panel);
        var key = (string)Prop(store, "CatalogIdentity")!;
        var primary = selection.Variants[0];
        var secondary = selection.Variants[1];
        var unselected = selection.Variants[2];
        void SetExposure(double value) => exposure.GetType().GetProperty("Value", Flags)!.SetValue(exposure, value);
        JsonNode? Saved(Guid id) => Call(store, "Read", id) is { } look ? JsonSerializer.SerializeToNode(look, look.GetType()) : null;
        string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
        if (phase == "A-first")
        {
            Check(!apply.IsEnabled && !applyBatch.IsEnabled && !File.Exists(copyPath), "a fresh profile has no copied look");
            selection.Select(primary, primary);
            SetExposure(.81);
            toggle.IsChecked = true;
            optics.IsChecked = grain.IsChecked = master.IsChecked = false;
            Click(copy);
            Check(apply.IsEnabled && applyBatch.IsEnabled, "copy makes the film section available for both Apply commands");
            var copied = JsonNode.Parse(File.ReadAllText(copyPath))!.AsObject();
            Check(JsonNode.DeepEquals(copied["Film"], Saved(primary)!["Look"])
                && !copied.ContainsKey("Optics") && !copied.ContainsKey("Grain") && !copied.ContainsKey("Enabled"),
                "only the checked film section is serialized");
            var lookPath = (string)Call(store, "GetPath", primary)!;
            File.WriteAllText(sourceReceipt, JsonSerializer.Serialize(new
            {
                catalog, key, primary, lookPath, copyHash = Hash(copyPath), lookHash = Hash(lookPath)
            }));
        }
        else
        {
            var source = JsonNode.Parse(File.ReadAllText(sourceReceipt))!;
            var filmCopy = JsonNode.Parse(File.ReadAllText(copyPath))!["Film"];
            Check(source["catalog"]!.GetValue<string>() != catalog && source["key"]!.GetValue<string>() != key
                && source["primary"]!.GetValue<Guid>() == primary && Saved(primary) is null,
                "the destination catalog keeps its own look even when the native variant UUID is shared");
            Check(apply.IsEnabled && applyBatch.IsEnabled, "the next Capture One process sees copied settings in its new panel");
            film.IsChecked = false;
            Check(!apply.IsEnabled && !applyBatch.IsEnabled, "checking only uncopied sections disables Apply");
            film.IsChecked = true;
            selection.Select(primary, primary);
            SetExposure(-.45);
            toggle.IsChecked = false;
            var beforePrimary = Saved(primary)!;
            Click(apply);
            Check(OnlyFilmChanged(beforePrimary, Saved(primary), filmCopy), "the real Apply button copies only film into the destination catalog");
            var undo = Field(panel, "nativeUndo")!;
            var history = undo.GetType().GetInterfaces().Single(type => type.FullName == "P1.C1.ModelEntities.UndoInterfaces.IUndoManager");
            void Undo() => history.GetMethod("Undo", new[] { typeof(bool) })!.Invoke(undo, new object[] { true });
            Undo();
            Check(JsonNode.DeepEquals(beforePrimary, Saved(primary)), "one native Undo restores the cross-catalog paste");
            selection.Select(secondary, secondary);
            SetExposure(.32);
            var beforeSecondary = Saved(secondary)!;
            var beforeUnselected = Saved(unselected);
            selection.Select(primary, primary, secondary);
            var clipboard = Field(panel, "lookClipboard")!;
            var copied = Call(clipboard, "Read")!;
            var preset = Call(copied, "ToPreset", Field(panel, "defaultLook"))!;
            var sections = Prop(copied, "Sections")!;
            var confirmed = 0;
            var task = (Task<int>)Call(panel, "ApplyCopiedToSelectionAsync", preset, sections,
                (Func<int, bool>)(count => { confirmed = count; return true; }))!;
            Check(await task == 2 && confirmed == 2, "the recovered clipboard applies to exactly the approved two variants");
            Check(OnlyFilmChanged(beforePrimary, Saved(primary), filmCopy) && OnlyFilmChanged(beforeSecondary, Saved(secondary), filmCopy)
                && JsonNode.DeepEquals(beforeUnselected, Saved(unselected)), "batch paste changes only film on the selected destination variants");
            Undo();
            Check(JsonNode.DeepEquals(beforePrimary, Saved(primary)) && JsonNode.DeepEquals(beforeSecondary, Saved(secondary)),
                "one native Undo restores both cross-catalog batch targets");
            Check(Hash(copyPath) == source["copyHash"]!.GetValue<string>()
                && Hash(source["lookPath"]!.GetValue<string>()) == source["lookHash"]!.GetValue<string>(),
                "pasting leaves the persisted copy and source catalog look byte for byte");
        }
        File.WriteAllText(Path.Combine(folder, phase + ".passed"), $"PASS {checks} native copied-look assertions for {phase}");

        static bool OnlyFilmChanged(JsonNode baseline, JsonNode? saved, JsonNode? filmCopy) => saved is not null
            && JsonNode.DeepEquals(saved["Look"], filmCopy)
            && JsonNode.DeepEquals(saved["Optics"], baseline["Optics"])
            && JsonNode.DeepEquals(saved["Grain"], baseline["Grain"])
            && JsonNode.DeepEquals(saved["Enabled"], baseline["Enabled"]);
    }

    private static async Task TestCatalogIsolation(Assembly assembly, object panel, object spatial, object window,
        object store, Guid variant, string catalog)
    {
        var phase = File.ReadAllText(Path.Combine(folder, "phase.txt"));
        var catalogName = phase[0];
        var restart = phase.EndsWith("-restart", StringComparison.Ordinal);
        var expected = catalogName == 'A' ? -1.5 : 1.5;
        var lookPath = (string)Call(store, "GetPath", variant)!;
        var key = (string)Prop(store, "CatalogIdentity")!;
        Check(Path.GetDirectoryName(catalog) == Path.Combine(folder, catalogName.ToString())
            && lookPath == Path.Combine(folder, "Variant looks", key, variant.ToString("N") + ".json"),
            "native clone and its look are in the expected independent catalog scope");
        var document = Field(panel, "document")!;
        var documentInterface = document.GetType().GetInterface("P1.C1.Core.ModelEntities.ICaptureOneDocument")!;
        var documentId = (Guid)documentInterface.GetProperty("UUID")!.GetValue(document)!;
        var target = assembly.GetType("HostProfile")!.GetMethod("CaptureTarget", Flags)!.Invoke(null, new[] { window })!;
        var source = (string)Prop(target, "SourcePath")!;
        Check(Equals(Prop(target, "VariantId"), variant) && File.Exists(source), "native export target uses the selected clone's RAW variant");
        string SourceHash()
        {
            using var stream = File.OpenRead(source);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        var originalSource = SourceHash();
        var slider = Field(panel, "exposure")!;
        var toggle = (CheckBox)Field(panel, "enableSpektraFilm")!;
        if (!restart)
        {
            Check(Call(store, "Read", variant) is null && !File.Exists(lookPath),
                "opening a fresh cloned catalog does not read the identically named variant's other look");
            toggle.IsChecked = true;
            slider.GetType().GetProperty("Value", Flags)!.SetValue(slider, expected);
        }
        var saved = Call(store, "Read", variant)!;
        Check(File.Exists(lookPath) && Prop(Prop(saved, "Look")!, "Exposure") is double value && value == expected
            && Equals(Prop(slider, "Value"), expected) && toggle.IsChecked == true && Prop(saved, "Enabled") is true,
            "native slider, master and durable file agree on the clone's exposure");

        var wait = Stopwatch.StartNew();
        var viewer = Field(spatial, "viewer")!;
        BitmapSource? preview;
        while ((preview = Field(spatial, "renderedDisplay") as BitmapSource) is null
               || Field(spatial, "frameCurrent") is not true || Field(viewer, "attachment") is not { } attachment
               || Prop(viewer, "HasPainted") is not true
               || !ImageLayers((Visual)Prop(attachment, "Painter")!).Any(image => ReferenceEquals(image, preview)))
        {
            if (wait.Elapsed >= TimeSpan.FromSeconds(30)) throw new TimeoutException("No settled film drawing for the catalog clone.");
            await Task.Delay(100);
        }
        Check(preview.Format == PixelFormats.Bgra32 || preview.Format == PixelFormats.Pbgra32,
            "settled film drawing exposes its 32-bit display pixels");
        const int width = 32;
        var previewBytes = new byte[width * width * 4];
        preview.CopyPixels(new Int32Rect(preview.PixelWidth / 2, preview.PixelHeight / 2, width, width), previewBytes, width * 4, 0);
        var previewMean = previewBytes.Where((_, index) => index % 4 != 3).Average(code => (double)code) / 255;

        var output = Path.Combine(folder, phase + ".tif");
        var export = (Task<bool>)Call(spatial, "ExportWithDestinationAsync", false, null,
            (Func<SaveFileDialog, Window?, string?>)((_, _) => output))!;
        Check(await export && File.Exists(output), "full-resolution film export from the active clone completed");
        using var input = File.OpenRead(output);
        var frame = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
            BitmapCacheOption.OnDemand).Frames[0];
        Check(frame.Format == PixelFormats.Rgb48, "each cloned catalog uses the native 16-bit export route");
        var samples = new byte[width * width * 6];
        frame.CopyPixels(new Int32Rect(frame.PixelWidth / 2, frame.PixelHeight / 2, width, width), samples, width * 6, 0);
        var exportMean = Enumerable.Range(0, samples.Length / 2).Average(index => BitConverter.ToUInt16(samples, index * 2)) / 65535;
        Check(SourceHash() == originalSource, "the original RAW hash matches after preview and export");

        var probe = new IsolationProbe(catalog, document.GetType().FullName!, documentId, key, variant, source, originalSource,
            lookPath, expected, previewMean, exportMean);
        IsolationProbe? Read(string name)
        {
            var path = Path.Combine(folder, name + ".json");
            return File.Exists(path) ? JsonSerializer.Deserialize<IsolationProbe>(File.ReadAllText(path)) : null;
        }
        if (Read((catalogName == 'A' ? 'B' : 'A') + "-first") is { } other)
        {
            Check(other.DocumentId == documentId && other.Variant == variant && other.Source == source && other.SourceSha256 == originalSource
                && Path.GetFileName(other.Catalog) == Path.GetFileName(catalog),
                "clones reuse the native document and variant UUIDs, filename, source bytes and database basename");
            Check(other.CatalogKey != key && other.LookPath != lookPath && File.Exists(other.LookPath),
                "identical fixture variants have disjoint durable paths in one shared plugin profile");
            Check(Math.Abs(other.PreviewMean - previewMean) >= .01 && Math.Abs(other.ExportMean - exportMean) >= .01,
                "the two cloned catalogs produce different measured film pixels in preview and export");
        }
        if (restart)
        {
            var first = Read(catalogName + "-first")!;
            Check(first.CatalogKey == key && first.LookPath == lookPath && first.Exposure == expected
                && Math.Abs(first.PreviewMean - previewMean) < .005 && Math.Abs(first.ExportMean - exportMean) < .005,
                "restart restores this clone's preview and export within measured native quantization tolerance");
        }
        File.WriteAllText(Path.Combine(folder, phase + ".json"), JsonSerializer.Serialize(probe, new JsonSerializerOptions { WriteIndented = true }));
        File.WriteAllText(Path.Combine(folder, phase + ".passed"), $"PASS {checks} native cloned-catalog assertions for {phase}");
    }
}
