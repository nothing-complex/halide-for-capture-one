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
            "optics_only" => "optics_only",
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

        var film = mode != "optics_only";
        var printing = mode == "print";
        var standaloneDiffuse = IsOn(OpticalControls.DiffuseEnabled);
        if (film)
        {
            Set("stock", look.Film);
            Set("paper", look.Paper);
        }
        Set("input-color", inputColor);
        Set("output-color", outputColor);
        Set("mode", mode);
        if (film)
        {
            Set(FilmControls.SpectralMethodOption, look.SpectralMethod);
            Set("film-push-pull-mode", look.FilmPushPullMode);
            FilmControls.AppendRendererOptions(look, printing, args);
        }

        bool Applies(OpticalControls.Binding binding)
        {
            var key = binding.Parameter.Key;
            if (OpticalControls.IsStandaloneDiffusion(key))
                return standaloneDiffuse && binding.ShouldSend(printing, IsOn, Selected, Number);
            if (key.StartsWith("camera-diffusion-", StringComparison.Ordinal) && standaloneDiffuse)
                return false;
            return (film || key == "film-format" || key.StartsWith("lens-", StringComparison.Ordinal))
                && binding.ShouldSend(printing, IsOn, Selected, Number);
        }

        foreach (var binding in Choices)
            if (Applies(binding))
                Set(OpticalControls.WorkerKey(binding.Parameter.Key), Selected(binding.Parameter.Key));
        var fastGrain = !export && (draft || fastSynthesis) && Selected("grain-model") == "synthesis";
        var grainQuality = Math.Min(Number("grain-synthesis-quality"), 2);
        foreach (var binding in Numbers)
        {
            if (!Applies(binding))
                continue;
            var key = binding.Parameter.Key;
            var value = Number(key);
            if (fastGrain && key == "grain-synthesis-samples")
                value = Math.Min(value, Math.Floor(2 / grainQuality));
            if (fastGrain && key == "grain-synthesis-quality")
                value = grainQuality;
            Numeric(OpticalControls.WorkerKey(key), value);
        }
        foreach (var binding in Switches)
            if (Applies(binding))
                Set(binding.Parameter.Key, IsOn(binding.Parameter.Key) ? "true" : "false");
        return args.ToArray();
    }

    private static OpticalControls.Binding[] Bindings<T>() where T : OpticalParameter =>
        OpticalControls.Parameters.Values.Where(binding => binding.Parameter is T).ToArray();
}
