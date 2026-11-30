using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

public static partial class StartupHook
{
    private static async Task TestNativeIndependentOptics(object hosted, object bridge, object panel, object spatial,
        object store, object window)
    {
        var phase = File.ReadAllText(Path.Combine(folder, "phase.txt"));
        var selection = new FixtureSelection(panel);
        var ids = selection.Variants;
        Check(ids.Length == 4, "the optics catalog contains four private variants");
        selection.Select(ids[0], new[] { ids[0] });
        var film = (CheckBox)Field(panel, "enableSpektraFilm")!;
        var switches = (IDictionary)Field(spatial, "toggles")!;
        var sliders = (IDictionary)Field(spatial, "values")!;
        var diffuse = (CheckBox)switches["standalone-diffuse"]!;
        var lens = (CheckBox)switches["standalone-lens"]!;
        var overrideColor = (CheckBox)switches["manual-optics-color"]!;
        var opticsInput = (ComboBox)Field(spatial, "opticsInputSpace")!;
        var opticsOutput = (ComboBox)Field(spatial, "opticsOutputSpace")!;
        var viewer = Field(spatial, "viewer")!;
        var quality = (ComboBox)Field(spatial, "previewSize")!;
        quality.SelectedItem = quality.ItemsSource.Cast<object>().Single(item => Prop(item, "Id") is "1200");
        var profile = panel.GetType().Assembly.GetType("HostProfile", true)!;
        var selected = Prop(profile.GetMethod("ReadSelection", Flags)!.Invoke(null, new[] { window })!, "Variant")!;
        var keywordMethods = AppDomain.CurrentDomain.GetAssemblies().Single(assembly => assembly.GetName().Name == "P1.C1.Core")
            .GetType("P1.C1.Core.Keyword.ExtensionMethodsForKeyword", true)!;
        string[] Keywords() => ((IEnumerable)keywordMethods.GetMethod("GetVariantKeywords")!.Invoke(null, new[] { selected })!)
            .Cast<object>().Select(item => (string)Prop(item, "Path")!).Order(StringComparer.Ordinal).ToArray();
        JsonNode? Saved(Guid id) => Call(store, "Read", id) is { } value ? JsonSerializer.SerializeToNode(value, value.GetType()) : null;
        var receipt = Path.Combine(folder, "independent-optics.json");

        async Task WaitFor(Func<bool> predicate, string description)
        {
            var start = Stopwatch.GetTimestamp();
            while (!predicate())
            {
                if (Stopwatch.GetElapsedTime(start) > TimeSpan.FromSeconds(25))
                    throw new TimeoutException(description);
                await Task.Delay(50);
            }
            Check(true, description);
        }

        void SetSlider(string key, double value)
        {
            var slider = sliders[key]!;
            slider.GetType().GetProperty("Value", Flags)!.SetValue(slider, value);
        }

        if (phase == "first")
        {
            Check(film.IsChecked is false && diffuse.IsChecked is false && lens.IsChecked is false
                && Prop(hosted, "IsSpektraExportActive") is false, "all three effects default off");
            diffuse.IsChecked = true;
            Check(film.IsChecked is false && lens.IsChecked is false && Prop(hosted, "IsSpektraExportActive") is true,
                "Diffuse alone connects the existing export route");
            await WaitFor(() => Prop(viewer, "HasPainted") is true && Field(spatial, "frameCurrent") is true,
                "Diffuse alone paints a settled Capture One Viewer frame");
            var source = Prop(Field(spatial, "renderSession")!, "Source")!;
            var identity = Prop(Prop(source, "Description")!, "Source")!;
            Check(overrideColor.IsChecked is false && Prop(identity, "InputEncoding")?.ToString() == "LinearRec2020"
                && Prop(identity, "Transfer")?.ToString() == "Linear", "automatic optics uses a linear Capture One development");
            overrideColor.IsChecked = true;
            opticsInput.SelectedItem = opticsInput.ItemsSource.Cast<object>().Single(item => Prop(item, "Id") is "prophoto");
            opticsOutput.SelectedItem = opticsOutput.ItemsSource.Cast<object>().Single(item => Prop(item, "Id") is "rec709_gamma24");
            Check(Saved(ids[0])?["Optics"]?["Selections"]?["optics-input-color"]?.GetValue<string>() == "prophoto",
                "the per-photo optics override saves independently of the Film color fields");
            await WaitFor(() => Prop(viewer, "HasPainted") is true && Field(spatial, "frameCurrent") is true
                && Prop(Prop(Prop(Prop(Field(spatial, "renderSession")!, "Source")!, "Description")!, "Source")!, "InputEncoding")?.ToString() == "ProPhotoRgb",
                "the manual override requests the chosen native ICC development");
            overrideColor.IsChecked = false;


            lens.IsChecked = true;
            SetSlider("lens-distortion", -.12);
            SetSlider("lens-vignette", 1.4);
            SetSlider("lens-fringe", .01);
            diffuse.IsChecked = false;
            var look = Saved(ids[0]);
            Check(look?["Enabled"]?.GetValue<bool>() is false &&
                  look["Optics"]?["Switches"]?["standalone-lens"]?.GetValue<bool>() is true &&
                  Prop(hosted, "IsSpektraExportActive") is true, "Lens alone saves its own switch and keeps native Export enabled");
            await WaitFor(() => Prop(viewer, "HasPainted") is true && Field(spatial, "frameCurrent") is true,
                "Lens alone paints a settled Capture One Viewer frame");

            diffuse.IsChecked = true;
            var baselineKeywords = Keywords();
            keywordMethods.GetMethod("AddKeywordAndAncestors")!.Invoke(null, new object[] { selected, "Fixture metadata" });
            var save = (Button)Field(panel, "saveEffectKeywords")!;
            Check(save.IsEnabled, "the native keyword saving action is available without Film");
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var stored = Keywords();
            Check(stored.Count(tag => tag == "Spektrafilm Diffuse") == 1 && stored.Count(tag => tag == "Spektrafilm Lens") == 1
                && !stored.Contains("Spektrafilm Film") && stored.Contains("Fixture metadata") && baselineKeywords.All(stored.Contains),
                "native keyword saves are idempotent and preserve existing metadata");

            Call(panel, "CopyQuickLook");
            selection.Select(ids[1], new[] { ids[1] });
            Check(await (Task<int>)Call(panel, "ApplyQuickLookAsync", (Func<int, bool>)(_ => true))! == 1
                && JsonNode.DeepEquals(Saved(ids[0]), Saved(ids[1])) && film.IsChecked is false && diffuse.IsChecked is true && lens.IsChecked is true,
                "copy and apply preserve both independent switches and their values without activating Film");
            selection.Select(ids[0], new[] { ids[0] });
            await ExportOptics();
            File.WriteAllText(receipt, Saved(ids[0])!.ToJsonString());
        }
        else
        {
            Check(JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllText(receipt)), Saved(ids[0])) &&
                film.IsChecked is false && diffuse.IsChecked is true && lens.IsChecked is true,
                "independent effects retain their exact look across restart");
            Check(overrideColor.IsChecked is false && Prop(opticsInput.SelectedItem!, "Id") is "prophoto"
                && Prop(opticsOutput.SelectedItem!, "Id") is "rec709_gamma24", "saved override choices survive switching back to automatic and restarting");
            Check(new[] { "Spektrafilm Diffuse", "Spektrafilm Lens", "Fixture metadata" }.All(Keywords().Contains),
                "Capture One reopens the native effect keywords and unrelated tag");
            diffuse.IsChecked = false;
            Check(Prop(hosted, "IsSpektraExportActive") is true && lens.IsChecked is true, "turning Diffuse off leaves Lens active");
            lens.IsChecked = false;
            Check(Prop(hosted, "IsSpektraExportActive") is false && film.IsChecked is false, "turning the last effect off returns to ordinary Capture One export");
        }
        File.WriteAllText(Path.Combine(folder, phase + ".passed"), $"PASS {checks} independent optics assertions");

        async Task ExportOptics()
        {
            var recipe = ReadSelectedRecipeForTest(bridge, out var notifications);
            var saved = new[] { "FileType", "TiffBits", "DestinationRootFolder", "DestinationCustomRootFolder",
                    "DestinationSubFolder", "DestinationFilename", "FileOverwriteAction", "CropExportMethod",
                    "WatermarkType", "SharpeningOutputControl", "IncludeAnnotations", "IncludeOverlay", "IncludeGuides",
                    "ScaleType", "ScaleUnit", "ScaleLongEdge" }
                .Select(name => recipe.GetType().GetProperty(name, Flags)!)
                .ToDictionary(property => property.Name, property => (Property: property, Value: property.GetValue(recipe)));
            void Set(string name, object value) => saved[name].Property.SetValue(recipe, value);
            void Choose(string name, string value) => Set(name, Enum.Parse(saved[name].Property.PropertyType, value));
            var strength = Field(panel, "strength")!;
            var strengthValue = strength.GetType().GetProperty("Value", Flags)!;
            var journal = Field(spatial, "exportJobs")!;
            var priorNotification = notifications.GetValue(recipe);
            notifications.SetValue(recipe, true);
            try
            {
                Choose("FileType", "Tiff");
                Set("TiffBits", 16);
                Choose("ScaleType", "LongEdge");
                Choose("ScaleUnit", "Pixel");
                Set("ScaleLongEdge", Convert.ChangeType(768, saved["ScaleLongEdge"].Property.PropertyType));
                Choose("DestinationRootFolder", "CustomPath");
                Set("DestinationCustomRootFolder", folder);
                Set("DestinationSubFolder", "");
                Choose("FileOverwriteAction", "Rename");
                Choose("CropExportMethod", "Default");
                Choose("WatermarkType", "None");
                Choose("SharpeningOutputControl", "LensAndSharpening");
                Set("IncludeAnnotations", false);
                Set("IncludeOverlay", false);
                Set("IncludeGuides", false);
                var normal = Field(Field(bridge, "normal")!, "command")!;
                var previous = Field(Field(bridge, "previous")!, "command")!;
                const string control = "Optics baseline", result = "Independent optics";
                strengthValue.SetValue(strength, 0d);
                Set("DestinationFilename", control);
                ShowNativeExportDialog(bridge, window, normal, () =>
                {
                    if (Prop(bridge, "Dialog") is not Window { IsVisible: true, DataContext: { } model }
                        || Prop(model, "ExportCommand") is not ICommand confirm || !confirm.CanExecute(null))
                        return false;
                    confirm.Execute(null);
                    return true;
                });
                strengthValue.SetValue(strength, 100d);
                Set("DestinationFilename", result);
                ExecuteNativeExportCommand(previous);
                var outputPath = Path.Combine(folder, result + ".tif");
                await WaitFor(() => Call(journal, "ReadLatest") is { } job &&
                    Equals(Prop(job, "Destination"), outputPath) && Prop(job, "Stage")?.ToString() == "Completed",
                    "native Export with Previous Settings completes the Diffuse and Lens TIFF");
                BitmapFrame Read(string path)
                {
                    using var stream = File.OpenRead(path);
                    return BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
                        BitmapCacheOption.OnLoad).Frames.Single();
                }
                var before = Read(Path.Combine(folder, control + ".tif"));
                var after = Read(outputPath);
                byte[] Pixels(BitmapFrame frame)
                {
                    var stride = checked(frame.PixelWidth * 6);
                    var bytes = new byte[checked(stride * frame.PixelHeight)];
                    frame.CopyPixels(bytes, stride, 0);
                    return bytes;
                }
                Check(before.Format == PixelFormats.Rgb48 && after.Format == PixelFormats.Rgb48 &&
                    Math.Max(after.PixelWidth, after.PixelHeight) == 768 && after.PixelWidth == before.PixelWidth && after.PixelHeight == before.PixelHeight
                    && !Pixels(before).AsSpan().SequenceEqual(Pixels(after)),
                    "native recipe export delivers changed 16-bit RGB pixels with Film off");
            }
            finally
            {
                foreach (var (property, value) in saved.Values) property.SetValue(recipe, value);
                notifications.SetValue(recipe, priorNotification);
            }
        }
    }
}
