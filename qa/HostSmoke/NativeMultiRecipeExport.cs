using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

public static partial class StartupHook
{
    private static async Task TestNativeMultiRecipeExport(object bridge, object panel, object spatial, object window)
    {
        var first = ReadSelectedRecipeForTest(bridge, out var suppress);
        var firstName = (string)Prop(first, "Name")!;
        var program = window.GetType().Assembly.GetType("P1.C1.Program", true)!;
        var library = program.GetProperty("DestinationManager", Flags)!.GetValue(null)!;
        var second = ((IEnumerable)Prop(library, "Destinations")!).Cast<object>()
            .First(item => !Equals(Prop(item, "Name"), firstName));
        var secondName = (string)Prop(second, "Name")!;
        var document = Field(panel, "document")!;
        var previousRecipes = ((IEnumerable)Prop(document, "OutputRecipes")!).Cast<string>().ToArray();
        var counter = document.GetType().GetProperty("OutputCounter", Flags)!;
        var step = document.GetType().GetProperty("OutputCounterIncrement", Flags)!;
        var oldCounter = counter.GetValue(document);
        var oldStep = step.GetValue(document);
        var fields = new[] { "FileType", "TiffBits", "DestinationRootFolder", "DestinationCustomRootFolder", "DestinationSubFolder",
            "DestinationFilename", "FileOverwriteAction", "CropExportMethod", "WatermarkType", "SharpeningOutputControl",
            "IncludeAnnotations", "IncludeOverlay", "IncludeGuides", "ColorProfilePath" };
        var originalValues = new[] { first, second }.Select(item => (Item: item, Fields: fields.Select(name => item.GetType().GetProperty(name, Flags)!)
            .ToDictionary(member => member.Name, member => (Property: member, Value: member.GetValue(item))))).ToArray();
        var selection = new FixtureSelection(panel);
        var variants = selection.Variants.Take(2).ToArray();
        var toggle = (CheckBox)Field(panel, "enableSpektraFilm")!;
        var priorMaster = variants.Select(id => { selection.Select(id, id); return toggle.IsChecked; }).ToArray();
        var previous = Field(Field(bridge, "previous")!, "command")!;
        var normal = Field(Field(bridge, "normal")!, "command")!;
        var manager = ((Delegate)Field(bridge, "destinations")!).DynamicInvoke()!;
        var selectedRecipe = manager.GetType().GetProperty("SelectedDestination", Flags)!;
        var oldSelectedRecipe = selectedRecipe.GetValue(manager);
        var profiles = program.GetProperty("ColorProfileLibrary", Flags)!.GetValue(null)!;
        var deliveryProfiles = new[] { (string)Prop(profiles, "SRGBProfilePath")!, (string)Prop(profiles, "AdobeRGB1998ProfilePath")! };
        var stem = NativeNameToken("OriginalName");
        var numberedStem = stem + " " + NativeNameToken("Counter");
        try
        {
            suppress.SetValue(first, true);
            suppress.SetValue(second, true);
            Call(document, "ResetOutputRecipes", (object)new[] { firstName, secondName });
            var enabled = ((IEnumerable)Prop(manager, "EnabledDestinations")!).Cast<object>()
                .Select(item => (string)Prop(item, "Name")!).ToArray();
            Check(enabled.ToHashSet(StringComparer.Ordinal).SetEquals(new[] { firstName, secondName }),
                "the native manager returns both enabled recipes");
            foreach (var id in variants)
            {
                selection.Select(id, id);
                toggle.IsChecked = false;
            }
            selection.Select(variants[0], variants);
            Check(Call(bridge, "RequiresSpektrafilm", true) is false, "the recipe reference runs through unmodified native Export");
            var bothNumbered = await NativeReference("both-numbered", numberedStem, numberedStem);
            var secondNumbered = await NativeReference("second-numbered", stem, numberedStem);
            selectedRecipe.SetValue(manager, second);
            var firstNumbered = await NativeReference("first-numbered-selected-second", numberedStem, stem);
            var lastIsFirst = enabled[^1] == firstName;
            Check(bothNumbered.Counter == 47 && firstNumbered.Counter == (lastIsFirst ? 47 : 41)
                && secondNumbered.Counter == (lastIsFirst ? 41 : 47),
                "the last enabled recipe controls the counter independently of the highlighted recipe");
            selection.Select(variants[0], variants[0]);
            toggle.IsChecked = true;
            selection.Select(variants[0], variants);
            var confirmed = await FilmRecipes("film-confirmed", bothNumbered, numberedStem, numberedStem, useDialog: true);
            var previousSettings = lastIsFirst
                ? await FilmRecipes("film-previous", secondNumbered, stem, numberedStem, useDialog: false)
                : await FilmRecipes("film-previous", firstNumbered, numberedStem, stem, useDialog: false);
            selection.Select(variants[0], variants[0]);
            toggle.IsChecked = false;
            var nativeSingle = await NativeReference("native-single", numberedStem, numberedStem, multiple: false);
            toggle.IsChecked = true;
            var filmSingle = await FilmRecipes("film-single", nativeSingle, numberedStem, numberedStem,
                useDialog: false, multiple: false);
            Check(nativeSingle.Counter == 44, "one selected photo consumes one native counter slot across both recipes");
            File.WriteAllText(Path.Combine(folder, "native-multi-recipe.json"), JsonSerializer.Serialize(new
            {
                enabled, firstName, secondName, bothNumbered, secondNumbered, firstNumbered, confirmed, previousSettings, nativeSingle, filmSingle,
            }, new JsonSerializerOptions { WriteIndented = true }));
            File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} native multi-recipe assertions");
        }
        finally
        {
            try
            {
                foreach (var (item, set) in originalValues)
                    foreach (var (member, value) in set.Values) member.SetValue(item, value);
                Call(document, "ResetOutputRecipes", (object)previousRecipes);
                selectedRecipe.SetValue(manager, oldSelectedRecipe);
                counter.SetValue(document, oldCounter);
                step.SetValue(document, oldStep);
                for (var i = 0; i < variants.Length; i++)
                {
                    selection.Select(variants[i], variants[i]);
                    toggle.IsChecked = priorMaster[i];
                }
                selection.Select(variants[0], variants[0]);
            }
            finally
            {
                suppress.SetValue(first, false);
                suppress.SetValue(second, false);
            }
        }

        void Configure(int index, string output, string template)
        {
            var (item, set) = originalValues[index];
            void Set(string name, object value) => set[name].Property.SetValue(item, value);
            void Choose(string name, string value) => Set(name, Enum.Parse(set[name].Property.PropertyType, value));
            Choose("FileType", index == 0 ? "Tiff" : "Png");
            Set("TiffBits", 16);
            Choose("DestinationRootFolder", "CustomPath");
            Set("DestinationCustomRootFolder", output);
            Set("DestinationSubFolder", "");
            Set("DestinationFilename", template);
            Set("ColorProfilePath", deliveryProfiles[index]);
            Choose("FileOverwriteAction", "Rename");
            Choose("CropExportMethod", "Default");
            Choose("WatermarkType", "None");
            Choose("SharpeningOutputControl", "LensAndSharpening");
            Set("IncludeAnnotations", false);
            Set("IncludeOverlay", false);
            Set("IncludeGuides", false);
        }

        void Prepare(string output, string firstTemplate, string secondTemplate)
        {
            var firstRoot = Directory.CreateDirectory(Path.Combine(output, "first")).FullName;
            var secondRoot = Directory.CreateDirectory(Path.Combine(output, "second")).FullName;
            Configure(0, firstRoot, firstTemplate);
            Configure(1, secondRoot, secondTemplate);
            counter.SetValue(document, 41);
            step.SetValue(document, 3);
        }

        async Task<(RecipeFile[] Files, int Counter)> WaitForOutputs(string output, int photos)
        {
            var wait = Stopwatch.StartNew();
            string[] files;
            do
            {
                files = Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories)
                    .Where(path => Path.GetExtension(path) is ".tif" or ".png").Where(Complete)
                    .Select(path => Path.GetRelativePath(output, path)).Order(StringComparer.Ordinal).ToArray();
                if (files.Length == photos * 2) break;
                await Task.Delay(60);
            } while (wait.Elapsed < TimeSpan.FromSeconds(25));
            Check(files.Length == photos * 2 && files.Count(path => Path.GetDirectoryName(path) == "first") == photos,
                "the export delivers every selected image to both recipe roots");
            var rows = files.Select(relative =>
            {
                using var stream = File.OpenRead(Path.Combine(output, relative));
                var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnDemand).Frames.Single();
                Check(frame.Format == PixelFormats.Rgb48 || frame.Format == PixelFormats.Rgba64,
                    $"'{relative}' opens at 16-bit precision");
                using var profileStream = frame.ColorContexts!.Single().OpenProfileStream();
                return new RecipeFile(relative, frame.PixelWidth, frame.PixelHeight, Convert.ToHexString(SHA256.HashData(profileStream)));
            }).ToArray();
            return (rows, (int)counter.GetValue(document)!);
        }

        async Task<RecipeExportObservation> NativeReference(string label, string firstTemplate, string secondTemplate, bool multiple = true)
        {
            var output = Path.Combine(folder, label);
            Prepare(output, firstTemplate, secondTemplate);
            ExecuteNativeExportCommand(previous, multiple);
            var (files, value) = await WaitForOutputs(output, multiple ? 2 : 1);
            var observation = new RecipeExportObservation(label, files, value);
            File.AppendAllText(Path.Combine(folder, "native-multi-recipe-observation.jsonl"), JsonSerializer.Serialize(observation) + Environment.NewLine);
            return observation;
        }

        async Task<object> FilmRecipes(string label, RecipeExportObservation native, string firstTemplate, string secondTemplate,
            bool useDialog, bool multiple = true)
        {
            var output = Path.Combine(folder, label);
            Prepare(output, firstTemplate, secondTemplate);
            if (useDialog)
            {
                ShowNativeExportDialog(bridge, window, normal, () =>
                {
                    if (Prop(bridge, "Dialog") is not Window { IsVisible: true } owner
                        || owner.DataContext is not { } model || Prop(model, "ExportCommand") is not ICommand confirm
                        || !confirm.CanExecute(null)) return false;
                    Check(!Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories).Any(),
                        "the two-recipe selection writes no files before native confirmation");
                    confirm.Execute(null);
                    return true;
                }, multiple: multiple);
            }
            else
            {
                ExecuteNativeExportCommand(previous, multiple);
                var wait = Stopwatch.StartNew();
                while (Prop(bridge, "Busy") is true && wait.Elapsed < TimeSpan.FromSeconds(65)) await Task.Delay(40);
                Check(Prop(bridge, "Busy") is false, "native Previous Settings finished the recipe set");
            }
            var photos = multiple ? 2 : 1;
            var (files, value) = await WaitForOutputs(output, photos);
            Check(value == native.Counter && files.SequenceEqual(native.Files)
                && files.Select(item => item.Icc).Distinct(StringComparer.Ordinal).Count() == 2,
                "Spektrafilm matches native paths, dimensions, recipe ICC and shared Output Counter behavior");
            var pending = Directory.GetFiles(Path.Combine(folder, "Export jobs"), "pending.json", SearchOption.AllDirectories).Single();
            using var documentJson = JsonDocument.Parse(File.ReadAllBytes(pending));
            var plan = documentJson.RootElement;
            var entries = plan.GetProperty("Entries").EnumerateArray().ToArray();
            Check(plan.GetProperty("Version").GetInt32() == 5 && plan.GetProperty("Closed").GetBoolean()
                && entries.Length == photos * 2 && entries.Select(entry => entry.GetProperty("JobId").GetGuid()).Distinct().Count() == entries.Length
                && entries.GroupBy(entry => entry.GetProperty("RecipeName").GetString()).All(group => group.Count() == photos)
                && (native.Counter == 41 ? !plan.TryGetProperty("Counter", out _)
                    : plan.GetProperty("Counter").GetProperty("Reserved").GetBoolean()),
                "the durable recipe set stores one independent job for each variant and recipe");
            var ids = entries.ToDictionary(entry => entry.GetProperty("JobId").GetGuid(), entry => entry.GetProperty("VariantId").GetGuid());
            var rendered = File.ReadLines(Path.Combine(folder, "panel.log"))
                .Select(line => JsonDocument.Parse(line))
                .Select(log => { using (log) return log.RootElement.Clone(); })
                .Where(line => line.GetProperty("Message").GetString() == "export.performance.v2")
                .Select(line => line.GetProperty("Details"))
                .Where(detail => ids.ContainsKey(detail.GetProperty("JobId").GetGuid())).ToArray();
            Check(rendered.Length == entries.Length && rendered.All(row => row.GetProperty("SourceBitDepth").GetInt32() == 16
                && (row.GetProperty("FilmRenderAndTransportMs").ValueKind == JsonValueKind.Number)
                    == (ids[row.GetProperty("JobId").GetGuid()] == variants[0])),
                "both recipes use high-depth development and apply film only to the enabled variant");
            return new { label, files, counter = value, jobs = entries.Select(entry => entry.GetProperty("JobId").GetGuid()).ToArray() };
        }

        static bool Complete(string path)
        {
            try { using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read); return stream.Length > 4096; }
            catch (IOException) { return false; }
        }
    }

    private sealed record RecipeFile(string Path, int Width, int Height, string Icc);
    private sealed record RecipeExportObservation(string Label, RecipeFile[] Files, int Counter);
}
