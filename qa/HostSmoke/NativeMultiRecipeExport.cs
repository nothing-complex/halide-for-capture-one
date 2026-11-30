using System;
using System.Collections.Generic;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;

public static partial class StartupHook
{
    private const int SmokeExportLongEdge = 1024;

    private static async Task TestNativeMultiRecipeExport(object bridge, object panel, object spatial, object window, bool recover,
        bool overwriteRecovery, bool mixedCollisions, bool smoke, bool stopPreparation, bool sharedTokens)
    {
        var first = ReadSelectedRecipeForTest(bridge, out var suppress);
        var firstName = (string)Prop(first, "Name")!;
        var program = window.GetType().Assembly.GetType("P1.C1.Program", true)!;
        var library = program.GetProperty("DestinationManager", Flags)!.GetValue(null)!;
        var additional = ((IEnumerable)Prop(library, "Destinations")!).Cast<object>()
            .Where(item => !Equals(Prop(item, "Name"), firstName)).Take(recover || mixedCollisions || smoke || stopPreparation || sharedTokens ? 1 : 3).ToArray();
        var second = additional[0];
        var secondName = (string)Prop(second, "Name")!;
        var document = Field(panel, "document")!;
        var previousRecipes = ((IEnumerable)Prop(document, "OutputRecipes")!).Cast<string>().ToArray();
        var counter = document.GetType().GetProperty("OutputCounter", Flags)!;
        var step = document.GetType().GetProperty("OutputCounterIncrement", Flags)!;
        var oldCounter = counter.GetValue(document);
        var oldStep = step.GetValue(document);
        var fields = new[] { "FileType", "TiffBits", "DestinationRootFolder", "DestinationCustomRootFolder", "DestinationSubFolder",
            "DestinationFilename", "FileOverwriteAction", "CropExportMethod", "WatermarkType", "SharpeningOutputControl",
            "IncludeAnnotations", "IncludeOverlay", "IncludeGuides", "ColorProfilePath", "ScaleType", "ScaleUnit", "ScaleLongEdge",
            "MetadataIncludeCameraData", "MetadataIncludeAllOther" };
        var originalValues = additional.Prepend(first).Select(item => (Item: item, Fields: fields.Select(name => item.GetType().GetProperty(name, Flags)!)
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
        string? sharedSubfolder = null;
        try
        {
            foreach (var (item, _) in originalValues)
                suppress.SetValue(item, true);
            Call(document, "ResetOutputRecipes", (object)new[] { firstName, secondName });
            var enabled = ((IEnumerable)Prop(manager, "EnabledDestinations")!).Cast<object>()
                .Select(item => (string)Prop(item, "Name")!).ToArray();
            Check(enabled.ToHashSet(StringComparer.Ordinal).SetEquals(new[] { firstName, secondName }),
                "the native manager returns both enabled recipes");
            if (mixedCollisions)
            {
                await TestMixedCollisionPolicies(enabled);
                return;
            }
            if (recover)
            {
                if (overwriteRecovery) await RunOverwriteRecovery();
                else await RunRecovery();
                return;
            }
            if (stopPreparation)
            {
                await StopDuringRecipePreparation();
                return;
            }
            if (smoke)
            {
                await RunSmoke(enabled);
                return;
            }
            if (sharedTokens)
            {
                await RunSharedTokens();
                return;
            }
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
            foreach (var name in new[] { "ScaleType", "ScaleUnit", "ScaleLongEdge" })
                originalValues[0].Fields[name].Property.SetValue(first, originalValues[1].Fields[name].Value);
            toggle.IsChecked = false;
            var compatibleReference = await NativeReference("native-compatible", numberedStem, numberedStem, multiple: false);
            Check(compatibleReference.Files.Select(file => (file.Width, file.Height)).Distinct().Count() == 1,
                "different native formats and profiles are configured with exactly the same delivery dimensions");
            toggle.IsChecked = true;
            var compatible = await FilmRecipes("film-compatible", compatibleReference, numberedStem, numberedStem,
                useDialog: true, multiple: false, expectReuse: true);
            var isolated = await FilmRecipes("film-different-sharpening", compatibleReference, numberedStem, numberedStem,
                useDialog: false, multiple: false, disableSharpeningFor: enabled[0]);
            var sharedFile = compatibleReference.Files.Single(file => Path.GetDirectoryName(file.Path) ==
                (enabled[1] == firstName ? "first" : "second")).Path;
            var sharedPixels = ReadSamples(Path.Combine(folder, "film-compatible", sharedFile));
            var separatePixels = ReadSamples(Path.Combine(folder, "film-different-sharpening", sharedFile));
            Check(sharedPixels.Length == separatePixels.Length, "the shared and independent recipe frames have identical pixel layouts");
            long difference = 0;
            var peak = 0;
            for (var i = 0; i < sharedPixels.Length; i++)
            {
                var sample = Math.Abs(sharedPixels[i] - separatePixels[i]);
                difference += sample;
                peak = Math.Max(peak, sample);
            }
            var mean = (double)difference / sharedPixels.Length;
            Check(mean <= 1.0 && peak <= 128,
                $"the reused film pixels match independent development to within native repeatability (mean {mean:F5}, peak {peak} RGB16 codes)");
            var interleaved = await TestInterleavedRecipes(skipMiddle: false);
            var interleavedSkip = await TestInterleavedRecipes(skipMiddle: true);
            File.WriteAllText(Path.Combine(folder, "native-multi-recipe.json"), JsonSerializer.Serialize(new
            {
                enabled, firstName, secondName, bothNumbered, secondNumbered, firstNumbered, confirmed, previousSettings, nativeSingle, filmSingle,
                compatibleReference, compatible, isolated, comparison = new { sharedFile, samples = sharedPixels.Length, mean, peak },
                interleaved, interleavedSkip,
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
                foreach (var (item, _) in originalValues)
                    suppress.SetValue(item, false);
            }
        }

        async Task StopDuringRecipePreparation()
        {
            const string checkingSecond = "Checking recipe output 2 of 4…";
            var output = Path.Combine(folder, "stopped-recipe-preparation");
            Prepare(output, numberedStem, numberedStem);
            selection.Select(variants[0], variants[0]);
            toggle.IsChecked = true;
            selection.Select(variants[0], variants);
            Check(Call(bridge, "RequiresSpektrafilm", true) is true, "the two-photo export needs Spektrafilm");
            var journal = Field(spatial, "exportJobs")!;
            var activity = Field(spatial, "exportActivity")!;
            var status = (TextBlock)Field(spatial, "exportStatus")!;
            var stop = (Button)Field(spatial, "stopExportBatch")!;
            var changed = activity.GetType().GetEvent("Changed", Flags)!;
            var confirmed = false;
            var stopped = false;
            var closeFromNative = false;
            Action stopDuringCheck = () =>
            {
                if (stopped || status.Text != checkingSecond) return;
                Check(confirmed && stop.Visibility == Visibility.Visible && Equals(stop.Content, "Stop batch"),
                    "Stop batch stays available after confirmation and before any image is accepted");
                Check(!File.Exists((string)Prop(journal, "BatchPath")!), "checking the second output has not published a batch plan");
                stopped = true;
                if (closeFromNative) ((Window)Prop(bridge, "Dialog")!).Close();
                else stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(Prop(activity, "BatchStopped") is true, "the stop action cancels preparation immediately");
            };
            changed.GetAddMethod(nonPublic: true)!.Invoke(activity, new object[] { stopDuringCheck });
            try
            {
                await ConfirmAndStop();
                closeFromNative = true;
                await ConfirmAndStop();
            }
            finally { changed.GetRemoveMethod(nonPublic: true)!.Invoke(activity, new object[] { stopDuringCheck }); }
            File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} native recipe preparation stop assertions");

            async Task ConfirmAndStop()
            {
                confirmed = stopped = false;
                var action = closeFromNative ? "Closing the native dialog" : "Stop batch";
                ShowNativeExportDialog(bridge, window, normal, () =>
                {
                    if (Prop(bridge, "Dialog") is not Window { IsVisible: true } owner
                        || owner.DataContext is not { } model || Prop(model, "ExportCommand") is not ICommand confirm
                        || !confirm.CanExecute(null)) return false;
                    confirmed = true;
                    confirm.Execute(null);
                    return true;
                }, failureAfterHandling: () =>
                {
                    if (!closeFromNative && stopped && Prop(activity, "BatchActive") is false
                        && Prop(bridge, "Dialog") is Window { IsVisible: true } owner)
                        owner.Close();
                    return null;
                }, multiple: true);
                var wait = Stopwatch.StartNew();
                while (Prop(bridge, "Busy") is true && wait.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(40);
                Check(stopped && Prop(bridge, "Busy") is false && Prop(activity, "BatchActive") is false
                    && stop.Visibility == Visibility.Collapsed && status.Text.Contains("Recipe export canceled.", StringComparison.Ordinal),
                    $"{action} settles the native command and reports cancellation");
                Check(!File.Exists((string)Prop(journal, "BatchPath")!)
                    && !Directory.Exists(Path.Combine(folder, "Export jobs"))
                    && !Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories).Any(),
                    $"{action} writes no journal, receipt or photo");
                Check((int)counter.GetValue(document)! == 41 && (int)step.GetValue(document)! == 3,
                    $"{action} leaves Capture One's Output Counter and increment unchanged");
            }
        }

        async Task RunSmoke(string[] enabled)
        {
            selection.Select(variants[0], variants[0]);
            var hostProfile = panel.GetType().Assembly.GetType("HostProfile", true)!;
            var target = hostProfile.GetMethod("CaptureTarget", Flags)!.Invoke(null, new[] { window })!;
            var sourcePath = (string)Prop(target, "SourcePath")!;
            var firstTemplate = numberedStem;
            var currentName = Path.GetFileNameWithoutExtension(sourcePath);
            var selected = hostProfile.GetMethod("ReadSelection", Flags)!.Invoke(null, new[] { window })!;
            var variant = Prop(selected, "Variant")!;
            // The runner opens a disposable catalog copy. These values are
            // catalog edits and never need a sidecar or a modified RAW.
            var editorialFields = new (string Property, string Xmp, string Value)[]
            {
                ("IptcCreatorTitle", "AuthorsPosition", "Fixture photographer"),
                ("IptcDescriptionWriter", "CaptionWriter", "Fixture caption editor"),
                ("IptcStatusProvider", "Credit", "Fixture agency ©"),
                ("IptcStatusSource", "Source", "Fixture source"),
                ("IptcStatusJobID", "TransmissionReference", "Fixture job 日"),
                ("IptcStatusInstructions", "Instructions", "Use <caption> & credit"),
            };
            foreach (var field in editorialFields)
                variant.GetType().GetProperty(field.Property, Flags)!.SetValue(variant, field.Value);
            var cameraMethod = variant.GetType().GetMethod("SerializeVariantInfoAsXmp", Flags)!;
            var noKeywords = Enum.Parse(cameraMethod.GetParameters()[0].ParameterType, "None");
            var cameraPacket = (string)cameraMethod.Invoke(variant,
                new object[] { noKeywords, Array.Empty<string>(), false, false, false, true, false })!;
            var expectedCamera = ReadCameraFields(XDocument.Parse(cameraPacket));
            Check(expectedCamera["Model"] is not null && expectedCamera["ExposureTime"] is not null
                && expectedCamera["FNumber"] is not null && expectedCamera["FocalLength"] is not null
                && expectedCamera["ISOSpeedRatings"] is not null,
                "the selected RAW supplies model, exposure, aperture, focal length and ISO in Capture One's native camera packet");
            string? recordedName = null;
            if (Enum.IsDefined(NativeNameTokenType(), "SourceFilename"))
            {
                var image = Prop(variant, "CoreImage")!;
                recordedName = Path.GetFileName(Prop(image, "SourceFilename") as string);
                Check(!string.IsNullOrWhiteSpace(recordedName)
                    && !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileNameWithoutExtension(recordedName), currentName),
                    "the Source Filename fixture needs a private RAW imported and renamed in Capture One");
                firstTemplate = NativeNameToken("SourceFilename") + " " + NativeNameToken("Counter");
            }
            string rawDigest;
            long rawBytes;
            using (var original = File.OpenRead(sourcePath))
            {
                rawBytes = original.Length;
                rawDigest = Convert.ToHexString(SHA256.HashData(original));
            }
            toggle.IsChecked = false;
            Check(Call(bridge, "RequiresSpektrafilm", true) is false, "the reference uses unmodified native Export");
            var native = await NativeReference("native-smoke", firstTemplate, numberedStem, multiple: false);
            Check(native.Counter == 44, "one selected photo consumes one native counter slot across both recipes");
            Check(native.Files.All(file => Math.Max(file.Width, file.Height) <= SmokeExportLongEdge)
                && native.Files.Select(file => (file.Width, file.Height)).Distinct().Count() == 2,
                "the naming fixture uses two distinct delivery sizes with a bounded long edge");
            if (recordedName is not null)
            {
                var importedStem = Path.GetFileNameWithoutExtension(recordedName);
                var fromSourceToken = StemFrom("first");
                var fromImageName = StemFrom("second");
                Check((fromSourceToken == importedStem + " 041" || fromSourceToken == recordedName + " 041")
                    && fromImageName == currentName + " 041" && fromSourceToken != fromImageName,
                    "native Source Filename uses the import name and Image Name uses the renamed RAW");
            }
            toggle.IsChecked = true;
            var confirmed = await FilmRecipes("film-smoke-confirmed", native, firstTemplate, numberedStem, useDialog: true, multiple: false);
            CheckRecipeSourcePlan();
            var previousSettings = await FilmRecipes("film-smoke-previous", native, firstTemplate, numberedStem, useDialog: false, multiple: false);
            CheckRecipeSourcePlan();
            var log = File.ReadLines(Path.Combine(folder, "panel.log")).Select(line => JsonDocument.Parse(line))
                .Select(entry => { using (entry) return entry.RootElement.Clone(); }).ToArray();
            var sourceReads = log
                .Where(entry => entry.GetProperty("Message").GetString() == "export.recipe-source-fingerprint.v1")
                .Select(entry => entry.GetProperty("Details").GetProperty("Bytes").GetInt64()).ToArray();
            Check(sourceReads.SequenceEqual(new[] { rawBytes, rawBytes }),
                "both native commands hash the RAW once per approval across two independent delivery recipes");
            var required = (IReadOnlyList<string>)panel.GetType().Assembly.GetType("RuntimeAssets", true)!
                .GetProperty("RequiredFiles", Flags)!.GetValue(null)!;
            var runtimeRoot = Environment.GetEnvironmentVariable("SPEKTRAFILM_ROOT")!;
            var runtimeBytes = required.Sum(path => new FileInfo(Path.Combine(runtimeRoot, path)).Length);
            var runtimeReads = log.Where(entry => entry.GetProperty("Message").GetString() == "export.recipe-runtime-fingerprint.v1")
                .Select(entry => entry.GetProperty("Details"))
                .Select(details => (Bytes: details.GetProperty("Bytes").GetInt64(), Files: details.GetProperty("Files").GetInt32()))
                .ToArray();
            Check(runtimeReads.SequenceEqual(new[] { (runtimeBytes, required.Count), (runtimeBytes, required.Count) }),
                "both native commands hash each renderer asset once per approval and successfully render the approved film look");
            var cameraMetadata = new List<object>();
            foreach (var label in new[] { "film-smoke-confirmed", "film-smoke-previous" })
            foreach (var file in native.Files)
            {
                var metadata = ReadEmbeddedXmp(Path.Combine(folder, label, file.Path));
                var camera = ReadCameraFields(metadata);
                var included = Path.GetDirectoryName(file.Path) == "first";
                Check(included ? camera.OrderBy(field => field.Key).SequenceEqual(expectedCamera.OrderBy(field => field.Key))
                    : camera.Values.All(value => value is null),
                    $"{label}/{file.Path} honors the selected recipe's Camera Data toggle");
                Check(!metadata.Descendants().Attributes().Any(field => field.Name.LocalName.Contains("GPS", StringComparison.Ordinal)
                    || field.Name.LocalName.Contains("SerialNumber", StringComparison.Ordinal)),
                    $"{label}/{file.Path} carries no GPS attributes or device serial numbers");
                XNamespace photoshop = "http://ns.adobe.com/photoshop/1.0/";
                var editorial = editorialFields.ToDictionary(field => field.Xmp,
                    field => metadata.Descendants().Attributes(photoshop + field.Xmp).SingleOrDefault()?.Value);
                Check(editorialFields.All(field => editorial[field.Xmp] == (included ? field.Value : null)),
                    $"{label}/{file.Path} honors the selected recipe's All Other Metadata toggle for editorial fields");
                cameraMetadata.Add(new { label, file.Path, included, camera, editorial });
            }
            var comparisons = native.Files.Select(file =>
            {
                var baseline = ReadSamples(Path.Combine(folder, native.Label, file.Path));
                return new
                {
                    file.Path,
                    confirmed = MeasureChangedSamples("film-smoke-confirmed", file, baseline),
                    previousSettings = MeasureChangedSamples("film-smoke-previous", file, baseline)
                };
            }).ToArray();
            File.WriteAllText(Path.Combine(folder, "native-multi-recipe-smoke.json"), JsonSerializer.Serialize(new
            {
                enabled, native, confirmed, previousSettings, comparisons, sourceReads, currentName, recordedName, cameraMetadata,
                runtimeReads = runtimeReads.Select(read => new { read.Bytes, read.Files })
            }, new JsonSerializerOptions { WriteIndented = true }));
            File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} short native multi-recipe assertions");

            string StemFrom(string recipeDirectory) => Path.GetFileNameWithoutExtension(native.Files
                .Single(file => Path.GetDirectoryName(file.Path) == recipeDirectory).Path);

            void CheckRecipeSourcePlan()
            {
                var pending = Directory.GetFiles(Path.Combine(folder, "Export jobs"), "pending.json", SearchOption.AllDirectories).Single();
                using var saved = JsonDocument.Parse(File.ReadAllBytes(pending));
                var retries = saved.RootElement.GetProperty("Entries").EnumerateArray().Select(entry => entry.GetProperty("Retry")).ToArray();
                Check(retries.Length == 2 && retries.All(retry => retry.GetProperty("Original").GetString() == rawDigest)
                    && retries.Select(retry => retry.GetProperty("Delivery").GetString()).Distinct(StringComparer.Ordinal).Count() == 2,
                    "both jobs retain the exact original hash and each keeps its own delivery fingerprint");
            }
        }

        async Task RunSharedTokens()
        {
            var assembly = panel.GetType().Assembly;
            var native = assembly.GetType("HostProfile", true)!.GetMethod("ReadSelection", Flags)!.Invoke(null, new[] { window })!;
            var source = assembly.GetType("HostImageSource", true)!;
            object Editor(string accessor)
            {
                var getter = (MethodInfo)source.GetField(accessor, Flags)!.GetValue(null)!;
                return Prop(getter.Invoke(Prop(native, "Manager"), new[] { document })!, "SubNamingManager")!;
            }
            var job = Editor("GetExportNamingManager");
            var subfolder = Editor("GetRecipeSubfolderNamingManager");
            var jobFormat = job.GetType().GetProperty("TokenNameRepresentation", Flags)!;
            var folderFormat = subfolder.GetType().GetProperty("TokenNameRepresentation", Flags)!;
            var oldJob = jobFormat.GetValue(job);
            var oldFolder = folderFormat.GetValue(subfolder);
            string Token(object editor) => NativeNameToken(Prop(editor, "TokenRepresentingMyContents")!.ToString()!);
            var counterToken = NativeNameToken("Counter");
            var naming = Token(job) + " - " + stem + " - " + counterToken;
            var referenceLabel = "native-shared-tokens";
            var confirmedLabel = "film-shared-confirmed";
            var previousLabel = "film-shared-previous";
            try
            {
                jobFormat.SetValue(job, "Film roll " + counterToken);
                folderFormat.SetValue(subfolder, "Proof " + stem);
                sharedSubfolder = Token(subfolder);
                foreach (var id in variants)
                {
                    selection.Select(id, id);
                    toggle.IsChecked = false;
                }
                selection.Select(variants[0], variants);
                Check(Call(bridge, "RequiresSpektrafilm", true) is false, "the two-recipe reference runs through ordinary native Export");
                var reference = await NativeReference(referenceLabel, naming, naming);
                Check(reference.Counter == 47 && reference.Files.All(file => Path.GetFileNameWithoutExtension(file.Path) is { } filename
                    && (filename.StartsWith("Film roll 041 - ", StringComparison.Ordinal) && filename.EndsWith(" - 041", StringComparison.Ordinal)
                        || filename.StartsWith("Film roll 044 - ", StringComparison.Ordinal) && filename.EndsWith(" - 044", StringComparison.Ordinal)))
                    && reference.Files.Select(file => Path.GetFileNameWithoutExtension(file.Path)).Distinct(StringComparer.Ordinal).Count() == 2
                    && reference.Files.All(file => file.Path.Split(Path.DirectorySeparatorChar) is [_, "Delivery", var proof, _]
                        && proof.StartsWith("Proof ", StringComparison.Ordinal)),
                    "two shared-token recipes use two counter slots and resolve each photo's proof subfolder");

                selection.Select(variants[0], variants[0]);
                toggle.IsChecked = true;
                selection.Select(variants[0], variants);
                var confirmed = await FilmRecipes(confirmedLabel, reference, naming, naming, useDialog: true);
                var previousSettings = await FilmRecipes(previousLabel, reference, naming, naming, useDialog: false);
                var lookChanges = reference.Files
                    .Where(file => Path.GetFileNameWithoutExtension(file.Path).StartsWith("Film roll 041 - ", StringComparison.Ordinal))
                    .Select(file =>
                    {
                        var original = ReadSamples(Path.Combine(folder, referenceLabel, file.Path));
                        return new { file.Path, confirmed = MeasureChangedSamples(confirmedLabel, file, original),
                            previous = MeasureChangedSamples(previousLabel, file, original) };
                    }).ToArray();
                Check(lookChanges.Length == 2, "the first numbered image is checked against both reference recipe files");
                var writtenPaths = new[] { referenceLabel, confirmedLabel, previousLabel }
                    .SelectMany(label => reference.Files.Select(file => Path.Combine(folder, label, file.Path))).ToArray();
                var outputBytes = writtenPaths.Sum(path => new FileInfo(path).Length);
                File.WriteAllText(Path.Combine(folder, "native-multi-recipe-shared-tokens.json"),
                    JsonSerializer.Serialize(new { reference, confirmed, previousSettings, lookChanges, outputBytes },
                        new JsonSerializerOptions { WriteIndented = true }));
                foreach (var path in writtenPaths) File.Delete(path);
                File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} native multi-recipe shared-token assertions");
            }
            finally
            {
                jobFormat.SetValue(job, oldJob);
                folderFormat.SetValue(subfolder, oldFolder);
            }
        }

        double MeasureChangedSamples(string label, RecipeFile file, ushort[] baseline)
        {
            var samples = ReadSamples(Path.Combine(folder, label, file.Path));
            var pixels = file.Width * file.Height;
            var baselineChannels = baseline.Length / pixels;
            var channels = samples.Length / pixels;
            // The native and film encoders may choose different alpha layouts.
            var changed = 0;
            for (var pixel = 0; pixel < pixels; pixel++)
                for (var channel = 0; channel < 3; channel++)
                    if (Math.Abs((int)baseline[pixel * baselineChannels + channel] - samples[pixel * channels + channel]) >= 256)
                        changed++;
            var fraction = (double)changed / (pixels * 3);
            Check(fraction >= 0.01, $"{label}/{file.Path} contains a visible look change ({fraction:P1} of RGB values changed by at least 256 codes)");
            return fraction;
        }

        void Configure(int index, string output, string template)
        {
            var (item, set) = originalValues[index];
            void Set(string name, object value) => set[name].Property.SetValue(item, value);
            void Choose(string name, string value) => Set(name, Enum.Parse(set[name].Property.PropertyType, value));
            Choose("FileType", index % 2 == 0 ? "Tiff" : "Png");
            Set("TiffBits", 16);
            Choose("DestinationRootFolder", "CustomPath");
            Set("DestinationCustomRootFolder", output);
            Set("DestinationSubFolder", sharedSubfolder is null ? "" : Path.Combine("Delivery", sharedSubfolder));
            if (smoke || sharedTokens || recover && !overwriteRecovery)
            {
                Choose("ScaleType", "LongEdge");
                Choose("ScaleUnit", "Pixel");
                Set("MetadataIncludeCameraData", index == 0);
                Set("MetadataIncludeAllOther", index == 0);
                var edge = smoke ? (index == 0 ? SmokeExportLongEdge : 896) : (index == 0 ? 512 : 384);
                Set("ScaleLongEdge", Convert.ChangeType(edge, set["ScaleLongEdge"].Property.PropertyType));
            }
            Set("DestinationFilename", template);
            Set("ColorProfilePath", deliveryProfiles[index % 2]);
            Choose("FileOverwriteAction", "Rename");
            Choose("CropExportMethod", "Default");
            Choose("WatermarkType", "None");
            Choose("SharpeningOutputControl", "LensAndSharpening");
            Set("IncludeAnnotations", false);
            Set("IncludeOverlay", false);
            Set("IncludeGuides", false);
        }

        async Task<object> TestInterleavedRecipes(bool skipMiddle)
        {
            var root = Path.Combine(folder, skipMiddle ? "film-interleaved-skip" : "film-interleaved");
            var names = originalValues.Select(recipe => (string)Prop(recipe.Item, "Name")!).ToArray();
            Call(document, "ResetOutputRecipes", (object)names);
            var order = ((IEnumerable)Prop(manager, "EnabledDestinations")!).Cast<object>()
                .Select(item => (string)Prop(item, "Name")!).ToArray();
            Check(order.Length == 4 && order.ToHashSet(StringComparer.Ordinal).SetEquals(names),
                "Capture One exposes all four enabled recipes in their native order");
            var skippedPath = (string?)null;
            var skippedHash = (string?)null;
            var sizes = originalValues[1].Fields;
            for (var recipeIndex = 0; recipeIndex < order.Length; recipeIndex++)
            {
                var sourceIndex = Array.IndexOf(names, order[recipeIndex]);
                var recipeRoot = Directory.CreateDirectory(Path.Combine(root, recipeIndex.ToString())).FullName;
                Configure(sourceIndex, recipeRoot, numberedStem);
                var (item, set) = originalValues[sourceIndex];
                foreach (var property in new[] { "ScaleType", "ScaleUnit", "ScaleLongEdge" })
                    set[property].Property.SetValue(item, sizes[property].Value);
                if (recipeIndex % 2 != 0)
                {
                    var sharpening = set["SharpeningOutputControl"].Property;
                    sharpening.SetValue(item, Enum.Parse(sharpening.PropertyType, "Disabled"));
                }
                if (skipMiddle && recipeIndex == 1)
                {
                    var overwrite = set["FileOverwriteAction"].Property;
                    overwrite.SetValue(item, Enum.Parse(overwrite.PropertyType, "Skip"));
                    var oldFile = Directory.GetFiles(Path.Combine(folder, "film-interleaved", "1")).Single();
                    skippedPath = Path.Combine(recipeRoot, Path.GetFileName(oldFile));
                    File.Copy(oldFile, skippedPath);
                    skippedHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(skippedPath)));
                }
            }
            counter.SetValue(document, 41);
            step.SetValue(document, 3);
            ExecuteNativeExportCommand(previous, multiple: false);
            var wait = Stopwatch.StartNew();
            while (Prop(bridge, "Busy") is true && wait.Elapsed < TimeSpan.FromSeconds(65)) await Task.Delay(40);
            var pending = Directory.GetFiles(Path.Combine(folder, "Export jobs"), "pending.json", SearchOption.AllDirectories).Single();
            using var journal = JsonDocument.Parse(File.ReadAllBytes(pending));
            var entries = journal.RootElement.GetProperty("Entries").EnumerateArray().ToArray();
            Check(Prop(bridge, "Busy") is false && journal.RootElement.GetProperty("Closed").GetBoolean()
                && entries.Select(entry => entry.GetProperty("RecipeName").GetString()).SequenceEqual(order)
                && Equals(counter.GetValue(document), 44), "interleaved render groups preserve publication order and the native naming counter");
            var jobIds = entries.Select(entry => entry.GetProperty("JobId").GetGuid()).ToArray();
            var metrics = File.ReadLines(Path.Combine(folder, "panel.log"))
                .Select(line => { using var row = JsonDocument.Parse(line); return row.RootElement.Clone(); })
                .Where(row => row.GetProperty("Message").GetString() == "export.performance.v2")
                .Select(row => row.GetProperty("Details")).Where(row => jobIds.Contains(row.GetProperty("JobId").GetGuid())).ToArray();
            var expected = skipMiddle ? new[] { 0, 2, 3 } : new[] { 0, 1, 2, 3 };
            Check(metrics.Select(row => row.GetProperty("JobId").GetGuid()).SequenceEqual(expected.Select(index => jobIds[index]))
                && metrics.All(row => row.GetProperty("SourceBitDepth").GetInt32() == 16 && row.GetProperty("FilmApplied").GetBoolean())
                && metrics.Where(row => row.GetProperty("ReusedRecipeRender").GetBoolean()).Select(row => row.GetProperty("JobId").GetGuid())
                    .SequenceEqual((skipMiddle ? new[] { 2 } : new[] { 2, 3 }).Select(index => jobIds[index])),
                "compatible recipes reuse the correct independently developed RGB16 frames across intervening recipes");
            var files = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Where(Complete).ToArray();
            var profilesByRecipe = deliveryProfiles.Select(path => SHA256.HashData(File.ReadAllBytes(path))).ToArray();
            var sizesByRecipe = entries.Select((entry, index) =>
            {
                var path = entry.GetProperty("Destination").GetString()!;
                using var input = File.OpenRead(path);
                var bitmap = BitmapDecoder.Create(input, BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnDemand).Frames.Single();
                using var icc = bitmap.ColorContexts!.Single().OpenProfileStream();
                var recipeProfile = profilesByRecipe[Array.IndexOf(names, order[index]) % 2];
                Check((bitmap.Format == PixelFormats.Rgb48 || bitmap.Format == PixelFormats.Rgba64)
                    && SHA256.HashData(icc).SequenceEqual(recipeProfile), "an interleaved output preserves 16-bit samples and its own recipe ICC");
                return (bitmap.PixelWidth, bitmap.PixelHeight);
            }).ToArray();
            Check(files.Length == 4 && sizesByRecipe.Distinct().Count() == 1,
                "every interleaved recipe writes exactly one file at the shared delivery size");
            if (skippedPath is not null)
                Check(skipMiddle && entries[1].GetProperty("SkipExisting").GetBoolean()
                    && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(skippedPath))) == skippedHash,
                    "an intervening Skip receipt preserves the existing file and the later compatible render");
            return new { order, jobIds, metrics, files, skippedPath };
        }

        async Task TestMixedCollisionPolicies(string[] order)
        {
            var journalRoot = Path.Combine(folder, "Export jobs");
            var profileNames = deliveryProfiles.Select(Digest).ToArray();
            string Profile(int index) => profileNames[order[index] == firstName ? 0 : 1];
            var outcomes = new System.Collections.Generic.List<object>();
            var references = new System.Collections.Generic.List<(string File, string ExpectedProfile)>();
            selection.Select(variants[0], variants[0]);
            foreach (var overwriteFirst in new[] { true, false })
            foreach (var occupied in new[] { true, false })
            {
                var label = (overwriteFirst ? "overwrite-first" : "skip-first") + (occupied ? "-occupied" : "-empty");
                var policies = overwriteFirst ? new[] { "Overwrite", "Skip" } : new[] { "Skip", "Overwrite" };
                var expectedProfile = Profile(overwriteFirst && occupied ? 0 : 1);
                toggle.IsChecked = false;
                var native = PrepareShared("native-" + label);
                ExecuteNativeExportCommand(previous, multiple: false);
                var elapsed = Stopwatch.StartNew();
                while (TryReadIcc(native) != expectedProfile && elapsed.Elapsed < TimeSpan.FromSeconds(30))
                    await Task.Delay(80);
                Check(TryReadIcc(native) == expectedProfile, "the native collision ends with the expected recipe's RGB16 TIFF");
                references.Add((native, expectedProfile));

                toggle.IsChecked = true;
                var target = PrepareShared("film-" + label);
                ExecuteNativeExportCommand(previous, multiple: false);
                elapsed.Restart();
                while (Prop(bridge, "Busy") is true && elapsed.Elapsed < TimeSpan.FromSeconds(45)) await Task.Delay(40);
                var path = Directory.GetFiles(journalRoot, "pending.json", SearchOption.AllDirectories).Single();
                using var data = JsonDocument.Parse(File.ReadAllBytes(path));
                var batch = data.RootElement;
                var entries = batch.GetProperty("Entries").EnumerateArray().ToArray();
                var jobs = entries.Select(entry => entry.GetProperty("JobId").GetGuid()).ToArray();
                Check(Prop(bridge, "Busy") is false && batch.GetProperty("Version").GetInt32() == 6
                    && batch.GetProperty("Closed").GetBoolean() && entries.Length == 2
                    && entries.All(entry => entry.GetProperty("Destination").GetString() == target)
                    && entries.Select(entry => entry.GetProperty("RecipeName").GetString()).SequenceEqual(order),
                    "the two policies retain the same destination and Capture One's recipe order in their journal");
                var skipIndex = overwriteFirst ? 1 : 0;
                bool HasFlag(string key) => entries[skipIndex].TryGetProperty(key, out var value) && value.GetBoolean();
                Check(HasFlag("SkipExisting") == occupied && HasFlag("SkipApprovedEmpty") == (!occupied && overwriteFirst),
                    "the journal distinguishes existing files from earlier queued writes");
                var stages = jobs.Select(id =>
                {
                    var receiptPath = Directory.GetFiles(journalRoot, "*-" + id.ToString("N") + ".json", SearchOption.AllDirectories).Single();
                    using var receipt = JsonDocument.Parse(File.ReadAllBytes(receiptPath));
                    return receipt.RootElement.GetProperty("Stage").GetString();
                }).ToArray();
                Check(stages[skipIndex] == (occupied ? "Skipped" : "Completed")
                    && stages[1 - skipIndex] == "Completed" && TryReadIcc(target) == expectedProfile
                    && Directory.GetFiles(Path.GetDirectoryName(target)!).Length == 1,
                    "mixed recipes match native Skip and Overwrite with one final RGB16 file and the exact winning ICC");
                outcomes.Add(new { label, native, target, expectedProfile, jobs, stages, sha256 = Digest(target) });

                string PrepareShared(string name)
                {
                    var root = Directory.CreateDirectory(Path.Combine(folder, name)).FullName;
                    for (var index = 0; index < order.Length; index++)
                    {
                        var recipeIndex = order[index] == firstName ? 0 : 1;
                        Configure(recipeIndex, root, "Shared");
                        var (item, values) = originalValues[recipeIndex];
                        var format = values["FileType"].Property;
                        format.SetValue(item, Enum.Parse(format.PropertyType, "Tiff"));
                        var policy = values["FileOverwriteAction"].Property;
                        policy.SetValue(item, Enum.Parse(policy.PropertyType, policies[index]));
                    }
                    var file = Path.Combine(root, "Shared.tif");
                    if (occupied) File.WriteAllBytes(file, [4, 3, 9]);
                    return file;
                }
            }
            Check(references.All(reference => TryReadIcc(reference.File) == reference.ExpectedProfile),
                "all independent native controls still contain the expected winning recipe");
            File.WriteAllText(Path.Combine(folder, "native-mixed-recipe-collisions.json"), JsonSerializer.Serialize(outcomes));
            File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} native mixed-recipe collision assertions");

            static string? TryReadIcc(string path)
            {
                try
                {
                    using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (stream.Length < 4096) return null;
                    var image = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.PreservePixelFormat,
                        BitmapCacheOption.OnDemand).Frames.Single();
                    if (image.Format != PixelFormats.Rgb48 || image.ColorContexts is not { Count: 1 }) return null;
                    using var profile = image.ColorContexts[0].OpenProfileStream();
                    return Convert.ToHexString(SHA256.HashData(profile));
                }
                catch (IOException) { return null; }
                catch (FileFormatException) { return null; }
            }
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
            Check(files.Length == photos * 2 && files.Count(path => path.StartsWith("first" + Path.DirectorySeparatorChar, StringComparison.Ordinal)) == photos,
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
            bool useDialog, bool multiple = true, bool expectReuse = false, string? disableSharpeningFor = null)
        {
            var output = Path.Combine(folder, label);
            Prepare(output, firstTemplate, secondTemplate);
            if (disableSharpeningFor is not null)
            {
                var (item, set) = originalValues[disableSharpeningFor == firstName ? 0 : 1];
                var sharpening = set["SharpeningOutputControl"].Property;
                sharpening.SetValue(item, Enum.Parse(sharpening.PropertyType, "Disabled"));
            }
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
                && row.GetProperty("FilmApplied").GetBoolean() == (ids[row.GetProperty("JobId").GetGuid()] == variants[0])),
                "both recipes use high-depth input and apply film only to the enabled variant");
            var reuse = rendered.Where(row => row.GetProperty("ReusedRecipeRender").GetBoolean()).ToArray();
            Check(reuse.Length == (expectReuse ? 1 : 0)
                && rendered.All(row => row.GetProperty("ReusedRecipeRender").GetBoolean()
                    ? row.GetProperty("NativeDevelopmentMs").GetDouble() == 0
                        && row.GetProperty("FilmRenderAndTransportMs").ValueKind == JsonValueKind.Null
                    : row.GetProperty("NativeDevelopmentMs").GetDouble() > 0
                        && (row.GetProperty("FilmRenderAndTransportMs").ValueKind == JsonValueKind.Number)
                            == row.GetProperty("FilmApplied").GetBoolean()),
                "only exactly compatible render settings skip a repeated native development and film render");
            return new { label, files, counter = value, jobs = ids.Keys.ToArray(), timings = rendered };
        }

        static ushort[] ReadSamples(string path)
        {
            using var stream = File.OpenRead(path);
            var bitmap = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnDemand).Frames.Single();
            var stride = bitmap.PixelWidth * bitmap.Format.BitsPerPixel / 8;
            var samples = new ushort[stride * bitmap.PixelHeight / 2];
            bitmap.CopyPixels(samples, stride, 0);
            return samples;
        }

        async Task RunRecovery()
        {
            const int reservedEnd = 47;
            var output = Path.Combine(folder, "interrupted-recipes");
            var evidence = Path.Combine(folder, "interrupted-recipe-set.json");
            var journal = Field(spatial, "exportJobs")!;
            var activity = Field(spatial, "exportActivity")!;
            object? OpenPlan() => Call(journal, "ReadPendingBatch");
            object[] Entries(object plan) => ((IEnumerable)Prop(plan, "Entries")!).Cast<object>().ToArray();
            string? Stage(object plan, object item) => Call(journal, "ReadBatchItem", plan, item) is { } receipt
                ? Prop(receipt, "Stage")?.ToString() : null;
            int Value() => (int)counter.GetValue(document)!;
            int Increment() => (int)step.GetValue(document)!;
            var firstPhase = File.ReadAllText(Path.Combine(folder, "phase.txt")) == "first";
            if (firstPhase)
            {
                foreach (var id in variants)
                {
                    selection.Select(id, id);
                    toggle.IsChecked = true;
                }
                selection.Select(variants[0], variants);
                Prepare(output, numberedStem, numberedStem);
                var changed = activity.GetType().GetEvent("Changed", Flags)!;
                Exception? failure = null;
                Action interrupt = () =>
                {
                    try
                    {
                        // DevelopingSource is reported synchronously on the
                        // dispatcher before the export starts native development.
                        if (!Equals(Prop(activity, "Message"), "Developing export pixels in Capture One…")
                            || OpenPlan() is not { } plan) return;
                        var entries = Entries(plan);
                        if (Stage(plan, entries[1]) != "DevelopingSource") return;
                        var paths = entries.Select(item => (string)Prop(item, "Destination")!).ToArray();
                        Check(Prop(plan, "Version") is 5 && Prop(Prop(plan, "Counter")!, "Reserved") is true && Value() == reservedEnd
                            && entries.Length == 4 && Stage(plan, entries[0]) == "Completed"
                            && Prop(Call(journal, "ReadBatchItem", plan, entries[1])!, "Publication") is null
                            && !File.Exists(paths[1]) && Stage(plan, entries[2]) is null && Stage(plan, entries[3]) is null,
                            "the second recipe is interrupted before producing a file, with the first recipe already committed");
                        Check(Equals(Prop(entries[0], "VariantId"), Prop(entries[1], "VariantId"))
                            && !Equals(Prop(entries[0], "RecipeName"), Prop(entries[1], "RecipeName")),
                            "the interrupted and published files belong to different recipes of the same photo");
                        var interrupted = new InterruptedRecipeSet((Guid)Prop(plan, "Id")!,
                            entries.Select(item => (Guid)Prop(item, "JobId")!).ToArray(), paths,
                            entries.Select(item => (string)Prop(item, "RecipeName")!).ToArray(), Digest(paths[0]), Environment.ProcessId);
                        File.WriteAllText(evidence, JsonSerializer.Serialize(interrupted));
                        File.WriteAllText(Path.Combine(folder, "validated-interruption"), $"PASS {checks} checks before multi-recipe publication");
                        File.Move(Path.Combine(folder, "validated-interruption"), Path.Combine(folder, "first.passed"));
                        using var process = Process.GetCurrentProcess();
                        process.Kill();
                    }
                    catch (Exception error) { failure = error; }
                };
                changed.GetAddMethod(true)!.Invoke(activity, new object[] { interrupt });
                try
                {
                    ExecuteNativeExportCommand(previous, multiple: true);
                    var wait = Stopwatch.StartNew();
                    while (Prop(bridge, "Busy") is true && wait.Elapsed < TimeSpan.FromSeconds(65)) await Task.Delay(40);
                }
                finally { changed.GetRemoveMethod(true)!.Invoke(activity, new object[] { interrupt }); }
                throw failure ?? new InvalidOperationException("The multi-recipe batch never reached the pre-publication interruption.");
            }

            var opened = JsonSerializer.Deserialize<InterruptedRecipeSet>(File.ReadAllText(evidence))!;
            Configure(0, Path.Combine(output, "first"), numberedStem);
            Configure(1, Path.Combine(output, "second"), numberedStem);
            var plan = OpenPlan() ?? throw new InvalidOperationException("The recipe set is missing on restart.");
            var entries = Entries(plan);
            var reopenedCounter = Value();
            var reopenedStep = Increment();
            bool CompletedStillExact() => Stage(plan, entries[0]) == "Completed" && Digest(opened.Paths[0]) == opened.FirstSha256;
            Check(opened.Process != Environment.ProcessId && Equals(Prop(plan, "Id"), opened.Id)
                && entries.Select(item => (Guid)Prop(item, "JobId")!).SequenceEqual(opened.Jobs)
                && entries.Select(item => (string)Prop(item, "Destination")!).SequenceEqual(opened.Paths)
                && entries.Select(item => (string)Prop(item, "RecipeName")!).SequenceEqual(opened.Recipes)
                && CompletedStillExact() && Stage(plan, entries[1]) == "DevelopingSource" && !File.Exists(opened.Paths[1]),
                "the fresh process loads the original recipe-specific destinations, job IDs and publication states");
            Task<int> Resume(bool approve) => (Task<int>)Call(spatial, "ResumeExportBatchAsync", (Func<string, bool>)(_ => approve))!;
            Check(await Resume(false) == 0 && Value() == reopenedCounter && !File.Exists(opened.Paths[1]),
                "declining recovery keeps the unfinished file absent and the counter unchanged");

            var changedRecipe = opened.Recipes[1] == firstName ? 0 : 1;
            var (item, capturedFields) = originalValues[changedRecipe];
            var profile = capturedFields["ColorProfilePath"].Property;
            int Fingerprints() => File.ReadLines(Path.Combine(folder, "panel.log")).Count(line =>
            {
                using var entry = JsonDocument.Parse(line);
                return entry.RootElement.GetProperty("Message").GetString() == "export.recipe-runtime-fingerprint.v1";
            });
            var fingerprintsBeforeResume = Fingerprints();
            selectedRecipe.SetValue(manager, originalValues[1 - changedRecipe].Item);
            profile.SetValue(item, deliveryProfiles[1 - changedRecipe]);
            try
            {
                Check(await Resume(true).WaitAsync(TimeSpan.FromSeconds(80)) == 1
                    && Stage(plan, entries[1]) == "DevelopingSource" && !File.Exists(opened.Paths[1])
                    && Stage(plan, entries[2]) == "Completed" && Stage(plan, entries[3]) is null && CompletedStillExact()
                    && Value() == Math.Max(reopenedCounter, reservedEnd) && Increment() == reopenedStep,
                    "changing one recipe leaves only its files pending and reserves the saved number range once");
            }
            finally { profile.SetValue(item, deliveryProfiles[changedRecipe]); }
            Check(await Resume(true).WaitAsync(TimeSpan.FromSeconds(80)) == 2 && OpenPlan() is null && CompletedStillExact()
                && entries.All(entry => Stage(plan, entry) == "Completed") && Value() == Math.Max(reopenedCounter, reservedEnd)
                && Increment() == reopenedStep,
                "restoring the recipe re-renders the interrupted output and finishes under the same job IDs and numbers");
            var (files, finalCounter) = await WaitForOutputs(output, 2);
            Check(Fingerprints() - fingerprintsBeforeResume == 2,
                "each approved resume hashes the renderer once across its remaining files, including a changed-recipe refusal");
            var expectedProfiles = deliveryProfiles.Select(Digest).ToArray();
            Check(files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal)
                .SetEquals(opened.Paths.Select(path => Path.GetRelativePath(output, path)))
                && files.All(file => file.Icc == expectedProfiles[Path.GetDirectoryName(file.Path) == "first" ? 0 : 1]),
                "recovered TIFFs and PNGs keep the exact approved paths and their individual ICC profiles");
            File.WriteAllText(Path.Combine(folder, "multi-recipe-recovered.json"), JsonSerializer.Serialize(new
            {
                opened.Id, opened.Jobs, opened.Recipes, opened.FirstSha256, reopenedCounter, finalCounter, reopenedStep,
                interrupted = opened.Paths[1], delivered = files,
            }, new JsonSerializerOptions { WriteIndented = true }));
            File.WriteAllText(Path.Combine(folder, "restart.passed"), $"PASS {checks} licensed multi-recipe recovery assertions");
        }

        async Task RunOverwriteRecovery()
        {
            var root = Path.Combine(folder, "overwrite-recovery");
            var evidence = Path.Combine(folder, "interrupted-overwrite.json");
            var journal = Field(spatial, "exportJobs")!;
            var activity = Field(spatial, "exportActivity")!;
            object? OpenPlan() => Call(journal, "ReadPendingBatch");
            static object[] Entries(object plan) => ((IEnumerable)Prop(plan, "Entries")!).Cast<object>().ToArray();
            object? Receipt(object plan, object entry) => Call(journal, "ReadBatchItem", plan, entry);
            string? Stage(object plan, object entry) => Receipt(plan, entry) is { } receipt ? Prop(receipt, "Stage")?.ToString() : null;
            Prepare(root, "Shared", "Shared");
            foreach (var (item, fields) in originalValues)
            {
                var policy = fields["FileOverwriteAction"].Property;
                policy.SetValue(item, Enum.Parse(policy.PropertyType, "Overwrite"));
            }
            if (File.ReadAllText(Path.Combine(folder, "phase.txt")) == "first")
            {
                File.WriteAllBytes(Path.Combine(root, "first", "Shared.tif"), [3, 8, 5]);
                foreach (var id in variants)
                {
                    selection.Select(id, id);
                    toggle.IsChecked = true;
                }
                selection.Select(variants[0], variants);
                var changed = activity.GetType().GetEvent("Changed", Flags)!;
                Exception? failure = null;
                Action interrupt = () =>
                {
                    try
                    {
                        if (!Equals(Prop(activity, "Message"), "Developing export pixels in Capture One…")
                            || OpenPlan() is not { } plan) return;
                        var entries = Entries(plan);
                        if (Stage(plan, entries[2]) != "DevelopingSource") return;
                        var paths = entries.Select(item => (string)Prop(item, "Destination")!).ToArray();
                        Check(Prop(plan, "Version") is 6 && Prop(plan, "IsRecipeSet") is true
                            && entries.Length == 4 && paths[0] == paths[2] && paths[1] == paths[3]
                            && entries.Take(2).All(item => Stage(plan, item) == "Completed"
                                && Prop(Prop(Receipt(plan, item)!, "Publication")!, "OutputIdentity") is not null),
                            "both first-variant recipe files were published with identities before the next variant started");
                        var interrupted = new InterruptedRecipeSet((Guid)Prop(plan, "Id")!,
                            entries.Select(item => (Guid)Prop(item, "JobId")!).ToArray(), paths,
                            entries.Select(item => (string)Prop(item, "RecipeName")!).ToArray(), Digest(paths[2]), Environment.ProcessId);
                        File.WriteAllText(evidence, JsonSerializer.Serialize(interrupted));
                        File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} native overwrite interruption assertions");
                        using var process = Process.GetCurrentProcess();
                        process.Kill();
                    }
                    catch (Exception error) { failure = error; }
                };
                changed.GetAddMethod(true)!.Invoke(activity, new object[] { interrupt });
                try
                {
                    ExecuteNativeExportCommand(previous, multiple: true);
                    var watch = Stopwatch.StartNew();
                    while (Prop(bridge, "Busy") is true && watch.Elapsed < TimeSpan.FromSeconds(65)) await Task.Delay(40);
                }
                finally { changed.GetRemoveMethod(true)!.Invoke(activity, new object[] { interrupt }); }
                throw failure ?? new InvalidOperationException("The native Overwrite batch did not reach its interruption.");
            }
            var opened = JsonSerializer.Deserialize<InterruptedRecipeSet>(File.ReadAllText(evidence))!;
            var saved = OpenPlan() ?? throw new InvalidOperationException("The Overwrite queue did not reopen.");
            var pending = Entries(saved);
            var destination = opened.Paths[2];
            Check(opened.Process != Environment.ProcessId && Equals(Prop(saved, "Id"), opened.Id)
                && pending.Select(item => (Guid)Prop(item, "JobId")!).SequenceEqual(opened.Jobs)
                && Stage(saved, pending[2]) == "DevelopingSource" && Digest(destination) == opened.FirstSha256,
                "the restarted catalog keeps pending job IDs and the first variant's delivered file");
            var parked = destination + ".verified-predecessor";
            File.Move(destination, parked);
            File.Copy(parked, destination);
            Task<int> Resume(bool approve) => (Task<int>)Call(spatial, "ResumeExportBatchAsync", (Func<string, bool>)(message =>
            {
                Check(message.Contains("Overwrite", StringComparison.Ordinal), "restart confirmation discloses the Overwrite policy");
                return approve;
            }))!;
            Check(await Resume(false) == 0 && Digest(destination) == opened.FirstSha256,
                "declining recovery preserves the replacement file");
            Check(await Resume(true).WaitAsync(TimeSpan.FromSeconds(80)) == 1
                && Stage(saved, pending[2]) == "DevelopingSource" && Stage(saved, pending[3]) == "Completed"
                && Digest(destination) == opened.FirstSha256,
                "copying identical bytes to the occupied path blocks only that recipe's replacement");
            File.Delete(destination);
            File.Move(parked, destination);
            Check(await Resume(true).WaitAsync(TimeSpan.FromSeconds(80)) == 1 && OpenPlan() is null
                && pending.All(item => Stage(saved, item) == "Completed") && Digest(destination) != opened.FirstSha256,
                "restoring the verified file lets the last variant finish under the original job IDs");
            var (files, _) = await WaitForOutputs(root, 1);
            Check(files.All(file => file.Icc == Digest(deliveryProfiles[Path.GetDirectoryName(file.Path) == "first" ? 0 : 1])),
                "the final two recipe files reopen at high depth with their exact ICC profiles");
            File.WriteAllText(Path.Combine(folder, "recovered-overwrite.json"), JsonSerializer.Serialize(new
            {
                opened.Id, opened.Jobs, opened.Paths, opened.FirstSha256, finalSha256 = Digest(destination), files,
            }));
            File.WriteAllText(Path.Combine(folder, "restart.passed"), $"PASS {checks} native overwrite restart assertions");
        }

        static string Digest(string path)
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }

        static bool Complete(string path)
        {
            try { using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read); return stream.Length > 4096; }
            catch (IOException) { return false; }
        }
    }

    private static XDocument ReadEmbeddedXmp(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var start = bytes.AsSpan().IndexOf("<?xpacket begin="u8);
        ReadOnlySpan<byte> marker = "<?xpacket end=\"w\"?>"u8;
        var end = start >= 0 ? bytes.AsSpan(start).IndexOf(marker) : -1;
        if (end < 0) throw new InvalidDataException("The Spektrafilm export has no complete XMP packet.");
        return XDocument.Parse(Encoding.UTF8.GetString(bytes, start, end + marker.Length));
    }

    private static Dictionary<string, string?> ReadCameraFields(XDocument metadata)
    {
        XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        XNamespace tiff = "http://ns.adobe.com/tiff/1.0/";
        XNamespace exif = "http://ns.adobe.com/exif/1.0/";
        XNamespace auxiliary = "http://ns.adobe.com/exif/1.0/aux/";
        var descriptions = metadata.Descendants(rdf + "Description").ToArray();
        string? Scalar(XName name) => descriptions.Select(node => node.Attribute(name)?.Value ?? node.Element(name)?.Value)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();
        var iso = descriptions.SelectMany(node => node.Elements(exif + "ISOSpeedRatings")).Elements(rdf + "Seq")
            .Elements(rdf + "li").Select(node => node.Value).ToArray();
        return new()
        {
            ["Make"] = Scalar(tiff + "Make"),
            ["Model"] = Scalar(tiff + "Model"),
            ["Lens"] = Scalar(auxiliary + "Lens"),
            ["ExposureTime"] = Scalar(exif + "ExposureTime"),
            ["FNumber"] = Scalar(exif + "FNumber"),
            ["FocalLength"] = Scalar(exif + "FocalLength"),
            ["ExposureBiasValue"] = Scalar(exif + "ExposureBiasValue"),
            ["ISOSpeedRatings"] = iso.Length != 0 ? string.Join(",", iso) : null,
        };
    }

    private sealed record RecipeFile(string Path, int Width, int Height, string Icc);
    private sealed record RecipeExportObservation(string Label, RecipeFile[] Files, int Counter);
    private sealed record InterruptedRecipeSet(Guid Id, Guid[] Jobs, string[] Paths, string[] Recipes, string FirstSha256, int Process);
}
