using System;
using System.Collections.Generic;
using System.Linq;

internal static class LookRendererOptions
{
    // Keep the command order from the panel's original construction: choices,
    // numbers, and switches, with each group in optical section order.
    private static readonly OpticalControls.Binding[] Choices = Bindings<OpticalChoice>();
    private static readonly OpticalControls.Binding[] Numbers = Bindings<OpticalSlider>();
    private static readonly OpticalControls.Binding[] Switches = Bindings<OpticalToggle>();

    internal static string[] Build(LookSettings look, string inputColor, string outputColor,
        bool export, bool draft, SpatialPreview.Settings optics, bool fastSynthesis)
    {
        var mode = look.Mode switch
        {
            "print" => "print",
            "scan" => look.ScanInvert ? "scan_inverted" : "scan",
            "process_negative" or "process_negatives" =>
                throw new InvalidOperationException("Process Negative requires an encoded negative scan as input."),
            _ => throw new InvalidOperationException($"The saved processing mode '{look.Mode}' is unavailable."),
        };
        var args = new List<string>();
        string Selected(string key) => key == FilmControls.SpectralMethodOption ? look.SpectralMethod
            : optics.Selections.GetValueOrDefault(key, ((OpticalChoice)OpticalControls.Parameters[key].Parameter).Default);
        double Number(string key) => OpticalControls.Parameters.TryGetValue(key, out var binding)
            ? ((OpticalSlider)binding.Parameter).ReadSavedValue(optics.Numbers)
            : FilmStage.WireNumber(FilmControls.DevelopmentValue(look.Development, key));
        bool IsOn(string key) => optics.Switches.GetValueOrDefault(key, ((OpticalToggle)OpticalControls.Parameters[key].Parameter).Initial);
        void Set(string key, string value) { args.Add("--" + key); args.Add(value); }
        void Numeric(string key, double value) => Set(key, RendererParameters.NumberToken(value));

        Set("stock", look.Film);
        Set("paper", look.Paper);
        Set("input-color", inputColor);
        Set("output-color", outputColor);
        var printing = mode == "print";
        Set("mode", mode);
        Set(FilmControls.SpectralMethodOption, look.SpectralMethod);
        Set("film-push-pull-mode", look.FilmPushPullMode);
        FilmControls.AppendRendererOptions(look, printing, args);

        foreach (var binding in Choices)
            if (binding.ShouldSend(printing, IsOn, Selected, Number))
                Set(binding.Parameter.Key, Selected(binding.Parameter.Key));
        var fastGrain = !export && (draft || fastSynthesis) && Selected("grain-model") == "synthesis";
        var grainQuality = Math.Min(Number("grain-synthesis-quality"), 2);
        foreach (var binding in Numbers)
        {
            if (!binding.ShouldSend(printing, IsOn, Selected, Number))
                continue;
            var key = binding.Parameter.Key;
            var value = Number(key);
            if (fastGrain && key == "grain-synthesis-samples")
                value = Math.Min(value, Math.Floor(2 / grainQuality));
            if (fastGrain && key == "grain-synthesis-quality")
                value = grainQuality;
            Numeric(key, value);
        }
        foreach (var binding in Switches)
            if (binding.ShouldSend(printing, IsOn, Selected, Number))
                Set(binding.Parameter.Key, IsOn(binding.Parameter.Key) ? "true" : "false");
        return args.ToArray();
    }

    private static OpticalControls.Binding[] Bindings<T>() where T : OpticalParameter =>
        OpticalControls.Parameters.Values.Where(binding => binding.Parameter is T).ToArray();
}
