using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

[JsonConverter(typeof(JsonStringEnumConverter<ExportStage>))]
internal enum ExportStage { Accepted, WaitingForViewer, DevelopingSource, RenderingFilm, Encoding, Completed, Canceled, Failed, Skipped }

internal sealed record ExportRetryDescriptor(bool FollowRecipe, string NativeModel, string Original, string Delivery)
{
    internal bool Valid => IsDigest(NativeModel) && IsDigest(Original) && IsDigest(Delivery);
    internal static bool IsDigest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    internal string? Mismatch(ExportRetryDescriptor? current)
    {
        if (current is null) return "Spektrafilm could not verify the inputs for this export.";
        if (this == current) return null;
        var reasons = new List<string>(3);
        if (Original != current.Original) reasons.Add("The original image contents changed.");
        if (NativeModel != current.NativeModel) reasons.Add("Capture One’s source settings no longer match the approved image.");
        if (Delivery != current.Delivery || FollowRecipe != current.FollowRecipe)
            reasons.Add("The film settings, renderer or Export Recipe changed.");
        return string.Join(" ", reasons);
    }
}

internal sealed record ExportSingleCounter(Guid Document, int First, int Increment, string Recipe, string Template)
{
    internal bool Valid => Document != Guid.Empty && First >= 0 && Increment > 0 && (long)First + Increment <= int.MaxValue
        && Recipe is { Length: > 0 and <= 4096 } && Template is { Length: > 0 and <= 4096 };

    internal int Next => checked(First + Increment);
}

internal sealed record ExportPublication(long Length, string Sha256, string? DeliveryNote = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExportSingleCounter? Counter = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OutputPathGuard.FileIdentity? OutputIdentity = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StagingName = null)
{
    internal bool Valid => Length > 0 && ExportRetryDescriptor.IsDigest(Sha256) && DeliveryNote is not { Length: > 2048 }
        && Counter is not { Valid: false } && (StagingName is null || OutputIdentity is not null
            && StagingName.Length == 45 && StagingName.StartsWith(".spektra-", StringComparison.Ordinal)
            && StagingName.EndsWith(".tmp", StringComparison.Ordinal)
            && Guid.TryParseExact(StagingName.AsSpan(9, 32), "N", out _));

    internal bool Matches(FileStream stream, CancellationToken stop) => stream.Length == Length
        && (OutputIdentity is null || OutputPathGuard.ReadIdentity(stream) == OutputIdentity)
        && StringComparer.OrdinalIgnoreCase.Equals(Read(stream, stop).Sha256, Sha256);

    internal static ExportPublication Read(Stream stream, CancellationToken stop, bool identifyFile = false, bool allowMissingIdentity = false)
    {
        var length = stream.Length;
        stream.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);
        try
        {
            long remaining = length;
            while (remaining > 0)
            {
                stop.ThrowIfCancellationRequested();
                var count = (int)Math.Min(remaining, buffer.Length);
                stream.ReadExactly(buffer.AsSpan(0, count));
                hash.AppendData(buffer.AsSpan(0, count));
                remaining -= count;
            }
            stop.ThrowIfCancellationRequested();
            OutputPathGuard.FileIdentity? identity = null;
            if (identifyFile)
            {
                try
                {
                    var file = OutputPathGuard.ReadIdentity((FileStream)stream);
                    if (file.Low == 0 && file.High == 0)
                        throw new IOException("The output filesystem did not return a usable file identity.");
                    identity = file;
                }
                catch (IOException) when (allowMissingIdentity) { }
            }
            return new ExportPublication(length, Convert.ToHexString(hash.GetHashAndReset()), OutputIdentity: identity);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}

internal sealed record ExportBatchRoot(string Folder, OutputPathGuard.DirectoryIdentity Identity);

internal sealed record ExportBatchEntry(Guid JobId, Guid ImageId, Guid VariantId, string OriginalPath, string Destination,
    ExportRetryDescriptor? Retry,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SkipExisting = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExportBatchRoot? RecipeRoot = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RecipeName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OutputPathGuard.OverwriteApproval? Overwrite = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SkipApprovedEmpty = false);

internal enum ExportCounterAction { Reject, Reserve, Keep }

internal sealed record ExportBatchCounter(int First, int Increment, string Recipe, string Template, bool Reserved = false)
{
    internal bool Valid(int count) => First >= 0 && Increment > 0 && count > 0
        && (long)First + (long)count * Increment <= int.MaxValue
        && Recipe is { Length: > 0 and <= 4096 } && Template is { Length: > 0 and <= 4096 };

    internal int At(int index) => checked(First + index * Increment);

    internal ExportCounterAction Action(int current, int step, int count, bool resuming,
        (int Value, int Increment)? approvedRecovery = null)
    {
        if (resuming)
        {
            if (current >= At(count)) return ExportCounterAction.Keep;
            return current >= 0 && step > 0 && approvedRecovery == (current, step)
                ? ExportCounterAction.Reserve : ExportCounterAction.Reject;
        }
        return !Reserved && current == First && step == Increment ? ExportCounterAction.Reserve : ExportCounterAction.Reject;
    }
}

internal sealed record ExportBatchPlan(int Version, Guid Id, DateTime AcceptedUtc, string Folder, ExportBatchEntry[] Entries,
    bool Closed = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OutputPathGuard.DirectoryIdentity? RootIdentity = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExportBatchCounter? Counter = null)
{
    internal static ExportBatchPlan Create(string folder, ExportBatchEntry[] entries, OutputPathGuard.DirectoryIdentity? rootIdentity = null,
        ExportBatchCounter? counter = null) =>
        new(entries.Any(item => item.Overwrite is not null) ? 6 : entries.Any(item => item.RecipeName is not null) ? 5
            : counter is not null ? 4 : entries.Any(item => item.RecipeRoot is not null) ? 3 : rootIdentity is null ? 1 : 2,
            Guid.NewGuid(), DateTime.UtcNow, folder, entries, RootIdentity: rootIdentity, Counter: counter);

    internal bool IsRecipeSet => Version == 5 || Version == 6 && Entries is { Length: > 0 } && Entries[0]?.RecipeName is not null;
    internal int CounterSlots => IsRecipeSet ? Entries.DistinctBy(entry => entry.VariantId).Count() : Entries.Length;

    internal ExportBatchRoot? RootFor(ExportBatchEntry entry) =>
        entry.RecipeRoot ?? (RootIdentity is { } identity ? new ExportBatchRoot(Folder, identity) : null);
}

internal sealed record ExportReceipt([property: JsonRequired] int Version, [property: JsonRequired] Guid JobId,
    [property: JsonRequired] Guid VariantId, [property: JsonRequired] string Destination, [property: JsonRequired] DateTime AcceptedUtc,
    [property: JsonRequired] DateTime UpdatedUtc, [property: JsonRequired] ExportStage Stage,
    int Width = 0, int Height = 0, string? Error = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DeliveryNote = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExportRetryDescriptor? Retry = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? RetryOf = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? BatchId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExportPublication? Publication = null)
{
    internal bool Finished => Stage is ExportStage.Completed or ExportStage.Canceled or ExportStage.Failed or ExportStage.Skipped;
}

internal sealed record ExportRecovery(ExportBatchPlan? Batch, ExportReceipt? Latest)
{
    internal ExportReceipt? Single => Latest is { Finished: false, BatchId: null }
        && (Latest.Retry is { Valid: true } || Latest.Publication is not null) ? Latest : null;
}

internal sealed class ExportJobJournal(string directory, Action<string> log)
{
    internal const int MaxBatchEntries = 1000;
    private const int MaxBatchBytes = 4 * 1024 * 1024;
    private string BatchPath => Path.Combine(directory, "batch", "pending.json");
    // Windows cannot replace an open destination even when the reader shares
    // deletion. The Viewer, diagnostics and a newly attached tool can read
    // through different journal instances while a worker advances a receipt.
    private static readonly object FileGate = new();

    internal ExportReceipt? ReadLatest()
    {
        lock (FileGate)
            return ReadLatestUnderLock();
    }

    internal ExportRecovery ReadRecovery()
    {
        lock (FileGate)
            return new(ReadPendingBatch(), ReadLatestUnderLock());
    }

    internal bool DiscardPendingBatch(Guid expectedId)
    {
        lock (FileGate)
        {
            if (ReadPendingBatch() is not { } current || current.Id != expectedId)
                return false;
            SaveBatch(current with { Closed = true });
            return true;
        }
    }

    internal ExportBatchPlan? ReadPendingBatch()
    {
        lock (FileGate)
        {
            try
            {
                using var stream = File.OpenRead(BatchPath);
                if (stream.Length > MaxBatchBytes)
                    throw new InvalidDataException("The saved export batch is too large.");
                var data = new byte[checked((int)stream.Length)];
                stream.ReadExactly(data);
                var plan = PanelFiles.DecodePreset<ExportBatchPlan>(data);
                ValidateBatch(plan);
                if (plan.Closed) return null;
                try
                {
                    return plan.Entries.All(item => ReadBatchItem(plan, item) is { Finished: true }) ? null : plan;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
                {
                    log("One queued export receipt needs review: " + error.GetBaseException().Message);
                    return plan;
                }
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
            {
                log("Could not read the saved export batch: " + error.GetBaseException().Message);
                return null;
            }
        }
    }

    internal void SaveBatch(ExportBatchPlan plan, CancellationToken stop = default)
    {
        stop.ThrowIfCancellationRequested();
        ValidateBatch(plan);
        var data = JsonSerializer.SerializeToUtf8Bytes(plan);
        if (data.Length > MaxBatchBytes)
            throw new InvalidDataException("This batch is too large to save. Export a smaller selection.");
        lock (FileGate)
        {
            stop.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(BatchPath)!);
            PanelFiles.WriteAtomically(BatchPath, stream => stream.Write(data),
                beforeCommit: stop.ThrowIfCancellationRequested, discardOnProcessExit: true);
        }
    }

    internal ExportReceipt? ReadBatchItem(ExportBatchPlan plan, ExportBatchEntry item)
    {
        var expected = BatchReceipt(plan, item);
        lock (FileGate)
        {
            var path = Path.Combine(directory, Name(expected));
            if (!File.Exists(path)) return null;
            var saved = PanelFiles.ReadPreset<ExportReceipt>(path);
            if (!ValidReceipt(saved, path) || saved.BatchId != plan.Id || saved.VariantId != item.VariantId
                || !StringComparer.OrdinalIgnoreCase.Equals(saved.Destination, item.Destination)
                || plan.Version == 6 && saved.Stage == ExportStage.Completed && saved.Publication?.OutputIdentity is null)
                throw new InvalidDataException("An export receipt does not match its queued image.");
            return saved;
        }
    }

    internal ExportPublication? ReadPreviousOutput(ExportBatchPlan plan, ExportBatchEntry item)
    {
        foreach (var prior in plan.Entries.TakeWhile(entry => entry.JobId != item.JobId)
            .Where(entry => StringComparer.OrdinalIgnoreCase.Equals(entry.Destination, item.Destination)).Reverse())
        {
            var receipt = ReadBatchItem(plan, prior);
            if (receipt is not { Finished: true })
                throw new IOException("An earlier export to this filename is still pending.");
            if (receipt.Stage == ExportStage.Completed)
                return receipt.Publication;
        }
        return null;
    }

    internal ExportReceipt BeginBatchItem(ExportBatchPlan plan, ExportBatchEntry item)
    {
        lock (FileGate)
        {
            if (ReadBatchItem(plan, item) is { Finished: true })
                throw new InvalidOperationException("This queued export already finished.");
            var receipt = BatchReceipt(plan, item);
            WriteReceipt(receipt);
            return receipt;
        }
    }

    private static ExportReceipt BatchReceipt(ExportBatchPlan plan, ExportBatchEntry item)
    {
        var index = Array.FindIndex(plan.Entries, candidate => candidate.JobId == item.JobId);
        if (index < 0) throw new ArgumentException("The image is outside the approved batch.");
        var accepted = plan.AcceptedUtc.AddTicks(index);
        return new ExportReceipt(1, item.JobId, item.VariantId, item.Destination, accepted, accepted, ExportStage.Accepted,
            Retry: item.Retry, BatchId: plan.Id);
    }

    private static void ValidateBatch(ExportBatchPlan plan)
    {
        var sharedRoot = plan.RootIdentity;
        var recipeSet = plan.IsRecipeSet;
        var ordered = plan.Version == 6;
        var individualRoots = plan.Version is 3 or 5 || plan.Version is 4 or 6 && sharedRoot is null;
        if (plan.Version is not (1 or 2 or 3 or 4 or 5 or 6) || plan.Id == Guid.Empty || !Path.IsPathFullyQualified(plan.Folder)
            || (plan.Version is 1 or 3 || recipeSet) && sharedRoot is not null || plan.Version == 2 && sharedRoot is null
            || sharedRoot is not null && !Path.IsPathFullyQualified(sharedRoot.FinalName)
            || plan.AcceptedUtc.Ticks > DateTime.MaxValue.Ticks - MaxBatchEntries
            || plan.Entries is not { Length: > 0 and <= MaxBatchEntries }
            || !recipeSet && !ordered && (plan.Version == 4) != (plan.Counter is not null))
            throw new InvalidDataException("The saved export batch is invalid.");
        var ids = new HashSet<Guid>();
        var variants = new HashSet<(Guid Variant, string? Recipe)>();
        var paths = new Dictionary<string, (bool InitiallyOccupied, OutputPathGuard.OverwriteApproval? Overwrite)>(StringComparer.OrdinalIgnoreCase);
        if (ordered != plan.Entries.Any(item => item?.Overwrite is not null))
            throw new InvalidDataException("The saved export batch collision policy is invalid.");
        var originals = ordered ? plan.Entries.Where(item => item is not null && Path.IsPathFullyQualified(item.OriginalPath))
            .Select(item => Path.GetFullPath(item.OriginalPath)).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        foreach (var item in plan.Entries)
        {
            if (item is null || item.JobId == Guid.Empty || !ids.Add(item.JobId) || item.VariantId == Guid.Empty
                || !variants.Add((item.VariantId, item.RecipeName))
                || item.ImageId == Guid.Empty || !Path.IsPathFullyQualified(item.OriginalPath) || !Path.IsPathFullyQualified(item.Destination)
                || item.Retry is { Valid: false } || item.SkipExisting && item.Retry is not null
                || item.SkipApprovedEmpty && (item.SkipExisting || item.Overwrite is not { Prior: null })
                || individualRoots != (item.RecipeRoot is not null)
                || recipeSet != (item.RecipeName is not null) || recipeSet && (string.IsNullOrWhiteSpace(item.RecipeName) || item.RecipeName.Length > 4096)
                || (plan.Counter is not null || recipeSet || ordered) && !item.SkipExisting && item.Retry is null
                || item.RecipeRoot is { } approved && (!Path.IsPathFullyQualified(approved.Folder)
                    || approved.Identity is null || !Path.IsPathFullyQualified(approved.Identity.FinalName)))
                throw new InvalidDataException("A saved export batch item is invalid.");
            var destination = Path.GetFullPath(item.Destination);
            var parent = Path.GetDirectoryName(destination);
            var root = plan.RootFor(item);
            if (parent is null || (root is null ? !StringComparer.OrdinalIgnoreCase.Equals(parent, plan.Folder)
                : !OutputPathGuard.AtOrBelow(parent, Path.GetFullPath(root.Folder))))
                throw new InvalidDataException("A saved export batch item is outside the approved folder.");
            if (item.Overwrite is { } overwrite && (item.SkipExisting || overwrite.Folder is not { FileId: not null } parentFolder
                || string.IsNullOrEmpty(parentFolder.FinalName) || !OutputPathGuard.IsDirectDirectory(parent, parentFolder)
                || overwrite.Prior?.Sha256 is { } digest && !ExportRetryDescriptor.IsDigest(digest)))
                throw new InvalidDataException("A saved Overwrite output has an invalid directory or policy.");
            if (!item.SkipExisting && originals?.Contains(destination) == true)
                throw new InvalidDataException("A saved export output conflicts with a selected original.");
            var occupied = item.SkipExisting || item.Overwrite?.Prior is not null;
            if (paths.TryGetValue(destination, out var prior))
            {
                if ((item.Overwrite is null && !item.SkipExisting) || occupied != prior.InitiallyOccupied
                    || item.Overwrite is { } later && prior.Overwrite is { } first && later != first)
                    throw new InvalidDataException("Batch items disagree on the approved destination or its collision policy.");
            }
            else if (item.SkipApprovedEmpty || item.Overwrite is not null && root is null)
                throw new InvalidDataException("A saved collision has no earlier writer or approved folder.");
            paths[destination] = (occupied, prior.Overwrite ?? item.Overwrite);
        }
        if (recipeSet)
        {
            var names = plan.Entries.Select(item => item.RecipeName!).ToHashSet(StringComparer.Ordinal);
            if (names.Count < 2 || names.Count * plan.CounterSlots != plan.Entries.Length
                || plan.Counter is { } range && !names.Contains(range.Recipe)
                || plan.Entries.GroupBy(item => item.VariantId).Any(group => group.Any(item => item.ImageId != group.First().ImageId
                    || !StringComparer.OrdinalIgnoreCase.Equals(item.OriginalPath, group.First().OriginalPath))))
                throw new InvalidDataException("The saved recipe set is incomplete or its images changed.");
        }
        if (plan.Counter is { } counter && !counter.Valid(plan.CounterSlots))
            throw new InvalidDataException("The saved Output Counter range is invalid.");

    }

    private static bool ValidReceipt(ExportReceipt receipt, string path) =>
        receipt.Version == 1 && receipt.JobId != Guid.Empty && receipt.VariantId != Guid.Empty
        && receipt.Destination is { Length: > 0 } && Path.IsPathFullyQualified(receipt.Destination) && Enum.IsDefined(receipt.Stage)
        && receipt.AcceptedUtc <= receipt.UpdatedUtc && Path.GetFileName(path) == Name(receipt)
        && (receipt.Retry is null || receipt.Retry.Valid)
        && (receipt.Publication is null || receipt is { Width: > 0, Height: > 0, Publication.Valid: true }
            && (receipt.Stage == ExportStage.Encoding
                || receipt is { Stage: ExportStage.Completed, BatchId: not null, Publication.OutputIdentity: not null }))
        && (receipt.Publication?.Counter is null || receipt.BatchId is null)
        && (receipt.RetryOf is null || receipt.RetryOf != Guid.Empty && receipt.RetryOf != receipt.JobId)
        && receipt.BatchId != Guid.Empty;

    private ExportReceipt? ReadLatestUnderLock()
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.json").OrderByDescending(path => path, StringComparer.Ordinal).Take(16))
            {
                try
                {
                    var receipt = PanelFiles.ReadPreset<ExportReceipt>(path);
                    if (ValidReceipt(receipt, path))
                        return receipt;
                    log("Ignored a malformed Spektrafilm export record.");
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
                {
                    log("Could not read a Spektrafilm export record: " + error.GetBaseException().Message);
                }
            }
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log("Could not read Spektrafilm export history: " + error.GetBaseException().Message);
        }
        return null;
    }

    internal ExportReceipt Accept(Guid variantId, string destination) => AcceptRetry(variantId, destination, null);

    internal ExportReceipt AcceptRetry(Guid variantId, string destination, Guid? previous)
    {
        if (variantId == Guid.Empty || !Path.IsPathFullyQualified(destination))
            throw new ArgumentException("A saved export needs a variant and an absolute destination path.");
        var now = DateTime.UtcNow;
        var receipt = new ExportReceipt(1, Guid.NewGuid(), variantId, destination, now, now, ExportStage.Accepted, RetryOf: previous);
        Save(receipt);
        return receipt;
    }

    internal ExportReceipt RecordRetry(ExportReceipt receipt, ExportRetryDescriptor descriptor)
    {
        if (receipt.Stage != ExportStage.Accepted || receipt.Retry is not null || !descriptor.Valid)
            throw new InvalidOperationException("Resume information belongs to a newly accepted export.");
        var next = receipt with { Retry = descriptor };
        Save(next);
        return next;
    }

    internal ExportReceipt RecordPublication(ExportReceipt receipt, ExportPublication publication)
    {
        if (receipt is not { Stage: ExportStage.Encoding, Width: > 0, Height: > 0, Publication: null } || !publication.Valid
            || receipt.BatchId is not null && publication.Counter is not null)
            throw new InvalidOperationException("A verified publication belongs to an export that is encoding.");
        var next = receipt with { Publication = publication };
        if (publication.Counter is null && publication.OutputIdentity is null) Save(next);
        else
        {
            // Persist a counter intent or file identity before replacing the destination.
            lock (FileGate) WriteReceipt(next);
        }
        return next;
    }

    internal ExportReceipt? CompletePublished(ExportReceipt receipt, CancellationToken stop,
        Func<ExportSingleCounter, bool>? reconcileCounter = null)
    {
        if (receipt is not { Stage: ExportStage.Encoding, Publication: { Valid: true } publication })
            return null;
        stop.ThrowIfCancellationRequested();
        ExportReceipt? result = null;
        WithPublicationLease(receipt.JobId, () => result = CompleteUnderLease(receipt, publication, stop, reconcileCounter));
        return result;
    }

    private ExportReceipt? CompleteUnderLease(ExportReceipt receipt, ExportPublication publication, CancellationToken stop,
        Func<ExportSingleCounter, bool>? reconcileCounter)
    {
        if (OperatingSystem.IsWindows() && publication.StagingName is { } stage)
        {
            lock (FileGate) VerifyCurrentReceipt();
            var path = Path.Combine(Path.GetDirectoryName(receipt.Destination)!, stage);
            try
            {
                if (!OutputPathGuard.DiscardVerifiedStage(path, publication, stop))
                    log("Preserved an interrupted export's temporary path because the file no longer matches the saved stage.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                log("Could not remove the verified interrupted export stage: " + error.GetBaseException().Message);
            }
        }
        FileStream file;
        try
        {
            file = new FileStream(receipt.Destination, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.SequentialScan);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        using (file)
        {
            if (!publication.Matches(file, stop))
                return null;
            if (publication.Counter is { } counter)
            {
                if (reconcileCounter is null)
                    throw new InvalidOperationException("A numbered export needs its original Capture One catalog to check its Output Counter.");
                lock (FileGate) VerifyCurrentReceipt();
                // Hold the output read lease, but release the journal lock while
                // Capture One shows the confirmation and updates its counter.
                if (!reconcileCounter(counter))
                    throw new OperationCanceledException("The Capture One Output Counter check was dismissed.");
            }
            lock (FileGate)
            {
                stop.ThrowIfCancellationRequested();
                VerifyCurrentReceipt();
                var next = AdvanceReceipt(receipt, ExportStage.Completed, deliveryNote: publication.DeliveryNote);
                WriteReceipt(next);
                return next;
            }
        }

        void VerifyCurrentReceipt()
        {
            stop.ThrowIfCancellationRequested();
            var path = Path.Combine(directory, Name(receipt));
            var current = PanelFiles.ReadPreset<ExportReceipt>(path);
            if (!ValidReceipt(current, path) || current != receipt)
                throw new InvalidOperationException("The saved export changed while its output was being checked.");
        }
    }

    internal static void WithPublicationLease(Guid jobId, Action action)
    {
        using var lease = new Mutex(false, @"Local\Spektrafilm.Export." + jobId.ToString("N"));
        try
        {
            if (!lease.WaitOne(0)) throw new IOException("Another operation is publishing or verifying this export.");
        }
        catch (AbandonedMutexException)
        {
            // A stopped publisher relinquished the job. Verify its files
            // against the receipt before doing anything with them.
        }
        try { action(); }
        finally { lease.ReleaseMutex(); }
    }

    internal ExportReceipt Report(ExportReceipt current, ExportStage stage, int width = 0, int height = 0,
        string? error = null, string? deliveryNote = null)
    {
        var next = AdvanceReceipt(current, stage, width, height, error, deliveryNote);
        if (stage == ExportStage.Completed && next.Publication?.OutputIdentity is not null)
        {
            lock (FileGate) WriteReceipt(next);
        }
        else Save(next);
        return next;
    }

    private static ExportReceipt AdvanceReceipt(ExportReceipt current, ExportStage stage, int width = 0, int height = 0,
        string? error = null, string? deliveryNote = null)
    {
        if (current.Finished || stage <= current.Stage || !Enum.IsDefined(stage))
            throw new InvalidOperationException("The Spektrafilm export stage cannot move backwards or change after completion.");
        var now = DateTime.UtcNow;
        return current with { Stage = stage, UpdatedUtc = now < current.UpdatedUtc ? current.UpdatedUtc : now, Width = width == 0 ? current.Width : width,
            Height = height == 0 ? current.Height : height, Error = error is { Length: > 1000 } ? error[..1000] : error,
            DeliveryNote = stage == ExportStage.Completed ? deliveryNote : null,
            Retry = stage is ExportStage.Completed or ExportStage.Canceled or ExportStage.Failed or ExportStage.Skipped ? null : current.Retry,
            Publication = stage == ExportStage.Completed && current.BatchId is not null && current.Publication?.OutputIdentity is not null
                ? current.Publication with { StagingName = null } : null };
    }

    private void Save(ExportReceipt receipt)
    {
        try
        {
            lock (FileGate)
                WriteReceipt(receipt);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            log("Could not save Spektrafilm export progress: " + error.GetBaseException().Message);
        }
    }

    private void WriteReceipt(ExportReceipt receipt)
    {
        Directory.CreateDirectory(directory);
        PanelFiles.WriteCompactPreset(Path.Combine(directory, Name(receipt)), receipt);
    }

    private static string Name(ExportReceipt receipt) =>
        receipt.AcceptedUtc.ToString("yyyyMMdd-HHmmss-fffffff", CultureInfo.InvariantCulture) + "-" + receipt.JobId.ToString("N") + ".json";
}
