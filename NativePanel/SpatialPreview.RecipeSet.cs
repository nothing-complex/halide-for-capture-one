using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using P1.C1.Common.DestinationNaming;
using P1.C1.Core.DestinationProcessing;

internal sealed partial class SpatialPreview
{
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
        try
        {
            var first = document.OutputCounter;
            var step = document.OutputCounterIncrement;
            var counterRecipe = recipes[^1];
            var needsCounter = recipes.Any(recipe => UsesOutputCounter(recipe.DestinationFilename));
            // Capture One resets to the photo's starting value before each
            // recipe. The last recipe therefore determines the next value.
            var range = UsesOutputCounter(counterRecipe.DestinationFilename)
                ? new ExportBatchCounter(first, step, counterRecipe.Name, counterRecipe.DestinationFilename) : null;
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
                foreach (var recipe in recipes)
                {
                    token.ThrowIfCancellationRequested();
                    var job = source is null ? await CaptureBatchSourceAsync(item, token, recipe)
                        : CaptureAnotherRecipe(item, source, recipe);
                    source ??= job;
                    var current = job.Snapshot.Recipe!;
                    var policy = new SpektraExport.RecipeDelivery(current.FormatId, current.TiffBits, current.CropMode,
                        current.Omissions, HasPsdCropPath: current.CropPath is not null, HasPsdGuides: current.Guides is { Length: > 0 });
                    var location = current.Location;
                    if (!policy.CanWriteRecipeDestination || RequiresLargeDocument(current)
                        || location.Root is null || (!string.IsNullOrWhiteSpace(current.Subfolder) && location.RelativeSubfolder is null)
                        || current.SuggestedFilename is not { } filename)
                        throw new InvalidOperationException($"Export Recipe '{current.Name}' needs a supported 16-bit format and a resolvable output path.");
                    if (UsesOutputCounter(current.Filename))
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
                return 0;

            var roots = await Task.Run(() => jobs.Select(job => job.Source.Snapshot.Recipe!.Location)
                .DistinctBy(location => location.Root, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(location => location.Root!, location => new ExportBatchRoot(location.Root!,
                    OutputPathGuard.PrepareRecipeRoot(location.Root!, location.CreateRoot, token)), StringComparer.OrdinalIgnoreCase),
                token).WaitAsync(token);
            if (roots.Count > 1 && roots.Values.Any(root => root.Identity.FileId is null
                || !OutputPathGuard.IsDirectDirectory(root.Folder, root.Identity)))
                throw new IOException("Choose directly accessible folders for the enabled Export Recipes.");

            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entries = new ExportBatchEntry[total];
            var destinations = new OutputPathGuard.ApprovedDestination[total];
            for (var index = 0; index < total; index++)
            {
                token.ThrowIfCancellationRequested();
                var (source, name) = jobs[index];
                var recipe = source.Snapshot.Recipe!;
                var root = roots[recipe.Location.Root!];
                var approved = await Task.Run(() => ApproveRecipeSetOutput(source, name, root, paths, token), token).WaitAsync(token);
                if (!approved.AlreadyExists) paths.Add(approved.Path);
                var descriptor = approved.AlreadyExists ? null : await CaptureBatchDescriptorAsync(source, token).WaitAsync(token)
                    ?? throw new InvalidOperationException("A recipe output could not be verified. Start Export again.");
                destinations[index] = approved;
                entries[index] = new(Guid.NewGuid(), source.Target.ImageId, source.Target.VariantId, source.Target.SourcePath,
                    approved.Path, descriptor, SkipExisting: approved.AlreadyExists, RecipeRoot: root, RecipeName: recipe.Name);
            }
            token.ThrowIfCancellationRequested();
            if (disposed || owner is { IsVisible: false } || exportActivity.BatchStopped) return 0;
            if (needsCounter && document.OutputCounter != first)
                throw new InvalidOperationException("Capture One’s Output Counter changed. Start Export again.");
            if (range is not null && document.OutputCounterIncrement != step)
                throw new InvalidOperationException("Capture One’s Output Counter increment changed. Start Export again.");
            var plan = ExportBatchPlan.Create(entries[0].RecipeRoot!.Folder, entries, counter: range);
            exportJobs.SaveBatch(plan, token);
            interruptedBatch = plan;
            plan = ReserveBatchCounter(plan, token, resuming: false);
            exportActivity.PersistBatchStop = () => CloseBatchPlan(plan);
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
                if (await RunExportWithDestinationAsync(true, null, ChooseExportDestination, null, source))
                    completed++;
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
            var outcome = $"Saved {completed} of {total} recipe files · {skipped} skipped";
            exportActivity.EndBatch(message is null ? outcome : outcome + Environment.NewLine + message);
        }
        return completed + skipped;
    }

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
        if (recipe.SkipExistingOutput && !reserved.Contains(requested) && ExistingRecipeOutput(requested, Approve) is { } skip)
            return skip;
        source.DeliveryProfile.VerifyFiles();
        if (relative is not null)
            OutputPathGuard.PrepareRecipeSubfolder(root.Folder, root.Identity, relative, token);
        if (recipe.AddSuffixToExistingFileName)
            return ApproveNewBatchDestination(directory, filename, Approve, reserved, token, nativeSuffix: true);
        var exact = Approve(requested);
        if (exact.AlreadyExists && recipe.SkipExistingOutput && !reserved.Contains(exact.Path))
            return exact;
        if (exact.AlreadyExists || reserved.Contains(exact.Path))
            throw new IOException($"Export Recipe '{recipe.Name}' would replace an existing or planned output. Choose Add Suffix or a different path.");
        return exact;
    }

    private static bool UsesOutputCounter(string template) =>
        !string.IsNullOrWhiteSpace(template) && new DestinationName(template, null).HasCounter;
}
