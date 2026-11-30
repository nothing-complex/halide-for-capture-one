using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.IO;
using System.Security.Cryptography;
using P1.C1.Components.CommandsLogic;
using P1.C1.Core;
using P1.C1.Core.Interfaces;
using P1.C1.Core.ModelEntities;
using P1.C1.Core.Selection;
using P1.C1.ViewModels.Commands;
using Forms = System.Windows.Forms;

internal sealed class NativeVariantCloneHook : IDisposable
{
    private const string VerifiedCloneHost = "4E17B2AB68CB60CCE18BB92CF0C829A93A62024B15354136FD30A3F9EED2E342";
    private const string VerifiedCloneCore = "9640C8F53852C1593CEE1B96CC643C54BADF189018E38C277ABCBA2ABDE32062";
    private static readonly Lazy<bool> OrderedClones = new(VerifyOrderedCloneHost);
    private readonly Forms.Form window;
    private readonly ICaptureOneDocument document;
    private readonly Func<Guid, VariantLook?> captureLook;
    private readonly Action<Guid, Guid, VariantLook> saveLook;
    private readonly Action<string> report;
    private readonly ExportHook.CommandBinding binding;
    private bool running;
    private bool reentered;
    private bool disposed;

    internal NativeVariantCloneHook(Forms.Form window, ICaptureOneDocument document, Func<Guid, VariantLook?> captureLook,
        Action<Guid, Guid, VariantLook> saveLook, Action<string> report)
    {
        this.window = window;
        this.document = document;
        this.captureLook = captureLook;
        this.saveLook = saveLook;
        this.report = report;
        var commands = window.GetType().GetField("mCommands", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(window) as Commands
            ?? throw new InvalidOperationException("Capture One’s variant commands are unavailable.");
        binding = new ExportHook.CommandBinding(commands.CloneVariant, window, "OnCloneVariantOnOnExecuteMultiple", Clone,
            "m_commandHookerImage", "OnCloneVariantExecuteMultiple");
    }

    private void Clone(Command command, bool editMultiple)
    {
        if (disposed || running)
        {
            if (running) reentered = true;
            binding.Original(command, editMultiple);
            return;
        }
        running = true;
        reentered = false;
        try
        {
            var snapshots = new List<CloneSource>();
            bool incomplete = false;
            try { CaptureSources(editMultiple, snapshots, ref incomplete); }
            catch (Exception error)
            {
                incomplete = true;
                StartupHook.Log("Could not capture a source look before native Clone: " + error.GetBaseException().Message);
            }

            // The verified command creates native clones and selects them
            // synchronously. Preserve its result and exception semantics.
            binding.Original(command, editMultiple);
            if (disposed || snapshots.Count == 0 && !incomplete)
                return;
            try
            {
                var active = HostProfile.ReadSelection(window);
                if (!ReferenceEquals(active.Document, document))
                    return;
                if (reentered)
                {
                    report("Some clones could not inherit their Spektrafilm look. Use Copy selected settings and Apply copied settings.");
                    return;
                }
                var selected = ActiveSelection?.SelectedVariants?.Select(item => item.UUID).ToHashSet() ?? [];
                int inherited = 0;
                foreach (var source in snapshots)
                {
                    try
                    {
                        var variants = source.Image.CoreVariants.ToArray();
                        var added = source.Looks.Length == 1
                            ? variants.Where(variant => !source.Existing.Contains(variant.UUID)).Take(2).ToArray()
                            : OrderedSuffix(variants, source.Existing);
                        if (added.Length != source.Looks.Length
                            || added.Select(item => item.UUID).Distinct().Count() != added.Length
                            || added.Any(item => item.UUID == Guid.Empty || source.Existing.Contains(item.UUID)
                                || !selected.Contains(item.UUID) || item.CoreImage?.UUID != source.Image.UUID))
                        {
                            incomplete = true;
                            continue;
                        }
                        for (var i = 0; i < added.Length; i++)
                        {
                            if (source.Looks[i] is not { } look) continue;
                            try
                            {
                                saveLook(added[i].UUID, source.Image.UUID, look);
                                inherited++;
                            }
                            catch (Exception error)
                            {
                                incomplete = true;
                                StartupHook.Log("Could not persist a native clone’s Spektrafilm look: " + error.GetBaseException().Message);
                            }
                        }
                    }
                    catch (Exception error)
                    {
                        incomplete = true;
                        StartupHook.Log("Could not verify a RAW’s native clone lineage: " + error.GetBaseException().Message);
                    }
                }
                if (inherited > 0)
                    StartupHook.Log("clone.looks.inherited.v1", new { Count = inherited });
                if (incomplete)
                    report("Some clones could not inherit their Spektrafilm look. Use Copy selected settings and Apply copied settings.");
            }
            catch (Exception error)
            {
                StartupHook.Log("Could not verify native clone lineage: " + error.GetBaseException().Message);
            }
        }
        finally { running = false; }
    }

    private ISelection? ActiveSelection => ((ISelectedCollectionsProvider)document).PrimarySelectedCollectionSelection;

    private void CaptureSources(bool editMultiple, List<CloneSource> snapshots, ref bool incomplete)
    {
        if (!ReferenceEquals(HostProfile.ReadSelection(window).Document, document))
            return;
        var affected = SelectionHelper.GetAffectedVariants(document, editMultiple, false)
            .OfType<ICoreVariant>().Take(VariantLookBatch.MaxVariants + 1).ToArray();
        if (affected.Length > VariantLookBatch.MaxVariants)
        {
            incomplete = true;
            return;
        }
        foreach (var group in affected.Where(variant => variant.CoreImage is not null).GroupBy(variant => variant.CoreImage!.UUID))
        {
            // GroupBy preserves the native affected-variant order within a RAW.
            var sources = group.ToArray();
            if (group.Key == Guid.Empty || sources.Length > 1 && !OrderedClones.Value)
            {
                incomplete = true;
                continue;
            }
            try
            {
                var looks = sources.Select(source => captureLook(source.UUID)).ToArray();
                if (looks.All(look => look is null) || sources[0].CoreImage is not { } image)
                    continue;
                var existing = image.CoreVariants.Select(variant => variant.UUID).ToArray();
                if (existing.Distinct().Count() != existing.Length
                    || sources.Select(source => source.UUID).Distinct().Count() != sources.Length
                    || sources.Any(source => source.UUID == Guid.Empty || !existing.Contains(source.UUID)))
                    incomplete = true;
                else
                    snapshots.Add(new(image, existing, looks));
            }
            catch (Exception error)
            {
                incomplete = true;
                StartupHook.Log("Could not read a clone’s source look: " + error.GetBaseException().Message);
            }
        }
    }

    private static ICoreVariant[] OrderedSuffix(ICoreVariant[] current, Guid[] existing)
    {
        // The verified host's CreateVariants loops over the affected array.
        // CloneCoreVariant appends once for each successful clone, before the
        // native command selects the new variants. A missing clone or change
        // to the original prefix makes the whole RAW group ambiguous.
        if (!current.Take(existing.Length).Select(variant => variant.UUID).SequenceEqual(existing))
            return [];
        return current[existing.Length..];
    }

    private static bool VerifyOrderedCloneHost()
    {
        if (!StringComparer.OrdinalIgnoreCase.Equals(StartupHook.VerifiedHost?.AssemblySha256, VerifiedCloneHost))
            return false;
        try
        {
            using var core = File.OpenRead(typeof(ICoreImage).Assembly.Location);
            return Convert.ToHexString(SHA256.HashData(core)) == VerifiedCloneCore;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            StartupHook.Log("Could not verify ordered native cloning: " + error.GetBaseException().Message);
            return false;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        binding.Dispose();
    }

    private sealed record CloneSource(ICoreImage Image, Guid[] Existing, VariantLook?[] Looks);
}
