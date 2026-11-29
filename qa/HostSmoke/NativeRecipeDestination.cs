using System;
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
    private static async Task TestNativeRecipeDestination(object bridge, object panel, object spatial, object window, bool crossRecipeTokens)
    {
        var recipe = ReadSelectedRecipeForTest(bridge, out var notifications);
        var saved = new[] { "FileType", "TiffBits", "DestinationRootFolder", "DestinationCustomRootFolder",
            "DestinationSubFolder", "DestinationFilename", "FileOverwriteAction", "CropExportMethod", "WatermarkType",
            "SharpeningOutputControl", "IncludeAnnotations", "IncludeOverlay", "IncludeGuides", "ScaleType", "ScaleUnit", "ScaleLongEdge" }
            .Select(name => recipe.GetType().GetProperty(name, Flags)!)
            .ToDictionary(property => property.Name, property => (Property: property, Value: property.GetValue(recipe)));
        var output = Directory.CreateDirectory(Path.Combine(folder, "native-confirmed-output")).FullName;
        var proof = Directory.CreateDirectory(Path.Combine(output, "Proofs")).FullName;
        var normal = Field(Field(bridge, "normal")!, "command")!;
        var previous = Field(Field(bridge, "previous")!, "command")!;
        var journal = Field(spatial, "exportJobs")!;
        var toggle = (CheckBox)Field(panel, "enableSpektraFilm")!;
        var exposure = Field(panel, "exposure")!;
        var exposureValue = exposure.GetType().GetProperty("Value", Flags)!;
        var priorExposure = exposureValue.GetValue(exposure);
        var wasEnabled = toggle.IsChecked;
        var fixture = new byte[] { 2, 9, 5 };
        notifications.SetValue(recipe, true);
        try
        {
            toggle.IsChecked = true;
            exposureValue.SetValue(exposure, 1.15);
            Choose("FileType", "Tiff");
            Set("TiffBits", 16);
            Choose("DestinationRootFolder", "CustomPath");
            Set("DestinationCustomRootFolder", output);
            Set("DestinationSubFolder", "Proofs");
            Set("DestinationFilename", "Native proof");
            Choose("FileOverwriteAction", "Rename");
            Choose("CropExportMethod", "Default");
            Choose("WatermarkType", "None");
            Choose("SharpeningOutputControl", "LensAndSharpening");
            Set("IncludeAnnotations", false);
            Set("IncludeOverlay", false);
            Set("IncludeGuides", false);
            if (crossRecipeTokens)
            {
                await VerifyCrossRecipeTokens();
                File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} native cross-recipe token assertions");
                return;
            }
            var occupied = Path.Combine(proof, "Native proof.tif");
            var next = Path.Combine(proof, "Native proof 1.tif");
            File.WriteAllBytes(occupied, fixture);
            var originalReceipt = Call(journal, "ReadLatest");
            ShowNativeExportDialog(bridge, window, normal, () =>
            {
                if (Prop(bridge, "Dialog") is not Window { IsVisible: true } owner) return false;
                owner.Close();
                return true;
            });
            Check(Equals(Call(journal, "ReadLatest"), originalReceipt) && !File.Exists(next),
                "closing Capture One's Export window before confirmation creates no photo job");

            var confirmedRecipe = CurrentRecipe();
            Check(Equals(Prop(confirmedRecipe, "ExactDirectory"), proof)
                && Equals(Prop(confirmedRecipe, "SuggestedFilename"), "Native proof")
                && Prop(confirmedRecipe, "Omissions")?.ToString() == "None",
                "the selected native recipe resolves an exact filename, directory and supported delivery");
            var profile = (string)Prop(confirmedRecipe, "ColorProfilePath")!;
            var icc = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(profile)));
            ConfirmSingle();
            var tiff = await WaitForReceipt(next, "Completed", originalReceipt);
            Check(File.ReadAllBytes(occupied).SequenceEqual(fixture),
                "native Add Suffix keeps the first file and writes the first free filename without a second dialog");
            var dimensions = VerifyDepth(next, PixelFormats.Rgb48, icc);

            Choose("FileType", "Png");
            Choose("FileOverwriteAction", "Skip");
            var png = Path.Combine(proof, "Native proof.png");
            ExecuteNativeExportCommand(previous);
            var pngReceipt = await WaitForReceipt(png, "Completed", tiff);
            Check(VerifyDepth(png, PixelFormats.Rgba64, icc) == dimensions,
                "Previous Settings writes the same selected high-depth geometry and profile directly");
            var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(png)));
            ExecuteNativeExportCommand(previous);
            var skipped = await WaitForReceipt(png, "Skipped", pngReceipt);
            Check(Prop(skipped, "Width") is 0 && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(png))) == digest,
                "repeating Previous Settings honours Skip and preserves the existing PNG bytes");

            Choose("FileType", "Psd");
            Set("TiffBits", 16);
            var psdRecipe = CurrentRecipe();
            Check(Prop(psdRecipe, "FormatId") is "Psd" && Prop(psdRecipe, "TiffBits") is 16
                && Prop(psdRecipe, "Omissions")?.ToString() == "None",
                "the native Photoshop recipe explicitly requests 16-bit delivery after the format change");
            var photoshop = Path.Combine(proof, "Native proof.psd");
            ExecuteNativeExportCommand(previous);
            var photoshopReceipt = await WaitForReceipt(photoshop, "Completed", skipped);
            using (var stream = File.OpenRead(photoshop))
            {
                var document = PsdFixture.Read(stream);
                Check(document.Version == 1 && (document.Width, document.Height) == dimensions
                    && Convert.ToHexString(SHA256.HashData(document.Resources[1039])) == icc,
                    "Previous Settings also saves the supported 16-bit Photoshop recipe directly");
            }
            foreach (var item in new[] { tiff, pngReceipt, photoshopReceipt })
                Check(UsedFilm(item),
                    "the native confirmation ran the film pipeline for the directly saved recipe file");
            Choose("FileType", "Tiff");
            Choose("FileOverwriteAction", "Overwrite");
            Set("DestinationFilename", "Overwrite proof");
            var overwrite = Path.Combine(proof, "Overwrite proof.tif");
            var previousBytes = File.ReadAllBytes(next);
            File.WriteAllBytes(overwrite, previousBytes);
            var overwriteHash = Convert.ToHexString(SHA256.HashData(previousBytes));
            var overwriteRecipe = CurrentRecipe();
            Check(Prop(overwriteRecipe, "OverwriteExistingOutput") is true && Prop(overwriteRecipe, "SkipExistingOutput") is false
                && Prop(overwriteRecipe, "AddSuffixToExistingFileName") is false,
                "the real recipe records Overwrite as a distinct file policy");
            ShowNativeExportDialog(bridge, window, normal, () =>
            {
                if (Prop(bridge, "Dialog") is not Window { IsVisible: true } owner) return false;
                owner.Close();
                return true;
            });
            Check(File.ReadAllBytes(overwrite).SequenceEqual(previousBytes) && Equals(Call(journal, "ReadLatest"), photoshopReceipt),
                "closing native Export before confirmation preserves the occupied Overwrite destination and its job history");

            exposureValue.SetValue(exposure, .65);
            ConfirmSingle();
            var overwritten = await WaitForReceipt(overwrite, "Completed", photoshopReceipt);
            var confirmedHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(overwrite)));
            Check(UsedFilm(overwritten) && confirmedHash != overwriteHash
                && VerifyDepth(overwrite, PixelFormats.Rgb48, icc) == dimensions,
                "confirmed native Export overwrites the exact occupied TIFF with the changed 16-bit film look and recipe ICC");

            exposureValue.SetValue(exposure, -.3);
            File.SetAttributes(overwrite, FileAttributes.ReadOnly);
            object failure;
            try
            {
                ExecuteNativeExportCommand(previous);
                failure = await WaitForReceipt(overwrite, "Failed", overwritten);
                Check(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(overwrite))) == confirmedHash,
                    "a read-only Overwrite failure preserves every byte of the previously delivered TIFF");
            }
            finally { File.SetAttributes(overwrite, FileAttributes.Normal); }
            ExecuteNativeExportCommand(previous);
            var previousOverwrite = await WaitForReceipt(overwrite, "Completed", failure);
            var previousHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(overwrite)));
            Check(UsedFilm(previousOverwrite) && previousHash != confirmedHash
                && VerifyDepth(overwrite, PixelFormats.Rgb48, icc) == dimensions && File.ReadAllBytes(next).SequenceEqual(previousBytes),
                "Previous Settings replaces the same approved file with current 16-bit film pixels and leaves the other output intact");

            exposureValue.SetValue(exposure, 1.15);
            Choose("FileOverwriteAction", "Rename");
            Set("DestinationFilename", "Native proof");
            var singleSubfolder = Path.Combine("Single", "Proofs");
            Set("DestinationSubFolder", singleSubfolder);
            var nested = Path.Combine(output, singleSubfolder, "Native proof.tif");
            var missing = CurrentRecipe();
            Check(Prop(missing, "ExactDirectory") is null && Equals(Prop(missing, "SuggestedDirectory"), output)
                && !Directory.Exists(Path.Combine(output, "Single")),
                "capturing a recipe with a missing single-photo subfolder leaves the filesystem alone");
            ShowNativeExportDialog(bridge, window, normal, () =>
            {
                if (Prop(bridge, "Dialog") is not Window { IsVisible: true } owner) return false;
                owner.Close();
                return true;
            });
            Check(Equals(Call(journal, "ReadLatest"), previousOverwrite) && !Directory.Exists(Path.Combine(output, "Single")),
                "closing native Export before confirmation leaves the missing recipe subfolder absent");
            ConfirmSingle();
            var nestedReceipt = await WaitForReceipt(nested, "Completed", previousOverwrite);
            Check(VerifyDepth(nested, PixelFormats.Rgb48, icc) == dimensions,
                "native Export creates the exact missing recipe subfolder and writes the high-depth TIFF there");

            Choose("FileType", "Png");
            Choose("FileOverwriteAction", "Skip");
            var previousSubfolder = Path.Combine("Previous", "Proofs");
            Set("DestinationSubFolder", previousSubfolder);
            var previousNested = Path.Combine(output, previousSubfolder, "Native proof.png");
            ExecuteNativeExportCommand(previous);
            var previousNestedReceipt = await WaitForReceipt(previousNested, "Completed", nestedReceipt);
            Check(VerifyDepth(previousNested, PixelFormats.Rgba64, icc) == dimensions,
                "Previous Settings creates its missing recipe subfolder and writes the high-depth PNG there");
            var nestedDigest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(previousNested)));
            ExecuteNativeExportCommand(previous);
            await WaitForReceipt(previousNested, "Skipped", previousNestedReceipt);
            Check(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(previousNested))) == nestedDigest,
                "Skip still preserves the existing file in the newly created recipe folder");
            Choose("FileType", "Tiff");
            Set("TiffBits", 16);
            Choose("FileOverwriteAction", "Rename");
            var missingBase = Path.Combine(folder, "native-new-output", "Base");
            Set("DestinationCustomRootFolder", missingBase);
            Set("DestinationSubFolder", "Proofs");
            var newRecipe = CurrentRecipe();
            var newLocation = Prop(newRecipe, "Location")!;
            Check(Prop(newRecipe, "FormatId") is "Tiff" && Prop(newRecipe, "TiffBits") is 16
                && Prop(newRecipe, "Omissions")?.ToString() == "None",
                "the missing-root fixture requests a supported 16-bit TIFF before confirming native Export");
            Check(Equals(Prop(newLocation, "Root"), missingBase) && Prop(newLocation, "CreateRoot") is true
                && Prop(newRecipe, "ExactDirectory") is null && !Directory.Exists(Path.GetDirectoryName(missingBase)!),
                "capture preserves the explicit missing native custom base without any filesystem changes");
            var beforeNewRoot = Call(journal, "ReadLatest");
            ShowNativeExportDialog(bridge, window, normal, () =>
            {
                if (Prop(bridge, "Dialog") is not Window { IsVisible: true } owner) return false;
                owner.Close();
                return true;
            });
            Check(Equals(Call(journal, "ReadLatest"), beforeNewRoot) && !Directory.Exists(Path.GetDirectoryName(missingBase)!),
                "dismissing the native dialog leaves the missing base and all subfolders absent");
            var newBaseTiff = Path.Combine(missingBase, "Proofs", "Native proof.tif");
            ConfirmSingle();
            var newBaseReceipt = await WaitForReceipt(newBaseTiff, "Completed", beforeNewRoot);
            Check(VerifyDepth(newBaseTiff, PixelFormats.Rgb48, icc) == dimensions
                && RenderedFilm(File.ReadLines(Path.Combine(folder, "panel.log")).Single(line =>
                    line.Contains("export.performance.v2", StringComparison.Ordinal)
                    && line.Contains(((Guid)Prop(newBaseReceipt, "JobId")!).ToString(), StringComparison.OrdinalIgnoreCase))),
                "native Export writes the 16-bit film result into the new custom base and its recipe subfolder");
            Choose("FileType", "Png");
            var previousBase = Path.Combine(folder, "native-previous-output", "Base");
            Set("DestinationCustomRootFolder", previousBase);
            Set("DestinationSubFolder", "");
            var previousBasePng = Path.Combine(previousBase, "Native proof.png");
            ExecuteNativeExportCommand(previous);
            await WaitForReceipt(previousBasePng, "Completed", newBaseReceipt);
            Check(VerifyDepth(previousBasePng, PixelFormats.Rgba64, icc) == dimensions,
                "Previous Settings saves at the newly created custom base when the recipe has no subfolder");
            Set("DestinationCustomRootFolder", output);
            Set("DestinationSubFolder", "Proofs");
            var batch = await VerifyBatchDestinations(icc);
            File.WriteAllText(Path.Combine(folder, "native-recipe-destination.json"), JsonSerializer.Serialize(new
            {
                nativeExport = next,
                previousSettings = png,
                photoshop,
                overwrite = new { destination = overwrite, before = overwriteHash, afterConfirmed = confirmedHash, afterPreviousSettings = previousHash },
                singleCreatedSubfolder = nested,
                previousCreatedSubfolder = previousNested,
                singleCreatedRoot = newBaseTiff,
                previousCreatedRoot = previousBasePng,
                occupiedUnchanged = true,
                skippedUnchanged = true,
                dimensions.Width, dimensions.Height, icc,
                batch,
            }));
            File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} native recipe destination assertions");
        }
        finally
        {
            try { foreach (var (property, value) in saved.Values) property.SetValue(recipe, value); }
            finally
            {
                notifications.SetValue(recipe, false);
                toggle.IsChecked = wasEnabled;
                exposureValue.SetValue(exposure, priorExposure);
            }
        }

        void Set(string name, object value) => saved[name].Property.SetValue(recipe, value);
        void Choose(string name, string value) => Set(name, Enum.Parse(saved[name].Property.PropertyType, value));
        bool UsedFilm(object receipt)
        {
            var id = ((Guid)Prop(receipt, "JobId")!).ToString();
            return File.ReadLines(Path.Combine(folder, "panel.log")).Any(line => line.Contains("export.performance.v2", StringComparison.Ordinal)
                && line.Contains(id, StringComparison.OrdinalIgnoreCase) && RenderedFilm(line));
        }
        object CurrentRecipe() => panel.GetType().Assembly.GetType("HostImageSource", true)!
            .GetMethod("ActiveRecipe", Flags)!.Invoke(null, new[] { window })!;
        void ConfirmSingle() => ShowNativeExportDialog(bridge, window, normal, () =>
        {
            if (Prop(bridge, "Dialog") is not Window { IsVisible: true } owner
                || owner.DataContext is not { } model || Prop(model, "ExportCommand") is not ICommand confirm
                || !confirm.CanExecute(null))
                return false;
            confirm.Execute(null);
            return true;
        });

        async Task VerifyCrossRecipeTokens()
        {
            var module = panel.GetType().Assembly;
            var selection = module.GetType("HostProfile")!.GetMethod("ReadSelection", Flags)!.Invoke(null, new[] { window })!;
            var document = Prop(selection, "Document")!;
            var hostSource = module.GetType("HostImageSource")!;
            object TokenEditor(string accessor)
            {
                var get = (MethodInfo)hostSource.GetField(accessor, Flags)!.GetValue(null)!;
                var naming = get.Invoke(Prop(selection, "Manager"), new[] { document })!;
                return Prop(naming, "SubNamingManager")!;
            }
            var jobName = TokenEditor("GetExportNamingManager");
            var subfolder = TokenEditor("GetRecipeSubfolderNamingManager");
            var jobValue = jobName.GetType().GetProperty("TokenNameRepresentation", Flags)!;
            var folderValue = subfolder.GetType().GetProperty("TokenNameRepresentation", Flags)!;
            var jobBefore = jobValue.GetValue(jobName);
            var folderBefore = folderValue.GetValue(subfolder);
            var counter = document.GetType().GetProperty("OutputCounter", Flags)!;
            var increment = document.GetType().GetProperty("OutputCounterIncrement", Flags)!;
            var oldCounter = counter.GetValue(document);
            var oldIncrement = increment.GetValue(document);
            int Counter() => (int)counter.GetValue(document)!;
            string Token(object editor) => NativeNameToken(Prop(editor, "TokenRepresentingMyContents")!.ToString()!);

            Choose("ScaleType", "LongEdge");
            Choose("ScaleUnit", "Pixel");
            Set("ScaleLongEdge", Convert.ChangeType(768, saved["ScaleLongEdge"].Property.PropertyType));
            try
            {
                var counterToken = NativeNameToken("Counter");
                var originalToken = NativeNameToken("OriginalName");
                var jobFormat = "Film roll " + counterToken;
                jobValue.SetValue(jobName, jobFormat);
                folderValue.SetValue(subfolder, "Proof " + originalToken);
                Set("DestinationFilename", Token(jobName) + " - " + originalToken);
                Set("DestinationSubFolder", Path.Combine("Delivery", Token(subfolder)));
                counter.SetValue(document, 41);
                increment.SetValue(document, 3);

                var baseline = Directory.CreateDirectory(Path.Combine(output, "Native reference")).FullName;
                Set("DestinationCustomRootFolder", baseline);
                toggle.IsChecked = false;
                ExecuteNativeExportCommand(previous);
                var native = await WaitForNativeTiff(baseline);
                var relative = Path.GetRelativePath(baseline, native);
                var afterNative = Counter();
                Check(relative.StartsWith(@"Delivery\Proof ", StringComparison.Ordinal)
                    && Path.GetFileName(native).StartsWith("Film roll 041 - ", StringComparison.Ordinal)
                    && afterNative == 44, "ordinary Capture One expands both shared tokens and consumes the counter supplied by Job Name");

                toggle.IsChecked = true;
                counter.SetValue(document, 41);
                var confirmed = Directory.CreateDirectory(Path.Combine(output, "Confirmed")).FullName;
                Set("DestinationCustomRootFolder", confirmed);
                var captured = CurrentRecipe();
                var icc = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes((string)Prop(captured, "ColorProfilePath")!)));
                var state = Prop(captured, "Naming")!;
                var template = (string)Prop(captured, "Filename")!;
                Check(Equals(Prop(state, "Template"), template) && template.Contains(counterToken, StringComparison.Ordinal)
                    && Equals(Prop(captured, "SuggestedFilename"), Path.GetFileNameWithoutExtension(native)),
                    "the panel records the actual expanded filename and its nested counter before confirmation");
                jobValue.SetValue(jobName, "Changed roll " + counterToken);
                Check(((Delegate)Prop(state, "AdvanceCounter")!).DynamicInvoke() is false && Counter() == 41,
                    "changing shared Job Name invalidates the previous counter approval without advancing it");
                jobValue.SetValue(jobName, jobFormat);
                var first = Path.Combine(confirmed, relative);
                Check(!Directory.Exists(Path.GetDirectoryName(first)), "preflight leaves the shared-token subfolder uncreated");
                var originalReceipt = Call(journal, "ReadLatest");
                ConfirmSingle();
                var firstReceipt = await WaitForReceipt(first, "Completed", originalReceipt);
                Check(Counter() == afterNative && UsedFilm(firstReceipt)
                    && VerifyDepth(first, PixelFormats.Rgb48, icc) == VerifyDepth(native, PixelFormats.Rgb48, icc)
                    && PixelDigest(first) != PixelDigest(native),
                    "native confirmation writes changed 16-bit film pixels at the same relative path and counter as Capture One");

                counter.SetValue(document, 41);
                var previousRoot = Directory.CreateDirectory(Path.Combine(output, "Previous")).FullName;
                Set("DestinationCustomRootFolder", previousRoot);
                var second = Path.Combine(previousRoot, relative);
                ExecuteNativeExportCommand(previous);
                var secondReceipt = await WaitForReceipt(second, "Completed", firstReceipt);
                Check(Counter() == afterNative && UsedFilm(secondReceipt) && VerifyDepth(second, PixelFormats.Rgb48, icc) == VerifyDepth(first, PixelFormats.Rgb48, icc),
                    "Previous Settings also expands both shared tokens and writes 16-bit film at the native path");
                File.WriteAllText(Path.Combine(folder, "cross-recipe-tokens.json"), JsonSerializer.Serialize(new
                {
                    relative, template, nativeCounter = afterNative, filmCounter = Counter(), icc,
                    nativePixels = PixelDigest(native), confirmedPixels = PixelDigest(first), previousPixels = PixelDigest(second),
                }));
            }
            finally
            {
                jobValue.SetValue(jobName, jobBefore);
                folderValue.SetValue(subfolder, folderBefore);
                counter.SetValue(document, oldCounter);
                increment.SetValue(document, oldIncrement);
            }

            static async Task<string> WaitForNativeTiff(string root)
            {
                var start = Stopwatch.GetTimestamp();
                do
                {
                    foreach (var path in Directory.GetFiles(root, "*.tif", SearchOption.AllDirectories))
                    {
                        try
                        {
                            using var ready = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                            if (ready.Length > 4096) return path;
                        }
                        catch (IOException) { }
                    }
                    await Task.Delay(100);
                } while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(15));
                throw new InvalidOperationException("Capture One did not produce a reference file using the shared tokens.");
            }

            static string PixelDigest(string path)
            {
                using var stream = File.OpenRead(path);
                var bmp = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                var stride = (bmp.PixelWidth * bmp.Format.BitsPerPixel + 7) / 8;
                var bytes = new byte[checked(stride * bmp.PixelHeight)];
                bmp.CopyPixels(bytes, stride, 0);
                return Convert.ToHexString(SHA256.HashData(bytes));
            }
        }

        async Task<object> VerifyBatchDestinations(string icc)
        {
            var selection = new FixtureSelection(panel);
            var primary = selection.Variants[0];
            var secondary = selection.Variants[1];
            selection.Select(secondary, secondary);
            var previousSecondary = toggle.IsChecked;
            toggle.IsChecked = false;
            selection.Select(primary, primary, secondary);
            try
            {
                Check(toggle.IsChecked == true && Call(bridge, "RequiresSpektrafilm", true) is true,
                    "the actual two-image selection routes through Spektrafilm");
                Choose("FileType", "Tiff");
                Set("TiffBits", 16);
                Choose("FileOverwriteAction", "Rename");
                var reserved = Path.Combine(proof, "Native batch.tif");
                File.WriteAllBytes(reserved, fixture);
                Set("DestinationFilename", "Native batch");
                ConfirmBatch();
                var native = VerifyPair("Native batch 1.tif", "Native batch 2.tif");
                Check(File.ReadAllBytes(reserved).SequenceEqual(fixture), "the native batch keeps the occupied recipe file");

                Set("DestinationFilename", "Previous batch");
                ExecuteNativeExportCommand(previous, multiple: true);
                var wait = Stopwatch.StartNew();
                while (Prop(bridge, "Busy") is true && wait.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(40);
                Check(Prop(bridge, "Busy") is false, "Previous Settings completed the native batch");
                var previousPair = VerifyPair("Previous batch.tif", "Previous batch 1.tif");

                Set("DestinationFilename", "Native batch");
                Choose("FileOverwriteAction", "Skip");
                ConfirmBatch();
                var skipped = Receipts().Where(row => row.Path == reserved && row.Stage == "Skipped").ToArray();
                Check(skipped.Length == 2 && skipped.Select(row => row.Variant).ToHashSet().SetEquals(new[] { primary, secondary })
                    && File.ReadAllBytes(reserved).SequenceEqual(fixture),
                    "an all-skipped native batch closes the dialog and preserves the exact existing file");

                Choose("FileOverwriteAction", "Overwrite");
                var replaced = new System.Collections.Generic.List<object>();
                foreach (var fromPrevious in new[] { false, true })
                {
                    var stemOverride = fromPrevious ? "Overwrite batch previous" : "Overwrite batch confirmed";
                    Set("DestinationFilename", stemOverride);
                    var destination = Path.Combine(proof, stemOverride + ".tif");
                    File.WriteAllBytes(destination, fixture);
                    if (fromPrevious)
                    {
                        ExecuteNativeExportCommand(previous, multiple: true);
                        var pending = Stopwatch.StartNew();
                        while (Prop(bridge, "Busy") is true && pending.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(40);
                    }
                    else ConfirmBatch();
                    var planPath = Directory.GetFiles(Path.Combine(folder, "Export jobs"), "pending.json", SearchOption.AllDirectories).Single();
                    using var data = JsonDocument.Parse(File.ReadAllBytes(planPath));
                    var plan = data.RootElement;
                    var entries = plan.GetProperty("Entries").EnumerateArray().ToArray();
                    var ids = entries.Select(entry => entry.GetProperty("JobId").GetGuid()).ToArray();
                    var history = Receipts().Where(row => ids.Contains(row.Job)).ToArray();
                    Check(plan.GetProperty("Version").GetInt32() == 6 && plan.GetProperty("Closed").GetBoolean()
                        && entries.Length == 2 && entries.All(entry => entry.GetProperty("Destination").GetString() == destination
                            && entry.GetProperty("Overwrite").GetProperty("Prior").ValueKind == JsonValueKind.Object)
                        && history.Length == 2 && history.All(row => row.Stage == "Completed"),
                        "both selected variants write the same approved Overwrite path in a durable batch");
                    var publications = ids.Select(id =>
                    {
                        var receipt = Directory.GetFiles(Path.Combine(folder, "Export jobs"), "*-" + id.ToString("N") + ".json",
                            SearchOption.AllDirectories).Single();
                        using var current = JsonDocument.Parse(File.ReadAllBytes(receipt));
                        var completed = current.RootElement.GetProperty("Publication");
                        Check(completed.GetProperty("OutputIdentity").ValueKind == JsonValueKind.Object,
                            "each completed overwrite retains a physical file identity");
                        return (Hash: completed.GetProperty("Sha256").GetString(),
                            Width: current.RootElement.GetProperty("Width").GetInt32(),
                            Height: current.RootElement.GetProperty("Height").GetInt32());
                    }).ToArray();
                    var hashes = publications.Select(publication => publication.Hash).ToArray();
                    var final = publications[^1];
                    Check(hashes.Distinct().Count() == 2 && hashes[^1] == Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(destination)))
                        && VerifyDepth(destination, PixelFormats.Rgb48, icc) == (final.Width, final.Height)
                        && history.Count(row => row.Variant == primary) == 1,
                        "the last native variant owns the only occupied TIFF at the approved path");
                    Check(history.Where(row => row.Variant == primary).Any(row =>
                        File.ReadLines(Path.Combine(folder, "panel.log")).Any(line =>
                            line.Contains("export.performance.v2", StringComparison.Ordinal)
                            && line.Contains(row.Job.ToString(), StringComparison.OrdinalIgnoreCase) && RenderedFilm(line))),
                        "the film-enabled variant passed through Spektrafilm before ordered replacement");
                    replaced.Add(new { destination, ids, hashes });
                }

                Choose("FileOverwriteAction", "Rename");
                var token = NativeNameToken("OriginalName");
                Set("DestinationFilename", token);
                Set("DestinationSubFolder", Path.Combine("By image", token, "Proofs"));
                var nested = new[] { primary, secondary }.Select(id =>
                {
                    selection.Select(id, id);
                    var current = CurrentRecipe();
                    var stem = (string)Prop(current, "SuggestedFilename")!;
                    return Path.Combine("By image", stem, "Proofs", stem + ".tif");
                }).ToArray();
                Check(Path.GetDirectoryName(nested[0]) != Path.GetDirectoryName(nested[1])
                    && !Directory.Exists(Path.Combine(output, "By image")),
                    "the recipe resolves two different image-token paths without creating output folders during preflight");
                selection.Select(primary, primary, secondary);
                ConfirmBatch();
                var tokenFolders = VerifyPair(nested[0], nested[1], output);
                var newRoot = Path.Combine(folder, "native-batch-output", "Base");
                Set("DestinationCustomRootFolder", newRoot);
                Check(!Directory.Exists(Path.GetDirectoryName(newRoot)!), "before confirmation the batch custom base is absent");
                ConfirmBatch();
                var createdBatchRoot = VerifyPair(nested[0], nested[1], newRoot);
                var nativeCounters = await ObserveNativeCounters();
                var filmCounters = await VerifyFilmCounters();
                return new { native, previousSettings = previousPair, skipped = skipped.Length, replaced, tokenFolders, createdBatchRoot, nativeCounters, filmCounters };
            }
            finally
            {
                selection.Select(secondary, secondary);
                toggle.IsChecked = previousSecondary;
                selection.Select(primary, primary);
            }

            async Task<object> VerifyFilmCounters()
            {
                var document = Prop(window, "Document")!;
                var counter = document.GetType().GetProperty("OutputCounter", Flags)!;
                var step = document.GetType().GetProperty("OutputCounterIncrement", Flags)!;
                var previousCounter = (int)counter.GetValue(document)!;
                var previousStep = (int)step.GetValue(document)!;
                var root = Directory.CreateDirectory(Path.Combine(folder, "spektrafilm-counter-output")).FullName;
                var format = "Frame " + NativeNameToken("Counter");
                Set("DestinationSubFolder", "");
                Set("DestinationFilename", format);
                step.SetValue(document, 3);
                selection.Select(primary, primary, secondary);
                try
                {
                    var rename = Prepare("Rename");
                    var before = Receipts().Length;
                    ShowNativeExportDialog(bridge, window, normal, () =>
                    {
                        if (Prop(bridge, "Dialog") is not Window { IsVisible: true } owner) return false;
                        owner.Close();
                        return true;
                    }, multiple: true);
                    Check((int)counter.GetValue(document)! == 41 && Receipts().Length == before
                        && Directory.GetFiles(rename).Length == 1,
                        "dismissing native Export leaves the Output Counter, files and journal unchanged");
                    ConfirmBatch();
                    var renamed = VerifyPair("Frame 041 1.tif", "Frame 044.tif", rename);
                    VerifyRange(rename);

                    var skip = Prepare("Skip");
                    ExecuteNativeExportCommand(previous, multiple: true);
                    var wait = Stopwatch.StartNew();
                    while (Prop(bridge, "Busy") is true && wait.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(40);
                    Check(Prop(bridge, "Busy") is false, "native Previous Settings completes the numbered Skip batch");
                    var skippedOutput = Path.Combine(skip, "Frame 041.tif");
                    var secondOutput = Path.Combine(skip, "Frame 044.tif");
                    var skipped = Receipts().Single(row => row.Path == skippedOutput);
                    var saved = Receipts().Single(row => row.Path == secondOutput);
                    Check(skipped.Stage == "Skipped" && skipped.Variant == primary && saved.Stage == "Completed"
                        && saved.Variant == secondary && Directory.GetFiles(skip).Length == 2,
                        "a skipped counter slot has its own receipt and the next selected image uses the next native number");
                    _ = VerifyDepth(secondOutput, PixelFormats.Rgb48, icc);
                    VerifyRange(skip);
                    var overwrite = Prepare("Overwrite");
                    ConfirmBatch();
                    var replaced = VerifyPair("Frame 041.tif", "Frame 044.tif", overwrite);
                    Check(Directory.GetFiles(overwrite).Select(Path.GetFileName).Order(StringComparer.Ordinal)
                        .SequenceEqual(new[] { "Frame 041.tif", "Frame 044.tif" }),
                        "numbered Overwrite uses the two exact native names");
                    VerifyRange(overwrite, replaced: true);
                    var folderOnly = VerifyLiteralSubfolder(numberedFile: false);
                    var folderAndFilename = VerifyLiteralSubfolder(numberedFile: true);
                    return new { renamed, skipped = skipped.Path, saved = saved.Path, replaced, folderOnly, folderAndFilename };
                }
                finally
                {
                    counter.SetValue(document, previousCounter);
                    step.SetValue(document, previousStep);
                }

                string Prepare(string policy)
                {
                    var directory = Directory.CreateDirectory(Path.Combine(root, policy)).FullName;
                    Set("DestinationCustomRootFolder", directory);
                    Choose("FileOverwriteAction", policy);
                    counter.SetValue(document, 41);
                    File.WriteAllBytes(Path.Combine(directory, "Frame 041.tif"), fixture);
                    return directory;
                }

                void VerifyRange(string directory, bool replaced = false)
                {
                    Check((int)counter.GetValue(document)! == 47 && (int)step.GetValue(document)! == 3
                        && File.ReadAllBytes(Path.Combine(directory, "Frame 041.tif")).SequenceEqual(fixture) != replaced,
                        "the numbered batch matches Capture One's final counter and existing-file policy");
                    var path = Directory.GetFiles(Path.Combine(folder, "Export jobs"), "pending.json", SearchOption.AllDirectories).Single();
                    using var data = JsonDocument.Parse(File.ReadAllBytes(path));
                    var batch = data.RootElement;
                    var range = batch.GetProperty("Counter");
                    Check(batch.GetProperty("Version").GetInt32() == (replaced ? 6 : 4) && batch.GetProperty("Closed").GetBoolean()
                        && range.GetProperty("First").GetInt32() == 41 && range.GetProperty("Increment").GetInt32() == 3
                        && range.GetProperty("Reserved").GetBoolean(),
                        "the native batch journal records the exact completed reservation for safe recovery");
                }

                object VerifyLiteralSubfolder(bool numberedFile)
                {
                    var label = numberedFile ? "Folder and filename" : "Folder only";
                    var directory = Directory.CreateDirectory(Path.Combine(root, label)).FullName;
                    var token = NativeNameToken("Counter");
                    var relative = Path.Combine("Grouped", "Roll " + token, "Proofs");
                    var originalName = NativeNameToken("OriginalName");
                    Set("DestinationCustomRootFolder", directory);
                    Set("DestinationSubFolder", relative);
                    Set("DestinationFilename", originalName);
                    Choose("FileOverwriteAction", "Rename");
                    counter.SetValue(document, 41);
                    var files = new[] { primary, secondary }.Select((id, index) =>
                    {
                        selection.Select(id, id);
                        var current = CurrentRecipe();
                        var stem = (string)Prop(current, "SuggestedFilename")!;
                        return Path.Combine(relative, stem + (numberedFile ? (index == 0 ? " 041" : " 044") : "") + ".tif");
                    }).ToArray();
                    Set("DestinationFilename", originalName + (numberedFile ? " " + token : ""));
                    selection.Select(primary, primary, secondary);
                    Check(!Directory.Exists(Path.Combine(directory, "Grouped")),
                        "preflight does not create the native resolved subfolder");
                    ConfirmBatch();
                    var exports = VerifyPair(files[0], files[1], directory);
                    var observed = Directory.EnumerateFiles(directory, "*.tif", SearchOption.AllDirectories)
                        .Select(path => Path.GetRelativePath(directory, path)).ToHashSet(StringComparer.Ordinal);
                    var expected = Directory.EnumerateFiles(Path.Combine(folder, "native-counter-reference", label), "*.tif", SearchOption.AllDirectories)
                        .Select(path => Path.GetRelativePath(Path.Combine(folder, "native-counter-reference", label), path));
                    var after = (int)counter.GetValue(document)!;
                    Check(observed.Count == 2 && observed.SetEquals(expected) && after == (numberedFile ? 47 : 41),
                        "processed batch matches the independent native output folders, filenames and counter use");
                    return new { label, files, after, exports };
                }
            }

            async Task<object> ObserveNativeCounters()
            {
                var document = Prop(window, "Document")!;
                var counter = document.GetType().GetProperty("OutputCounter", Flags)!;
                var step = document.GetType().GetProperty("OutputCounterIncrement", Flags)!;
                var previousCounter = (int)counter.GetValue(document)!;
                var previousStep = (int)step.GetValue(document)!;
                var counterOutput = Directory.CreateDirectory(Path.Combine(folder, "native-counter-reference")).FullName;
                var token = NativeNameToken("Counter");
                var format = "Frame " + token + " - " + NativeNameToken("OriginalName") + " - " + token;
                int Value() => (int)counter.GetValue(document)!;
                try
                {
                    Set("DestinationCustomRootFolder", counterOutput);
                    Set("DestinationSubFolder", "");
                    Set("DestinationFilename", format);
                    Choose("FileOverwriteAction", "Rename");
                    counter.SetValue(document, 41);
                    step.SetValue(document, 3);
                    // Both masters are off for the independent native control.
                    selection.Select(primary, primary);
                    toggle.IsChecked = false;
                    var primaryFirst = Forecast(41);
                    var primarySecond = Forecast(44);
                    selection.Select(secondary, secondary);
                    var secondaryFirst = Forecast(41);
                    var secondarySecond = Forecast(44);
                    selection.Select(primary, primary, secondary);
                    Check(Value() == 41 && (int)step.GetValue(document)! == 3
                        && primaryFirst.Contains("041", StringComparison.Ordinal) && primarySecond.Contains("044", StringComparison.Ordinal)
                        && primaryFirst != secondaryFirst,
                        "seeding only an observation token resolves future native filenames without modifying the catalog counter");
                    Check(Call(bridge, "RequiresSpektrafilm", true) is false,
                        "the numbered reference batch delegates to unmodified Capture One");
                    ExecuteNativeExportCommand(previous, multiple: true);
                    var files = await WaitForFiles(counterOutput, 2);
                    var primaryFirstNames = new[] { primaryFirst, secondarySecond }.Order(StringComparer.Ordinal).ToArray();
                    var secondaryFirstNames = new[] { secondaryFirst, primarySecond }.Order(StringComparer.Ordinal).ToArray();
                    Check(files.Length == 2 && Value() == 47
                        && (files.SequenceEqual(primaryFirstNames) || files.SequenceEqual(secondaryFirstNames)),
                        "Capture One uses one counter step per selected photo and one value for both tokens in its filename");
                    foreach (var file in files)
                        _ = VerifyDepth(Path.Combine(counterOutput, file), PixelFormats.Rgb48, icc);
                    var rename = await ObserveCollision("Rename", 2);
                    var skip = await ObserveCollision("Skip", 1);
                    var overwrite = await ObserveCollision("Overwrite", 2);
                    var folderOnly = await ObserveNumberedFolder(false);
                    var folderAndFilename = await ObserveNumberedFolder(true);
                    return new { before = 41, increment = 3, after = Value(), files, primaryFirst = files.SequenceEqual(primaryFirstNames),
                        rename, skip, overwrite, folderOnly, folderAndFilename };
                }
                finally
                {
                    selection.Select(primary, primary);
                    toggle.IsChecked = true;
                    counter.SetValue(document, previousCounter);
                    step.SetValue(document, previousStep);
                }

                async Task<string[]> ObserveCollision(string action, int expectedCount)
                {
                    var directory = Directory.CreateDirectory(Path.Combine(counterOutput, action)).FullName;
                    var occupied = Path.Combine(directory, "Frame 041.tif");
                    File.WriteAllBytes(occupied, fixture);
                    Set("DestinationCustomRootFolder", directory);
                    Set("DestinationFilename", "Frame " + token);
                    Choose("FileOverwriteAction", action);
                    counter.SetValue(document, 41);
                    ExecuteNativeExportCommand(previous, multiple: true);
                    var results = await WaitForFiles(directory, expectedCount);
                    File.AppendAllText(Path.Combine(folder, "counter-collision-reference.log"),
                        action + " " + Value() + " " + string.Join(" | ", results) + Environment.NewLine);
                    Check(results.Length == expectedCount && results.Contains("Frame 044.tif") && Value() == 47
                        && File.ReadAllBytes(occupied).SequenceEqual(fixture) == (action != "Overwrite"),
                        $"native {action} applies its existing-file policy and consumes one slot for each photo");
                    if (action == "Overwrite")
                        _ = VerifyDepth(occupied, PixelFormats.Rgb48, icc);
                    return results;
                }

                async Task<object> ObserveNumberedFolder(bool numberedFile)
                {
                    var label = numberedFile ? "Folder and filename" : "Folder only";
                    var directory = Directory.CreateDirectory(Path.Combine(counterOutput, label)).FullName;
                    var subfolder = Path.Combine("Grouped", "Roll " + token, "Proofs");
                    Set("DestinationCustomRootFolder", directory);
                    Set("DestinationSubFolder", subfolder);
                    Set("DestinationFilename", NativeNameToken("OriginalName") + (numberedFile ? " " + token : ""));
                    Choose("FileOverwriteAction", "Rename");
                    counter.SetValue(document, 41);
                    var first = Forecast(41, subfolder);
                    var second = Forecast(44, subfolder);
                    Check(Value() == 41 && !Directory.Exists(Path.Combine(directory, "Grouped")),
                        "native subfolder forecasting leaves the counter and filesystem unchanged");
                    ExecuteNativeExportCommand(previous, multiple: true);
                    var results = await WaitForFiles(directory, 2, recursive: true);
                    var after = Value();
                    var observed = new { label, first, second, files = results, after };
                    File.AppendAllText(Path.Combine(folder, "numbered-native-subfolders.jsonl"), JsonSerializer.Serialize(observed) + Environment.NewLine);
                    Check(results.Length == 2 && results.All(path => Path.GetDirectoryName(path) == subfolder)
                        && first == subfolder && second == subfolder && after == (numberedFile ? 47 : 41),
                        "Capture One leaves the Counter token literal in subfolders and advances it only for filenames");
                    return observed;
                }

                async Task<string[]> WaitForFiles(string directory, int count, bool recursive = false)
                {
                    var timer = Stopwatch.StartNew();
                    string[] results;
                    do
                    {
                        results = Directory.GetFiles(directory, "*.tif", recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
                            .Where(FinishedFile).Select(path => Path.GetRelativePath(directory, path)).Order(StringComparer.Ordinal).ToArray();
                        if (results.Length == count && (recursive || Value() == 47)) break;
                        await Task.Delay(60);
                    } while (timer.Elapsed < TimeSpan.FromSeconds(15));
                    return results;
                }

                string Forecast(int value, string? subfolder = null)
                {
                    var types = panel.GetType().Assembly;
                    var native = types.GetType("HostProfile")!.GetMethod("ReadSelection", Flags)!.Invoke(null, new[] { window })!;
                    var manager = subfolder is null ? "GetExportNamingManager" : "GetRecipeSubfolderNamingManager";
                    var accessor = (MethodInfo)types.GetType("HostImageSource")!.GetField(manager, Flags)!.GetValue(null)!;
                    var naming = accessor.Invoke(Prop(native, "Manager"), new[] { document })!;
                    var create = naming.GetType().GetMethod("CreateNamingCounterToken", Flags)!;
                    var option = Nullable.GetUnderlyingType(create.GetParameters()[0].ParameterType)!;
                    var seeded = create.Invoke(naming, new[] { Enum.Parse(option, "Output"), (object)false })!;
                    var cachedCounter = seeded.GetType().GetField("mCounterReadValue", Flags)!;
                    Check(cachedCounter.FieldType == typeof(int?), "the native observation token has a local counter value");
                    cachedCounter.SetValue(seeded, value);
                    var variant = Prop(native, "Variant")!;
                    var now = DateTime.Now;
                    return (string)Call(naming, "RetrieveName", seeded, Prop(variant, "CoreImage"), variant, recipe, "Fixture", null, 0,
                        null, null, now, subfolder is null ? null : now, subfolder ?? format)! + (subfolder is null ? ".tif" : "");
                }

                static bool FinishedFile(string path)
                {
                    try { using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read); return stream.Length > 4096; }
                    catch (IOException) { return false; }
                }
            }

            void ConfirmBatch() => ShowNativeExportDialog(bridge, window, normal, () =>
            {
                if (Prop(bridge, "Dialog") is not Window { IsVisible: true } owner
                    || owner.DataContext is not { } model || Prop(model, "ExportCommand") is not ICommand confirm
                    || !confirm.CanExecute(null))
                    return false;
                confirm.Execute(null);
                return true;
            }, multiple: true);

            object VerifyPair(string first, string second, string? root = null)
            {
                var paths = new[] { Path.Combine(root ?? proof, first), Path.Combine(root ?? proof, second) };
                var entries = Receipts().Where(row => paths.Contains(row.Path) && row.Stage == "Completed").ToArray();
                Check(entries.Length == 2 && entries.Select(row => row.Variant).ToHashSet().SetEquals(new[] { primary, secondary }),
                    "the two approved recipe paths each have one completed native job");
                foreach (var row in entries)
                {
                    _ = VerifyDepth(row.Path, PixelFormats.Rgb48, icc);
                    var line = File.ReadLines(Path.Combine(folder, "panel.log")).Single(line =>
                        line.Contains("export.performance.v2", StringComparison.Ordinal)
                        && line.Contains(row.Job.ToString(), StringComparison.OrdinalIgnoreCase));
                    Check(RenderedFilm(line) == (row.Variant == primary),
                        "each selected variant uses its own saved master switch in the native batch");
                }
                return entries.Select(row => new { row.Job, row.Path, row.Variant }).ToArray();
            }

            (Guid Job, Guid Variant, string Path, string Stage)[] Receipts() =>
                Directory.EnumerateFiles(Path.Combine(folder, "Export jobs"), "*.json", SearchOption.AllDirectories)
                    .Where(path => Path.GetFileName(path) != "pending.json").Select(path =>
                    {
                        using var data = JsonDocument.Parse(File.ReadAllBytes(path));
                        var entry = data.RootElement;
                        return (entry.GetProperty("JobId").GetGuid(), entry.GetProperty("VariantId").GetGuid(),
                            entry.GetProperty("Destination").GetString()!, entry.GetProperty("Stage").GetString()!);
                    }).ToArray();
        }

        static bool RenderedFilm(string line)
        {
            using var log = JsonDocument.Parse(line);
            return log.RootElement.GetProperty("Details").GetProperty("FilmRenderAndTransportMs") is
                { ValueKind: JsonValueKind.Number } time && time.GetDouble() > 0;
        }

        async Task<object> WaitForReceipt(string path, string stage, object? before)
        {
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(30))
            {
                if (Call(journal, "ReadLatest") is { } current && !Equals(current, before)
                    && Equals(Prop(current, "Destination"), path) && Prop(current, "Stage")?.ToString() == stage)
                    return current;
                await Task.Delay(50);
            }
            throw new InvalidOperationException($"Capture One did not record {stage} for the confirmed recipe path.");
        }

        (int Width, int Height) VerifyDepth(string path, PixelFormat format, string expectedIcc)
        {
            using var stream = File.OpenRead(path);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.OnLoad).Frames.Single();
            Check(frame.Format == format && frame.ColorContexts is { Count: 1 },
                "the directly saved recipe file reopens as 16-bit with an embedded profile");
            using var iccStream = frame.ColorContexts![0].OpenProfileStream();
            Check(Convert.ToHexString(SHA256.HashData(iccStream)) == expectedIcc, "the output contains the exact selected recipe ICC");
            return (frame.PixelWidth, frame.PixelHeight);
        }
    }
}
