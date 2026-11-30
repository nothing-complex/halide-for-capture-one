using System.Reflection;
using System.Text.Json;

internal static class PanelCapabilityManifest
{
    internal static void Write(string rendererPath, string outputPath)
    {
        using var renderer = JsonDocument.Parse(File.ReadAllBytes(rendererPath));
        using var inventory = ReadResource("Spektrafilm.PanelControls.json");
        using var stocks = ReadResource("Spektrafilm.Stocks.json");
        var controls = inventory.RootElement.EnumerateArray().ToArray();
        var workerKeys = renderer.RootElement.GetProperty("parameters").EnumerateArray()
            .Select(parameter => parameter.GetProperty("key").GetString()!).ToHashSet(StringComparer.Ordinal);
        var panelKeys = controls.Where(control => control.GetProperty("Capability").GetString() == "vulkan")
            .Select(control => OpticalControls.WorkerKey(control.GetProperty("Option").GetString()!)).ToHashSet(StringComparer.Ordinal);
        if (panelKeys.Except(workerKeys).FirstOrDefault() is { } missing)
            throw new InvalidDataException($"The panel inventory advertises an uncompiled option '{missing}'.");

        var film = FilmControls.Development.Values
            .Concat([FilmControls.Exposure, FilmControls.PrintExposure, FilmControls.Strength])
            .OrderBy(slider => slider.StateKey, StringComparer.Ordinal)
            .Select(slider => new
            {
                slider.StateKey, slider.WorkerKey, slider.Label,
                slider.Minimum, slider.Maximum, slider.Increment, slider.Initial, slider.Unit, slider.DisplayScale,
                modes = Modes(slider == FilmControls.PrintExposure || FilmControls.Printing.Contains(slider)),
                requires = slider.Requires is { } stage ? new { stage.Driver, above = 0, stage.Hint } : null,
            }).ToArray();
        var optics = OpticalControls.Parameters.Values.OrderBy(binding => binding.Parameter.Key, StringComparer.Ordinal)
            .Select(binding => new
            {
                binding.Parameter.Key, binding.Parameter.Label,
                workerKey = binding.Parameter is OpticalToggle { SendsToWorker: false } ? null : OpticalControls.WorkerKey(binding.Parameter.Key),
                modes = Modes(binding.PrintOnly),
                requirements = binding.Requirements,
                setting = Describe(binding.Parameter),
            }).ToArray();
        var contract = new
        {
            schemaVersion = 1,
            renderer = renderer.RootElement,
            panel = new
            {
                backend = "vulkan",
                renderRoutes = new[] { "viewer", "native-export" },
                film, optics,
                inputSpaces = OpticalControls.Inputs.Select(input => new { input.Id, input.Label, requiresVerifiedProfile = true }),
                filmOutputEncodings = OpticalControls.Outputs,
                choices = stocks.RootElement,
                inventory = inventory.RootElement,
                workerOptionsWithoutDirectControl = workerKeys.Except(panelKeys).Order(StringComparer.Ordinal),
            },
        };
        var json = JsonSerializer.SerializeToUtf8Bytes(contract, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
        });
        PanelFiles.WriteAtomically(outputPath, stream => stream.Write(json));
        Console.WriteLine($"Wrote the combined capability manifest for {film.Length + optics.Length} authored settings and {controls.Length} native controls.");
    }

    private static JsonDocument ReadResource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidDataException($"Missing capability source '{name}'.");
        return JsonDocument.Parse(stream);
    }

    private static object Describe(OpticalParameter parameter) => parameter switch
    {
        OpticalSlider slider => new
        {
            kind = slider.Integer ? "integer" : "number", slider.Minimum, slider.Maximum, slider.Increment,
            slider.Initial, unit = DisplayUnit(slider.Label),
        },
        OpticalChoice choice => new { kind = "choice", choice.Default, choice.Options },
        OpticalToggle toggle => new { kind = "boolean", toggle.Initial },
        _ => throw new InvalidDataException($"Unsupported optical control '{parameter.Key}'."),
    };

    private static string DisplayUnit(string label)
    {
        var start = label.LastIndexOf(" (", StringComparison.Ordinal);
        return start >= 0 && label.EndsWith(')') ? label[(start + 2)..^1] : "";
    }

    private static string[] Modes(bool printOnly) => printOnly ? ["print"] : ["print", "scan", "scan_inverted"];
}
