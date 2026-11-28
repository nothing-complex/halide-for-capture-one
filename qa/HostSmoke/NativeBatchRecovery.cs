using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

public static partial class StartupHook
{
    private sealed record InterruptedBatchFixture(Guid Id, Guid[] Variants, Guid[] Jobs, string[] Paths, string? FirstSha256,
        string SkippedSha256, long Written, int Process);

    private static async Task TestNativeBatchRecovery(object bridge, object panel, object spatial, object window, bool numbered)
    {
        var fixture = Environment.GetEnvironmentVariable("SPEKTRAFILM_HOST_METADATA_FIXTURE");
        var privateRawRoot = string.IsNullOrWhiteSpace(fixture) ? null : Path.Combine(fixture, "Raw");
        Call(panel, "SyncSelection");
        var selected = privateRawRoot is null ? new FixtureSelection(panel) : await SelectPrivateBatchCollection(panel, privateRawRoot);
        var recipe = ReadSelectedRecipeForTest(bridge, out var suppress);
        var type = recipe.GetType();
        var fields = new[] { "FileType", "TiffBits", "FileOverwriteAction", "DestinationFilename", "DestinationRootFolder",
            "DestinationCustomRootFolder", "DestinationSubFolder", "CropExportMethod", "WatermarkType",
            "SharpeningOutputControl", "IncludeOverlay", "IncludeAnnotations", "IncludeGuides" }
            .Select(name => type.GetProperty(name, Flags)!).ToDictionary(p => p.Name, p => (Property: p, Value: p.GetValue(recipe)));
        void Set(string name, object value) => fields[name].Property.SetValue(recipe, value);
        void Choose(string name, string value) => Set(name, Enum.Parse(fields[name].Property.PropertyType, value));
        suppress.SetValue(recipe, true);
        try
        {
            Choose("FileType", "Tiff");
            Set("TiffBits", 16);
            Choose("FileOverwriteAction", "Skip");
            var token = NativeNameToken("OriginalName");
            Set("DestinationFilename", numbered ? "Frame " + NativeNameToken("Counter") : token);
            Choose("DestinationRootFolder", privateRawRoot is null ? "CustomPath" : "ImageFolder");
            if (privateRawRoot is null)
                Set("DestinationCustomRootFolder", Directory.CreateDirectory(Path.Combine(folder, "batch-recovery")).FullName);
            Set("DestinationSubFolder", Path.Combine("Proofs", token));
            Choose("CropExportMethod", "Default");
            Choose("WatermarkType", "None");
            Choose("SharpeningOutputControl", "LensAndSharpening");
            Set("IncludeOverlay", false);
            Set("IncludeAnnotations", false);
            Set("IncludeGuides", false);
            await VerifyNativeBatchRecovery(bridge, panel, spatial, window, selected, privateRawRoot, numbered);
        }
        finally
        {
            try { foreach (var (member, value) in fields.Values) member.SetValue(recipe, value); }
            finally { suppress.SetValue(recipe, false); }
        }
    }

    private static async Task VerifyNativeBatchRecovery(object bridge, object panel, object spatial, object window,
        FixtureSelection selected, string? privateRawRoot, bool numbered)
    {
        const double secondExposure = -.55;
        var phase = File.ReadAllText(Path.Combine(folder, "phase.txt"));
        var evidence = Path.Combine(folder, "native-batch-interrupted.json");
        var journal = Field(spatial, "exportJobs")!;
        var exposureSlider = Field(panel, "exposure")!;
        var exposure = exposureSlider.GetType().GetProperty("Value", Flags)!;
        var enable = (CheckBox)Field(panel, "enableSpektraFilm")!;
        var resultButton = (Button)Field(spatial, "resumeExportBatch")!;
        var variants = (IDictionary)Field(selected, "variants")!;
        var document = Field(panel, "document")!;
        var nativeCounter = document.GetType().GetProperty("OutputCounter", Flags)!;
        var nativeIncrement = document.GetType().GetProperty("OutputCounterIncrement", Flags)!;
        const int firstNumber = 41, increment = 3, reservedEnd = 53;
        int Counter() => (int)nativeCounter.GetValue(document)!;
        int Increment() => (int)nativeIncrement.GetValue(document)!;
        string NumberedName(int index) => FormattableString.Invariant($"Frame {firstNumber + increment * index:D3}");
        void RecordCounter(string point) => File.AppendAllText(Path.Combine(folder, "native-batch-counter-recovery.jsonl"),
            JsonSerializer.Serialize(new { point, counter = Counter(), increment = Increment(), process = Environment.ProcessId }) + Environment.NewLine);
        object? Plan() => Call(journal, "ReadPendingBatch");
        static object[] Entries(object plan) => ((IEnumerable)Prop(plan, "Entries")!).Cast<object>().ToArray();
        static string Digest(string path)
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        void RecordModelFields(string label, Guid id)
        {
            var variant = variants[id]!;
            var host = panel.GetType().Assembly.GetType("HostImageSource", true)!;
            var revision = host.GetMethod("ReadRevision", Flags)!.Invoke(null, new[] { variant })!;
            var model = (string)Prop(Prop(variant, "Settings")!, "ModelCoreRepresentation")!;
            var fields = model.Split('\n')
                .Select(line => (Line: line, Field: Regex.Match(line, "^\\s*\"([A-Za-z0-9_]+)\"\\s*:")))
                .Where(row => row.Field.Success)
                .GroupBy(row => row.Field.Groups[1].Value, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => Convert.ToHexString(SHA256.HashData(
                    Encoding.UTF8.GetBytes(string.Join("\n", group.Select(row => row.Line))))));
            var identity = host.GetMethod("TryReadNativeIdentity", Flags)!.Invoke(null, new[] { variant, revision, (object)true });
            var timestampShapes = model.Split('\n')
                .Where(line => Regex.IsMatch(line, "\"(?:lastMetadataModificationDate|rawMetadataModificationDate|xMPMetadataModificationDate)\""))
                .Select(line => Regex.Replace(line.Trim(), "[0-9]", "0")).ToArray();
            File.WriteAllText(Path.Combine(folder, label + "-batch-model-fields.json"), JsonSerializer.Serialize(new
            {
                identity, fields, timestampShapes,
            }));
        }

        if (phase == "first")
        {
            Check(selected.Variants.Length == 4, "batch recovery uses four private native RAW variants");
            if (numbered)
            {
                nativeCounter.SetValue(document, firstNumber);
                nativeIncrement.SetValue(document, increment);
                RecordCounter("starting");
            }
            var candidates = selected.Variants;
            selected.Select(candidates[0], candidates);
            var hostProfile = panel.GetType().Assembly.GetType("HostProfile")!;
            var order = ((IEnumerable)hostProfile.GetMethod("CaptureSelectionSet", Flags)!
                .Invoke(null, new[] { window, Field(panel, "document") })!).Cast<object>()
                .Select(row => (Guid)Prop(Prop(row, "Variant")!, "UUID")!).ToArray();
            for (var i = 0; i < order.Length; i++)
            {
                selected.Select(order[i], order[i]);
                exposure.SetValue(exposureSlider, i == 1 ? secondExposure : .65);
                enable.IsChecked = i != 2;
            }
            var roots = order.Select(id =>
            {
                if (privateRawRoot is null)
                    return Path.Combine(folder, "batch-recovery");
                var image = Prop(variants[id]!, "CoreImage")!;
                var source = (string)Prop(image, "FullpathFilename")!;
                var expected = Path.Combine(privateRawRoot, Path.GetFileNameWithoutExtension(source));
                if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(source), expected) || !File.Exists(source))
                    throw new InvalidOperationException("The image-folder fixture must use only the verified private RAW copies.");
                return expected;
            }).ToArray();
            if (privateRawRoot is not null)
                Check(roots.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 4,
                    "Capture One resolves the four private RAWs in four separate source directories");
            selected.Select(order[3], order[3]);
            var host = panel.GetType().Assembly.GetType("HostImageSource", true)!;
            var captured = host.GetMethod("ActiveRecipe", Flags)!.Invoke(null, new[] { window })!;
            Check(Prop(captured, "FormatId") is "Tiff" && Prop(captured, "TiffBits") is 16
                && Prop(captured, "SkipExistingOutput") is true && Prop(captured, "SuggestedFilename") is string,
                "the fourth variant has a named 16-bit TIFF recipe with native Skip");
            var stem = numbered ? NumberedName(3) : (string)Prop(captured, "SuggestedFilename")!;
            var location = (string)Prop(Prop(captured, "Location")!, "RelativeSubfolder")!;
            var protectedFolder = Directory.CreateDirectory(Path.Combine(roots[3], location)).FullName;
            var protectedFile = Path.Combine(protectedFolder, stem + ".tif");
            File.WriteAllBytes(protectedFile, new byte[] { 31, 12, 8, 47 });
            var protectedSha = Digest(protectedFile);
            selected.Select(order[0], order);
            RecordModelFields("first-planned", order[1]);
            var previous = Field(Field(bridge, "previous")!, "command")!;
            ExecuteNativeExportCommand(previous, multiple: true);
            var wait = Stopwatch.StartNew();
            while (Prop(bridge, "Busy") is true && wait.Elapsed < TimeSpan.FromSeconds(75))
            {
                if (Plan() is { } plan && Call(journal, "ReadLatest") is { } current
                    && Equals(Prop(current, "VariantId"), order[1]) && Prop(current, "Stage")?.ToString() == "Encoding"
                    && Field(spatial, "exportWork") is { } work && Prop(work, "EncoderBytesWritten") is long bytes && bytes > 1_048_576)
                {
                    var entries = Entries(plan);
                    Check(entries.Length == 4 && entries.Take(3).All(item => Prop(item, "Retry") is { } retry && Prop(retry, "Valid") is true)
                        && Prop(entries[3], "SkipExisting") is true && Prop(entries[3], "Retry") is null,
                        "the verified destinations and read-only Skip decision reached disk before rendering");
                    var paths = entries.Select(item => (string)Prop(item, "Destination")!).ToArray();
                    var jobs = entries.Select(item => (Guid)Prop(item, "JobId")!).ToArray();
                    Check(ApprovedRootsMatch(plan, entries) && paths.Select((path, index) => numbered
                        ? Path.GetFileName(path) == NumberedName(index) + ".tif"
                            && Path.GetDirectoryName(path)!.StartsWith(Path.Combine(roots[index], "Proofs") + Path.DirectorySeparatorChar,
                                StringComparison.OrdinalIgnoreCase)
                        : Path.GetDirectoryName(path) == Path.Combine(roots[index], "Proofs", Path.GetFileNameWithoutExtension(path))).All(match => match),
                        "native Previous Settings persists all four resolved locations and their approved folder identities");
                    if (numbered)
                    {
                        RecordCounter("before-termination");
                        Check(Counter() == reservedEnd && Increment() == increment,
                            "the live native counter reserves exactly the four numbered entries, including Skip");
                    }
                    var first = Call(journal, "ReadBatchItem", plan, entries[0])!;
                    var firstStage = Prop(first, "Stage")?.ToString();
                    var firstCompleted = firstStage == "Completed" && File.Exists(paths[0]);
                    var firstSourceRefused = privateRawRoot is not null && firstStage == "Failed" && !File.Exists(paths[0])
                        && Prop(first, "Error") is string error && error.Contains("image settings changed", StringComparison.OrdinalIgnoreCase);
                    Check(entries.Select(item => (Guid)Prop(item, "VariantId")!).SequenceEqual(order)
                        && (firstCompleted || firstSourceRefused) && !File.Exists(paths[2])
                        && paths[3] == protectedFile && Digest(protectedFile) == protectedSha,
                        firstSourceRefused
                            ? "the source-revision refusal leaves no file and the remaining recipe folders are still usable"
                            : "the first job completed while the second is writing and the approved Skip file remains intact");
                    using var process = Process.GetCurrentProcess();
                    var receipt = new InterruptedBatchFixture((Guid)Prop(plan, "Id")!, order, jobs, paths,
                        firstCompleted ? Digest(paths[0]) : null, protectedSha, bytes, process.Id);
                    RecordModelFields("first-encoding", order[1]);
                    File.WriteAllText(evidence, JsonSerializer.Serialize(receipt));
                    File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} checks before interrupted native batch encoding");
                    process.Kill();
                    return;
                }
                await Task.Delay(10);
            }
            throw new TimeoutException("The second batch image did not reach active encoding. " + ((TextBlock)Field(spatial, "exportStatus")!).Text);
        }

        var interrupted = JsonSerializer.Deserialize<InterruptedBatchFixture>(File.ReadAllText(evidence))!;
        var savedPlan = Plan() ?? throw new InvalidOperationException("The pending batch was missing on restart.");
        var savedEntries = Entries(savedPlan);
        if (numbered) RecordCounter("reopened");
        RecordModelFields("restart-opened", interrupted.Variants[1]);
        string? Stage(int i) => Call(journal, "ReadBatchItem", savedPlan, savedEntries[i]) is { } receipt
            ? Prop(receipt, "Stage")?.ToString() : null;
        bool FirstUnchanged() => interrupted.FirstSha256 is { } sha
            ? Stage(0) == "Completed" && Digest(interrupted.Paths[0]) == sha
            : Stage(0) == "Failed" && !File.Exists(interrupted.Paths[0]);
        Check(interrupted.Process != Environment.ProcessId && interrupted.Written > 1_048_576
            && Equals(Prop(savedPlan, "Id"), interrupted.Id)
            && savedEntries.Select(item => (Guid)Prop(item, "JobId")!).SequenceEqual(interrupted.Jobs)
            && savedEntries.Select(item => (string)Prop(item, "Destination")!).SequenceEqual(interrupted.Paths)
            && ApprovedRootsMatch(savedPlan, savedEntries),
            "restart recovers all four job identities and their exact nested destinations");
        Check(resultButton.Visibility == Visibility.Visible && FirstUnchanged() && Stage(1) == "Encoding"
            && Stage(2) is null && Stage(3) is null
            && Prop(savedEntries[3], "SkipExisting") is true && Digest(interrupted.Paths[3]) == interrupted.SkippedSha256,
            "the restarted panel distinguishes the completed, interrupted and pending jobs");
        Task<int> Resume(bool approve, Action<string>? observe = null) => (Task<int>)Call(spatial, "ResumeExportBatchAsync",
            (Func<string, bool>)(message => { observe?.Invoke(message); return approve; }))!;
        var beforeDecline = numbered ? Counter() : 0;
        var beforeIncrement = numbered ? Increment() : 0;
        string? prompt = null;
        Check(await Resume(false, message => prompt = message) == 0 && Stage(1) == "Encoding" && !File.Exists(interrupted.Paths[2])
            && (!numbered || Counter() == beforeDecline && Increment() == beforeIncrement),
            "declining recovery leaves the journal and destinations alone");
        if (numbered && beforeDecline < reservedEnd)
        {
            Check(prompt?.Contains($"from {beforeDecline} to {reservedEnd}", StringComparison.Ordinal) == true
                && prompt.Contains($"increment of {beforeIncrement}", StringComparison.Ordinal),
                "native restart discloses the exact counter change and the current increment before approval");
            try
            {
                Check(await Resume(true, _ => nativeIncrement.SetValue(document, beforeIncrement + 1)) == 0
                    && Stage(1) == "Encoding" && Stage(2) is null && Counter() == beforeDecline && Increment() == beforeIncrement + 1,
                    "a second counter edit at confirmation prevents a stale recovery from advancing it");
            }
            finally { nativeIncrement.SetValue(document, beforeIncrement); }
        }

        var movedSkipFile = Path.Combine(folder, "moved-approved-skip.tif");
        File.Move(interrupted.Paths[3], movedSkipFile);
        var secondPublished = File.Exists(interrupted.Paths[1]) ? Digest(interrupted.Paths[1]) : null;
        if (!numbered && secondPublished is null)
        {
            selected.Select(interrupted.Variants[1], interrupted.Variants[1]);
            exposure.SetValue(exposureSlider, secondExposure + .24);
        }
        selected.Select(interrupted.Variants[0], interrupted.Variants[0]);
        var resumed = await Resume(true).WaitAsync(TimeSpan.FromSeconds(80));
        if (numbered) RecordCounter("after-approval");
        Check(resumed == (numbered && secondPublished is null ? 2 : 1) && Stage(2) == "Completed"
            && Stage(3) == "Skipped" && !File.Exists(interrupted.Paths[3]) && Digest(movedSkipFile) == interrupted.SkippedSha256
            && Equals(Prop(panel, "DisplayedVariant"), interrupted.Variants[0])
            && (!numbered || Counter() == Math.Max(beforeDecline, reservedEnd) && Increment() == beforeIncrement && Stage(1) == "Completed"),
            "recovery completes the approved exports and keeps the filename approved for Skip. "
            + ((TextBlock)Field(spatial, "exportStatus")!).Text);
        VerifyFile(interrupted.Paths[2]);
        var thirdSha = Digest(interrupted.Paths[2]);
        if (!numbered && secondPublished is null)
        {
            Check(Stage(1) == "Encoding" && !File.Exists(interrupted.Paths[1]), "the changed look stays pending");
            selected.Select(interrupted.Variants[1], interrupted.Variants[1]);
            exposure.SetValue(exposureSlider, secondExposure);
            selected.Select(interrupted.Variants[0], interrupted.Variants[0]);
            RecordModelFields("restart-restored", interrupted.Variants[1]);
            Check(await Resume(true).WaitAsync(TimeSpan.FromSeconds(80)) == 1 && Stage(1) == "Completed",
                "restoring the interrupted look completes its original job");
        }
        else if (secondPublished is not null)
        {
            Check(Stage(1) == "Completed" && Digest(interrupted.Paths[1]) == secondPublished,
                "recovery verifies and completes output published immediately before process termination");
        }
        Check(Plan() is null && FirstUnchanged() && Digest(interrupted.Paths[2]) == thirdSha
            && !File.Exists(interrupted.Paths[3]) && Digest(movedSkipFile) == interrupted.SkippedSha256
            && resultButton.Visibility == Visibility.Collapsed,
            "the finished queue preserves the earlier terminal jobs and Skip decision");
        VerifyFile(interrupted.Paths[1]);
        File.WriteAllText(Path.Combine(folder, "native-batch-recovered.json"), JsonSerializer.Serialize(new
        {
            interrupted.Id, interrupted.Jobs, interrupted.Written, outcomes = Enumerable.Range(0, 4).Select(Stage),
            CompletedFile = interrupted.FirstSha256, DisabledFile = thirdSha, SecondFile = Digest(interrupted.Paths[1]),
            SecondFileExistedAtRestart = secondPublished is not null, SkippedFile = interrupted.SkippedSha256,
        }));
        File.WriteAllText(Path.Combine(folder, "restart.passed"), $"PASS {checks} interrupted native batch recovery checks");

        bool ApprovedRootsMatch(object plan, object[] entries)
        {
            if (numbered)
                return Prop(plan, "Version") is 4 && Prop(plan, "RootIdentity") is not null
                    && Prop(plan, "Counter") is { } counter && Prop(counter, "Reserved") is true
                    && Prop(counter, "First") is firstNumber && Prop(counter, "Increment") is increment;
            if (privateRawRoot is null)
                return Prop(plan, "Version") is 2 && Prop(plan, "RootIdentity") is not null;
            return Prop(plan, "Version") is 3 && Prop(plan, "RootIdentity") is null
                && entries.All(entry => Prop(entry, "RecipeRoot") is { } root
                    && Equals(Prop(root, "Folder"), Path.GetDirectoryName((string)Prop(entry, "OriginalPath")!))
                    && Prop(root, "Identity") is { } identity && Prop(identity, "FileId") is not null);
        }

        static void VerifyFile(string path)
        {
            using var stream = File.OpenRead(path);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.OnDemand).Frames.Single();
            Check((frame.Format == PixelFormats.Rgb48 || frame.Format == PixelFormats.Rgba64) && frame.ColorContexts is { Count: 1 },
                "a recovered queued image opens at 16 bits per channel with an embedded ICC");
        }
    }

    private static async Task<FixtureSelection> SelectPrivateBatchCollection(object panel, string rawRoot)
    {
        var document = Field(panel, "document")!;
        var core = AppDomain.CurrentDomain.GetAssemblies().Single(item => item.GetName().Name == "P1.C1.Core");
        var catalog = core.GetType("P1.C1.Core.ModelEntities.ICatalogDocument", true)!;
        var list = core.GetType("P1.C1.Core.ModelEntities.ICollection", true)!;
        var provider = core.GetType("P1.C1.Core.Interfaces.ISelectedCollectionsProvider", true)!;
        var collection = catalog.GetProperty("AllImagesCollection")!.GetValue(document)!;
        using var contents = (IDisposable)list.GetMethod("RequestPopulateContents")!.Invoke(collection, null)!;
        var collectionType = provider.GetProperty("PrimarySelectedCollection")!.PropertyType;
        provider.GetMethod("SelectOnly", new[] { collectionType })!.Invoke(document, new[] { collection });
        var prefix = rawRoot + Path.DirectorySeparatorChar;
        bool IsPrivateRaw(string path) => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        var wait = Stopwatch.StartNew();
        while (wait.Elapsed < TimeSpan.FromSeconds(15))
        {
            var selected = new FixtureSelection(panel, sourceFilter: IsPrivateRaw);
            if (selected.Variants.Length == 4)
            {
                selected.Select(selected.Variants[0], selected.Variants[0]);
                return selected;
            }
            await Task.Delay(100);
        }
        throw new InvalidOperationException("Capture One did not populate All Images with all four private RAW variants.");
    }
}
