using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

public static partial class StartupHook
{
    private sealed record PanelControl(string Section, string Label, string Kind, string Capability, string? Option = null);

    private static async Task VerifyLegacyBatchLook(object panel, object spatial, object store, object window, Guid variant)
    {
        var original = Call(panel, "CaptureLook")!;
        var saved = JsonSerializer.SerializeToNode(original, original.GetType())!.AsObject();
        var film = saved["Look"]!.AsObject();
        film["Film"] = "kodak_portra_400";
        film["Mode"] = "print";
        film["SpectralMethod"] = "hanatos2025";
        film["Development"] = new JsonObject();
        var optics = saved["Optics"]!.AsObject();
        optics["Numbers"] = new JsonObject
        {
            ["grain-seed"] = 17.5, ["grain-synthesis-samples"] = 79.7, ["grain-synthesis-cell-cap"] = 18.49,
            ["camera-diffusion-strength"] = 1.375,
        };
        optics["Selections"] = new JsonObject
        {
            ["grain-model"] = "synthesis", ["camera-diffusion-family"] = "pro_mist",
        };
        saved["Enabled"] = true;
        var legacy = JsonSerializer.Deserialize(saved, original.GetType())!;
        try
        {
            Call(store, "Queue", variant, legacy);
            Call(store, "FlushVariant", variant);
            var path = (string)Call(store, "GetPath", variant)!;
            var before = File.ReadAllBytes(path);
            var profile = panel.GetType().Assembly.GetType("HostProfile", throwOnError: true)!;
            var selection = (IEnumerable)profile.GetMethod("CaptureSelectionSet", Flags)!
                .Invoke(null, new[] { window, Prop(panel, "Document") })!;
            var item = selection.Cast<object>().Single(entry => Equals(Prop(Prop(entry, "Variant")!, "UUID"), variant));
            var pending = (Task)Call(spatial, "CaptureBatchSourceAsync", item, CancellationToken.None, null)!;
            await pending.WaitAsync(TimeSpan.FromSeconds(15));
            var arguments = (string[])Prop(Prop(pending, "Result")!, "Arguments")!;

            Call(panel, "InvalidateLookSelection");
            Call(panel, "SyncSelection");
            var panelArguments = (string[])Call(spatial, "RendererOptions", Call(panel, "CurrentSettings"), "srgb", "srgb", true, false)!;
            Check(arguments.SequenceEqual(panelArguments), "native batch preflight and the loaded Viewer look compile identical v1 export arguments");
            string Option(string key) => arguments[Array.IndexOf(arguments, "--" + key) + 1];
            Check(Option("dir-amount") == "1" && Option("spectral-method") == "hanatos2025",
                "native batch uses the panel's inherited development default and retains the saved reconstruction");
            Check(Option("grain-seed") == "18" && Option("grain-synthesis-samples") == "80"
                && Option("grain-synthesis-cell-cap") == "18" && Option("camera-diffusion-strength") == "1.375",
                "native batch rounds legacy integer grain values and preserves fractional optics");
            Check(before.AsSpan().SequenceEqual(File.ReadAllBytes(path)),
                "native batch and Viewer load leave the original sparse version-one file intact");

            film["Film"] = "fujifilm_provia_100f";
            film["Mode"] = "scan";
            film["ScanInvert"] = true;
            Call(store, "Queue", variant, JsonSerializer.Deserialize(saved, original.GetType()));
            Call(store, "FlushVariant", variant);
            var scan = Call(panel, "ReadBatchLook", variant)!;
            var stored = Call(store, "Read", variant)!;
            Check(Prop(Prop(scan, "Look")!, "ScanInvert") is false && Prop(Prop(stored, "Look")!, "ScanInvert") is true,
                "native batch suppresses inactive positive-film inversion and preserves its staged setting");

            film["Mode"] = "print";
            Call(store, "Queue", variant, JsonSerializer.Deserialize(saved, original.GetType()));
            Call(store, "FlushVariant", variant);
            var invalid = false;
            try { Call(panel, "ReadBatchLook", variant); }
            catch (TargetInvocationException error) when (error.InnerException is InvalidDataException inner
                && inner.Message == "This positive film needs scan mode.") { invalid = true; }
            Check(invalid, "native batch rejects the same unsupported print and positive-film combination as the panel");
        }
        finally
        {
            Call(store, "Queue", variant, original);
            Call(store, "FlushVariant", variant);
            Call(panel, "InvalidateLookSelection");
            Call(panel, "SyncSelection");
        }
    }

    private static void VerifyNativeSliderTypes(object panel, object spatial, object store, Guid variant)
    {
        var sliders = (IDictionary)Field(spatial, "values")!;
        var cases = new[]
        {
            ("grain-seed", 17.5m, 18d), ("grain-sublayer-count", 3.5m, 4d),
            ("grain-synthesis-samples", 79.7m, 80d), ("grain-synthesis-cell-cap", 18.49m, 18d),
            ("camera-diffusion-strength", 1.375m, 1.375), ("camera-diffusion-warmth", -.375m, -.375),
        };
        var original = Call(spatial, "CaptureSettings")!;
        var choices = (IDictionary)Field(spatial, "choices")!;
        var cameraFilter = (ComboBox)choices["camera-diffusion-family"]!;
        var model = (ComboBox)choices["grain-model"]!;
        var emulsion = (CheckBox)((IDictionary)Field(spatial, "toggles")!)["grain-sublayers"]!;
        cameraFilter.SelectedItem = OpticalOption(cameraFilter, "pro_mist");
        emulsion.IsChecked = false;
        var legacy = Call(spatial, "CaptureSettings")!;
        var legacyNumbers = (IDictionary)Prop(legacy, "Numbers")!;
        foreach (var (key, entered, expected) in cases)
        {
            model.SelectedItem = OpticalOption(model, key.StartsWith("grain-synthesis-", StringComparison.Ordinal) ? "synthesis" : "production");
            var slider = sliders[key]!;
            var control = Field(slider, "control")!;
            var value = control.GetType().GetProperty("Value", Flags)!;
            var notifications = new List<double>();
            var changed = slider.GetType().GetEvent("ValueChanged", Flags)!;
            EventHandler observe = (_, _) => notifications.Add((double)Prop(slider, "Value")!);
            changed.GetAddMethod(nonPublic: true)!.Invoke(slider, new object[] { observe });
            try
            {
                value.SetValue(control, entered);
            }
            finally
            {
                changed.GetRemoveMethod(nonPublic: true)!.Invoke(slider, new object[] { observe });
            }
            var saved = Call(store, "Read", variant)!;
            var numbers = (IDictionary)Prop(Prop(saved, "Optics")!, "Numbers")!;
            Check(notifications.SequenceEqual(new[] { expected }) && Equals(numbers[key], expected),
                $"{key} publishes and persists one valid setting from the native value change");
            legacyNumbers[key] = (double)entered;
            Call(slider, "ResetToDefault");
            Check(Equals(Prop(slider, "Value"), Prop(slider, "Initial")), $"{key} resets to its declared default");
        }
        Call(spatial, "ValidateSettings", legacy);
        Call(spatial, "LoadSettings", legacy);
        var controls = (IDictionary)Prop(Call(spatial, "CaptureSettings")!, "Numbers")!;
        model.SelectedItem = OpticalOption(model, "production");
        var production = OpticalWire(panel, spatial, Call(spatial, "CaptureSettings"));
        model.SelectedItem = OpticalOption(model, "synthesis");
        var synthesis = OpticalWire(panel, spatial, Call(spatial, "CaptureSettings"));
        foreach (var (key, entered, expected) in cases)
        {
            var wire = key.StartsWith("grain-synthesis-", StringComparison.Ordinal) ? synthesis : production;
            Check(Equals(controls[key], expected) && Equals(legacyNumbers[key], (double)entered)
                && wire[key] == expected.ToString(System.Globalization.CultureInfo.InvariantCulture),
                $"{key} loads legacy numeric input and emits a supported renderer value");
        }
        Call(spatial, "LoadSettings", original);
    }

    private static void VerifyOpticalModeDependencies(object panel, object spatial)
    {
        var mode = (ComboBox)Field(panel, "mode")!;
        var choices = (IDictionary)Field(spatial, "choices")!;
        var diffusion = (ComboBox)choices["print-diffusion-family"]!;
        var cameraFilter = (ComboBox)choices["camera-diffusion-family"]!;
        var scanner = (CheckBox)((IDictionary)Field(spatial, "toggles")!)["scanner-enabled"]!;
        var sliders = (IDictionary)Field(spatial, "values")!;
        var glare = sliders["scanner-glare"]!;
        var invert = (CheckBox)Field(panel, "scanInvert")!;
        var value = glare.GetType().GetProperty("Value", Flags)!;
        var preflash = DevelopmentSlider(panel, "preflash_exposure");
        var preflashValue = preflash.GetType().GetProperty("Value", Flags)!;
        var enabled = (CheckBox)Field(panel, "enableSpektraFilm")!;
        var previousMode = mode.SelectedItem;
        var previousDiffusion = diffusion.SelectedItem;
        var previousCameraFilter = cameraFilter.SelectedItem;
        var wasInverted = invert.IsChecked;
        var previousScanner = scanner.IsChecked;
        var previousGlare = value.GetValue(glare);
        var previousPreflash = preflashValue.GetValue(preflash);
        var wasEnabled = enabled.IsChecked;
        var sections = ((IEnumerable)Field(spatial, "printOnlyControls")!).Cast<FrameworkElement>().ToArray();
        var commands = new Dictionary<string, string[]>();
        void Record(string modeName)
        {
            var look = Call(panel, "CurrentSettings")!;
            foreach (var (name, export, draft) in new[] { ("settled", false, false), ("draft", false, true), ("export", true, false) })
                commands.Add(modeName + "-" + name, (string[])Call(spatial, "RendererOptions", look, "srgb", "srgb", export, draft)!);
            var saved = Call(panel, "CaptureLook")!;
            File.WriteAllText(Path.Combine(folder, "renderer-look-" + modeName + ".json"), JsonSerializer.Serialize(saved, saved.GetType()));
        }
        try
        {
            enabled.IsChecked = true;
            mode.SelectedItem = OpticalOption(mode, "print");
            diffusion.SelectedItem = OpticalOption(diffusion, "pro_mist");
            cameraFilter.SelectedItem = OpticalOption(cameraFilter, "pro_mist");
            scanner.IsChecked = true;
            value.SetValue(glare, .07d);
            preflashValue.SetValue(preflash, .25d);
            var print = OpticalWire(panel, spatial);
            Check(sections.Length == 2 && sections.All(section => section.IsEnabled)
                && print["print-diffusion-family"] == "pro_mist" && print["scanner-glare"] == "0.07",
                "Print Simulation enables the two print-only groups and sends their staged values");
            Record("print");

            invert.IsChecked = false;
            mode.SelectedItem = OpticalOption(mode, "scan");
            var scan = OpticalWire(panel, spatial);
            var omitted = print.Keys.Except(scan.Keys).ToArray();
            string[] printing = ["print-exposure", "print-gamma", "print-push-pull", "print-shadow-shape",
                "print-highlight-shape", "print-bleach-bypass", "cyan-filter", "magenta-filter", "yellow-filter",
                "preflash", "preflash-magenta", "preflash-yellow"];
            Check(sections.All(section => !section.IsEnabled) && scan["mode"] == "scan"
                && omitted.Count(key => key.StartsWith("print-diffusion-", StringComparison.Ordinal)
                    || key.StartsWith("scanner-glare", StringComparison.Ordinal)) == 13
                && omitted.Length == 13 + printing.Length && printing.All(omitted.Contains)
                && scan.ContainsKey("camera-diffusion-strength") && scan.ContainsKey("scanner-unsharp-amount"),
                "Scan Film omits print-only development and optics while retaining camera diffusion and scanner sharpening");
            var staged = Call(spatial, "CaptureSettings")!;
            Check(Equals(((IDictionary)Prop(staged, "Selections")!)["print-diffusion-family"], "pro_mist")
                && Equals(((IDictionary)Prop(staged, "Numbers")!)["scanner-glare"], .07d),
                "switching to Scan Film retains the dormant print optics in saved look state");
            Record("scan");
            invert.IsChecked = true;
            Record("scan-inverted");
            invert.IsChecked = false;

            mode.SelectedItem = OpticalOption(mode, "print");
            var returned = OpticalWire(panel, spatial);
            Check(sections.All(section => section.IsEnabled) && print.SequenceEqual(returned),
                "returning to Print Simulation restores the exact staged renderer request");
            File.WriteAllText(Path.Combine(folder, "renderer-option-vectors.json"), JsonSerializer.Serialize(commands));
        }
        finally
        {
            mode.SelectedItem = previousMode;
            invert.IsChecked = wasInverted;
            diffusion.SelectedItem = previousDiffusion;
            cameraFilter.SelectedItem = previousCameraFilter;
            scanner.IsChecked = previousScanner;
            value.SetValue(glare, previousGlare);
            preflashValue.SetValue(preflash, previousPreflash);
            enabled.IsChecked = wasEnabled;
        }
    }

    private static FrameworkElement DevelopmentSlider(object panel, string key)
    {
        var entry = ((IDictionary)Field(panel, "development")!)[key]!;
        return (FrameworkElement)Field(entry, "Item1")!;
    }

    private static void VerifyFilmStagePrerequisites(object panel, object spatial)
    {
        var mode = (ComboBox)Field(panel, "mode")!;
        var enabled = (CheckBox)Field(panel, "enableSpektraFilm")!;
        var optics = (IDictionary)Field(spatial, "values")!;
        var customDir = (CheckBox)((IDictionary)Field(spatial, "toggles")!)["custom-dir-rgb"]!;
        var original = Call(panel, "CaptureLook")!;
        void Select(string id) => mode.SelectedItem = OpticalOption(mode, id);
        void Value(FrameworkElement slider, double number) => slider.GetType().GetProperty("Value", Flags)!.SetValue(slider, number);
        Dictionary<string, string> Wire() => OpticalWire(panel, spatial);
        static bool HasDisabledHint(FrameworkElement slider) => !slider.IsEnabled && slider.ToolTip is string hint
            && ToolTipService.GetShowOnDisabled(slider)
            && AutomationProperties.GetItemStatus((DependencyObject)Field(slider, "control")!) == hint;
        void Record(string name, Dictionary<string, string> dormant, Dictionary<string, string> active, Dictionary<string, string> staged) =>
            File.WriteAllText(Path.Combine(folder, "native-" + name + "-stage-vectors.json"), JsonSerializer.Serialize(new
            {
                Dormant = dormant, Active = active, Staged = staged,
            }));

        var preflash = DevelopmentSlider(panel, "preflash_exposure");
        var magenta = DevelopmentSlider(panel, "preflash_magenta");
        var yellow = DevelopmentSlider(panel, "preflash_yellow");
        var dir = DevelopmentSlider(panel, "dir_amount");
        var same = DevelopmentSlider(panel, "dir_same_layer");
        var inter = DevelopmentSlider(panel, "dir_interlayer");
        var diffusion = (FrameworkElement)optics["dir-diffusion"]!;
        var tail = (FrameworkElement)optics["dir-tail-size"]!;
        var channel = (FrameworkElement)optics["dir-r-to-g"]!;
        try
        {
            enabled.IsChecked = true;
            Select("print");
            Value(preflash, .31);
            Value(magenta, -15);
            Value(yellow, 23);
            var preflashActive = Wire();
            Check(magenta.IsEnabled && yellow.IsEnabled && preflashActive["preflash-magenta"] == "-15" && preflashActive["preflash-yellow"] == "23",
                "positive preflash enables both native colour controls and uses their exact values");
            Select("scan");
            Check(HasDisabledHint(magenta) && HasDisabledHint(yellow) && !Wire().Keys.Any(key => key.StartsWith("preflash", StringComparison.Ordinal)),
                "Scan Film disables preflash colour and omits print-stage arguments");
            Select("print");
            Check(Wire().SequenceEqual(preflashActive), "returning to Print Simulation restores preflash");
            Value(preflash, 0);
            var preflashDormant = Wire();
            Check(preflash.IsEnabled && HasDisabledHint(magenta) && HasDisabledHint(yellow) && preflashDormant["preflash"] == "0"
                && !preflashDormant.ContainsKey("preflash-magenta") && !preflashDormant.ContainsKey("preflash-yellow"),
                "zero preflash keeps the amount available with a native tooltip and item status on each dormant colour control");
            var saved = Call(panel, "CaptureLook")!;
            Value(preflash, .31);
            Value(magenta, 8);
            Call(panel, "ApplyControls", Prop(saved, "Look"), Prop(saved, "Optics"), Prop(saved, "Enabled"), Prop(saved, "Grain"));
            Check(HasDisabledHint(magenta) && Wire().SequenceEqual(preflashDormant), "loading a saved zero preflash restores native availability");
            Value(preflash, .31);
            Check(Wire().SequenceEqual(preflashActive), "loading a saved zero preflash keeps staged colour");
            Record("preflash", preflashDormant, preflashActive, new() { ["preflash-magenta"] = "-15", ["preflash-yellow"] = "23" });

            Value(dir, .9);
            Value(same, .4);
            Value(inter, 1.5);
            customDir.IsChecked = true;
            Value(diffusion, 35);
            Value((FrameworkElement)optics["dir-tail-weight"]!, .2);
            Value(tail, 420);
            Value(channel, .81);
            var dirActive = Wire();
            Check(same.IsEnabled && inter.IsEnabled && customDir.IsEnabled && diffusion.IsEnabled && tail.IsEnabled && channel.IsEnabled
                && dirActive["dir-same-layer"] == "0.4" && dirActive["dir-interlayer"] == "1.5" && dirActive["dir-r-to-g"] == "0.81",
                "positive DIR activates inhibition, diffusion, tail and enabled stock override controls");
            Value(dir, 0);
            var dirDormant = Wire();
            Check(dir.IsEnabled && HasDisabledHint(same) && HasDisabledHint(inter) && HasDisabledHint(diffusion)
                && HasDisabledHint(channel) && !customDir.IsEnabled && dirDormant["dir-amount"] == "0"
                && dirDormant.Keys.Count(key => key.StartsWith("dir-", StringComparison.Ordinal)) == 1,
                "zero DIR leaves its amount editable while inhibition, diffusion and RGB overrides are dormant");
            var savedDir = Call(panel, "CaptureLook")!;
            Value(dir, .9);
            Value(channel, .12);
            Call(panel, "ApplyControls", Prop(savedDir, "Look"), Prop(savedDir, "Optics"), Prop(savedDir, "Enabled"), Prop(savedDir, "Grain"));
            Check(HasDisabledHint(diffusion) && Wire().SequenceEqual(dirDormant), "loading a saved zero DIR restores the optical availability");
            Value(dir, .9);
            Check(Wire().SequenceEqual(dirActive), "loading a saved zero DIR keeps the inhibition and optical values");
            Record("dir", dirDormant, dirActive, new()
            {
                ["dir-same-layer"] = "0.4", ["dir-interlayer"] = "1.5", ["dir-diffusion"] = "35",
                ["dir-tail-size"] = "420", ["dir-r-to-g"] = "0.81",
            });
        }
        finally
        {
            Call(panel, "ApplyControls", Prop(original, "Look"), Prop(original, "Optics"), Prop(original, "Enabled"), Prop(original, "Grain"));
        }
    }

    private static object OpticalOption(ComboBox chooser, string id) =>
        chooser.Items.Cast<object>().Single(item => Equals(Prop(item, "Id"), id));

    private static Dictionary<string, string> OpticalWire(object panel, object spatial, object? frozen = null)
    {
        var look = Call(panel, "CurrentSettings")!;
        string[] args;
        if (frozen is null)
            args = (string[])Call(spatial, "RendererOptions", look, "srgb", "srgb", false, false)!;
        else if (panel.GetType().Assembly.GetType("LookRendererOptions") is { } options)
            args = (string[])options.GetMethod("Build", Flags)!.Invoke(null,
                new[] { look, "srgb", "srgb", true, false, frozen, false })!;
        else
            args = (string[])Call(spatial, "BuildRendererOptions", look, "srgb", "srgb", true, false, frozen)!;
        return Enumerable.Range(0, args.Length / 2)
            .ToDictionary(i => args[i * 2][2..], i => args[i * 2 + 1], StringComparer.Ordinal);
    }

    private static void VerifyOpticalPrerequisites(object panel, object spatial)
    {
        var mode = (ComboBox)Field(panel, "mode")!;
        var spectral = (ComboBox)Field(panel, "spectralMethod")!;
        var enabled = (CheckBox)Field(panel, "enableSpektraFilm")!;
        var numbers = (IDictionary)Field(spatial, "values")!;
        var choices = (IDictionary)Field(spatial, "choices")!;
        var toggles = (IDictionary)Field(spatial, "toggles")!;
        var previousMode = mode.SelectedItem;
        var previousSpectral = spectral.SelectedItem;
        var wasEnabled = enabled.IsChecked;
        var previousSettings = Call(spatial, "CaptureSettings")!;
        void Toggle(string key, bool active) => ((CheckBox)toggles[key]!).IsChecked = active;
        void Select(string key, string option)
        {
            var chooser = (ComboBox)choices[key]!;
            chooser.SelectedItem = OpticalOption(chooser, option);
        }
        void Value(string key, double number)
        {
            var slider = numbers[key]!;
            slider.GetType().GetProperty("Value", Flags)!.SetValue(slider, number);
        }
        void Expect(string key, FrameworkElement control, string? value)
        {
            var wire = OpticalWire(panel, spatial);
            Check(control.IsEnabled == (value is not null)
                && wire.GetValueOrDefault(key) == value
                && (value is not null || control.ToolTip is string && ToolTipService.GetShowOnDisabled(control)),
                $"{key} has matching native availability, prerequisite hint and Viewer arguments");
        }
        try
        {
            enabled.IsChecked = true;
            mode.SelectedItem = OpticalOption(mode, "print");
            Toggle("auto-exposure", true);
            Select("auto-exposure-meter", "median");
            Expect("auto-exposure-meter", (ComboBox)choices["auto-exposure-meter"]!, "median");
            Toggle("auto-exposure", false);
            Expect("auto-exposure-meter", (ComboBox)choices["auto-exposure-meter"]!, null);

            Select("camera-diffusion-family", "glimmerglass");
            var filterStrength = (FrameworkElement)numbers["camera-diffusion-strength"]!;
            filterStrength.GetType().GetProperty("Value", Flags)!.SetValue(filterStrength, 1.375);
            Expect("camera-diffusion-strength", filterStrength, "1.375");
            Check(Equals(filterStrength.ToolTip, "Filter strength"), "an active optical slider retains its standard label tooltip");
            Select("camera-diffusion-family", "off");
            Expect("camera-diffusion-strength", filterStrength, null);

            Toggle("scanner-enabled", true);
            Toggle("scanner-white", true);
            Toggle("scanner-black", false);
            const string preserveRadius = "scanner-unsharp-physical";
            var physical = (CheckBox)toggles[preserveRadius]!;
            Value("scanner-unsharp-amount", .7);
            Expect(preserveRadius, physical, "false");
            Toggle(preserveRadius, true);
            Expect(preserveRadius, physical, "true");
            var physicalLook = Call(spatial, "CaptureSettings")!;
            Toggle(preserveRadius, false);
            Check(OpticalWire(panel, spatial, physicalLook).GetValueOrDefault(preserveRadius) == "true",
                "a saved wider scanner radius is also used by the frozen export settings");
            Call(spatial, "LoadSettings", physicalLook);
            Expect(preserveRadius, physical, "true");
            Value("scanner-unsharp-radius", 0);
            Expect(preserveRadius, physical, null);
            Check(physical.IsChecked == true && !OpticalWire(panel, spatial, Call(spatial, "CaptureSettings")!).ContainsKey(preserveRadius),
                "zero scanner radius disables and omits the physical-radius preference while keeping its staged value");
            Value("scanner-unsharp-radius", 8);
            Expect(preserveRadius, physical, "true");
            Value("scanner-unsharp-amount", 0);
            Expect(preserveRadius, physical, null);
            var white = (FrameworkElement)numbers["scanner-white-level"]!;
            white.GetType().GetProperty("Value", Flags)!.SetValue(white, .8);
            Expect("scanner-white-level", white, "0.8");
            Expect("scanner-black-level", (FrameworkElement)numbers["scanner-black-level"]!, null);
            Toggle("scanner-enabled", false);
            Expect("scanner-white", (CheckBox)toggles["scanner-white"]!, null);
            Expect("scanner-white-level", white, null);

            spectral.SelectedItem = OpticalOption(spectral, "hanatos2025");
            Toggle("color-adaptation", true);
            Toggle("color-input-compression", false);
            var compression = (CheckBox)toggles["color-input-compression"]!;
            Expect("color-input-compression", compression, "false");
            spectral.SelectedItem = OpticalOption(spectral, "mallett2019");
            Expect("color-input-compression", compression, null);
            var mallettOptics = Call(spatial, "CaptureSettings")!;
            Check(compression.IsChecked == false && compression.ToolTip is string spectralHint
                && spectralHint.Contains("Hanatos", StringComparison.Ordinal)
                && ((CheckBox)toggles["color-curve-smoothing"]!).IsEnabled
                && !OpticalWire(panel, spatial, mallettOptics).ContainsKey("color-input-compression"),
                "Mallett retains dormant compression without hiding the other adaptation options or applying it during Export");
            Call(spatial, "LoadSettings", mallettOptics);
            spectral.SelectedItem = OpticalOption(spectral, "hanatos2026");
            Expect("color-input-compression", compression, "false");
            spectral.SelectedItem = OpticalOption(spectral, "hanatos2025");
            Expect("color-input-compression", compression, "false");
            Toggle("color-adaptation", false);
            Expect("color-input-compression", (CheckBox)toggles["color-input-compression"]!, null);
            var dormant = Call(spatial, "CaptureSettings")!;
            var dormantWire = OpticalWire(panel, spatial);

            Toggle("auto-exposure", true);
            Select("camera-diffusion-family", "glimmerglass");
            Toggle("scanner-enabled", true);
            Toggle("color-adaptation", true);
            Expect("auto-exposure-meter", (ComboBox)choices["auto-exposure-meter"]!, "median");
            Expect("camera-diffusion-strength", filterStrength, "1.375");
            Expect("scanner-white-level", white, "0.8");
            Expect("color-input-compression", (CheckBox)toggles["color-input-compression"]!, "false");
            Check(OpticalWire(panel, spatial, dormant).SequenceEqual(dormantWire),
                "frozen native batch export honors saved prerequisites after the live toggles change");
            Call(spatial, "LoadSettings", dormant);
            Expect("scanner-white-level", white, null);
            Check(Equals(((IDictionary)Prop(Call(spatial, "CaptureSettings")!, "Numbers")!)["scanner-white-level"], .8d),
                "reloading dormant optics restores availability and keeps the staged white point");

            Select("camera-diffusion-family", "glimmerglass");
            Select("print-diffusion-family", "pro_mist");
            Toggle("scanner-enabled", true);
            Toggle("custom-halation-rgb", true);
            var detail = new (string Key, double Staged, string Wire)[]
            {
                ("enlarger-x", 31, "31"), ("enlarger-y", -22, "-22"), ("scatter-scale", 2.5, "2.5"),
                ("halation-scale", 2, "2"), ("halation-boost-range", .45, "0.45"),
                ("halation-protect", 2.5, "2.5"), ("halation-red", .11, "0.11"),
                ("scanner-glare-roughness", 1.3, "1.3"), ("scanner-glare-blur", 1.8, "1.8"),
                ("scanner-unsharp-radius", 8, "8"), ("camera-diffusion-warmth", .5, "0.5"),
                ("print-diffusion-bloom-size", 2.4, "2.4"), ("dir-tail-size", 372, "372"), ("dir-tail-weight", .12, "0.12"),
            };
            foreach (var entry in detail) Value(entry.Key, entry.Staged);
            var drivers = new (string Key, double Bypassed, double Active)[]
            {
                ("enlarger-scale", 1, 1.5), ("halation-amount", 0, .7), ("scatter-amount", 0, .6),
                ("scanner-glare", 0, .02), ("scanner-unsharp-amount", 0, .6),
                ("camera-diffusion-strength", 0, .8), ("print-diffusion-scale", 0, 1), ("dir-diffusion", 0, 20),
            };
            foreach (var driver in drivers) Value(driver.Key, driver.Bypassed);
            Value("halation-boost", 1.3);
            foreach (var entry in detail) Expect(entry.Key, (FrameworkElement)numbers[entry.Key]!, null);
            Expect("halation-boost", (FrameworkElement)numbers["halation-boost"]!, null);
            var numericDormant = Call(spatial, "CaptureSettings")!;
            var numericDormantWire = OpticalWire(panel, spatial);
            Check(detail.All(entry => Equals(((IDictionary)Prop(numericDormant, "Numbers")!)[entry.Key], entry.Staged)),
                "native numeric gates retain every staged value");

            Value("scatter-amount", .6);
            Expect("scatter-scale", (FrameworkElement)numbers["scatter-scale"]!, "2.5");
            Expect("halation-boost", (FrameworkElement)numbers["halation-boost"]!, "1.3");
            Expect("halation-red", (FrameworkElement)numbers["halation-red"]!, null);
            foreach (var driver in drivers) Value(driver.Key, driver.Active);
            foreach (var entry in detail) Expect(entry.Key, (FrameworkElement)numbers[entry.Key]!, entry.Wire);
            Check(OpticalWire(panel, spatial, numericDormant).SequenceEqual(numericDormantWire),
                "the frozen Export computes numeric prerequisites from its snapshot instead of the live controls");
            const string wideDirKey = "dir-physical";
            var wideDir = (CheckBox)toggles[wideDirKey]!;
            Expect(wideDirKey, wideDir, "false");
            Toggle(wideDirKey, true);
            Expect(wideDirKey, wideDir, "true");
            var wideDirLook = Call(spatial, "CaptureSettings")!;
            Value("dir-diffusion", 0);
            Expect(wideDirKey, wideDir, null);
            Check(OpticalWire(panel, spatial, wideDirLook).GetValueOrDefault(wideDirKey) == "true",
                "the frozen export look retains the wide DIR setting and diffusion width");
            Call(spatial, "LoadSettings", wideDirLook);
            Expect(wideDirKey, wideDir, "true");
            Toggle(wideDirKey, false);
            var numericActive = OpticalWire(panel, spatial);
            Value("halation-boost", 0);
            Expect("halation-boost-range", (FrameworkElement)numbers["halation-boost-range"]!, null);
            Value("camera-diffusion-scale", 0);
            Expect("camera-diffusion-warmth", (FrameworkElement)numbers["camera-diffusion-warmth"]!, null);
            Value("dir-tail-weight", 0);
            Expect("dir-tail-size", (FrameworkElement)numbers["dir-tail-size"]!, null);
            Call(spatial, "LoadSettings", numericDormant);
            Expect("enlarger-x", (FrameworkElement)numbers["enlarger-x"]!, null);
            Value("enlarger-scale", 1.5);
            Expect("enlarger-x", (FrameworkElement)numbers["enlarger-x"]!, "31");
            File.WriteAllText(Path.Combine(folder, "native-optical-numeric-vectors.json"), JsonSerializer.Serialize(new
            {
                Dormant = numericDormantWire, Active = numericActive,
                Staged = detail.ToDictionary(entry => entry.Key, entry => entry.Wire),
            }));
        }
        finally
        {
            mode.SelectedItem = previousMode;
            spectral.SelectedItem = previousSpectral;
            Call(spatial, "LoadSettings", previousSettings);
            enabled.IsChecked = wasEnabled;
        }
    }

    private static void VerifyGrainPrerequisites(object panel, object spatial)
    {
        var model = (ComboBox)((IDictionary)Field(spatial, "choices")!)["grain-model"]!;
        var knobs = (IDictionary)Field(spatial, "values")!;
        var switches = (IDictionary)Field(spatial, "toggles")!;
        var emulsion = (CheckBox)switches["grain-sublayers"]!;
        var layered = (CheckBox)switches["grain-synthesis-layered"]!;
        var enabled = (CheckBox)Field(panel, "enableSpektraFilm")!;
        var wasEnabled = enabled.IsChecked;
        var original = Call(spatial, "CaptureSettings")!;
        void Select(string id) => model.SelectedItem = OpticalOption(model, id);
        bool Matches(Dictionary<string, string> wire, string key, bool available) =>
            wire.ContainsKey(key) == available && ((FrameworkElement)knobs[key]!).IsEnabled == available;
        try
        {
            enabled.IsChecked = true;
            Select("off");
            var off = OpticalWire(panel, spatial);
            Check(off["grain-model"] == "off" && off.ContainsKey("film-format")
                && Matches(off, "grain-seed", false) && Matches(off, "grain-synthesis-size", false),
                "Grain Off disables grain inputs but keeps the optical film format and model choice");

            Select("preview");
            emulsion.IsChecked = false;
            var preview = OpticalWire(panel, spatial);
            Check(Matches(preview, "grain-amount", true) && Matches(preview, "grain-sublayer-count", true)
                && Matches(preview, "grain-dye-cloud-blur", true) && Matches(preview, "grain-microstructure", false)
                && Matches(preview, "grain-layer-scale-0", false) && Matches(preview, "grain-synthesis-size", false),
                "Preview grain exposes particle tuning and the fallback count");

            Select("production");
            emulsion.IsChecked = true;
            var production = OpticalWire(panel, spatial);
            Check(Matches(production, "grain-sublayer-count", false) && Matches(production, "grain-layer-scale-0", true)
                && Matches(production, "grain-microstructure", true) && Matches(production, "grain-uniformity-r", true),
                "Production grain exposes emulsion tuning and disables the fallback count while emulsion sublayers are on");

            Select("synthesis");
            layered.IsChecked = true;
            var synthesis = OpticalWire(panel, spatial);
            Check(Matches(synthesis, "grain-synthesis-amount", true) && Matches(synthesis, "grain-synthesis-layer-scale-0", true)
                && Matches(synthesis, "grain-particle-area", true) && Matches(synthesis, "grain-dye-cloud-blur", true)
                && Matches(synthesis, "grain-final-blur", true) && Matches(synthesis, "grain-uniformity-r", false)
                && Matches(synthesis, "grain-sublayer-count", false) && Matches(synthesis, "grain-amount", false),
                "Synthesis retains shared emulsion effects and uses its own amount and layer tuning");
            void Adjust(string key, double value)
            {
                var knob = knobs[key]!;
                knob.GetType().GetProperty("Value", Flags)!.SetValue(knob, value);
            }
            Adjust("grain-synthesis-samples", 64);
            Adjust("grain-synthesis-radius-quantile", .96);
            Adjust("grain-synthesis-observation", 0);
            Adjust("grain-synthesis-radius-sd", 0);
            var fixedPoint = OpticalWire(panel, spatial);
            Check(Matches(fixedPoint, "grain-synthesis-samples", false)
                && Matches(fixedPoint, "grain-synthesis-radius-quantile", false),
                "zero observation width and fixed radius disable their unused grain controls");
            Adjust("grain-synthesis-observation", 1);
            Adjust("grain-synthesis-radius-sd", .1);
            var variable = OpticalWire(panel, spatial);
            Check(Matches(variable, "grain-synthesis-samples", true)
                && Matches(variable, "grain-synthesis-radius-quantile", true)
                && variable["grain-synthesis-samples"] == "64" && variable["grain-synthesis-radius-quantile"] == "0.96",
                "re-enabling observation and radius variation restores the staged grain values");
            Adjust("grain-synthesis-amount", 0);
            var blurOnly = OpticalWire(panel, spatial);
            var blurEnabled = Matches(blurOnly, "grain-final-blur", true);
            var amountEnabled = Matches(blurOnly, "grain-synthesis-amount", true);
            Check(blurEnabled && amountEnabled && blurOnly["grain-synthesis-amount"] == "0"
                && Matches(blurOnly, "grain-seed", false) && Matches(blurOnly, "grain-synthesis-samples", false)
                && Matches(blurOnly, "grain-particle-area", false) && !layered.IsEnabled && layered.IsChecked == true
                && !OpticalWire(panel, spatial, Call(spatial, "CaptureSettings")!).ContainsKey("grain-synthesis-layered"),
                "zero synthesis amount stages grain settings while retaining the final density blur and the amount control");
            Adjust("grain-synthesis-amount", 1);
            var restored = OpticalWire(panel, spatial);
            Check(Matches(restored, "grain-synthesis-samples", true) && restored["grain-synthesis-samples"] == "64"
                && layered.IsEnabled && layered.IsChecked == true,
                "restoring synthesis amount immediately reactivates the staged grain settings");

            var scale = knobs["grain-synthesis-layer-scale-0"]!;
            scale.GetType().GetProperty("Value", Flags)!.SetValue(scale, 4.5d);
            layered.IsChecked = false;
            emulsion.IsChecked = false;
            var single = OpticalWire(panel, spatial);
            Check(Matches(single, "grain-synthesis-layer-scale-0", false) && Matches(single, "grain-particle-area", false)
                && Matches(single, "grain-dye-cloud-blur", false) && Matches(single, "grain-microstructure", false),
                "Single-layer synthesis with emulsion effects off disables both sets of inactive controls");
            var saved = Call(spatial, "CaptureSettings")!;

            Select("production");
            Call(spatial, "LoadSettings", saved);
            layered.IsChecked = true;
            Check(Matches(OpticalWire(panel, spatial), "grain-synthesis-layer-scale-0", true)
                && OpticalWire(panel, spatial)["grain-synthesis-layer-scale-0"] == "4.5",
                "reload and re-enable restores the staged synthesis layer value");
        }
        finally
        {
            Call(spatial, "LoadSettings", original);
            enabled.IsChecked = wasEnabled;
        }
    }

    private static async Task VerifyRejectedLookClearsViewer(object panel, object spatial, Guid variant)
    {
        var presetType = panel.GetType().Assembly.GetType("LookPreset", true)!;
        var original = presetType.GetMethod("From", Flags)!.Invoke(null, new[] { Call(panel, "CaptureLook") })!;
        var preset = JsonSerializer.SerializeToNode(original, presetType)!.AsObject();
        preset["Enabled"] = true;
        preset["Look"]!["Strength"] = 1d;
        preset["Look"]!["Development"]!["print_exhaustion"] = 0d;
        var valid = JsonSerializer.Deserialize(preset.ToJsonString(), presetType)!;
        var quality = (ComboBox)Field(spatial, "previewSize")!;
        var previousQuality = quality.SelectedItem;
        var viewer = Field(spatial, "viewer")!;
        var status = (TextBlock)Field(spatial, "status")!;
        var clear = ((Panel)Field(panel, "printing")!).Children.OfType<Button>()
            .Single(button => Equals(button.Content, "Clear unsupported developer exhaustion"));
        bool Current() => Field(spatial, "frameCurrent") is true && Prop(viewer, "HasPainted") is true;
        async Task WaitFor(Func<bool> condition, string description)
        {
            var started = Stopwatch.GetTimestamp();
            while (!condition())
            {
                if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(25))
                    throw new TimeoutException(description + " Viewer: " + status.Text);
                await Task.Delay(65);
            }
            Check(true, description);
        }

        try
        {
            quality.SelectedItem = OpticalOption(quality, "720");
            Check(Call(panel, "ApplyPreset", variant, valid) is true, "the fixture enables a valid look on the selected native RAW");
            await WaitFor(Current, "a valid look is painted in the native Viewer before rejection");
            preset["Look"]!["Development"]!["print_exhaustion"] = .4d;
            var legacy = JsonSerializer.Deserialize(preset.ToJsonString(), presetType)!;
            Check(Call(panel, "ApplyPreset", variant, legacy) is true, "the Viewer receives a look containing the legacy unsupported setting");
            await WaitFor(() => Prop(spatial, "Health")?.ToString() == "ProcessingError",
                "a rejected look reports a processing error through the live Viewer");
            Check(Field(spatial, "frameCurrent") is false && Field(spatial, "viewerFrame") is null
                && Prop(viewer, "HasPainted") is false && status.Text.Contains("Developer exhaustion", StringComparison.Ordinal)
                && !((Button)Field(spatial, "savePreview")!).IsEnabled,
                "the rejected look removes the old film bitmap and disables preview saving");
            clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, clear));
            await WaitFor(Current, "clearing the unsupported setting paints a new settled film frame");
        }
        finally
        {
            Call(panel, "ApplyPreset", variant, original);
            quality.SelectedItem = previousQuality;
        }
    }

    private static void SavePanelControlInventory(object panel, object spatial)
    {
        var bindings = new Dictionary<object, (string Capability, string? Option)>(ReferenceEqualityComparer.Instance);
        var rows = new List<PanelControl>();
        using var worker = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(
            Environment.GetEnvironmentVariable("SPEKTRAFILM_ROOT")!, "renderer", "parameter-capabilities.json")));
        var workerOptions = worker.RootElement.GetProperty("parameters").EnumerateArray()
            .ToDictionary(option => option.GetProperty("key").GetString()!, StringComparer.Ordinal);

        var opticsDefinition = panel.GetType().Assembly.GetType("OpticalControls", throwOnError: true)!;
        string WorkerKey(string key) => (string)opticsDefinition.GetMethod("WorkerKey", Flags)!.Invoke(null, new object[] { key })!;

        foreach (var name in new[] { "values", "choices", "toggles" })
        {
            foreach (DictionaryEntry entry in (IDictionary)Field(spatial, name)!)
            {
                var key = (string)entry.Key;
                var local = key.StartsWith("custom-", StringComparison.Ordinal) || key is "standalone-diffuse" or "standalone-lens" or "manual-optics-color";
                Bind(entry.Value!, local ? "optical-controls" : "vulkan", key);
            }
        }
        var filmControls = panel.GetType().Assembly.GetType("FilmControls", throwOnError: true)!;
        var development = ((IEnumerable)filmControls.GetProperty("DevelopmentRendererParameters", Flags)!
            .GetValue(null)!).Cast<ITuple>().ToDictionary(item => (string)item[0]!, item => (string)item[1]!, StringComparer.Ordinal);
        foreach (DictionaryEntry entry in (IDictionary)Field(panel, "development")!)
        {
            var key = (string)entry.Key;
            var control = ((ITuple)entry.Value!)[0]!;
            if (key == "print_exhaustion")
                Bind(control, "unavailable");
            else
                Bind(control, "vulkan", development[key]);
        }
        BindFields(panel, "vulkan", ("mode", "mode"), ("film", "stock"), ("paper", "paper"), ("scanInvert", "mode"),
            ("filmPushPullMode", "film-push-pull-mode"), ("spectralMethod", "spectral-method"),
            ("exposure", "film-exposure"), ("printExposure", "print-exposure"));
        BindFields(spatial, "vulkan", ("inputSpace", "input-color"), ("outputSpace", "output-color"),
            ("opticsInputSpace", "optics-input-color"), ("opticsOutputSpace", "optics-output-color"));
        BindFields(panel, "look-state", ("enableSpektraFilm", null), ("recoverSavedLook", null));
        BindFields(panel, "color-delivery", ("strength", null));
        BindFields(panel, "capture-one-metadata", ("saveEffectKeywords", null));
        BindFields(panel, "native-grain", ("grainType", null), ("grainImpact", null), ("grainSize", null),
            ("applyGrain", null), ("restoreGrain", null));
        BindFields(spatial, "viewer-overlay", ("showSource", null), ("holdCompare", null), ("savePreview", null), ("retryViewer", null));
        BindFields(spatial, "viewer-quality", ("previewSize", null), ("dragPreviewSize", null), ("fastSynthesis", null));
        BindFields(spatial, "native-export", ("cancelExport", null), ("stopExportBatch", null), ("retryExport", null),
            ("resumeExportBatch", null), ("discardExportBatch", null));
        BindFields(panel, "lut-export", ("cancelLut", null));
        BindFields(panel, "presets", ("cancelBatch", null));
        BindFields(Field(spatial, "histogram")!, "viewer-analysis", ("markHighlights", null));

        var numericControls = bindings.Where(entry => entry.Value.Capability == "vulkan" && entry.Key.GetType().Name == "NativeSlider")
            .Select(entry =>
            {
                var option = entry.Value.Option!;
                var slider = entry.Key;
                var contract = workerOptions[WorkerKey(option)];
                return new
                {
                    Option = option,
                    Label = AutomationProperties.GetName((DependencyObject)Field(slider, "control")!),
                    Unit = Prop(Field(slider, "control")!, "Unit"),
                    Minimum = (double)Prop(slider, "Minimum")!,
                    Maximum = (double)Prop(slider, "Maximum")!,
                    Initial = (double)Prop(slider, "Initial")!,
                    Increment = (double)Prop(slider, "Increment")!,
                    WorkerKind = contract.GetProperty("kind").GetString()!,
                    WorkerMinimum = contract.GetProperty("minimum").GetDouble(),
                    WorkerMaximum = contract.GetProperty("maximum").GetDouble(),
                    WorkerDefault = contract.GetProperty("default").GetDouble(),
                };
            }).OrderBy(control => control.Option, StringComparer.Ordinal).ToArray();
        Check(numericControls.Length > 0 && numericControls.All(control =>
            (float)control.Minimum >= (float)control.WorkerMinimum && (float)control.Maximum <= (float)control.WorkerMaximum
            && control.Initial >= control.Minimum && control.Initial <= control.Maximum && control.Increment > 0
            && (control.WorkerKind != "integer" || control.Increment == Math.Truncate(control.Increment))),
            "every displayed worker slider's legal range and precision fit the compiled parameter type");
        File.WriteAllText(Path.Combine(folder, "panel-numeric-contract.json"),
            JsonSerializer.Serialize(numericControls, new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);

        var contextual = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Defaults"] = "look-state",
            ["Copy Look"] = "presets", ["Apply Look"] = "presets",
            ["Clear unsupported developer exhaustion"] = "look-state",
            ["Save preset…"] = "presets", ["Load preset…"] = "presets", ["Recent presets"] = "presets",
            ["Film and print"] = "presets", ["Optics and colour spaces"] = "presets",
            ["Staged Capture One grain"] = "presets", ["Master switch"] = "presets",
            ["Copy selected settings"] = "presets", ["Apply copied settings"] = "presets", ["Load selected sections…"] = "presets",
            ["Apply to selected variants…"] = "presets",
            ["Export 33-point LUT…"] = "lut-export", ["Export 65-point LUT…"] = "lut-export",
        };
        Visit((DependencyObject)panel, "Tool");
        Check(rows.All(row => row.Label is not ("Export with Spektrafilm…" or "Export selected images…")),
            "the panel has no duplicate entry point for exporting photos");
        rows.AddRange(new PanelControl[]
        {
            new("Tool menu", "Float Tool / Show Floating Tool / Dock Tool", "menu", "floating-tool"),
            new("Tool menu", "Retry look save", "menu", "look-state"),
            new("Tool menu", "Copy support details", "menu", "diagnostics"),
            new("Tool / Film stock menu", "Add to favourites / Remove from favourites", "menu", "stock-favourites"),
            new("Tool / Print stock menu", "Add to favourites / Remove from favourites", "menu", "stock-favourites"),
        });
        Check(bindings.Count == 0, "all registered capability controls are present in the native panel logical tree");
        Check(rows.All(row => row.Capability != "vulkan" || workerOptions.ContainsKey(WorkerKey(row.Option!))),
            "each native Vulkan control maps to one option in the compiled worker");
        Check(rows.Select(row => (row.Section, row.Label)).Distinct().Count() == rows.Count,
            "each native control has a unique section and label");
        var receipt = rows.OrderBy(row => row.Section, StringComparer.Ordinal).ThenBy(row => row.Label, StringComparer.Ordinal).ToArray();
        File.WriteAllText(Path.Combine(folder, "panel-control-inventory.json"),
            JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
        var expectedPath = Environment.GetEnvironmentVariable("SPEKTRAFILM_EXPECTED_CONTROL_INVENTORY");
        if (File.Exists(expectedPath))
        {
            var expected = JsonSerializer.Deserialize<PanelControl[]>(File.ReadAllBytes(expectedPath!))!;
            Check(receipt.SequenceEqual(expected), "the native control inventory matches the source used for package documentation");
        }

        void Bind(object control, string capability, string? option = null) => bindings.Add(control, (capability, option));

        void BindFields(object owner, string capability, params (string Field, string? Option)[] fields)
        {
            foreach (var entry in fields) Bind(Field(owner, entry.Field)!, capability, entry.Option);
        }

        void Visit(DependencyObject node, string section)
        {
            if (node is Expander expander && expander.Header is string header)
            {
                rows.Add(new(section, header, "section", "workspace-layout"));
                section += " / " + header;
            }
            var isSlider = node.GetType().Name == "NativeSlider";
            var kind = node switch
            {
                _ when isSlider => "slider",
                ComboBox => "select",
                CheckBox => "toggle",
                Button => "button",
                _ => null,
            };
            if (kind is not null)
            {
                var label = isSlider ? AutomationProperties.GetName((DependencyObject)Field(node, "control")!) :
                    node is ContentControl { Content: string text } ? text : AutomationProperties.GetName(node);
                if (string.IsNullOrWhiteSpace(label))
                    throw new InvalidOperationException($"Unnamed native {kind} in {section}.");
                if (ReferenceEquals(node, Field(panel, "recoverSavedLook")))
                    label = "Recover saved look / Restore pending edit / Restore latest saved look / Restore previous saved look";
                if (!bindings.Remove(node, out var bound))
                {
                    if (!contextual.TryGetValue(label, out var capability))
                        throw new InvalidOperationException($"Native {kind} has no declared capability: {section} / {label}.");
                    bound = (capability, null);
                }
                if (bound.Capability == "unavailable")
                    Check(node.GetValue(UIElement.IsEnabledProperty) is false && node is FrameworkElement { ToolTip: string },
                        "developer exhaustion is visibly disabled with a reason");
                rows.Add(new(section, label, kind, bound.Capability, bound.Option));
            }
            if (node is not FrameworkElement current || isSlider) return;
            foreach (var child in LogicalTreeHelper.GetChildren(current).OfType<DependencyObject>())
                Visit(child, section);
        }
    }
}
