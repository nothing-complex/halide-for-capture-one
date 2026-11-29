using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using P1.C1.Common.DestinationNaming;
using P1.C1.Core.DestinationProcessing;

internal sealed partial class SpatialPreview
{
    private const long RecipeRenderCacheLimit = 256L * 1024 * 1024;

    private sealed record RecipeRender(string RuntimeFingerprint, HostImageSource.ExportFrame Frame, byte[] Film)
    {
        internal long Bytes => Frame.Image.FloatBytes.LongLength + Film.LongLength;
    }

    private sealed class RecipeRenderReuse(RecipeRender? previous, bool retainForNext)
    {
        internal RecipeRender? Previous { get; } = previous;
        internal bool RetainForNext { get; } = retainForNext;
        internal RecipeRender? Saved { get; set; }
    }

    private sealed class RecipeSourceFingerprint : IDisposable
    {
        private OutputPathGuard.OriginalFile? original;
        private FileStream? lease;
        private string? digest;

        internal void ReleaseIfDifferent(OutputPathGuard.OriginalFile source)
        {
            if (!ReferenceEquals(original, source)) Dispose();
        }

        internal async Task<string> ReadAsync(OutputPathGuard.OriginalFile source, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (ReferenceEquals(original, source) && digest is not null) return digest;
            ReleaseIfDifferent(source);
            // OpenRead revalidates the captured path, identity and change time.
            // Keep the handle until all consecutive recipes for this source
            // have been approved so the bytes cannot change between recipes.
            lease = await Task.Run(source.OpenRead, token).ConfigureAwait(false);
            digest = Convert.ToHexString(await SHA256.HashDataAsync(lease, token).ConfigureAwait(false));
            original = source;
            StartupHook.Log("export.recipe-source-fingerprint.v1", new { Bytes = lease.Length });
            return digest;
        }

        public void Dispose()
        {
            lease?.Dispose();
            lease = null;
            original = null;
            digest = null;
        }
    }

    // OriginalFile and the argument array are shared by recipe snapshots of one
    // captured photo. Reference equality keeps separate captures independent.
    private sealed record RecipeRenderKey(double Strength, string[] Arguments, OutputPathGuard.OriginalFile Original,
        string Encoding, FrameSourceDescription Source, string NativeModel,
        double Scale, bool IgnoreCrop, int Width, int Height, int Sharpening)
    {
        internal static RecipeRenderKey? For(BatchExport source) =>
            source.Strength > 0 && source.RetryModel is { } model && source.Snapshot.Recipe is { } recipe
                ? new(source.Strength, source.Arguments, source.Original, source.Encoding, source.Snapshot.SourceIdentity,
                    model, recipe.Scale, recipe.IgnoreCrop, recipe.Width, recipe.Height, (int)recipe.Sharpening)
                : null;
    }

    internal async Task<int> ExportRecipeSetAsync(HostProfile.Selection[] selection, Window? owner,
        IDestinationProcessingSettings[] recipes)
    {
        if (disposed || OutputRenderActive) return 0;
        if (interruptedBatch is not null)
        {
            exportActivity.Report(null, "Resume or discard the interrupted batch before starting another batch.");
            return 0;
        }
        if (selection.Length == 0 || recipes.Length < 2
            || (long)selection.Length * recipes.Length > ExportJobJournal.MaxBatchEntries
            || recipes.Select(recipe => recipe.Name).Distinct(StringComparer.Ordinal).Count() != recipes.Length)
        {
            exportActivity.Report(null, $"Select a recipe set with up to {ExportJobJournal.MaxBatchEntries:N0} output files.");
            return 0;
        }

        var token = exportActivity.BeginBatch(lifetime.Token);
        var total = selection.Length * recipes.Length;
        var completed = 0;
        var skipped = 0;
        string? message = null;
        ExportRuntimeFingerprint? runtime = null;
        if (owner is not null) owner.Closed += StopBatchPreparationOnDialogClose;
        try
        {
            var first = document.OutputCounter;
            var step = document.OutputCounterIncrement;
            var templates = recipes.Select(recipe => (Recipe: recipe, Filename: HostImageSource.ExpandedRecipeFilename(window, recipe))).ToArray();
            var counterRecipe = templates[^1];
            var needsCounter = templates.Any(item => UsesOutputCounter(item.Filename));
            // Capture One resets to the photo's starting value before each
            // recipe. The last recipe therefore determines the next value.
            var range = UsesOutputCounter(counterRecipe.Filename)
                ? new ExportBatchCounter(first, step, counterRecipe.Recipe.Name, counterRecipe.Filename) : null;
            if (range is not null && !range.Valid(selection.Length))
                throw new InvalidOperationException("The selected images would exceed Capture One’s Output Counter range.");
            exportActivity.Report(null, "Checking the enabled Export Recipes…");
            await DrainPreviewWorkersAsync(token);
            await HostImageSource.WaitForNativeDevelopmentAsync(token);

            var jobs = new List<(BatchExport Source, string Filename)>(total);
            for (var index = 0; index < selection.Length; index++)
            {
                var item = selection[index];
                BatchExport? source = null;
                foreach (var (recipe, template) in templates)
                {
                    token.ThrowIfCancellationRequested();
                    var job = source is null ? await CaptureBatchSourceAsync(item, token, recipe)
                        : CaptureAnotherRecipe(item, source, recipe);
                    source ??= job;
                    var current = job.Snapshot.Recipe!;
                    if (!StringComparer.Ordinal.Equals(current.Filename, template))
                        throw new InvalidOperationException($"The naming template for '{current.Name}' changed. Start Export again.");
                    var policy = new SpektraExport.RecipeDelivery(current.FormatId, current.TiffBits, current.CropMode,
                        current.Omissions, HasPsdCropPath: current.CropPath is not null, HasPsdGuides: current.Guides is { Length: > 0 });
                    var location = current.Location;
                    if (!policy.CanWriteRecipeDestination || RequiresLargeDocument(current)
                        || location.Root is null || (!string.IsNullOrWhiteSpace(current.Subfolder) && location.RelativeSubfolder is null)
                        || current.SuggestedFilename is not { } filename)
                        throw new InvalidOperationException($"Export Recipe '{current.Name}' needs a supported 16-bit format and a resolvable output path.");
                    if (UsesOutputCounter(template))
                    {
                        if (current.Naming?.ForecastCounter is not { } forecast || forecast(first) != filename
                            || forecast(range?.At(index) ?? first) is not { } numbered)
                            throw new InvalidOperationException($"Capture One could not forecast Output Counter names for '{current.Name}'.");
                        filename = numbered;
                    }
                    jobs.Add((job, filename + policy.Extension));
                }
            }
            token.ThrowIfCancellationRequested();
            if (disposed || owner is { IsVisible: false } || exportActivity.BatchStopped)
            {
                message = "Recipe export canceled.";
                return 0;
            }

            var roots = await Task.Run(() => jobs.Select(job => job.Source.Snapshot.Recipe!.Location)
                .DistinctBy(location => location.Root, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(location => location.Root!, location => new ExportBatchRoot(location.Root!,
                    OutputPathGuard.PrepareRecipeRoot(location.Root!, location.CreateRoot, token)), StringComparer.OrdinalIgnoreCase),
                token).WaitAsync(token);
            if (roots.Count > 1 && roots.Values.Any(root => root.Identity.FileId is null
                || !OutputPathGuard.IsDirectDirectory(root.Folder, root.Identity)))
                throw new IOException("Choose directly accessible folders for the enabled Export Recipes.");

            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var protectedOriginals = jobs.Any(job => job.Source.Snapshot.Recipe!.OverwriteExistingOutput)
                ? BatchOriginals(jobs.Select(job => job.Source)) : null;
            var entries = new ExportBatchEntry[total];
            var destinations = new OutputPathGuard.ApprovedDestination[total];
            using (var sourceFingerprint = new RecipeSourceFingerprint())
            {
                for (var index = 0; index < total; index++)
                {
                    exportActivity.Report(null, $"Checking recipe output {index + 1} of {total}…");
                    token.ThrowIfCancellationRequested();
                    var (source, name) = jobs[index];
                    sourceFingerprint.ReleaseIfDifferent(source.Original);
                    var recipe = source.Snapshot.Recipe!;
                    var root = roots[recipe.Location.Root!];
                    var approved = await Task.Run(() => ApproveRecipeSetOutput(source, name, root, paths, token), token).WaitAsync(token);
                    var skip = recipe.SkipExistingOutput && approved.AlreadyExists;
                    var skipApprovedEmpty = recipe.SkipExistingOutput && !skip && paths.Contains(approved.Path);
                    var overwrite = recipe.OverwriteExistingOutput || skipApprovedEmpty ? approved.CaptureOverwrite(protectedOriginals) : null;
                    ExportRetryDescriptor? descriptor = null;
                    if (!skip)
                    {
                        paths.Add(approved.Path);
                        if (source.RetryModel is not null)
                        {
                            if (source.Strength > 0 && runtime is null)
                            {
                                var runtimeRoot = Environment.GetEnvironmentVariable("SPEKTRAFILM_ROOT")
                                    ?? throw new IOException("The Spektrafilm renderer folder is unavailable.");
                                runtime = await Task.Run(() => ExportRuntimeFingerprint.CaptureAsync(
                                    runtimeRoot, RuntimeAssets.RequiredFiles, token), token);
                                StartupHook.Log("export.recipe-runtime-fingerprint.v1",
                                    new { Bytes = runtime.BytesHashed, Files = RuntimeAssets.RequiredFiles.Count });
                            }
                            var originalSha256 = await sourceFingerprint.ReadAsync(source.Original, token);
                            descriptor = await CaptureBatchDescriptorAsync(source, token, originalSha256: originalSha256,
                                runtimeDigests: runtime?.Digests ?? default).WaitAsync(token);
                        }
                        if (descriptor is null)
                            throw new InvalidOperationException("A recipe output could not be verified. Start Export again.");
                    }
                    destinations[index] = approved;
                    entries[index] = new(Guid.NewGuid(), source.Target.ImageId, source.Target.VariantId, source.Target.SourcePath,
                        approved.Path, descriptor, SkipExisting: skip, RecipeRoot: root, RecipeName: recipe.Name,
                        Overwrite: overwrite, SkipApprovedEmpty: skipApprovedEmpty);
                }
            }
            if (runtime is not null)
                await Task.Run(() => runtime.VerifyPaths(Environment.GetEnvironmentVariable("SPEKTRAFILM_ROOT"), token), token);
            token.ThrowIfCancellationRequested();
            if (disposed || owner is { IsVisible: false } || exportActivity.BatchStopped)
            {
                message = "Recipe export canceled.";
                return 0;
            }
            if (needsCounter && document.OutputCounter != first)
                throw new InvalidOperationException("Capture One’s Output Counter changed. Start Export again.");
            if (range is not null && document.OutputCounterIncrement != step)
                throw new InvalidOperationException("Capture One’s Output Counter increment changed. Start Export again.");
            var plan = ExportBatchPlan.Create(entries[0].RecipeRoot!.Folder, entries, counter: range);
            if (owner is not null) owner.Closed -= StopBatchPreparationOnDialogClose;
            exportJobs.SaveBatch(plan, token);
            interruptedBatch = plan;
            plan = ReserveBatchCounter(plan, token, resuming: false);
            exportActivity.PersistBatchStop = () => CloseBatchPlan(plan);
            // Leave the native publication and counter order intact. Compute
            // the next use of each compatible frame, skipping existing files.
            var nextUse = new int[total];
            Array.Fill(nextUse, -1);
            var lastByRender = new Dictionary<RecipeRenderKey, int>();
            for (var index = total - 1; index >= 0; index--)
            {
                if (entries[index].SkipExisting || RecipeRenderKey.For(jobs[index].Source) is not { } key) continue;
                if (lastByRender.TryGetValue(key, out var next)) nextUse[index] = next;
                lastByRender[key] = index;
            }

            var retained = new Dictionary<int, RecipeRender>();
            long retainedBytes = 0;
            for (var index = 0; index < total && !exportActivity.BatchStopped; index++)
            {
                token.ThrowIfCancellationRequested();
                var entry = entries[index];
                if (entry.SkipExisting)
                {
                    RecordBatchSkip(plan, entry);
                    skipped++;
                    continue;
                }
                var source = jobs[index].Source with { Plan = plan, Entry = entry, Destination = destinations[index] };
                exportActivity.Report(null, $"Exporting file {index + 1} of {total} · {entry.RecipeName}");
                if (retainedBytes != 0 && !HasRecipeRenderHeadroom(source))
                {
                    retained.Clear();
                    retainedBytes = 0;
                }
                retained.Remove(index, out var previousRender);
                retainedBytes -= previousRender?.Bytes ?? 0;
                var useAgain = nextUse[index] >= 0;
                var reuse = previousRender is not null || useAgain ? new RecipeRenderReuse(previousRender, useAgain) : null;
                if (await RunExportWithDestinationAsync(true, null, ChooseExportDestination, null, source,
                    sharedRecipeRender: reuse, approvedRuntime: runtime))
                {
                    if (reuse?.Saved is { } saved && saved.Bytes <= RecipeRenderCacheLimit - retainedBytes)
                    {
                        retained.Add(nextUse[index], saved);
                        retainedBytes += saved.Bytes;
                    }
                    completed++;
                }
                else
                    message ??= exportActivity.Message;
            }
            if (entries.All(entry => exportJobs.ReadBatchItem(plan, entry) is { Finished: true }))
                CloseBatchPlan(plan);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            message = "Recipe export canceled.";
        }
        catch (Exception error)
        {
            message = "Could not complete the recipe export. " + error.GetBaseException().Message;
            StartupHook.Log(error.ToString());
            if (owner is { IsVisible: true } && !owner.Title.EndsWith(ExportFailureTitleSuffix, StringComparison.Ordinal))
                owner.Title += ExportFailureTitleSuffix;
        }
        finally
        {
            if (owner is not null) owner.Closed -= StopBatchPreparationOnDialogClose;
            runtime?.Dispose();
            var outcome = $"Saved {completed} of {total} recipe files · {skipped} skipped";
            exportActivity.EndBatch(message is null ? outcome : outcome + Environment.NewLine + message);
        }
        return completed + skipped;
    }

    private static bool HasRecipeRenderHeadroom(BatchExport source) =>
        source.Snapshot.Recipe?.RenderCanvasPixels is long pixels
        && RenderMemoryBudget.SystemMemory.AvailableForNewAllocation is long available
        && available >= RecipeRenderCacheLimit + RenderMemoryBudget.EstimateBytes(RenderAllocation.WorkerTransport, pixels);

    private static BatchExport CaptureAnotherRecipe(HostProfile.Selection item, BatchExport source, IDestinationProcessingSettings recipe)
    {
        var snapshot = HostImageSource.CaptureBatchExport(item, source.Target, source.Input.Space, recipe);
        if (snapshot.AdjustmentKey != source.Snapshot.AdjustmentKey || snapshot.Recipe is not { } selected)
            throw new InvalidOperationException("The image changed while capturing the enabled Export Recipes. Start Export again.");
        return source with { Snapshot = snapshot, RetryModel = snapshot.ReadRetryModel(),
            DeliveryProfile = ExportColorProfile.ForRecipe(selected.ColorProfileName, selected.ColorProfilePath) };
    }

    private static OutputPathGuard.ApprovedDestination ApproveRecipeSetOutput(BatchExport source, string filename,
        ExportBatchRoot root, IReadOnlySet<string> reserved, CancellationToken token)
    {
        var recipe = source.Snapshot.Recipe!;
        var relative = recipe.Location.RelativeSubfolder;
        var directory = relative is null ? root.Folder : Path.Combine(root.Folder, relative);
        var requested = Path.Combine(directory, filename);
        OutputPathGuard.ApprovedDestination Approve(string path) => source.Original.ApproveInBatch(path, root.Folder, root.Identity);
        if (recipe.SkipExistingOutput && ExistingRecipeOutput(requested, Approve) is { } skip)
            return skip;
        source.DeliveryProfile.VerifyFiles();
        if (relative is not null)
            OutputPathGuard.PrepareRecipeSubfolder(root.Folder, root.Identity, relative, token);
        if (recipe.AddSuffixToExistingFileName)
            return ApproveNewBatchDestination(directory, filename, Approve, reserved, token, nativeSuffix: true);
        var exact = Approve(requested);
        if (recipe.OverwriteExistingOutput || recipe.SkipExistingOutput)
            return exact;
        if (exact.AlreadyExists || reserved.Contains(exact.Path))
            throw new IOException($"Export Recipe '{recipe.Name}' would replace an existing or planned output. Choose Add Suffix or a different path.");
        return exact;
    }

    private static bool UsesOutputCounter(string template) =>
        !string.IsNullOrWhiteSpace(template) && new DestinationName(template, null).HasCounter;
}
