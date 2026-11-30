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
        var radialSource = Environment.GetEnvironmentVariable("SPEKTRAFILM_HOST_RADIAL_OPTICS_SOURCE");
        var radial = !string.IsNullOrEmpty(radialSource);
        var selection = radial ? new FixtureSelection(panel, 1, path => string.Equals(Path.GetFileName(path),
            radialSource, StringComparison.OrdinalIgnoreCase)) : new FixtureSelection(panel);
        var ids = selection.Variants.OrderByDescending(id => selection.Format(id) == "RAF").ToArray();
        Check(ids.Length == (radial ? 1 : 4), "the requested private optics fixture variants are available");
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
        const int testEdge = 720;
        quality.SelectedItem = quality.ItemsSource.Cast<object>().Single(item => Prop(item, "Id") is "720");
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
            var slider = (FrameworkElement)Field(sliders[key]!, "control")!;
            Check(slider.IsEnabled, key + " is enabled in the host tool");
            slider.GetType().GetProperty("Value", Flags)!.SetValue(slider, (decimal)value);
        }

        async Task<byte[]> ViewerPixels()
        {
            await WaitFor(() => Prop(viewer, "HasPainted") is true && Field(spatial, "frameCurrent") is true,
                "the adjusted Viewer frame settled");
            var frame = (BitmapSource)Field(spatial, "viewerFrame")!;
            var pixels = new byte[frame.PixelWidth * frame.PixelHeight * 4];
            frame.CopyPixels(pixels, frame.PixelWidth * 4, 0);
            return pixels;
        }

        void CheckNativeOnly(string label) => Check(Prop(viewer, "HasPainted") is false
            && Prop(hosted, "IsSpektraExportActive") is false && Call(bridge, "RequiresSpektrafilm", false) is false, label);

        if (radial)
        {
            var manager = ((Delegate)Field(bridge, "destinations")!).DynamicInvoke()!;
            var selectedRecipe = manager.GetType().GetProperty("SelectedDestination", Flags)!;
            if (selectedRecipe.GetValue(manager) is null)
            {
                var program = window.GetType().Assembly.GetType("P1.C1.Program", true)!;
                var library = program.GetProperty("DestinationManager", Flags)!.GetValue(null)!;
                var first = ((IEnumerable)Prop(library, "Destinations")!).Cast<object>().First();
                SetOutputRecipes(Field(panel, "document")!, (string)Prop(first, "Name")!);
                selectedRecipe.SetValue(manager, first);
            }
            await ExportOptics();
            File.WriteAllText(Path.Combine(folder, phase + ".passed"), $"PASS {checks} radial optics observations");
            return;
        }
        if (phase == "first")
        {
            Check(film.IsChecked is false && diffuse.IsChecked is false && lens.IsChecked is false
                && Prop(hosted, "IsSpektraExportActive") is false, "all three effects default off");
            lens.IsChecked = true;
            CheckNativeOnly("neutral Lens leaves the native Viewer and Export in control");
            SetSlider("lens-vignette", .5);
            var mildLens = await ViewerPixels();
            SetSlider("lens-vignette", 2);
            var strongLens = await ViewerPixels();
            Check(!strongLens.SequenceEqual(mildLens), "changing just the Lens dial changes the displayed pixels");
            SetSlider("lens-vignette", 0);
            CheckNativeOnly("zeroing the last Lens dial immediately restores native pixels");
            lens.IsChecked = false;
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
            var mildDiffuse = await ViewerPixels();
            SetSlider("standalone-diffusion-strength", 2);
            var strongDiffuse = await ViewerPixels();
            Check(!strongDiffuse.SequenceEqual(mildDiffuse), "changing just the Diffuse dial changes the displayed pixels");
            SetSlider("standalone-diffusion-strength", 0);
            CheckNativeOnly("zero diffusion strength restores the native Viewer and Export");
            SetSlider("standalone-diffusion-strength", .5);
            var family = (ComboBox)((IDictionary)Field(spatial, "choices")!)["standalone-diffusion-family"]!;
            var originalFamily = family.SelectedItem;
            family.SelectedItem = OpticalOption(family, "off");
            CheckNativeOnly("the Off filter restores native pixels with a saved nonzero strength");
            family.SelectedItem = originalFamily;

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
            CheckNativeOnly("turning off the last saved effect removes the Viewer frame and restores native Export");
        }
        File.WriteAllText(Path.Combine(folder, phase + ".passed"), $"PASS {checks} independent optics assertions");

        async Task ExportOptics()
        {
            var recipe = ReadSelectedRecipeForTest(bridge, out var notifications);
            var saved = new[] { "FileType", "TiffBits", "DestinationRootFolder", "DestinationCustomRootFolder",
                    "DestinationSubFolder", "DestinationFilename", "FileOverwriteAction", "CropExportMethod",
                    "WatermarkType", "SharpeningOutputControl", "IncludeAnnotations", "IncludeOverlay", "IncludeGuides",
                    "ScaleType", "ScaleUnit", "ScaleLongEdge", "ColorProfilePath" }
                .Select(name => recipe.GetType().GetProperty(name, Flags)!)
                .ToDictionary(property => property.Name, property => (Property: property, Value: property.GetValue(recipe)));
            void Set(string name, object value) => saved[name].Property.SetValue(recipe, value);
            void Choose(string name, string value) => Set(name, Enum.Parse(saved[name].Property.PropertyType, value));
            var document = Field(panel, "document")!;
            var originalRecipes = SnapshotOutputRecipes(document);
            var journal = Field(spatial, "exportJobs")!;
            var priorNotification = notifications.GetValue(recipe);
            notifications.SetValue(recipe, true);
            try
            {
                SetOutputRecipes(document, (string)Prop(recipe, "Name")!);
                var program = window.GetType().Assembly.GetType("P1.C1.Program", true)!;
                Set("ColorProfilePath", Prop(program.GetProperty("ColorProfileLibrary", Flags)!.GetValue(null)!, "SRGBProfilePath")!);
                Choose("FileType", "Tiff");
                Set("TiffBits", 16);
                Choose("ScaleType", "LongEdge");
                Choose("ScaleUnit", "Pixel");
                Set("ScaleLongEdge", Convert.ChangeType(testEdge, saved["ScaleLongEdge"].Property.PropertyType));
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
                async Task<BitmapFrame> NativeTiff(string name)
                {
                    Set("DestinationFilename", name);
                    ExecuteNativeExportCommand(previous);
                    BitmapFrame? frame = null;
                    await WaitFor(() =>
                    {
                        try { frame = Read(Path.Combine(folder, name + ".tif")); return true; }
                        catch (Exception error) when (error is IOException or System.IO.FileFormatException or NotSupportedException)
                        { return false; }
                    }, "Capture One wrote " + name);
                    return frame!;
                }
                diffuse.IsChecked = lens.IsChecked = false;
                var before = await NativeTiff("Native optics reference");
                if (radial)
                {
                    Choose("CropExportMethod", "Ignore");
                    await NativeTiff("Native full canvas");
                    Choose("CropExportMethod", "Default");
                }
                lens.IsChecked = true;
                SetSlider("lens-distortion", 0);
                SetSlider("lens-vignette", 0);
                SetSlider("lens-fringe", 0);
                if (radial)
                {
                    SavePainter("Native viewer");
                    SetSlider("lens-distortion", .064);
                }
                else
                {
                    var neutral = await NativeTiff("Neutral lens");
                    Check(Pixels(before).SequenceEqual(Pixels(neutral)), "neutral Lens is pixel-identical to the host's own 16-bit TIFF");
                    SetSlider("lens-vignette", 2);
                }
                var displayed = await ViewerPixels();
                if (radial)
                {
                    SavePainter("Radial viewer");
                    SaveImage("Radial canvas", (BitmapSource)Field(spatial, "viewerFrame")!);
                    using var support = JsonDocument.Parse((string)Call(panel, "BuildSupportDetails")!);
                    File.WriteAllText(Path.Combine(folder, "viewer-presentation.json"),
                        support.RootElement.GetProperty("ViewerPresentation").GetRawText());
                }
                const string result = "Lens only";
                Set("DestinationFilename", result);
                ShowNativeExportDialog(bridge, window, normal, () =>
                {
                    if (Prop(bridge, "Dialog") is not Window { IsVisible: true, DataContext: { } model }
                        || Prop(model, "ExportCommand") is not ICommand confirm || !confirm.CanExecute(null))
                        return false;
                    confirm.Execute(null);
                    return true;
                });
                var outputPath = Path.Combine(folder, result + ".tif");
                await WaitFor(() => Call(journal, "ReadLatest") is { } job &&
                    Equals(Prop(job, "Destination"), outputPath) && Prop(job, "Stage")?.ToString() == "Completed",
                    "native Export dialog completes the Lens-only TIFF");
                BitmapFrame Read(string path)
                {
                    using var stream = File.OpenRead(path);
                    return BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
                        BitmapCacheOption.OnLoad).Frames.Single();
                }
                var after = Read(outputPath);
                byte[] Pixels(BitmapFrame frame)
                {
                    var stride = checked(frame.PixelWidth * 6);
                    var bytes = new byte[checked(stride * frame.PixelHeight)];
                    frame.CopyPixels(bytes, stride, 0);
                    return bytes;
                }
                Check(before.Format == PixelFormats.Rgb48 && after.Format == PixelFormats.Rgb48 &&
                    Math.Max(after.PixelWidth, after.PixelHeight) == testEdge && after.PixelWidth == before.PixelWidth && after.PixelHeight == before.PixelHeight
                    && !Pixels(before).AsSpan().SequenceEqual(Pixels(after)),
                    "native recipe export delivers changed 16-bit RGB pixels with Film off");
                if (radial) return;
                var native = Pixels(before);
                var vignette = Pixels(after);
                var width = after.PixelWidth;
                var height = after.PixelHeight;
                Check(displayed.Length == width * height * 4, "the test RAF's Viewer and native export canvases align");
                double MeanChange(byte[] pixels, int channel, bool centre)
                {
                    long total = 0;
                    int count = 0;
                    for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                    {
                        var dx = Math.Abs(x - width * .5) / width;
                        var dy = Math.Abs(y - height * .5) / height;
                        if (centre ? dx > .04 || dy > .04 : dx < .35 || dy < .35) continue;
                        var i = (y * width + x) * 6 + 2 * channel;
                        total += BitConverter.ToUInt16(pixels, i) - BitConverter.ToUInt16(native, i);
                        count++;
                    }
                    return total / (count * 257.0); // Display-code equivalents for the sRGB recipe.
                }
                var centre = Enumerable.Range(0, 3).Select(c => MeanChange(vignette, c, true)).ToArray();
                var corners = Enumerable.Range(0, 3).Select(c => MeanChange(vignette, c, false)).ToArray();
                var viewerRgb = Enumerable.Range(0, 3).Select(c =>
                {
                    var delta = 0d;
                    var count = 0;
                    for (int y = height * 46 / 100; y < height * 54 / 100; y++)
                    for (int x = width * 46 / 100; x < width * 54 / 100; x++)
                    {
                        var pixel = y * width + x;
                        delta += displayed[pixel * 4 + 2 - c] - BitConverter.ToUInt16(native, pixel * 6 + c * 2) / 257d;
                        count++;
                    }
                    return delta / count;
                }).ToArray();
                File.WriteAllText(Path.Combine(folder, "optics-pixel-check.json"), JsonSerializer.Serialize(new { centre, corners, viewerRgb }));
                lens.IsChecked = false;
                diffuse.IsChecked = true;
                var diffused = await NativeTiff("Diffuse only");
                var diffusionPixels = Pixels(diffused);
                Check(diffused.Format == PixelFormats.Rgb48 && !native.SequenceEqual(diffusionPixels)
                    && !vignette.SequenceEqual(diffusionPixels), "the Diffuse-only 16-bit export has its own spatial effect");
                lens.IsChecked = true;
                SetSlider("lens-distortion", -.12);
                SetSlider("lens-vignette", 1.4);
                SetSlider("lens-fringe", .01);
                Check(centre.All(c => Math.Abs(c) < 2) && corners.All(c => c < -2),
                    "vignette preserves the central RGB values and darkens the corners against a genuine native TIFF");
                Check(viewerRgb.All(c => Math.Abs(c) < 2), "the settled Viewer also preserves the native central RGB values");
            }
            finally
            {
                foreach (var (property, value) in saved.Values) property.SetValue(recipe, value);
                Call(document, "ResetOutputRecipes", (object)originalRecipes);
                notifications.SetValue(recipe, priorNotification);
            }
        }

        void SavePainter(string name)
        {
            var grid = (DependencyObject)Prop(Prop(window, "Viewer")!, "VariantGridView")!;
            var painter = Descendants(grid).OfType<FrameworkElement>()
                .First(element => element.GetType().Name == "WPFViewer" && element.IsVisible && element.ActualWidth > 0);
            var scale = Math.Min(1, 960 / Math.Max(painter.ActualWidth, painter.ActualHeight));
            var image = new RenderTargetBitmap((int)Math.Ceiling(painter.ActualWidth * scale),
                (int)Math.Ceiling(painter.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            image.Render(painter);
            SaveImage(name, image);
        }

        void SaveImage(string name, BitmapSource image)
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var stream = File.Create(Path.Combine(folder, name + ".png"));
            encoder.Save(stream);
        }
    }
}
