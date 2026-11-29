using System;
using System.Buffers.Binary;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

public static partial class StartupHook
{
    private static async Task TestNativeWideOpticsExport(object bridge, object panel, object spatial, object window, bool large)
    {
        var requestedEdge = large ? 4352 : 1024;
        var enlargement = large ? 1 : 6;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(large ? 150 : 75));
        var token = deadline.Token;
        var recipe = ReadSelectedRecipeForTest(bridge, out var suppress);
        var document = Field(panel, "document")!;
        var originalRecipes = ((IEnumerable)Prop(document, "OutputRecipes")!).Cast<string>().ToArray();
        var fields = new[] { "FileType", "TiffBits", "TiffCompression", "DestinationRootFolder", "DestinationCustomRootFolder",
            "DestinationSubFolder", "DestinationFilename", "FileOverwriteAction", "ScaleType", "ScaleUnit", "ScaleLongEdge",
            "CropExportMethod", "WatermarkType", "SharpeningOutputControl", "IncludeAnnotations", "IncludeOverlay", "IncludeGuides",
            "ColorProfilePath" }.Select(name => recipe.GetType().GetProperty(name, Flags)!)
            .ToDictionary(property => property.Name, property => (Property: property, Value: property.GetValue(recipe)));
        void Set(string name, object value) => fields[name].Property.SetValue(recipe, value);
        void Choose(string name, string value) => Set(name, Enum.Parse(fields[name].Property.PropertyType, value));

        var program = window.GetType().Assembly.GetType("P1.C1.Program", true)!;
        var profiles = program.GetProperty("ColorProfileLibrary", Flags)!.GetValue(null)!;
        var srgb = (string)Prop(profiles, "SRGBProfilePath")!;
        var expectedIcc = SHA256.HashData(File.ReadAllBytes(srgb));
        var folderPath = Directory.CreateDirectory(Path.Combine(folder, "wide-optics-export")).FullName;
        var outputPath = Path.Combine(folderPath, "wide-optics.tif");
        var selection = new FixtureSelection(panel);
        var id = selection.Variants.First(variant => selection.Format(variant) == "NEF");
        selection.Select(id, id);
        var choices = (IDictionary)Field(spatial, "choices")!;
        var toggles = (IDictionary)Field(spatial, "toggles")!;
        var values = (IDictionary)Field(spatial, "values")!;
        void Pick(ComboBox control, string value) => control.SelectedItem = OpticalOption(control, value);
        void Value(object control, double value) => control.GetType().GetProperty("Value", Flags)!.SetValue(control, value);
        void SetValue(string option, double value) => Value(values[option]!, value);
        void Toggle(string option) => ((CheckBox)toggles[option]!).IsChecked = true;

        try
        {
            suppress.SetValue(recipe, true);
            Call(document, "ResetOutputRecipes", (object)new[] { (string)Prop(recipe, "Name")! });
            Choose("FileType", "Tiff");
            Choose("TiffCompression", "Zip");
            Set("TiffBits", 16);
            Choose("DestinationRootFolder", "CustomPath");
            Set("DestinationCustomRootFolder", folderPath);
            Set("DestinationSubFolder", "");
            Set("DestinationFilename", "wide-optics");
            Choose("FileOverwriteAction", "Rename");
            Choose("ScaleType", "LongEdge");
            Choose("ScaleUnit", "Pixel");
            Set("ScaleLongEdge", Convert.ChangeType(requestedEdge, fields["ScaleLongEdge"].Property.PropertyType));
            Choose("CropExportMethod", "Default");
            Choose("WatermarkType", "None");
            Choose("SharpeningOutputControl", "LensAndSharpening");
            Set("IncludeAnnotations", false);
            Set("IncludeOverlay", false);
            Set("IncludeGuides", false);
            Set("ColorProfilePath", srgb);

            ((CheckBox)Field(panel, "enableSpektraFilm")!).IsChecked = true;
            ((CheckBox)Field(panel, "scanInvert")!).IsChecked = false;
            Pick((ComboBox)Field(panel, "mode")!, "scan");
            Pick((ComboBox)Field(spatial, "inputSpace")!, "srgb");
            Pick((ComboBox)Field(spatial, "outputSpace")!, "srgb");
            Pick((ComboBox)Field(spatial, "previewSize")!, "1200");
            Pick((ComboBox)choices["film-format"]!, "8");
            Pick((ComboBox)choices["grain-model"]!, "off");
            Pick((ComboBox)choices["camera-diffusion-family"]!, "off");
            Value(Field(panel, "strength")!, 100);
            Value(DevelopmentSlider(panel, "dir_amount"), 1);
            SetValue("halation-amount", large ? .8 : 0);
            SetValue("scatter-amount", large ? .35 : 0);
            SetValue("enlarger-scale", enlargement);
            SetValue("dir-diffusion", 100);
            SetValue("dir-tail-size", large ? 80 : 250);
            SetValue("dir-tail-weight", .75);
            Toggle("dir-physical");
            Toggle("scanner-enabled");
            SetValue("scanner-mtf", 0);
            SetValue("scanner-unsharp-radius", 100);
            SetValue("scanner-unsharp-amount", 1.2);
            Toggle("scanner-unsharp-physical");
            var args = (string[])Call(spatial, "RendererOptions", Call(panel, "CurrentSettings"), "srgb", "srgb", true, false)!;
            string? Argument(string key)
            {
                var index = Array.IndexOf(args, "--" + key);
                return index >= 0 ? args[index + 1] : null;
            }
            Check(Argument("dir-physical") == "true" && Argument("scanner-unsharp-physical") == "true"
                && Argument("film-format") == "8" && Argument("enlarger-scale") == enlargement.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "saved look carries both wide optics and the requested film geometry");
            Check(Call(bridge, "RequiresSpektrafilm", false) is true, "native Export takes the Spektrafilm route");

            var assembly = panel.GetType().Assembly;
            var host = assembly.GetType("HostImageSource", true)!;
            var target = assembly.GetType("HostProfile", true)!.GetMethod("CaptureTarget", Flags)!.Invoke(null, new[] { window })!;
            var input = Enum.Parse(assembly.GetType("PreviewInputSpace", true)!, "Srgb");
            await ((Task)Call(spatial, "DrainPreviewWorkersAsync", token)!).WaitAsync(token);
            var snapshot = host.GetMethod("CaptureForExport", Flags)!.Invoke(null, new[] { window, target, input, true })!;
            var developed = await Task.Run(() => Call(snapshot, "RenderExport", null, token, true)!, token);
            var raw = Prop(developed, "Image")!;
            var crop = (System.Drawing.Rectangle)Prop(developed, "Crop")!;
            var width = (int)Prop(raw, "Width")!;
            var height = (int)Prop(raw, "Height")!;
            var rgba = (byte[])Prop(raw, "FloatBytes")!;
            Check(Prop(raw, "BitDepth") is 16 && Math.Max(crop.Width, crop.Height) == requestedEdge,
                "the independent reference develops the same original with the native RGB16 recipe dimensions");
            var worker = Path.Combine(Environment.GetEnvironmentVariable("SPEKTRAFILM_ROOT")!, "renderer", "SpektraStillRenderer.exe");
            if (large)
            {
                await VerifyWideOpticsAdapters(worker, args, rgba, width, height, token);
                return;
            }

            var command = Field(Field(bridge, "normal")!, "command")!;
            var status = (TextBlock)Field(spatial, "exportStatus")!;
            var activity = Field(spatial, "exportActivity")!;
            ShowNativeExportDialog(bridge, window, command, () =>
            {
                if (Prop(bridge, "Dialog") is not Window { IsVisible: true } owner
                    || owner.DataContext is not { } model || Prop(model, "ExportCommand") is not ICommand confirm
                    || !confirm.CanExecute(null)) return false;
                confirm.Execute(null);
                return true;
            }, failureAfterHandling: () => Prop(activity, "Active") is null && !File.Exists(outputPath) ? status.Text : null);
            Check(Directory.EnumerateFiles(folderPath).SequenceEqual(new[] { outputPath }),
                "the real Export command writes one TIFF at the native recipe destination");

            byte[] delivered;
            using (var stream = File.OpenRead(outputPath))
            {
                var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
                    BitmapCacheOption.OnDemand).Frames.Single();
                using var profile = frame.ColorContexts!.Single().OpenProfileStream();
                Check(frame.Format == PixelFormats.Rgb48 && frame.PixelWidth == crop.Width && frame.PixelHeight == crop.Height
                    && SHA256.HashData(profile).SequenceEqual(expectedIcc), "the delivered file reopens as RGB16 with the approved dimensions and sRGB ICC");
                delivered = new byte[crop.Width * crop.Height * 6];
                frame.CopyPixels(delivered, crop.Width * 6, 0);
            }
            var (wide, wideStats) = await DirectWideOpticsRender(worker, args, rgba, width, height, token);
            var (legacyDir, dirStats) = await DirectWideOpticsRender(worker, WithoutWide("dir-physical"), rgba, width, height, token);
            var (legacyScanner, scannerStats) = await DirectWideOpticsRender(worker, WithoutWide("scanner-unsharp-physical"), rgba, width, height, token);
            var measured = CompareWideOpticsPixels(delivered, wide, width, crop);
            var withoutDir = CompareWideOpticsPixels(delivered, legacyDir, width, crop);
            var withoutScanner = CompareWideOpticsPixels(delivered, legacyScanner, width, crop);
            Check(wideStats.GetProperty("scannerUnsharpReduction").GetInt32() > 1
                && scannerStats.GetProperty("scannerUnsharpReduction").GetInt32() == 1
                && wideStats.GetProperty("passCount").GetInt32() > dirStats.GetProperty("passCount").GetInt32(),
                "independent worker renders exercise both wide blur branches");
            Check(measured.MeanCode <= .5 && measured.MaximumCode <= 128, $"native TIFF matches the independent wide RGB16 reference ({measured})");
            Check(Math.Min(withoutDir.MeanCode, withoutScanner.MeanCode) > Math.Max(1, 10 * measured.MeanCode),
                $"disabling either wide effect is distinguishable in the delivered pixels (DIR {withoutDir.MeanCode:F3}, scanner {withoutScanner.MeanCode:F3} RGB16 codes)");
            File.WriteAllText(Path.Combine(folder, "wide-optics-pixels.json"), JsonSerializer.Serialize(new
            {
                crop.Width, crop.Height, sourceDepth = 16, sampleCount = delivered.Length / 2,
                iccSha256 = Convert.ToHexString(expectedIcc), nativeOutputBytes = new FileInfo(outputPath).Length,
                measured, withoutDir, withoutScanner, wideStats, dirStats, scannerStats
            }));
            File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} native wide optics export assertions");

            string[] WithoutWide(string key)
            {
                var copy = (string[])args.Clone();
                copy[Array.IndexOf(copy, "--" + key) + 1] = "false";
                return copy;
            }
        }
        finally
        {
            try
            {
                foreach (var (property, value) in fields.Values) property.SetValue(recipe, value);
                Call(document, "ResetOutputRecipes", (object)originalRecipes);
            }
            finally { suppress.SetValue(recipe, false); }
        }
    }

    private static async Task<(byte[] Pixels, JsonElement Metrics)> DirectWideOpticsRender(
        string exe, string[] args, byte[] rgba, int width, int height, CancellationToken stop,
        int? adapter = null, string? tileMode = null)
    {
        var start = new ProcessStartInfo(exe, "--export-stream")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("SPEKTRAFILM_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment.Remove("DOTNET_STARTUP_HOOKS");
        if (adapter is { } device)
            start.Environment["SPEKTRAFILM_VULKAN_DEVICE_INDEX"] = device.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (tileMode is not null) start.Environment["SPEKTRAFILM_VULKAN_TILE_MODE"] = tileMode;
        using var process = Process.Start(start) ?? throw new IOException("The independent film renderer did not start.");
        var stderr = process.StandardError.ReadToEndAsync(stop);
        var input = process.StandardInput.BaseStream;
        var output = process.StandardOutput.BaseStream;
        try
        {
            await input.WriteAsync(Encoding.ASCII.GetBytes($"FRAME {width} {height} {string.Join(' ', args)}\n"), stop);
            await input.WriteAsync(rgba, stop);
            await input.WriteAsync("METRICS\nQUIT\n"u8.ToArray(), stop);
            await input.FlushAsync(stop);
            var pixels = await ReadReply(rgba.Length);
            if (pixels.Length != rgba.Length) throw new InvalidDataException("The film renderer returned an incomplete reference.");
            using var metrics = JsonDocument.Parse(await ReadReply(65536));
            await process.WaitForExitAsync(stop);
            if (process.ExitCode != 0) throw new IOException("The independent film renderer failed. " + await stderr);
            return (pixels, metrics.RootElement.Clone());
        }
        finally { if (!process.HasExited) process.Kill(); }

        async Task<byte[]> ReadReply(int limit)
        {
            var header = new byte[8];
            await output.ReadExactlyAsync(header, stop);
            var status = BinaryPrimitives.ReadUInt32LittleEndian(header);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
            if (length > limit) throw new InvalidDataException("The independent renderer reply exceeds the fixture limit.");
            var payload = new byte[length];
            await output.ReadExactlyAsync(payload, stop);
            if (status != 0) throw new IOException(Encoding.UTF8.GetString(payload));
            return payload;
        }
    }

    private static async Task VerifyWideOpticsAdapters(string worker, string[] args, byte[] source,
        int width, int height, CancellationToken stop)
    {
        Check((long)width * height >= 12_000_000, "the real Nikon RAW supplies at least 12 MP of native RGB16 input");
        var (reference, stats) = await DirectWideOpticsRender(worker, args, source, width, height, stop, 0, "legacy");
        VerifyRoute(stats, tiled: false);
        var rows = new System.Collections.Generic.List<object>
        {
            new { adapter = 0, route = "full", difference = new WideOpticsFloatDifference(0, 0), stats },
        };
        foreach (var (adapter, route, tolerance) in new[]
        {
            (0, "tiled", 2e-6),
            (1, "legacy", 1d / ushort.MaxValue),
            (1, "tiled", 1d / ushort.MaxValue),
        })
        {
            var (pixels, metrics) = await DirectWideOpticsRender(worker, args, source, width, height, stop, adapter, route);
            VerifyRoute(metrics, route == "tiled");
            var difference = CompareFloatWideOptics(reference, pixels, source);
            rows.Add(new { adapter, route, difference, stats = metrics });
            SaveReport(); // Preserve completed routes if a later adapter refuses the workload.
            Check(difference.Maximum <= tolerance,
                $"adapter {adapter} {route} preserves the large wide-optics RGB and original alpha (max {difference.Maximum:G4})");
        }
        File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} large native RAW wide optics assertions");

        void SaveReport() => File.WriteAllText(Path.Combine(folder, "wide-optics-adapters.json"), JsonSerializer.Serialize(new
        {
            width, height, sourceDepth = 16, sourceSha256 = Convert.ToHexString(SHA256.HashData(source)),
            workerSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(worker))), rows
        }));

        static void VerifyRoute(JsonElement metrics, bool tiled)
        {
            Check(metrics.GetProperty("tiled").GetBoolean() == tiled
                && (!tiled || metrics.GetProperty("tileCount").GetInt32() > 1)
                && metrics.GetProperty("scannerUnsharpReduction").GetInt32() > 1,
                "the worker confirms the requested layout and the reduced scanner kernel");
        }
    }

    private sealed record WideOpticsFloatDifference(double Mean, double Maximum);

    private static WideOpticsFloatDifference CompareFloatWideOptics(byte[] reference, byte[] candidate, byte[] source)
    {
        var expected = MemoryMarshal.Cast<byte, float>(reference.AsSpan());
        var observed = MemoryMarshal.Cast<byte, float>(candidate.AsSpan());
        var original = MemoryMarshal.Cast<byte, float>(source.AsSpan());
        var total = 0d;
        var maximum = 0d;
        for (var index = 0; index < expected.Length; index += 4)
        {
            if (expected[index + 3] != original[index + 3] || observed[index + 3] != original[index + 3])
                throw new InvalidDataException("A wide-optics render changed source alpha.");
            for (var channel = index; channel < index + 3; channel++)
            {
                var delta = Math.Abs((double)observed[channel] - expected[channel]);
                if (!double.IsFinite(delta)) throw new InvalidDataException("Non-finite wide-optics comparison.");
                total += delta;
                maximum = Math.Max(maximum, delta);
            }
        }
        return new(total / (expected.Length / 4 * 3), maximum);
    }

    private sealed record WideOpticsPixelDifference(double MeanCode, int MaximumCode);

    private static WideOpticsPixelDifference CompareWideOpticsPixels(byte[] delivered, byte[] reference, int width, System.Drawing.Rectangle crop)
    {
        var native = MemoryMarshal.Cast<byte, ushort>(delivered.AsSpan());
        var film = MemoryMarshal.Cast<byte, float>(reference.AsSpan());
        var index = 0;
        long total = 0;
        var max = 0;
        for (var y = crop.Top; y < crop.Bottom; y++)
        {
            for (var x = crop.Left; x < crop.Right; x++)
            {
                var pixel = (y * width + x) * 4;
                for (var channel = 0; channel < 3; channel++)
                {
                    var value = film[pixel + channel];
                    if (!float.IsFinite(value)) throw new InvalidDataException("Non-finite independent film render.");
                    var expected = (int)Math.Round(Math.Clamp((double)value, 0, 1) * ushort.MaxValue);
                    var delta = Math.Abs(native[index++] - expected);
                    total += delta;
                    max = Math.Max(max, delta);
                }
            }
        }
        return new((double)total / index, max);
    }
}
