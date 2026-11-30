using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static partial class Program
{
    private static void TestExportRecoveryInputs()
    {
        var scratch = Directory.CreateTempSubdirectory("Spektrafilm-export-inputs-");
        try
        {
            string[] assets = ["renderer", "shader"];
            var paths = assets.Select(name => Path.Combine(scratch.FullName, name)).ToArray();
            File.WriteAllBytes(paths[0], [1, 2]);
            File.WriteAllBytes(paths[1], [3, 4, 5]);
            var expected = paths.SelectMany(path => System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))).ToArray();
            using (var held = ExportRuntimeFingerprint.CaptureAsync(scratch.FullName, assets, default).GetAwaiter().GetResult())
            {
                Check(held.BytesHashed == 5 && held.Digests.Span.SequenceEqual(expected), "recovery preserves the approved ordered file hashes");
                foreach (var path in paths)
                {
                    bool denied = false;
                    try { using var writer = File.OpenWrite(path); }
                    catch (IOException) { denied = true; }
                    Check(denied, "a writer cannot replace an asset between approval and rendering");
                }
                held.VerifyPaths(scratch.FullName, default);
            }
            File.WriteAllBytes(paths[1], [6, 7, 8]);
            using var next = ExportRuntimeFingerprint.CaptureAsync(scratch.FullName, assets, default).GetAwaiter().GetResult();
            Check(!next.Digests.Span.SequenceEqual(expected), "a later resume sees an independently changed shader");
            var original = new ExportRetryDescriptor(true, "model", "raw", "delivery");
            Check(original.Mismatch(original with { }) is null && original.Mismatch(null)!.Contains("could not verify"),
                "a matching job and unavailable inputs are distinct");
            var nativeOnly = original.Mismatch(original with { NativeModel = "other" })!;
            Check(nativeOnly.Contains("source settings") && !nativeOnly.Contains("Recipe"), "source drift names only Capture One settings");
            Check(original.Mismatch(original with { Delivery = "other" }) == original.Mismatch(original with { FollowRecipe = false }),
                "recipe mode and delivery settings both identify a delivery mismatch");
            var combined = original.Mismatch(original with { Original = "other", NativeModel = "other", Delivery = "other" })!;
            Check(combined.Contains("original image") && combined.Contains("source settings") && combined.Contains("Export Recipe"),
                "simultaneous changes report all three independent causes");
            TestSharedExportRecovery(scratch.FullName);
            TestCounterRecoveryAcrossProcesses(scratch.FullName);
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static void HoldExportCounter(string directory)
    {
        var journal = new ExportJobJournal(directory, _ => { });
        journal.CompletePublished(journal.ReadLatest()!, default, counter =>
        {
            // Stand in for the host having persisted its Output Counter before
            // the journal can mark the checked image complete.
            var staged = Path.Combine(directory, "counter.pending");
            File.WriteAllText(staged, counter.Next.ToString(CultureInfo.InvariantCulture));
            File.Move(staged, Path.Combine(directory, "counter"));
            Thread.Sleep(TimeSpan.FromSeconds(25));
            throw new TimeoutException("The fixture did not interrupt counter recovery.");
        });
    }

    private static void TestCounterRecoveryAcrossProcesses(string folder)
    {
        var directory = Directory.CreateDirectory(Path.Combine(folder, "counter-recovery")).FullName;
        var path = Path.Combine(directory, "Film 041.tif");
        var bytes = new byte[] { 14, 18, 25 };
        File.WriteAllBytes(path, bytes);
        var journal = new ExportJobJournal(directory, _ => { });
        var receipt = journal.Report(journal.Accept(Guid.NewGuid(), path), ExportStage.Encoding, 1, 1);
        using (var file = File.OpenRead(path))
            receipt = journal.RecordPublication(receipt, ExportPublication.Read(file, default, identifyFile: true)
                with { Counter = new(Guid.NewGuid(), 41, 3, "Test recipe", "Film [3 Digit Counter]") });
        var counterPath = Path.Combine(directory, "counter");
        using (var child = StartStorageFixture("--hold-export-counter", directory))
        {
            try
            {
                Check(SpinWait.SpinUntil(() => child.HasExited || File.Exists(counterPath), TimeSpan.FromSeconds(12))
                    && !child.HasExited && File.ReadAllText(counterPath) == "44", "the child owns the job after persisting the counter advance");
                bool refused = false;
                try { journal.CompletePublished(receipt, default, _ => throw new InvalidOperationException("Duplicate counter confirmation")); }
                catch (IOException) { refused = true; }
                Check(refused && journal.ReadLatest() == receipt, "a concurrent process cannot prompt for or complete the same numbered export");
            }
            finally
            {
                if (!child.HasExited) child.Kill();
                Check(child.WaitForExit(10000), "the exact fixture process stops before its receipt commits");
            }
        }
        var reopened = new ExportJobJournal(directory, _ => { });
        var completed = reopened.CompletePublished(reopened.ReadLatest()!, default,
            counter => int.Parse(File.ReadAllText(counterPath), CultureInfo.InvariantCulture) >= counter.Next);
        Check(completed is { Stage: ExportStage.Completed } && completed.JobId == receipt.JobId
            && reopened.ReadLatest() == completed && File.ReadAllText(counterPath) == "44" && File.ReadAllBytes(path).SequenceEqual(bytes),
            "the surviving process completes the original receipt, retaining the saved output and advanced counter");
    }

    private static void TestSharedExportRecovery(string folder)
    {
        var directory = Path.Combine(folder, "shared-journal");
        var docked = new ExportJobJournal(directory, _ => { });
        var floating = new ExportJobJournal(directory, _ => { });
        var activity = new ExportActivity();
        ExportRecovery? first = null, second = null;
        activity.Changed += () => first = activity.ReadIdleRecovery(docked);
        activity.Changed += () => second = activity.ReadIdleRecovery(floating);

        var variant = Guid.NewGuid();
        var destination = Path.Combine(folder, "published.bin");
        var receipt = docked.Accept(variant, destination);
        var digest = new string('A', 64);
        var retry = new ExportRetryDescriptor(true, digest, digest, digest);
        receipt = docked.RecordRetry(receipt, retry);
        activity.Report(null, "Review interrupted export");
        Check(first?.Single?.JobId == receipt.JobId && second?.Single?.JobId == receipt.JobId,
            "both idle views see the same interrupted single export");
        using (var work = new ExportOperation(variant))
        {
            activity.Begin(work);
            receipt = docked.Report(receipt, ExportStage.Encoding, 1, 1);
            File.WriteAllBytes(destination, [10, 20, 30]);
            using (var bytes = File.OpenRead(destination))
                receipt = docked.RecordPublication(receipt, ExportPublication.Read(bytes, default));
            Check(first is null && second is null, "active export hides recovery in both views");
            Check(docked.CompletePublished(receipt, default)?.Stage == ExportStage.Completed, "publication reconciles against the actual saved bytes");
            activity.End(work);
            Check(first is { Single: null, Latest.Stage: ExportStage.Completed } && second is { Single: null, Latest.Stage: ExportStage.Completed },
                "both views drop the stale single-export action when publication is reconciled");
        }

        var entry = new ExportBatchEntry(Guid.NewGuid(), Guid.NewGuid(), variant, Path.Combine(folder, "original.raw"),
            Path.Combine(folder, "queued.tif"), retry);
        var plan = ExportBatchPlan.Create(folder, [entry]);
        activity.BeginBatch(default);
        docked.SaveBatch(plan);
        var queued = docked.BeginBatchItem(plan, entry);
        Check(first is null && second is null, "recovery stays hidden during batch preparation and between images");
        activity.EndBatch("Interrupted batch");
        Check(first?.Batch?.Id == plan.Id && second?.Batch?.Id == plan.Id && second.Single is null && second.Latest?.JobId == queued.JobId,
            "both views recover the batch and neither offers its latest entry as a single export");
        var replacement = ExportBatchPlan.Create(folder, [entry with { JobId = Guid.NewGuid() }]);
        floating.SaveBatch(replacement);
        Check(!docked.DiscardPendingBatch(plan.Id) && docked.ReadPendingBatch()?.Id == replacement.Id,
            "an old discard confirmation preserves a newer pending batch");
        Check(floating.DiscardPendingBatch(replacement.Id), "the current batch can be discarded from the floating view");
        activity.Report(null, "Interrupted batch discarded");
        Check(first is { Batch: null, Single: null } && second is { Batch: null, Single: null } &&
            activity.ReadIdleRecovery(new ExportJobJournal(directory, _ => { })) is { Batch: null, Single: null },
            "idle discard clears both views and a newly attached view sees the durable result");
    }

    private const int InterruptedStageBytes = 1024 * 1024;
    private const string PublicationNote = "The recipe requested PNG. Saved 16-bit TIFF.";

    private static void TestCrashOwnedExportStage(string folder)
    {
        var directory = Directory.CreateDirectory(Path.Combine(folder, "storage-crash-" + Guid.NewGuid().ToString("N"))).FullName;
        var original = Path.Combine(directory, "original.raw");
        var destination = Path.Combine(directory, "existing.tif");
        var unrelated = Path.Combine(directory, ".spektra-unrelated.tmp");
        File.WriteAllText(original, "source");
        File.WriteAllText(destination, "previous");
        File.WriteAllText(unrelated, "unrelated");

        using var child = StartStorageFixture("--hold-guarded-export-stage", directory);
        try
        {
            var ready = Path.Combine(directory, "ready");
            Check(SpinWait.SpinUntil(() => child.HasExited || File.Exists(ready), TimeSpan.FromSeconds(15))
                && !child.HasExited && File.Exists(ready), "a separate process reached the protected export writer");
            var files = Directory.EnumerateFiles(directory, ".spektra-*.tmp").ToArray();
            Check(files.Length == 2 && files.Contains(unrelated)
                && File.ReadAllText(ready) == InterruptedStageBytes.ToString(CultureInfo.InvariantCulture),
                "the child is holding a populated protected output stage");
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            Check(child.WaitForExit(10000), "the exact export staging process stopped");
        }
        Check(Directory.EnumerateFiles(directory, ".spektra-*.tmp").SequenceEqual(new[] { unrelated }),
            "process termination removes the owned stage and preserves the unrelated temporary file");
        Check(File.ReadAllText(original) == "source" && File.ReadAllText(destination) == "previous"
            && File.ReadAllText(unrelated) == "unrelated", "process termination preserves the original, previous output and unrelated bytes");
    }

    private static void HoldGuardedExportStage(string directory)
    {
        var approved = OutputPathGuard.Approve(Path.Combine(directory, "existing.tif"), Path.Combine(directory, "original.raw"));
        approved.Write(stream =>
        {
            stream.Write(new byte[InterruptedStageBytes]);
            ((FileStream)stream).Flush(flushToDisk: true);
            var marker = Path.Combine(directory, "ready.pending");
            File.WriteAllText(marker, stream.Length.ToString(CultureInfo.InvariantCulture));
            File.Move(marker, Path.Combine(directory, "ready"));
            Thread.Sleep(TimeSpan.FromSeconds(25));
            throw new TimeoutException("The test did not stop the staging process.");
        }, CancellationToken.None);
    }

    private static void TestInterruptedPublication(string folder)
    {
        foreach (var point in new[] { "before", "after" })
        {
            var directory = Directory.CreateDirectory(Path.Combine(folder, $"publication-{point}-{Guid.NewGuid():N}")).FullName;
            var original = Path.Combine(directory, "original.raw");
            var destination = Path.Combine(directory, "existing.tif");
            var unrelated = Path.Combine(directory, ".spektra-unrelated.tmp");
            File.WriteAllText(original, "source");
            SpektraExport.Save(destination, PublicationImage(), CancellationToken.None);
            var formerBytes = File.ReadAllBytes(destination);
            OutputPathGuard.FileIdentity formerIdentity;
            using (var old = File.OpenRead(destination)) formerIdentity = OutputPathGuard.ReadIdentity(old);
            File.WriteAllText(unrelated, "unrelated");
            var journal = new ExportJobJournal(Path.Combine(directory, "journal"), _ => { });
            using var child = StartStorageFixture("--hold-verified-export", directory, point);
            ExportReceipt? receipt = null;
            try
            {
                var ready = Path.Combine(directory, "verified.ready");
                Check(SpinWait.SpinUntil(() => child.HasExited || File.Exists(ready), TimeSpan.FromSeconds(15))
                    && !child.HasExited && File.Exists(ready), $"a separate process reached the boundary {point} atomic publication");
                receipt = journal.ReadLatest();
                Check(receipt is { Stage: ExportStage.Encoding, Width: 32, Height: 24, Publication.Valid: true,
                        Publication.OutputIdentity: { } identity } && identity != formerIdentity
                    && receipt.Publication.StagingName is not null && receipt.Publication.DeliveryNote == PublicationNote,
                    "the encoding receipt identifies the staged file, temporary name and verified bytes");
            }
            finally
            {
                if (!child.HasExited) child.Kill();
                Check(child.WaitForExit(10000), "the owned publication fixture stopped");
            }
            Check(Directory.EnumerateFiles(directory, ".spektra-*.tmp").SequenceEqual(new[] { unrelated })
                && File.ReadAllText(original) == "source" && File.ReadAllText(unrelated) == "unrelated",
                "the hard stop leaves the original and unrelated file intact and clears owned staging");
            if (point == "before")
            {
                using var old = File.OpenRead(destination);
                Check(OutputPathGuard.ReadIdentity(old) == formerIdentity && File.ReadAllBytes(destination).SequenceEqual(formerBytes)
                    && receipt!.Publication!.Sha256 == Convert.ToHexString(SHA256.HashData(formerBytes))
                    && journal.CompletePublished(receipt, CancellationToken.None) is null && journal.ReadLatest() == receipt,
                    "a previously occupied file with the exact expected bytes cannot complete an unpublished single export");
                continue;
            }

            var published = File.ReadAllBytes(destination);
            Check(published.LongLength == receipt!.Publication!.Length
                && Convert.ToHexString(SHA256.HashData(published)) == receipt.Publication.Sha256,
                "the proof matches an independently read published 16-bit TIFF");
            var changed = (byte[])published.Clone();
            changed[^1] ^= 1;
            File.WriteAllBytes(destination, changed);
            Check(journal.CompletePublished(receipt, CancellationToken.None) is null && journal.ReadLatest() == receipt
                && File.ReadAllBytes(destination).SequenceEqual(changed), "an edited file with the same length is preserved and cannot complete the old job");
            File.WriteAllBytes(destination, published);
            using var stop = new CancellationTokenSource();
            stop.Cancel();
            var canceled = false;
            try { journal.CompletePublished(receipt, stop.Token); }
            catch (OperationCanceledException) { canceled = true; }
            Check(canceled && journal.ReadLatest() == receipt, "canceling verification keeps the Encoding receipt");

            var completed = journal.CompletePublished(receipt, CancellationToken.None);
            Check(completed is { Stage: ExportStage.Completed, Width: 32, Height: 24, Retry: null }
                && completed.Publication == (receipt.Publication! with { StagingName = null })
                && completed.JobId == receipt.JobId && completed.DeliveryNote == PublicationNote && completed == journal.ReadLatest()
                && completed.BatchId == receipt.BatchId && completed.BatchId is not null && journal.ReadPendingBatch() is null
                && File.ReadAllBytes(destination).SequenceEqual(published),
                "recovery closes the one-item batch under its original job ID and leaves the TIFF byte-exact");
        }
        TestNumberedPublication(folder);
        TestReleasedStageRecovery(folder);
    }

    private static void TestReleasedStageRecovery(string folder)
    {
        var directory = Directory.CreateDirectory(Path.Combine(folder, "released-export-stage")).FullName;
        var destination = Path.Combine(directory, "existing.tif");
        var original = Path.Combine(directory, "original.raw");
        var unrelated = Path.Combine(directory, $".spektra-{Guid.NewGuid():N}.tmp");
        File.WriteAllText(original, "source");
        SpektraExport.Save(destination, PublicationImage(), CancellationToken.None);
        var previous = File.ReadAllBytes(destination);
        File.WriteAllText(unrelated, "unrelated");
        var journal = new ExportJobJournal(Path.Combine(directory, "journal"), _ => { });
        using var child = StartStorageFixture("--hold-released-export-stage", directory);
        ExportReceipt? receipt = null;
        string? stage = null;
        try
        {
            var ready = Path.Combine(directory, "released.ready");
            Check(SpinWait.SpinUntil(() => child.HasExited || File.Exists(ready), TimeSpan.FromSeconds(15))
                && !child.HasExited && File.Exists(ready), "the real writer closed the stage after releasing its Windows delete disposition");
            receipt = journal.ReadLatest() ?? throw new InvalidDataException("The released stage has no export receipt.");
            var publication = receipt.Publication;
            Check(receipt is { Stage: ExportStage.Encoding, Width: 32, Height: 24 }
                && publication is { Valid: true, StagingName: not null, OutputIdentity: not null }
                && File.ReadAllText(ready) == publication.StagingName, "the actual encoder records the flushed stage before closing it");
            stage = Path.Combine(directory, publication!.StagingName!);
            using (var staged = File.OpenRead(stage))
                Check(publication.Matches(staged, CancellationToken.None)
                    && File.ReadAllBytes(destination).SequenceEqual(previous),
                    "the paused stage is independently readable and verified before any final rename");
            var busy = false;
            try { journal.CompletePublished(receipt, CancellationToken.None); }
            catch (IOException error) { busy = error.Message.Contains("publishing or verifying", StringComparison.Ordinal); }
            Check(busy && File.Exists(stage), "recovery leaves the verified stage alone while its publisher still owns the job");
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            Check(child.WaitForExit(10000), "the stopped job relinquishes its publication lease");
        }
        var before = File.ReadAllBytes(stage!);
        var savedObject = stage + ".held";
        File.Move(stage!, savedObject);
        File.WriteAllBytes(stage!, before);
        Check(journal.CompletePublished(receipt!, CancellationToken.None) is null && File.Exists(stage),
            "a byte-identical replacement at the recorded temporary name remains intact");
        File.Move(savedObject, stage!, overwrite: true);
        var linked = Path.Combine(directory, "stage-alias.tif");
        Check(CreateHardLink(linked, stage!, IntPtr.Zero), "the disposable volume provides an independent hardlink");
        Check(journal.CompletePublished(receipt!, CancellationToken.None) is null && File.Exists(stage) && File.Exists(linked),
            "recovery preserves staged files with an additional name");
        File.Delete(linked);
        var modified = (byte[])before.Clone();
        modified[^1] ^= 1;
        File.WriteAllBytes(stage!, modified);
        Check(journal.CompletePublished(receipt!, CancellationToken.None) is null && File.Exists(stage),
            "a changed stage with the expected identity is preserved");
        File.WriteAllBytes(stage!, before);
        Check(journal.CompletePublished(receipt!, CancellationToken.None) is null && !File.Exists(stage)
            && journal.ReadLatest() == receipt && File.ReadAllBytes(destination).SequenceEqual(previous)
            && File.ReadAllText(original) == "source" && File.ReadAllText(unrelated) == "unrelated",
            "recovery retires only the exact abandoned stage and keeps the destination and unfinished receipt");
        Check(!(receipt!.Publication! with { StagingName = "../existing.tif" }).Valid,
            "a stored stage locator cannot name a path outside the destination folder");
    }

    private static void HoldReleasedExportStage(string directory)
    {
        var destination = Path.Combine(directory, "existing.tif");
        var approved = OutputPathGuard.Approve(destination, Path.Combine(directory, "original.raw"));
        var journal = new ExportJobJournal(Path.Combine(directory, "journal"), _ => { });
        var receipt = journal.Report(journal.Accept(Guid.NewGuid(), destination), ExportStage.Encoding, width: 32, height: 24);
        PanelFiles.AfterReleasedStageClosed = (stage, target) =>
        {
            if (Path.GetFileName(target) != "existing.tif") return;
            var marker = Path.Combine(directory, "released.pending");
            File.WriteAllText(marker, Path.GetFileName(stage));
            File.Move(marker, Path.Combine(directory, "released.ready"));
            Thread.Sleep(TimeSpan.FromSeconds(25));
            throw new TimeoutException("The test did not stop the stage fixture.");
        };
        try
        {
            ExportJobJournal.WithPublicationLease(receipt.JobId, () =>
                SpektraExport.SaveApproved(approved, PublicationImage(), CancellationToken.None,
                    verified: publication => journal.RecordPublication(receipt, publication),
                    identifyPublication: true));
        }
        finally { PanelFiles.AfterReleasedStageClosed = null; }
    }

    private static void TestNumberedPublication(string folder)
    {
        var directory = Directory.CreateDirectory(Path.Combine(folder, "numbered-publication-" + Guid.NewGuid().ToString("N"))).FullName;
        var path = Path.Combine(directory, "Film 041.tif");
        var original = new byte[] { 5, 6, 7, 8 };
        File.WriteAllBytes(path, original);
        var journalPath = Path.Combine(directory, "jobs");
        var journal = new ExportJobJournal(journalPath, _ => { });
        var receipt = journal.Report(journal.Accept(Guid.NewGuid(), path), ExportStage.Encoding, width: 32, height: 24);
        var counter = new ExportSingleCounter(Guid.NewGuid(), 41, 3, "User recipe", "Film [3 Digit Counter]");
        ExportPublication proof;
        using (var file = File.OpenRead(path)) proof = ExportPublication.Read(file, CancellationToken.None, identifyFile: true) with { Counter = counter };
        Check(counter.Valid && counter.Next == 44 && !(counter with { First = int.MaxValue }).Valid
            && !(counter with { Document = Guid.Empty }).Valid, "numbered publication bounds its document and forward range");

        using (File.Open(Directory.GetFiles(journalPath, "*.json").Single(), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var refused = false;
            try { journal.RecordPublication(receipt, proof); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { refused = true; }
            Check(refused && journal.ReadLatest() == receipt && File.ReadAllBytes(path).SequenceEqual(original),
                "a numbered publication fails before replacement when its proof cannot be saved");
        }
        var saved = journal.RecordPublication(receipt, proof);
        var reopened = new ExportJobJournal(journalPath, _ => { });
        Check(reopened.ReadLatest() == saved, "the exact numbered publication intent survives a new journal instance");
        var moved = Path.Combine(directory, "published-original.tif");
        File.Move(path, moved);
        File.WriteAllBytes(path, original);
        Check(reopened.CompletePublished(saved, CancellationToken.None, _ => throw new InvalidOperationException(
            "A byte-identical replacement must never advance the native counter.")) is null && reopened.ReadLatest() == saved
            && File.ReadAllBytes(path).SequenceEqual(original),
            "a different file with identical TIFF bytes cannot finish a numbered export or change its native counter");
        File.Delete(path);
        File.Move(moved, path);
        var canCompleteWithoutOwner = true;
        try { reopened.CompletePublished(saved, CancellationToken.None); }
        catch (InvalidOperationException) { canCompleteWithoutOwner = false; }
        Check(!canCompleteWithoutOwner && reopened.ReadLatest() == saved,
            "a numbered publication cannot complete without its native catalog callback");
        File.WriteAllBytes(path, new byte[] { 5, 6, 7, 9 });
        Check(reopened.CompletePublished(saved, CancellationToken.None, _ => throw new InvalidOperationException(
            "A changed output must never reach the counter callback.")) is null && reopened.ReadLatest() == saved,
            "a same-length output change is rejected before any native counter work");
        File.WriteAllBytes(path, original);
        var declined = false;
        try { reopened.CompletePublished(saved, CancellationToken.None, _ => false); }
        catch (OperationCanceledException) { declined = true; }
        Check(declined && reopened.ReadLatest() == saved, "declining counter confirmation preserves the unfinished receipt");
        var completed = reopened.CompletePublished(saved, CancellationToken.None, plan =>
        {
            var fileProtected = false;
            try { using var writer = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.Read); }
            catch (IOException) { fileProtected = true; }
            Check(plan == counter && fileProtected, "the complete verified file remains read-locked while its counter is reconciled");
            return true;
        });
        Check(completed is { Stage: ExportStage.Completed, Publication: null } && completed.JobId == saved.JobId
            && reopened.ReadLatest() == completed && File.ReadAllBytes(path).SequenceEqual(original),
            "a confirmed counter finishes the original publication without writing its numbered output");
    }

    private static void HoldVerifiedExport(string directory, string point)
    {
        var destination = Path.Combine(directory, "existing.tif");
        var approved = OutputPathGuard.Approve(destination, Path.Combine(directory, "original.raw"));
        var journal = new ExportJobJournal(Path.Combine(directory, "journal"), _ => { });
        ExportReceipt accepted;
        if (point == "after")
        {
            var entry = new ExportBatchEntry(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                Path.Combine(directory, "original.raw"), destination, null);
            var plan = ExportBatchPlan.Create(directory, new[] { entry });
            journal.SaveBatch(plan);
            accepted = journal.BeginBatchItem(plan, entry);
        }
        else
            accepted = journal.Accept(Guid.NewGuid(), destination);
        var receipt = journal.Report(accepted, ExportStage.Encoding, width: 32, height: 24);
        SpektraExport.SaveApproved(approved, PublicationImage(), CancellationToken.None, verified: proof =>
        {
            journal.RecordPublication(receipt, proof with { DeliveryNote = PublicationNote });
            if (point == "before") SignalWait();
        });
        SignalWait();

        void SignalWait()
        {
            File.WriteAllText(Path.Combine(directory, "verified.ready"), point);
            Thread.Sleep(TimeSpan.FromSeconds(25));
            throw new TimeoutException("The test did not stop the publication process.");
        }
    }

    private static BitmapSource PublicationImage()
    {
        var pixels = Enumerable.Range(0, 32 * 24 * 3).Select(i => (ushort)(i * 61)).ToArray();
        return BitmapSource.Create(32, 24, 96, 96, PixelFormats.Rgb48, null, pixels, 32 * 6);
    }

    private static Process StartStorageFixture(params string[] arguments)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start the export storage fixture.");
    }

    private static void TestInterruptedBatchApproval(string folder)
    {
        var directory = Directory.CreateDirectory(Path.Combine(folder, "batch-approval-" + Guid.NewGuid().ToString("N"))).FullName;
        var batchFolder = Path.Combine(directory, "batch");
        var original = Path.Combine(directory, "original.raw");
        File.WriteAllText(original, "original bytes");
        var entries = new[] { "first", "second" }.Select(name =>
            new ExportBatchEntry(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), original,
                Path.Combine(directory, name + ".tif"), new(true, new string('A', 64), new string('B', 64), new string('C', 64)))).ToArray();
        var plan = ExportBatchPlan.Create(directory, entries);
        var journal = new ExportJobJournal(directory, _ => { });
        journal.SaveBatch(plan with { Id = Guid.NewGuid(), Closed = true });
        var pending = Path.Combine(batchFolder, "pending.json");
        var previous = File.ReadAllBytes(pending);
        var unrelated = Path.Combine(batchFolder, ".spektra-unrelated.tmp");
        File.WriteAllText(unrelated, "unrelated bytes");
        File.WriteAllBytes(Path.Combine(directory, "approved-fixture.json"), JsonSerializer.SerializeToUtf8Bytes(plan));

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var canceled = false;
        try { journal.SaveBatch(plan, cancellation.Token); }
        catch (OperationCanceledException) { canceled = true; }
        Check(canceled && journal.ReadPendingBatch() is null && File.ReadAllBytes(pending).SequenceEqual(previous),
            "canceling batch approval preserves the preceding closed queue exactly");

        foreach (var point in new[] { "before", "after" })
        {
            var ready = Path.Combine(directory, point + ".ready");
            using var child = StartStorageFixture("--hold-batch-approval", directory, point);
            try
            {
                Check(SpinWait.SpinUntil(() => child.HasExited || File.Exists(ready), TimeSpan.FromSeconds(15))
                    && !child.HasExited && File.Exists(ready), $"the batch approval process reached {point} publication");
                if (point == "before")
                    Check(File.ReadAllBytes(pending).SequenceEqual(previous), "a flushed batch stage cannot replace the previous queue early");
            }
            finally
            {
                if (!child.HasExited) child.Kill();
                Check(child.WaitForExit(10000), "the batch approval process stopped");
            }
            var reopened = new ExportJobJournal(directory, _ => { });
            if (point == "before")
                Check(reopened.ReadPendingBatch() is null && File.ReadAllBytes(pending).SequenceEqual(previous),
                    "a stop before batch publication leaves no recoverable uncommitted queue");
            else
                Check(reopened.ReadPendingBatch() is { } saved && saved.Id == plan.Id && saved.Entries.SequenceEqual(entries)
                    && entries.All(entry => reopened.ReadBatchItem(saved, entry) is null),
                    "a stop immediately after approval recovers every exact destination and descriptor before the first job starts");
            Check(Directory.EnumerateFiles(batchFolder, ".spektra-*.tmp").SequenceEqual(new[] { unrelated })
                && File.ReadAllText(unrelated) == "unrelated bytes" && File.ReadAllText(original) == "original bytes"
                && entries.All(entry => !File.Exists(entry.Destination)),
                "batch approval touches neither original nor output and releases its own interrupted stage");
        }
    }

    private static void HoldBatchApproval(string directory, string point)
    {
        var path = Path.Combine(directory, "approved-fixture.json");
        var bytes = File.ReadAllBytes(path);
        if (point == "before")
        {
            // Hold the same crash-owned atomic writer as SaveBatch immediately before publication.
            PanelFiles.WriteAtomically(Path.Combine(directory, "batch", "pending.json"), stream => stream.Write(bytes),
                beforeCommit: SignalWait, discardOnProcessExit: true);
            return;
        }
        var journal = new ExportJobJournal(directory, _ => { });
        journal.SaveBatch(PanelFiles.DecodePreset<ExportBatchPlan>(bytes));
        SignalWait();

        void SignalWait()
        {
            File.WriteAllText(Path.Combine(directory, point + ".ready"), point);
            Thread.Sleep(TimeSpan.FromSeconds(25));
            throw new TimeoutException("The test did not stop batch approval.");
        }
    }

    private static void TestOrderedBatchOverwrite(string folder)
    {
        var root = Directory.CreateDirectory(Path.Combine(folder, "batch-overwrite")).FullName;
        var originalPath = Path.Combine(root, "source.raw");
        var destination = Path.Combine(root, "proof.tif");
        File.WriteAllText(originalPath, "untouched RAW");
        File.WriteAllText(destination, "prior export");
        var directory = OutputPathGuard.CaptureDirectory(root);
        var original = new OutputPathGuard.OriginalFile(originalPath);
        var stop = CancellationToken.None;
        OutputPathGuard.ApprovedDestination Approve() => original.ApproveInBatch(destination, root, directory);
        var approval = Approve().CaptureOverwrite();
        Check(approval.Prior is not null, "the approved batch captures the existing file stamp");
        ExpectRefused(() => Approve().CaptureOverwrite(new HashSet<OutputPathGuard.FileIdentity> { approval.Prior!.Identity }),
            "a batch must protect every selected original, including other variants' hardlink identities");
        var descriptor = new ExportRetryDescriptor(true, new string('A', 64), new string('B', 64), new string('C', 64));
        var first = new ExportBatchEntry(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), originalPath, destination, descriptor, Overwrite: approval);
        var last = first with { JobId = Guid.NewGuid(), VariantId = Guid.NewGuid() };
        var plan = ExportBatchPlan.Create(root, [first, last], directory);
        var journals = Path.Combine(root, "journal");
        var writer = new ExportJobJournal(journals, _ => { });
        writer.SaveBatch(plan);
        var reopened = new ExportJobJournal(journals, _ => { });
        Check(reopened.ReadPendingBatch() is { Version: 6 } saved && saved.Entries.SequenceEqual(plan.Entries),
            "the restarted journal retains both identical destinations and their initial approvals");
        ExpectRefused(() => reopened.ReadPreviousOutput(plan, last), "a later overwrite cannot pass an unfinished predecessor");
        foreach (var invalid in new[]
        {
            plan with { Version = 2 },
            plan with { Entries = [first, last with { Overwrite = null }] },
            plan with { Entries = [first, last with { Overwrite = approval with { Prior = null } }] },
            plan with { Entries = [first, last with { OriginalPath = destination }] },
        })
        {
            var refused = false;
            try { writer.SaveBatch(invalid); }
            catch (InvalidDataException) { refused = true; }
            Check(refused && reopened.ReadPendingBatch()?.Id == plan.Id, "invalid overwrite data cannot replace the approved queue");
        }
        Approve().VerifyOverwrite(approval, null, stop);
        var written = Publish(first, "first film output");
        var parked = Path.Combine(root, "approved.tif");
        File.Move(destination, parked);
        File.Copy(parked, destination);
        Check(reopened.CompletePublished(written, stop) is null,
            "publication recovery refuses identical bytes at a different file identity");
        File.Delete(destination);
        File.Move(parked, destination);
        var reconciled = reopened.CompletePublished(written, stop);
        Check(reconciled is { Stage: ExportStage.Completed } && reconciled.Publication == written.Publication
            && reopened.ReadPreviousOutput(plan, last) == written.Publication,
            "reconciling the committed output retains its identity and digest for the next variant");
        var priorOutput = reopened.ReadPreviousOutput(plan, last);
        File.WriteAllText(destination, "external change");
        ExpectRefused(() => Approve().VerifyOverwrite(approval, priorOutput, stop), "a changed predecessor was approved for overwrite");
        Check(File.ReadAllText(destination) == "external change", "the unrelated output remains untouched");
        File.WriteAllText(destination, "first film output");
        Approve().VerifyOverwrite(approval, priorOutput, stop);
        var final = Publish(last, "last film output");
        _ = reopened.CompletePublished(final, stop);
        Check(File.ReadAllText(destination) == "last film output" && File.ReadAllText(originalPath) == "untouched RAW"
            && reopened.ReadPendingBatch() is null, "the last variant publishes at the same path and the original is untouched");

        var existing = Approve().CaptureOverwrite();
        var savedSkip = first with { Overwrite = null, SkipExisting = true, Retry = null };
        var mixed = ExportBatchPlan.Create(root, [savedSkip, last with { Overwrite = existing }], directory);
        writer.SaveBatch(mixed);
        Check(reopened.ReadPendingBatch()?.Entries.SequenceEqual(mixed.Entries) == true,
            "an occupied output is safe to skip before a later explicitly approved overwrite of the same path");
        File.Delete(destination);
        var empty = Approve().CaptureOverwrite();
        var firstWriter = first with { Overwrite = empty };
        var admittedSkip = last with { Overwrite = empty, SkipApprovedEmpty = true };
        var sequential = ExportBatchPlan.Create(root, [firstWriter, admittedSkip], directory);
        writer.SaveBatch(sequential);
        Check(reopened.ReadPendingBatch()?.Entries.SequenceEqual(sequential.Entries) == true,
            "reopening retains Skip's empty-path approval beside its earlier writer");
        ExpectRefused(() => reopened.ReadPreviousOutput(sequential, admittedSkip), "Skip waits for its earlier queued writer");
        writer.Report(writer.BeginBatchItem(sequential, firstWriter), ExportStage.Failed);
        Check(reopened.ReadPreviousOutput(sequential, admittedSkip) is null && !Approve().AlreadyExists,
            "a failed earlier job leaves the pending Skip free to write to the approved empty filename");
        File.WriteAllText(destination, "someone else's export");
        ExpectRefused(() => Approve().VerifyOverwrite(empty, reopened.ReadPreviousOutput(sequential, admittedSkip), stop),
            "Skip's empty-path approval cannot replace an independent file");
        Check(File.ReadAllText(destination) == "someone else's export", "the independent output stays unchanged");

        ExportReceipt Publish(ExportBatchEntry entry, string content)
        {
            var receipt = writer.Report(writer.BeginBatchItem(plan, entry), ExportStage.Encoding, 2, 2);
            Approve().Write(stream =>
            {
                stream.Write(System.Text.Encoding.UTF8.GetBytes(content));
                receipt = writer.RecordPublication(receipt, ExportPublication.Read(stream, stop, identifyFile: true));
            });
            return receipt;
        }

        static void ExpectRefused(Action action, string requirement)
        {
            var refused = false;
            try { action(); }
            catch (IOException) { refused = true; }
            Check(refused, requirement);
        }
    }

    private static void TestExportStorageFailures(string folder)
    {
        var directory = Directory.CreateDirectory(Path.Combine(folder, "storage-failure-" + Guid.NewGuid().ToString("N")));
        // Changing the destination folder ACL must not update the original's NTFS change time.
        var original = Path.Combine(directory.FullName, "original.raw");
        directory = directory.CreateSubdirectory("delivery");
        var destination = Path.Combine(directory.FullName, "existing.tif");
        byte[] source = { 1, 7, 3 };
        byte[] previous = { 4, 2, 8 };
        File.WriteAllBytes(original, source);
        File.WriteAllBytes(destination, previous);
        var image = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Rgb48, null, new byte[24], 12);

        using var account = WindowsIdentity.GetCurrent();
        var restricted = directory.GetAccessControl(AccessControlSections.Access);
        var denyCreation = new FileSystemAccessRule(account.User!, FileSystemRights.CreateFiles, AccessControlType.Deny);
        restricted.AddAccessRule(denyCreation);
        directory.SetAccessControl(restricted);
        try
        {
            var destinationInRestrictedFolder = OutputPathGuard.Approve(destination, original);
            ExpectDenied(() => SpektraExport.SaveApproved(destinationInRestrictedFolder, image, CancellationToken.None),
                "a Windows directory ACL denies creation of export staging");
        }
        finally
        {
            restricted.RemoveAccessRuleSpecific(denyCreation);
            directory.SetAccessControl(restricted);
        }
        VerifyOutputs();

        File.SetAttributes(destination, FileAttributes.ReadOnly);
        try
        {
            var readOnlyDestination = OutputPathGuard.Approve(destination, original);
            ExpectDenied(() => SpektraExport.SaveApproved(readOnlyDestination, image, CancellationToken.None),
                "Windows refuses the final rename over a read-only destination");
        }
        finally { File.SetAttributes(destination, FileAttributes.Normal); }
        VerifyOutputs();

        var diskFull = new IOException("The test volume exhausted its available storage.", unchecked((int)0x80070070));
        var approved = OutputPathGuard.Approve(destination, original);
        try
        {
            approved.Write(stream =>
            {
                stream.Write(new byte[64 * 1024]);
                throw diskFull;
            });
            throw new InvalidOperationException("A truncated protected export was unexpectedly committed.");
        }
        catch (IOException error)
        {
            Check(ReferenceEquals(error, diskFull) && (error.HResult & 0xffff) == 112,
                "a disk-full write failure preserves the Windows error after staging has started");
        }
        VerifyOutputs();

        var cancellation = new OperationCanceledException("The original accepted job was canceled.");
        string? staging = null;
        try
        {
            PanelFiles.WriteAtomically(destination, stream => stream.WriteByte(6), beforeCommit: () =>
            {
                staging = Directory.EnumerateFiles(directory.FullName, ".spektra-*.tmp").Single();
                File.SetAttributes(staging, FileAttributes.ReadOnly);
                throw cancellation;
            });
            throw new InvalidOperationException("The protected output was unexpectedly committed.");
        }
        catch (OperationCanceledException error)
        {
            Check(ReferenceEquals(error, cancellation) && error.Data["StagingCleanupError"] is string,
                "denied temporary-file removal preserves the primary cancellation and records the cleanup error");
        }
        finally
        {
            if (staging is not null)
            {
                File.SetAttributes(staging, FileAttributes.Normal);
                File.Delete(staging);
            }
        }
        VerifyOutputs();

        void VerifyOutputs()
        {
            Check(File.ReadAllBytes(original).SequenceEqual(source) && File.ReadAllBytes(destination).SequenceEqual(previous),
                "the original and previously exported bytes survive the storage failure");
            Check(!Directory.EnumerateFiles(directory.FullName, ".spektra-*.tmp").Any(),
                "the disposable output folder has no staging residue");
        }

        static void ExpectDenied(Action write, string test)
        {
            try { write(); }
            catch (Exception error) when ((error is UnauthorizedAccessException or IOException) && (error.HResult & 0xffff) == 5)
            {
                Check(true, test);
                return;
            }
            throw new InvalidOperationException(test);
        }
    }
}
