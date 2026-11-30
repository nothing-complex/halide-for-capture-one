using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

public static partial class StartupHook
{
    private sealed record InterruptedExport(Guid Job, Guid Variant, string Stage, string PreviousSha256,
        double Exposure, long StagedBytes, int InterruptedProcess);

    private sealed record PublishedExport(Guid Job, Guid Variant, long Length, string Sha256, string Icc,
        int Width, int Height, double FilmDelta, int ProcessId);

    private static async Task TestPublishedNativeExport(object bridge, object panel, object spatial, object window, bool numbered,
        bool stopAfterCounter = false, bool queued = false)
    {
        var phase = File.ReadAllText(Path.Combine(folder, "phase.txt"));
        var receiptPath = Path.Combine(folder, "published-native-export.json");
        const int firstNumber = 41, originalIncrement = 3, nextNumber = firstNumber + originalIncrement;
        var path = Path.Combine(folder, numbered ? "Reconciled film 041.tif" : "Reconciled film.tif");
        var nameTemplate = numbered ? "Reconciled film " + NativeNameToken("Counter") : "Reconciled film";
        var document = Field(panel, "document")!;
        var nativeCounter = document.GetType().GetProperty("OutputCounter", Flags)!;
        var nativeIncrement = document.GetType().GetProperty("OutputCounterIncrement", Flags)!;
        (int Value, int Step) Counter() => ((int)nativeCounter.GetValue(document)!, (int)nativeIncrement.GetValue(document)!);
        var journal = Field(spatial, "exportJobs")!;
        var toggle = (CheckBox)Field(panel, "enableSpektraFilm")!;
        var variant = (Guid)Prop(panel, "DisplayedVariant")!;
        object? Latest() => Call(journal, "ReadLatest");
        static string Digest(string file)
        {
            using var stream = File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        static BitmapFrame ReadTiff(string file)
        {
            using var stream = File.OpenRead(file);
            return BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.OnLoad).Frames.Single();
        }
        static string Profile(BitmapFrame frame)
        {
            using var stream = frame.ColorContexts!.Single().OpenProfileStream();
            return Convert.ToHexString(SHA256.HashData(stream));
        }

        if (phase == "first")
        {
            var control = Path.Combine(folder, "Native recovery control.tif");
            Check(!File.Exists(path) && !File.Exists(control) && !File.Exists(receiptPath),
                "the native publication fixture starts with an empty private destination");
            var recipe = ReadSelectedRecipeForTest(bridge, out var notifications);
            var saved = new[] { "FileType", "TiffBits", "DestinationRootFolder", "DestinationCustomRootFolder",
                "DestinationSubFolder", "DestinationFilename", "FileOverwriteAction", "CropExportMethod",
                "WatermarkType", "SharpeningOutputControl", "IncludeAnnotations", "IncludeOverlay", "IncludeGuides",
                "ScaleType", "ScaleUnit", "ScaleLongEdge" }
                .Select(name => recipe.GetType().GetProperty(name, Flags)!)
                .ToDictionary(property => property.Name, property => (Property: property, Value: property.GetValue(recipe)));
            void Set(string name, object value) => saved[name].Property.SetValue(recipe, value);
            void Choose(string name, string value) => Set(name, Enum.Parse(saved[name].Property.PropertyType, value));
            var strength = Field(panel, "strength")!;
            var strengthValue = strength.GetType().GetProperty("Value", Flags)!;
            var exposure = Field(panel, "exposure")!;
            notifications.SetValue(recipe, true);
            try
            {
                Choose("FileType", "Tiff");
                Set("TiffBits", 16);
                Choose("ScaleType", "LongEdge");
                Choose("ScaleUnit", "Pixel");
                Set("ScaleLongEdge", Convert.ChangeType(1536, saved["ScaleLongEdge"].Property.PropertyType));
                Choose("DestinationRootFolder", "CustomPath");
                Set("DestinationCustomRootFolder", folder);
                Set("DestinationSubFolder", "");
                Set("DestinationFilename", "Native recovery control");
                Choose("FileOverwriteAction", "Rename");
                Choose("CropExportMethod", "Default");
                Choose("WatermarkType", "None");
                Choose("SharpeningOutputControl", "LensAndSharpening");
                Set("IncludeAnnotations", false);
                Set("IncludeOverlay", false);
                Set("IncludeGuides", false);
                toggle.IsChecked = true;
                if (queued)
                {
                    strengthValue.SetValue(strength, 100d);
                    await TestNativeGpuQueue(bridge, panel, spatial, control);
                    return;
                }
                strengthValue.SetValue(strength, 0d);
                var normal = Field(Field(bridge, "normal")!, "command")!;
                ShowNativeExportDialog(bridge, window, normal, () =>
                {
                    if (Prop(bridge, "Dialog") is not Window { IsVisible: true, DataContext: { } model }
                        || Prop(model, "ExportCommand") is not ICommand confirm || !confirm.CanExecute(null))
                        return false;
                    confirm.Execute(null);
                    return true;
                });
                var baseline = Latest();
                Check(baseline is not null && Equals(Prop(baseline, "Destination"), control)
                    && Prop(baseline, "Stage")?.ToString() == "Completed" && File.Exists(control),
                    "the real native Export dialog writes a no-film control using the selected recipe");
                Set("DestinationFilename", nameTemplate);
                if (numbered)
                {
                    nativeCounter.SetValue(document, firstNumber);
                    nativeIncrement.SetValue(document, originalIncrement);
                }
                var source = panel.GetType().Assembly.GetType("HostImageSource", true)!;
                var settings = source.GetMethod("ActiveRecipe", Flags)!.Invoke(null, new[] { window })!;
                var icc = Digest((string)Prop(settings, "ColorProfilePath")!);
                strengthValue.SetValue(strength, 100d);
                exposure.GetType().GetProperty("Value", Flags)!.SetValue(exposure, 1.37);
                var previous = Field(Field(bridge, "previous")!, "command")!;
                ExecuteNativeExportCommand(previous);
                var start = Stopwatch.GetTimestamp();
                while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(35))
                {
                    if (Latest() is { } record && Equals(Prop(record, "Destination"), path)
                        && Prop(record, "Stage")?.ToString() == "Encoding")
                    {
                        // Pause the UI continuation while the existing worker finishes its atomic publication.
                        // No production hook or fabricated journal entry is needed.
                        var encodingStarted = Stopwatch.GetTimestamp();
                        while (Stopwatch.GetElapsedTime(encodingStarted) < TimeSpan.FromSeconds(15))
                        {
                            if (File.Exists(path) && Latest() is { } encoding && Equals(Prop(encoding, "Destination"), path)
                                && Prop(encoding, "Stage")?.ToString() == "Encoding"
                                && Prop(encoding, "Publication") is { } proof)
                            {
                                var hash = Digest(path);
                                var length = new FileInfo(path).Length;
                                using (var imageFile = File.OpenRead(path))
                                {
                                    var identity = panel.GetType().Assembly.GetType("OutputPathGuard", true)!
                                        .GetMethod("ReadIdentity", Flags, null, new[] { typeof(FileStream) }, null)!
                                        .Invoke(null, new object[] { imageFile });
                                    Check(identity is not null && Equals(Prop(proof, "OutputIdentity"), identity)
                                        && Prop(proof, "StagingName") is string stage && !File.Exists(Path.Combine(folder, stage))
                                        && Equals(Prop(proof, "Length"), length) && Equals(Prop(proof, "Sha256"), hash),
                                        "the published TIFF has the recorded stage identity and bytes, and the temporary name is gone");
                                }
                                var film = ReadTiff(path);
                                var reference = ReadTiff(control);
                                Check(film.Format == PixelFormats.Rgb48 && reference.Format == PixelFormats.Rgb48
                                    && film.PixelWidth == reference.PixelWidth && film.PixelHeight == reference.PixelHeight
                                    && Profile(film) == icc && Profile(reference) == icc,
                                    "both native exports reopen as RGB48 with the exact recipe ICC and matching dimensions");
                                var delta = Difference(reference, film);
                                Check(delta.Mean > 100d / ushort.MaxValue && delta.ChangedFraction > .25,
                                    "the published native Previous Settings TIFF contains the applied film look");
                                Check(Equals(Prop(encoding, "VariantId"), variant) && Prop(encoding, "Finished") is false
                                    && Prop(bridge, "Busy") is true && Prop(encoding, "BatchId") is null,
                                    "the original one-photo job is still in Encoding after publication");
                                if (numbered)
                                {
                                    var intent = Prop(proof, "Counter");
                                    Check(intent is not null && Prop(intent, "First") is firstNumber
                                        && Prop(intent, "Increment") is originalIncrement && Prop(intent, "Next") is nextNumber
                                        && Equals(Prop(intent, "Template"), nameTemplate) && Counter() == (firstNumber, originalIncrement),
                                        "the numbered file carries a durable counter intent before the native counter advances");
                                }
                                using var process = Process.GetCurrentProcess();
                                File.WriteAllText(receiptPath, JsonSerializer.Serialize(new PublishedExport(
                                    (Guid)Prop(encoding, "JobId")!, variant, length, hash, icc,
                                    film.PixelWidth, film.PixelHeight, delta.Mean, process.Id)));
                                File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} checks before stopping after native export publication");
                                process.Kill();
                                return;
                            }
                            Thread.Sleep(10);
                        }
                        throw new TimeoutException("The encoder did not publish the verified TIFF while the UI continuation was held.");
                    }
                    if (Prop(bridge, "Busy") is false) break;
                    await Task.Delay(12);
                }
                throw new InvalidOperationException("The native export did not reach Encoding. " + ((TextBlock)Field(spatial, "exportStatus")!).Text);
            }
            finally
            {
                try { foreach (var (property, value) in saved.Values) property.SetValue(recipe, value); }
                finally { notifications.SetValue(recipe, false); }
            }
        }

        var expected = JsonSerializer.Deserialize<PublishedExport>(File.ReadAllText(receiptPath))!;
        var pending = Latest()!;
        var action = (Button)Field(spatial, "retryExport")!;
        var activity = Field(spatial, "exportActivity")!;
        var status = (TextBlock)Field(spatial, "exportStatus")!;
        Check(expected.ProcessId != Environment.ProcessId
            && expected.ProcessId.ToString() == File.ReadAllText(Path.Combine(folder, "first.pid")),
            "recovery runs in a fresh native process after the recorded interruption");
        Check(Equals(Prop(pending, "JobId"), expected.Job) && Equals(Prop(pending, "VariantId"), expected.Variant)
            && Equals(Prop(pending, "Destination"), path) && Prop(pending, "Stage")?.ToString() == "Encoding"
            && Prop(pending, "Publication") is not null && Prop(pending, "Finished") is false
            && new FileInfo(path).Length == expected.Length && Digest(path) == expected.Sha256,
            "restart finds the original unfinished receipt and the byte-exact published file");
        if (phase == "counter")
        {
            // Call the real journal and native counter reconciler. Terminate in
            // their callback, after the host accepts the number and before the
            // journal regains control to record completion.
            var recipe = ReadSelectedRecipeForTest(bridge, out var suppress);
            suppress.SetValue(recipe, true);
            recipe.GetType().GetProperty("DestinationFilename", Flags)!.SetValue(recipe, nameTemplate);
            nativeCounter.SetValue(document, 7);
            nativeIncrement.SetValue(document, 2);
            Func<object, bool> advanceThenStop = intent =>
            {
                var accepted = Call(spatial, "ReconcileSingleCounter", intent,
                    (Func<string, bool>)(message => message.Contains("from 7 to 44", StringComparison.Ordinal)), CancellationToken.None);
                Check(accepted is true && Counter() == (nextNumber, 2) && Equals(Latest(), pending),
                    "Capture One has accepted 44 and the original receipt is still unfinished");
                File.WriteAllText(Path.Combine(folder, "counter.passed"), $"PASS {checks} checks at the native counter boundary");
                using var process = Process.GetCurrentProcess();
                process.Kill();
                throw new InvalidOperationException("The fixture did not terminate at the counter boundary.");
            };
            Call(journal, "CompletePublished", pending, CancellationToken.None, advanceThenStop);
            throw new InvalidOperationException("The verified output did not reach its native counter.");
        }
        var selection = new FixtureSelection(panel);
        var other = selection.Variants.First(id => id != expected.Variant);
        selection.Select(other, other);
        toggle.IsChecked = false;
        Check(action.Visibility == Visibility.Visible && action.IsEnabled
            && Equals(action.Content, "Check interrupted export…"),
            "the real check control is available with a different photo selected and its film effect disabled");
        var catalogKey = (string)Prop(Field(panel, "looks")!, "CatalogIdentity")!;
        var journalFolder = Path.Combine(folder, "Export jobs", catalogKey);
        var rowsBefore = Directory.GetFiles(journalFolder, "*.json").Length;
        Check(rowsBefore == 2, "the journal contains only the native control and interrupted film job");
        var published = File.ReadAllBytes(path);
        try
        {
            published[^1] ^= 1;
            File.WriteAllBytes(path, published);
            var changed = Digest(path);
            await CheckOutput();
            Check(changed != expected.Sha256 && Digest(path) == changed && Equals(Latest(), pending)
                && action.IsEnabled && action.Visibility == Visibility.Visible,
                "a same-length file edit is preserved and leaves the original check available");
        }
        finally
        {
            published[^1] ^= 1;
            File.WriteAllBytes(path, published);
        }
        var heldOutput = path + ".held";
        File.Move(path, heldOutput);
        try
        {
            File.WriteAllBytes(path, published);
            var counterBefore = Counter();
            await CheckOutput();
            Check(Digest(path) == expected.Sha256 && Equals(Latest(), pending) && Counter() == counterBefore,
                "a byte-identical replacement is preserved and cannot complete the original job or advance its counter");
        }
        finally { File.Move(heldOutput, path, overwrite: true); }
        var modified = File.GetLastWriteTimeUtc(path);
        object? counterEvidence = null;
        if (numbered) counterEvidence = await VerifyNumberedRecovery();
        else await CheckOutput();
        var completed = Latest()!;
        Check(Equals(Prop(completed, "JobId"), expected.Job) && Equals(Prop(completed, "VariantId"), expected.Variant)
            && Equals(Prop(completed, "Destination"), path) && Prop(completed, "Stage")?.ToString() == "Completed"
            && Equals(Prop(completed, "Width"), expected.Width) && Equals(Prop(completed, "Height"), expected.Height)
            && Prop(completed, "Publication") is null && Prop(completed, "RetryOf") is null,
            "the real recovery control completes the original job at its approved path and size");
        Check(Digest(path) == expected.Sha256 && File.GetLastWriteTimeUtc(path) == modified
            && Directory.GetFiles(journalFolder, "*.json").Length == rowsBefore
            && Field(spatial, "interruptedExport") is null && action.Visibility == Visibility.Collapsed
            && status.Text.Contains("Last Spektrafilm export", StringComparison.Ordinal),
            "confirmation leaves the TIFF untouched, creates no job and clears the interrupted state");
        var verified = ReadTiff(path);
        Check(verified.Format == PixelFormats.Rgb48 && Profile(verified) == expected.Icc,
            "the recovered export retains all 16-bit samples and the unchanged recipe ICC");
        File.WriteAllText(Path.Combine(folder, "published-native-export-restart.json"), JsonSerializer.Serialize(new
        {
            OriginalJob = expected.Job, RecoveredPath = path, FileUnchanged = true, NoNewJob = true, expected.Sha256,
            expected.Icc, expected.Width, expected.Height, expected.FilmDelta, checkedWithVariant = other, counterEvidence,
        }));
        File.WriteAllText(Path.Combine(folder, "restart.passed"), $"PASS {checks} native single-photo publication recovery checks");

        async Task<object> VerifyNumberedRecovery()
        {
            var onReopen = Counter();
            var proof = Prop(pending, "Publication")!;
            var intent = Prop(proof, "Counter") ?? throw new InvalidDataException("The numbered receipt lost its counter intent.");
            var recipe = ReadSelectedRecipeForTest(bridge, out var notifications);
            var filename = recipe.GetType().GetProperty("DestinationFilename", Flags)!;
            var original = filename.GetValue(recipe);
            var saveCalled = false;
            var prompts = 0;
            Task<bool> Recover(Func<string, bool> confirm) => ((Task<bool>)Call(spatial, "RecoverInterruptedExportAsync",
                (Func<SaveFileDialog, Window?, string?>)((_, _) => { saveCalled = true; return null; }),
                (Func<string, bool>)(message => { prompts++; return confirm(message); }))!).WaitAsync(TimeSpan.FromSeconds(20));
            notifications.SetValue(recipe, true);
            try
            {
                if (stopAfterCounter)
                {
                    Check(File.Exists(Path.Combine(folder, "counter.passed")) && expected.ProcessId != Environment.ProcessId
                        && File.ReadAllText(Path.Combine(folder, "counter.pid")) != Environment.ProcessId.ToString(),
                        "the recovery control is running in a third Capture One process");
                    filename.SetValue(recipe, nameTemplate);
                    Check(await Recover(message => message.Contains($"from {onReopen.Value} to {nextNumber}", StringComparison.Ordinal))
                        && Counter() == (Math.Max(nextNumber, onReopen.Value), onReopen.Step)
                        && prompts == (onReopen.Value < nextNumber ? 1 : 0) && !saveCalled,
                        "recovery keeps an advanced counter or confirms the exact lost range without rendering again");
                    return new { onReopen.Value, onReopen.Step, Final = Counter().Value, Prompts = prompts };
                }
                filename.SetValue(recipe, "Changed recipe");
                nativeCounter.SetValue(document, 7);
                nativeIncrement.SetValue(document, 2);
                Check(!await Recover(_ => true) && prompts == 0 && Counter() == (7, 2) && Equals(Latest(), pending),
                    "changing the original native numbering template blocks confirmation before any counter update");
                filename.SetValue(recipe, nameTemplate);
                nativeCounter.SetValue(document, 57);
                Check(Call(spatial, "ReconcileSingleCounter", intent, (Func<string, bool>)(_ => throw new InvalidOperationException(
                    "The existing higher counter needs no confirmation.")), CancellationToken.None) is true && Counter() == (57, 2),
                    "a previously advanced counter stays ahead without a second increment");
                nativeCounter.SetValue(document, 7);
                string? offered = null;
                Check(!await Recover(message => { offered = message; return false; }) && Counter() == (7, 2)
                    && Equals(Latest(), pending) && offered?.Contains("from 7 to 44", StringComparison.Ordinal) == true
                    && offered.Contains("increment of 2", StringComparison.Ordinal),
                    "declining the disclosed forward update preserves the file, receipt and current Output Counter");
                Check(!await Recover(_ => { nativeIncrement.SetValue(document, 5); return true; }) && Counter() == (7, 5)
                    && Equals(Latest(), pending), "a step change during confirmation invalidates the stale approval");
                Check(await Recover(message => message.Contains("from 7 to 44", StringComparison.Ordinal)
                    && message.Contains("increment of 5", StringComparison.Ordinal)) && Counter() == (nextNumber, 5)
                    && prompts == 3 && !saveCalled,
                    "explicit approval advances only to the reserved number and keeps the live step without another Save");
                return new { onReopen.Value, onReopen.Step, Until = nextNumber, FinalIncrement = Counter().Step, Prompts = prompts };
            }
            finally
            {
                try { filename.SetValue(recipe, original); }
                finally { notifications.SetValue(recipe, false); }
            }
        }

        async Task CheckOutput()
        {
            action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, action));
            Check(Prop(activity, "Active") is not null, "the native tool started checking the approved output");
            var start = Stopwatch.GetTimestamp();
            while (Prop(activity, "Active") is not null && Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(15))
                await Task.Delay(20);
            Check(Prop(activity, "Active") is null, "the output check returned control to the host");
        }
    }

    private static async Task TestNativeExportInterruption(object panel, object spatial, string stage)
    {
        var phase = File.ReadAllText(Path.Combine(folder, "phase.txt"));
        var evidence = Path.Combine(folder, "export-interruption.json");
        var target = Path.Combine(folder, "interrupted-export.tif");
        var unrelatedStage = Path.Combine(folder, ".spektra-unrelated.tmp");
        const string unrelatedText = "Unrelated disposable file";
        var jobs = Field(spatial, "exportJobs")!;
        var exposure = Field(panel, "exposure")!;
        var exposureValue = exposure.GetType().GetProperty("Value", Flags)!;
        var strength = Field(panel, "strength")!;
        var strengthValue = strength.GetType().GetProperty("Value", Flags)!;
        object? Read() => Call(jobs, "ReadLatest");
        string Digest(string path)
        {
            using var bytes = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(bytes));
        }
        Task<bool> Save(string path) => (Task<bool>)Call(spatial, "ExportWithDestinationAsync", false, null,
            (Func<SaveFileDialog, Window?, string?>)((_, _) => path))!;
        Task<bool> Retry(Func<SaveFileDialog, Window?, string?> choose) =>
            (Task<bool>)Call(spatial, "RetryInterruptedExportAsync", choose)!;
        void RecordModelFingerprint()
        {
            var host = panel.GetType().Assembly.GetType("HostProfile", true)!;
            var selection = host.GetMethod("ReadSelection", Flags)!.Invoke(null, new[] { Field(spatial, "window") })!;
            var settings = Prop(Prop(selection, "Variant")!, "Settings")!;
            var model = (string)Prop(settings, "ModelCoreRepresentation")!;
            // This fixture records identity without retaining the model values.
            var fields = model.Split('\n')
                .Select(line => (Line: line, Match: System.Text.RegularExpressions.Regex.Match(line, "^\\s*\"([A-Za-z0-9_]+)\"\\s*:")))
                .Where(field => field.Match.Success)
                .GroupBy(field => field.Match.Groups[1].Value, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => Convert.ToHexString(SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(string.Join("\n", group.Select(field => field.Line))))));
            File.WriteAllText(Path.Combine(folder, phase + "-retry-model-fields.json"), JsonSerializer.Serialize(fields));
        }
        var variant = (Guid)Prop(panel, "DisplayedVariant")!;
        if (phase == "first")
        {
            Check(!File.Exists(evidence) && !File.Exists(target), "the hard-interruption test is using a new private output");
            if (stage == "Encoding") File.WriteAllText(unrelatedStage, unrelatedText);
            ((CheckBox)Field(panel, "enableSpektraFilm")!).IsChecked = true;
            strengthValue.SetValue(strength, 0d);
            Check(await Save(target).WaitAsync(TimeSpan.FromSeconds(45)), "a full native high-depth reference is committed before interruption");
            var previous = Digest(target);
            var previousJob = Prop(Read()!, "JobId");
            strengthValue.SetValue(strength, 100d);
            exposureValue.SetValue(exposure, 1.37);
            var savedExposure = (double)exposureValue.GetValue(exposure)!;
            var writing = Save(target);
            var start = Stopwatch.GetTimestamp();
            while (!writing.IsCompleted && Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(35))
            {
                if (Read() is { } current && Prop(current, "JobId") is Guid jobId && !Equals(jobId, previousJob)
                    && Equals(Prop(current, "Destination"), target) && Prop(current, "Stage")?.ToString() == stage)
                {
                    // While the encoder holds the staging handle exclusively,
                    // external file metadata can lag behind confirmed writes.
                    var active = Field(spatial, "exportWork");
                    var stagedBytes = stage == "Encoding" && active is not null
                        ? (long)Prop(active, "EncoderBytesWritten")! : 0;
                    if (stage != "Encoding" || stagedBytes >= 1024 * 1024)
                    {
                        using var process = Process.GetCurrentProcess();
                        File.WriteAllText(evidence, JsonSerializer.Serialize(new InterruptedExport(jobId, variant, stage, previous,
                            savedExposure, stagedBytes, process.Id)));
                        Check(!writing.IsCompleted, "the approved export is still in progress when the disposable process is stopped");
                        Check(Prop(current, "Retry") is { } descriptor && Prop(descriptor, "Valid") is true,
                            "the original, native model and delivery digests are durable before the process stops");
                        RecordModelFingerprint();
                        var marker = Path.Combine(folder, "validated-interruption");
                        File.WriteAllText(marker, $"PASS {checks} checks before abrupt stop during {stage}");
                        File.Move(marker, Path.Combine(folder, "first.passed"));
                        process.Kill();
                        return;
                    }
                }
                await Task.WhenAny(writing, Task.Delay(10));
            }
            throw new TimeoutException($"Did not observe an active export in {stage}.");
        }

        var interrupted = JsonSerializer.Deserialize<InterruptedExport>(File.ReadAllText(evidence))
            ?? throw new InvalidDataException("The interrupted export receipt was not recorded.");
        var last = Read()!;
        var status = (TextBlock)Field(spatial, "exportStatus")!;
        Check(interrupted.Stage == stage && interrupted.InterruptedProcess != Environment.ProcessId
            && interrupted.InterruptedProcess.ToString() == File.ReadAllText(Path.Combine(folder, "first.pid")),
            "the recovery check is running in a new process after its own fixture stopped");
        Check(Equals(Prop(last, "JobId"), interrupted.Job) && Equals(Prop(last, "VariantId"), variant)
            && variant == interrupted.Variant && Equals(Prop(last, "Destination"), target)
            && Prop(last, "Stage")?.ToString() == stage && Prop(last, "Finished") is false,
            "restart retains the exact approved destination and unfinished export stage");
        Check(status.Text.Contains("Unfinished Spektrafilm export", StringComparison.Ordinal)
            && Field(spatial, "exportWork") is null && Digest(target) == interrupted.PreviousSha256,
            "restart reports the interrupted job and leaves the previously committed file intact");
        Check(((CheckBox)Field(panel, "enableSpektraFilm")!).IsChecked == true
            && Equals(exposureValue.GetValue(exposure), interrupted.Exposure) && Equals(strengthValue.GetValue(strength), 100d),
            "abrupt export interruption preserves the acknowledged variant look and master switch");

        var ownedStages = Directory.EnumerateFiles(folder, ".spektra-*.tmp")
            .Where(path => !string.Equals(path, unrelatedStage, StringComparison.OrdinalIgnoreCase)).ToArray();
        var orphanBytes = ownedStages.Select(path => new FileInfo(path).Length).DefaultIfEmpty().Max();
        if (stage == "Encoding")
            Check(interrupted.StagedBytes >= 1024 * 1024 && ownedStages.Length == 0
                && File.ReadAllText(unrelatedStage) == unrelatedText,
                "Windows released only the active Spektrafilm staging file after the process stopped mid-encoding");
        var retry = Path.Combine(folder, "explicit-retry.tif");
        var retryButton = (Button)Field(spatial, "retryExport")!;
        Check(retryButton.Visibility == Visibility.Visible && retryButton.IsEnabled,
            "the restarted tool offers a verified retry for the interrupted job");
        exposureValue.SetValue(exposure, interrupted.Exposure + .21);
        var offeredWhileChanged = false;
        Check(!await Retry((_, _) => { offeredWhileChanged = true; return retry; }).WaitAsync(TimeSpan.FromSeconds(45))
            && !offeredWhileChanged && !File.Exists(retry) && Equals(Prop(Read()!, "JobId"), interrupted.Job),
            "a changed look refuses the retry before opening Save or accepting another output");
        exposureValue.SetValue(exposure, interrupted.Exposure);
        RecordModelFingerprint();
        var offered = false;
        string SelectedDestination(SaveFileDialog picker)
        {
            Check(StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(picker.InitialDirectory), Path.GetDirectoryName(target))
                && picker.FileName == Path.GetFileName(target) && picker.DefaultExt.TrimStart('.') == "tif"
                && picker.FilterIndex == 1 && !picker.Filter.Contains("PNG", StringComparison.Ordinal) && picker.OverwritePrompt,
                "the retry suggests the approved path and keeps overwrite confirmation");
            offered = true;
            return retry;
        }
        Check(!await Retry((picker, _) => { SelectedDestination(picker); return null; }).WaitAsync(TimeSpan.FromSeconds(45))
            && offered && !File.Exists(retry) && Equals(Prop(Read()!, "JobId"), interrupted.Job),
            "canceling Save leaves the original interrupted receipt available");
        offered = false;
        Check(await Retry((picker, _) => SelectedDestination(picker)).WaitAsync(TimeSpan.FromSeconds(45)) && offered,
            "a verified explicit retry succeeds after the acknowledged look is restored");
        var completed = Read()!;
        Check(Prop(completed, "Stage")?.ToString() == "Completed" && !Equals(Prop(completed, "JobId"), interrupted.Job)
            && Equals(Prop(completed, "RetryOf"), interrupted.Job) && Equals(Prop(completed, "Destination"), retry)
            && Digest(target) == interrupted.PreviousSha256,
            "the retry accepted a distinct immutable destination and retained the previous output bytes");
        var retryDigest = Digest(retry);
        using var file = File.OpenRead(retry);
        var frame = BitmapDecoder.Create(file, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
            BitmapCacheOption.OnDemand).Frames[0];
        Check(frame.Format == PixelFormats.Rgb48 && frame.PixelWidth == 6000 && frame.PixelHeight == 4000
            && frame.ColorContexts is { Count: 1 } && retryDigest != interrupted.PreviousSha256,
            "the explicit retry reopens as a new 24 MP RGB48 film result with an embedded profile");
        File.WriteAllText(Path.Combine(folder, "export-interruption-restart.json"),
            JsonSerializer.Serialize(new { interrupted, orphanBytes, retryDigest }));
        File.WriteAllText(Path.Combine(folder, "restart.passed"), $"PASS {checks} hard interruption recovery checks for {stage}");
    }
}
