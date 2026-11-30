using System.Globalization;
using System.Reflection;
using System.Text.Json;

internal static class OpticalControlContracts
{
    internal static void VerifyCompiled(string path)
    {
        var renderer = RendererParameters.ReadManifest(path);
        OpticalControls.VerifyRendererChoices(renderer);
        OpticalControls.VerifyRendererToggles(renderer);
        var optics = OpticalControls.Parameters.Values.Select(item => item.Parameter).OfType<OpticalSlider>();
        var film = FilmControls.Development.Values.Append(FilmControls.Exposure).Append(FilmControls.PrintExposure)
            .Where(control => control.WorkerKey is not null);
        var numbers = optics.Select(item => (OpticalControls.WorkerKey(item.Key), item.Minimum, item.Maximum, item.Initial, item.Increment, item.Integer))
            .Concat(film.Select(item => (item.WorkerKey!, item.Minimum, item.Maximum, item.Initial, item.Increment, false))).ToArray();
        foreach (var (key, minimum, maximum, initial, increment, integer) in numbers)
        {
            renderer.VerifyNumericControl(key, minimum, maximum, initial, increment, integer);
            foreach (var value in new[] { minimum, initial, maximum })
                renderer.VerifyArguments(["--" + key, RendererParameters.NumberToken(value)]);
        }
        Console.WriteLine($"PASS compiled choices and toggles match the managed definitions. {numbers.Length} numeric controls accept both endpoints and their defaults.");

        using var catalog = Assembly.GetExecutingAssembly().GetManifestResourceStream("Spektrafilm.Stocks.json")!;
        using var stocks = JsonDocument.Parse(catalog);
        var films = stocks.RootElement.GetProperty("Films").EnumerateArray().Select(film => film.GetProperty("Id").GetString()!).ToArray();
        var methods = stocks.RootElement.GetProperty("SpectralMethods").EnumerateArray()
            .Select(method => method.GetProperty("Id").GetString()!).ToArray();
        renderer.VerifyOptions("stock", films);
        foreach (var filmId in films)
            if (!methods.Any(method => renderer.SupportsSpectralMethod(filmId, method)))
                throw new InvalidDataException($"The compiled renderer has no reconstruction method for public film stock '{filmId}'.");
        if (!renderer.SupportsSpectralMethod("kodak_portra_400", "hanatos2025"))
            throw new InvalidDataException("The public renderer cannot reproduce the default Hanatos 2025 look.");
        Console.WriteLine($"PASS {films.Length} public film stocks have a supported reconstruction method, including the existing Hanatos 2025 default look.");
    }

    internal static void Run(Action<string, bool> check)
    {
        const string opticsSection = "Tool / Spektrafilm optics";
        using var inventory = Assembly.GetExecutingAssembly().GetManifestResourceStream("Spektrafilm.PanelControls.json")!;
        using var document = JsonDocument.Parse(inventory);
        var tracked = document.RootElement.EnumerateArray()
            .Where(item => item.GetProperty("Option").GetString() is { } option &&
                (item.GetProperty("Section").GetString()!.StartsWith(opticsSection, StringComparison.Ordinal)
                    || option is OpticalControls.DiffuseEnabled or OpticalControls.LensEnabled))
            .ToDictionary(item => item.GetProperty("Option").GetString()!, StringComparer.Ordinal);
        check("optical schema covers the tracked native inventory", tracked.Count == OpticalControls.Parameters.Count + 4
            && tracked["input-color"].GetProperty("Label").GetString() == "Input color space"
            && tracked["output-color"].GetProperty("Label").GetString() == "Render output encoding");

        foreach (var (key, binding) in OpticalControls.Parameters)
        {
            var expected = tracked[key];
            var kind = binding.Parameter switch
            {
                OpticalSlider => "slider",
                OpticalChoice => "select",
                OpticalToggle => "toggle",
                _ => throw new InvalidDataException($"Unknown optical control type for {key}."),
            };
            var capability = binding.Parameter is OpticalToggle { SendsToWorker: false } ? "optical-controls" : "vulkan";
            check($"{key} matches its tracked label, control type and worker ownership", expected.GetProperty("Label").GetString() == binding.Parameter.Label
                && expected.GetProperty("Kind").GetString() == kind && expected.GetProperty("Capability").GetString() == capability);
            if (binding.Parameter is OpticalSlider number)
                check($"{key} accepts its bounds and authored initial value", number.Contains(number.Minimum)
                    && number.Contains(number.Initial) && number.Contains(number.Maximum));
            if (binding.Parameter is OpticalChoice choice)
                check($"{key} has a stable default and distinct choice IDs", OpticalControls.HasChoice(key, choice.Default)
                    && choice.Options.Select(option => option.Id).Distinct(StringComparer.Ordinal).Count() == choice.Options.Count);
            foreach (var requirement in binding.Requirements)
            {
                CheckCondition(requirement.Condition);
                if (requirement.Alternative is { } alternative)
                    CheckCondition(alternative);
            }

            void CheckCondition(OpticalCondition condition) =>
                check($"{key} has a valid prerequisite {condition.Key}", condition.Above is { } threshold
                    ? condition.Choice is null && HasNumericRange(condition.Key, threshold)
                        && OpticalControls.NumericDependents[condition.Key].Contains(binding)
                    : condition.Choice is { } choiceId
                    ? condition.Key == FilmControls.SpectralMethodOption
                        ? choiceId is "hanatos2025" or "hanatos2026"
                        : OpticalControls.HasChoice(condition.Key, choiceId)
                    : OpticalControls.Parameters[condition.Key].Parameter is OpticalToggle);
        }
        var selections = new Dictionary<string, string>
        {
            ["input-color"] = "prophoto", ["output-color"] = "rec709_gamma24",
            [OpticalControls.OpticsInput] = "adobe_rgb", [OpticalControls.OpticsOutput] = "srgb",
        };
        var switches = new Dictionary<string, bool>();
        var auto = OpticalControls.ResolveColor(true, selections, switches);
        check("independent optics uses the verified linear path by default even with saved overrides",
            auto.Input.Space == PreviewInputSpace.LinearRec2020 && auto.Output.Id == "linear_rec709");
        switches[OpticalControls.OpticsOverride] = true;
        var manual = OpticalControls.ResolveColor(true, selections, switches);
        var film = OpticalControls.ResolveColor(false, selections, switches);
        check("optics override and Film retain independent profile and transfer selections",
            manual.Input.Space == PreviewInputSpace.AdobeRgb && manual.Output.Id == "srgb"
            && film.Input.Space == PreviewInputSpace.ProPhotoRgb && film.Output.Id == "rec709_gamma24");
        selections.Remove(OpticalControls.OpticsInput);
        selections.Remove(OpticalControls.OpticsOutput);
        check("an older shared color choice can seed the optics override",
            OpticalControls.ResolveColor(true, selections, switches) == film
            && OpticalControls.ResolveColor(true, selections, new Dictionary<string, bool>()) == auto);

        bool On(string _) => true;
        string Filter(string key) => key switch
        {
            "grain-model" => "production",
            FilmControls.SpectralMethodOption => "hanatos2025",
            _ => "pro_mist",
        };
        string NoFilter(string key) => key.EndsWith("-diffusion-family", StringComparison.Ordinal) ? "off" : Filter(key);
        double Raised(string key) => FilmControls.Development.TryGetValue(key, out var film)
            ? film.Maximum : ((OpticalSlider)OpticalControls.Parameters[key].Parameter).Maximum;
        bool WithoutOverrides(string key) => !key.StartsWith("custom-", StringComparison.Ordinal);
        check("scan omits exactly the 13 print settings and keeps native negative controls",
            OpticalControls.Parameters.Values.Count(option => option.ShouldSend(true, On, Filter, Raised) && !option.ShouldSend(false, On, Filter, Raised)) == 13
            && OpticalControls.Parameters["camera-diffusion-strength"].ShouldSend(false, On, Filter, Raised)
            && OpticalControls.Parameters["scanner-unsharp-amount"].ShouldSend(false, On, Filter, Raised));
        check("the 12 stock overrides need their individual switches",
            OpticalControls.Parameters.Values.Count(option => option.ShouldSend(true, On, Filter, Raised) && !option.ShouldSend(true, WithoutOverrides, Filter, Raised)) == 12
            && OpticalControls.Parameters["halation-red"].ShouldSend(true, key => key == "custom-halation-rgb", Filter, Raised)
            && !OpticalControls.Parameters["dir-r-to-g"].ShouldSend(true, key => key == "custom-halation-rgb", Filter, Raised));
        check("all three diffusion families stay selectable while their 27 inactive tuning parameters are omitted",
            OpticalControls.Parameters.Values.Count(option => option.ShouldSend(true, On, Filter, Raised) && !option.ShouldSend(true, On, NoFilter, Raised)) == 27
            && OpticalControls.Parameters["camera-diffusion-family"].ShouldSend(true, On, NoFilter, Raised)
            && OpticalControls.Parameters["print-diffusion-family"].ShouldSend(true, On, NoFilter, Raised));
        foreach (var name in new[] { "white", "black" })
        {
            var level = OpticalControls.Parameters[$"scanner-{name}-level"];
            check($"scanner {name} point needs the master and its correction switch",
                level.ShouldSend(true, On, Filter, Raised)
                && !level.ShouldSend(true, key => key == "scanner-enabled", Filter, Raised)
                && !level.ShouldSend(true, key => key == $"scanner-{name}", Filter, Raised));
        }
        foreach (var (parent, count) in new[] { ("auto-exposure", 1), ("scanner-enabled", 11), ("color-adaptation", 4) })
            check($"disabling {parent} omits its {count} settings and preserves the switch",
                OpticalControls.Parameters.Values.Count(option => option.ShouldSend(true, On, Filter, Raised)
                    && !option.ShouldSend(true, key => key != parent, Filter, Raised)) == count
                && OpticalControls.Parameters[parent].ShouldSend(true, _ => false, Filter, Raised));

        foreach (var model in new[] { "off", "preview", "production", "synthesis" })
        foreach (var emulsion in new[] { false, true })
        foreach (var layered in new[] { false, true })
        {
            bool Switch(string key) => key == "grain-sublayers" ? emulsion : layered;
            string Choice(string key) => key == "grain-model" ? model : "off";
            bool Send(string key) => OpticalControls.Parameters[key].ShouldSend(true, Switch, Choice, Raised);
            var grain = model != "off";
            var particle = model is "preview" or "production";
            var synthesis = model == "synthesis";
            var emulsionPass = (model is "production" or "synthesis") && emulsion;
            check($"{model} grain with emulsion {emulsion} and synthesis layers {layered} exposes the actual shader inputs",
                Send("grain-model") && Send("film-format")
                && Send("grain-seed") == grain && Send("grain-final-blur") == grain && Send("grain-sublayers") == grain
                && Send("grain-amount") == particle && Send("grain-saturation") == particle
                && Send("grain-sublayer-count") == (particle && !emulsion)
                && Send("grain-uniformity-r") == particle
                && Send("grain-particle-area") == (particle || emulsionPass)
                && Send("grain-density-min-r") == (particle || emulsionPass)
                && Send("grain-particle-scale-r") == (particle || emulsionPass)
                && Send("grain-dye-cloud-blur") == (model == "preview" || emulsionPass)
                && Send("grain-microstructure") == emulsionPass && Send("grain-layer-scale-0") == emulsionPass
                && Send("grain-synthesis-amount") == synthesis && Send("grain-synthesis-layered") == synthesis
                && Send("grain-synthesis-layer-scale-0") == (synthesis && layered));
        }

        var synthesisNumbers = new Dictionary<string, double>
        {
            ["grain-synthesis-samples"] = 64,
            ["grain-synthesis-radius-quantile"] = .96,
            ["grain-synthesis-observation"] = 0,
            ["grain-synthesis-radius-sd"] = .000001,
        };
        var synthesisSettings = new SpatialPreview.Settings(synthesisNumbers, new() { ["grain-model"] = "synthesis" }, new());
        var synthesisLook = new LookSettings("kodak_portra_400", "kodak_portra_endura", 0, 0, 1, "print", "hanatos2025", false, []);
        string[] GrainOptions(bool export) => LookRendererOptions.Build(synthesisLook, "srgb", "srgb", export, false,
            synthesisSettings, fastSynthesis: false);
        check("fixed observation and radius omit dormant controls from live and frozen export arguments",
            new[] { false, true }.All(export => !GrainOptions(export).Contains("--grain-synthesis-samples")
                && !GrainOptions(export).Contains("--grain-synthesis-radius-quantile")));
        synthesisNumbers["grain-synthesis-observation"] = 1;
        synthesisNumbers["grain-synthesis-radius-sd"] = .000002;
        check("variable observation and radius restore staged values in export arguments",
            GrainOptions(true).Contains("--grain-synthesis-samples") && GrainOptions(true).Contains("64")
            && GrainOptions(true).Contains("--grain-synthesis-radius-quantile") && GrainOptions(true).Contains("0.96"));
        synthesisNumbers["grain-synthesis-amount"] = .0000004;
        var blurOnly = GrainOptions(false).Where(token => token.StartsWith("--grain-", StringComparison.Ordinal)).ToArray();
        check("zero wire amount keeps only the synthesis model, amount and final density blur in Viewer and Export",
            blurOnly.ToHashSet(StringComparer.Ordinal).SetEquals(["--grain-model", "--grain-synthesis-amount", "--grain-final-blur"])
            && GrainOptions(false).SequenceEqual(GrainOptions(true))
            && synthesisSettings.Numbers["grain-synthesis-samples"] == 64);

        VerifyNumericStages(check);
        VerifyFilmStages(check);
        VerifySpectralCompression(check);
        var sliders = OpticalControls.Parameters.Values.Select(option => option.Parameter).OfType<OpticalSlider>().ToArray();
        var random = new Random(20261120);
        for (var index = 0; index < 32; index++)
        {
            var numbers = sliders.ToDictionary(slider => slider.Key,
                slider => slider.Minimum + random.NextDouble() * (slider.Maximum - slider.Minimum), StringComparer.Ordinal);
            var copy = PanelFiles.DecodePreset<Dictionary<string, double>>(PanelFiles.EncodeCompactPreset(numbers));
            foreach (var (key, value) in copy) OpticalControls.ValidateNumber(key, value);
            check($"optical look {index} roundtrips every finite setting", numbers.SequenceEqual(copy));
            var mutated = sliders[random.Next(sliders.Length)];
            var invalid = Math.BitIncrement(mutated.Maximum).ToString("R", CultureInfo.InvariantCulture);
            var json = System.Text.Encoding.UTF8.GetBytes($$"""{"{{mutated.Key}}":{{invalid}}}""");
            var valueOutsideRange = PanelFiles.DecodePreset<Dictionary<string, double>>(json)[mutated.Key];
            try
            {
                OpticalControls.ValidateNumber(mutated.Key, valueOutsideRange);
                check($"{mutated.Key} rejects an out-of-range persisted value", false);
            }
            catch (InvalidDataException)
            {
                check($"{mutated.Key} rejects an out-of-range persisted value", true);
            }
        }
    }

    private static bool HasNumericRange(string key, double threshold) =>
        FilmControls.Development.TryGetValue(key, out var film)
            ? threshold >= film.Minimum && threshold < film.Maximum
            : OpticalControls.Parameters.TryGetValue(key, out var binding) && binding.Parameter is OpticalSlider optical
                && threshold >= optical.Minimum && threshold < optical.Maximum;

    private static void VerifySpectralCompression(Action<string, bool> check)
    {
        var optics = new SpatialPreview.Settings(new(), new(), new()
        {
            ["color-adaptation"] = true,
            ["color-input-compression"] = false,
        });
        var look = new LookSettings("kodak_portra_400", "kodak_portra_endura", 0, 0, 1, "print", "mallett2019", false, []);
        foreach (var (export, draft) in new[] { (false, false), (false, true), (true, false) })
        {
            string[] Arguments(string method) => LookRendererOptions.Build(look with { SpectralMethod = method },
                "prophoto", "srgb", export, draft, optics, fastSynthesis: false);
            var mallett = Arguments("mallett2019");
            var input = Array.IndexOf(mallett, "--input-color");
            check($"Mallett filters only inactive input spectral compression (export={export}, draft={draft})",
                !mallett.Contains("--color-input-compression") && mallett.Contains("--color-curve-smoothing")
                && mallett.Contains("--color-output-chroma-compression")
                && input >= 0 && mallett[input + 1] == "prophoto");
            foreach (var method in new[] { "hanatos2025", "hanatos2026" })
            {
                var args = Arguments(method);
                var offset = Array.IndexOf(args, "--color-input-compression");
                check($"{method} restores the stored compression choice (export={export}, draft={draft})",
                    offset >= 0 && args[offset + 1] == "false" && optics.Switches["color-input-compression"] == false);
            }
        }
    }

    private static void VerifyFilmStages(Action<string, bool> check)
    {
        var development = new Dictionary<string, double>()
        {
            ["dir_amount"] = 0, ["dir_same_layer"] = .4, ["dir_interlayer"] = 1.5,
            ["preflash_exposure"] = 0, ["preflash_magenta"] = -15, ["preflash_yellow"] = 23,
        };
        var optics = new SpatialPreview.Settings(
            new() { ["dir-diffusion"] = 35, ["dir-tail-weight"] = .2, ["dir-tail-size"] = 420, ["dir-r-to-g"] = .81 },
            new(), new() { ["custom-dir-rgb"] = true });
        var look = new LookSettings("kodak_portra_400", "kodak_portra_endura", 0, 0, 1, "print", "hanatos2025", false, development);
        Dictionary<string, string> Wire(string mode = "print", bool export = false, bool draft = false)
        {
            var args = LookRendererOptions.Build(look with { Mode = mode }, "srgb", "srgb", export, draft, optics, false);
            return Enumerable.Range(0, args.Length / 2).ToDictionary(i => args[2 * i][2..], i => args[2 * i + 1], StringComparer.Ordinal);
        }
        var off = Wire();
        check("an explicit zero preflash and DIR passes both drivers without their tuning parameters through every route",
            off["dir-amount"] == "0" && off["preflash"] == "0"
            && off.Keys.Count(key => key.StartsWith("dir-", StringComparison.Ordinal) || key.StartsWith("preflash", StringComparison.Ordinal)) == 2
            && off.SequenceEqual(Wire(export: true)) && off.SequenceEqual(Wire(draft: true)));
        development["preflash_exposure"] = development["dir_amount"] = .0000004;
        check("stage drivers that round to zero in the worker request still leave their tuning dormant",
            !Wire().ContainsKey("preflash-magenta") && !Wire().ContainsKey("dir-same-layer") && !Wire().ContainsKey("dir-diffusion"));
        development["preflash_exposure"] = .31;
        development.Remove("dir_amount");
        var active = Wire();
        check("sparse looks retain default DIR while both stages restore their exact saved parameters",
            active["dir-amount"] == "1" && active["dir-same-layer"] == "0.4" && active["dir-interlayer"] == "1.5"
            && active["dir-diffusion"] == "35" && active["dir-tail-size"] == "420" && active["dir-r-to-g"] == "0.81"
            && active["preflash-magenta"] == "-15" && active["preflash-yellow"] == "23"
            && active.SequenceEqual(Wire(export: true)) && active.SequenceEqual(Wire(draft: true)));
        var scan = Wire("scan", export: true);
        check("Scan Film leaves preflash dormant while it uses both DIR inhibition and optical coupling",
            scan.Keys.All(key => !key.StartsWith("preflash", StringComparison.Ordinal))
            && scan["dir-interlayer"] == "1.5" && scan["dir-r-to-g"] == "0.81"
            && look.Development["preflash_magenta"] == -15 && optics.Numbers["dir-r-to-g"] == .81);
    }

    private static void VerifyNumericStages(Action<string, bool> check)
    {
        var look = new LookSettings("kodak_portra_400", "kodak_portra_endura", 0, 0, 1, "print", "hanatos2025", false, []);
        var optics = new SpatialPreview.Settings(new()
        {
            ["enlarger-x"] = 31, ["enlarger-y"] = -22,
            ["halation-scale"] = 2, ["scatter-scale"] = 2.5, ["halation-boost"] = 1,
            ["halation-boost-range"] = .45, ["halation-red"] = .11,
            ["scanner-glare"] = 0, ["scanner-glare-roughness"] = 1.3,
            ["scanner-unsharp-amount"] = 0, ["scanner-unsharp-radius"] = 8,
            ["camera-diffusion-strength"] = 0, ["camera-diffusion-warmth"] = .5,
            ["print-diffusion-scale"] = 0, ["print-diffusion-bloom-size"] = 2.4,
            ["dir-diffusion"] = 0, ["dir-tail-weight"] = .12, ["dir-tail-size"] = 372,
        }, new() { ["camera-diffusion-family"] = "pro_mist", ["print-diffusion-family"] = "glimmerglass" },
            new() { ["custom-halation-rgb"] = true, ["scanner-enabled"] = true });
        Dictionary<string, string> Wire(bool export)
        {
            var args = LookRendererOptions.Build(look, "srgb", "srgb", export, false, optics, false);
            return Enumerable.Range(0, args.Length / 2).ToDictionary(i => args[2 * i][2..], i => args[2 * i + 1], StringComparer.Ordinal);
        }
        var staged = new[] { "enlarger-x", "enlarger-y", "halation-scale", "scatter-scale", "halation-boost-range",
            "halation-red", "scanner-glare-roughness", "scanner-unsharp-radius", "camera-diffusion-warmth",
            "print-diffusion-bloom-size", "dir-tail-weight", "dir-tail-size" };
        var bytes = PanelFiles.EncodeCompactPreset(optics);
        var off = Wire(false);
        check("settled and export arguments ignore staged controls in bypassed numeric stages without changing saved state",
            staged.All(key => !off.ContainsKey(key)) && !off.ContainsKey("halation-boost") && off.SequenceEqual(Wire(true))
            && bytes.SequenceEqual(PanelFiles.EncodeCompactPreset(optics)));
        optics.Numbers["scanner-unsharp-amount"] = 1.2;
        optics.Numbers["scanner-unsharp-radius"] = 0;
        optics.Switches["scanner-unsharp-physical"] = true;
        check("a zero scanner radius keeps both drivers but defers the saved physical-radius toggle in Viewer and Export",
            Wire(false)["scanner-unsharp-amount"] == "1.2" && Wire(false)["scanner-unsharp-radius"] == "0"
            && !Wire(false).ContainsKey("scanner-unsharp-physical") && Wire(false).SequenceEqual(Wire(true)));
        optics.Numbers["scanner-unsharp-amount"] = 0;
        optics.Numbers["scanner-unsharp-radius"] = 8;
        check("the off values and stage drivers remain explicit",
            new[] { "halation-amount", "scatter-amount", "scanner-glare", "scanner-unsharp-amount", "camera-diffusion-strength",
                "print-diffusion-scale", "dir-diffusion" }.All(key => off[key] == "0") && off["enlarger-scale"] == "1");
        optics.Numbers["enlarger-scale"] = 1 + 1e-6d;
        check("sub-threshold scale is still a bypass after float conversion", !Wire(false).ContainsKey("enlarger-x"));
        optics.Numbers["enlarger-scale"] = MathF.BitIncrement(1 + 1e-6f);
        optics.Numbers["scatter-amount"] = .6;
        var scatterOnly = Wire(false);
        check("enlarger offsets activate at the exact float boundary and scatter alone enables boost",
            scatterOnly["enlarger-x"] == "31" && scatterOnly["enlarger-y"] == "-22" && scatterOnly["halation-boost"] == "1"
            && scatterOnly["halation-boost-range"] == "0.45" && scatterOnly["scatter-scale"] == "2.5" && !scatterOnly.ContainsKey("halation-red"));
        optics.Numbers["halation-amount"] = .7;
        optics.Numbers["scanner-glare"] = .02;
        optics.Numbers["scanner-unsharp-amount"] = .6;
        optics.Numbers["camera-diffusion-strength"] = .8;
        optics.Numbers["print-diffusion-scale"] = 1;
        optics.Numbers["dir-diffusion"] = 20;
        var on = Wire(true);
        check("re-enabling numeric stages sends their exact staged values in both routes",
            staged.All(on.ContainsKey) && on.SequenceEqual(Wire(false)) && on["halation-red"] == "0.11"
            && on["scanner-unsharp-radius"] == "8" && on["camera-diffusion-warmth"] == "0.5" && on["dir-tail-size"] == "372");
        optics.Numbers["halation-boost"] = 0;
        optics.Numbers["halation-scale"] = 0;
        optics.Numbers["dir-tail-weight"] = 0;
        var bypass = Wire(false);
        check("nested zero sub-effects keep their own driver and omit only inactive detail controls",
            bypass["halation-boost"] == "0" && bypass["halation-scale"] == "0" && bypass["dir-tail-weight"] == "0"
            && !bypass.ContainsKey("halation-boost-range") && !bypass.ContainsKey("halation-red") && !bypass.ContainsKey("dir-tail-size"));
    }
}
