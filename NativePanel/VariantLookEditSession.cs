using System;

internal sealed record SavedLookEdit(Guid Variant, VariantLook Before, VariantLook After, string Name);

internal sealed class VariantLookEditSession(VariantLookStore store)
{
    private Guid? variant;
    private VariantLook? current;
    private VariantLook? gestureStart;
    private long? retryAt;

    internal Guid? Variant => variant;
    internal VariantLook? VerifiedRecoveryLook { get; private set; }
    internal bool RecoverLatestGeneration { get; private set; }
    internal bool AwaitingRead => retryAt is not null;

    internal bool IsDisabled(Guid selected) => variant == selected && current is { Enabled: false };

    internal bool NeedsLoad(Guid selected, long now) => variant != selected || retryAt is { } retry && now >= retry;

    internal LookLoadOutcome Load(Guid selected, Func<long> clock)
    {
        Clear();
        variant = selected;
        var outcome = store.ReadOutcome(selected);
        if (outcome.State == LookLoadState.TransientIo)
            retryAt = clock() + 1000;
        if (outcome.ReadOnly)
        {
            VerifiedRecoveryLook = outcome.Look;
            RecoverLatestGeneration = outcome.LatestGeneration;
        }
        return outcome;
    }

    internal void AcceptLoaded(Guid selected, VariantLook? loaded)
    {
        RequireSelection(selected);
        current = loaded;
    }

    internal void ProtectUnreadable(Guid selected, Exception error)
    {
        RequireSelection(selected);
        current = VerifiedRecoveryLook = null;
        RecoverLatestGeneration = false;
        store.ProtectUnreadable(selected, error);
    }

    internal void Clear()
    {
        variant = null;
        current = null;
        gestureStart = null;
        VerifiedRecoveryLook = null;
        RecoverLatestGeneration = false;
        retryAt = null;
    }

    internal SavedLookEdit? Queue(Guid selected, VariantLook look, string name)
    {
        RequireSelection(selected);
        if (AwaitingRead)
            throw new InvalidOperationException("Wait for the saved look to finish loading.");
        var before = current;
        store.Queue(selected, look);
        current = look;
        return gestureStart is null ? Changed(selected, before, look, name) : null;
    }

    internal void StartGesture(Guid? selected)
    {
        if (variant == selected) gestureStart ??= current;
    }

    internal SavedLookEdit? FinishGesture(Guid? selected)
    {
        var start = gestureStart;
        gestureStart = null;
        return selected is { } owner && variant == owner && current is { } end
            ? Changed(owner, start, end, "Spektrafilm slider") : null;
    }

    internal (LookSettings Film, SpatialPreview.Settings? Optics, bool? Enabled, GrainControls? Grain)? PlanPreset(
        Guid selected, VariantLook observed, LookPreset preset, LookSections sections)
    {
        preset.Validate();
        if (variant != selected || sections == LookSections.None || AwaitingRead || store.IsBlocked(selected))
            return null;
        return preset.SelectSections(observed, sections);
    }

    internal void Recover(Guid selected, VariantLook? verified, VariantLook? defaults)
    {
        RequireSelection(selected);
        if (verified is not null)
            store.RestoreVerifiedLook(selected, verified);
        else
            store.ResetBlocked(selected, defaults ?? throw new InvalidOperationException("Film stocks are not ready."));
        Clear();
    }

    private void RequireSelection(Guid selected)
    {
        if (variant != selected)
            throw new InvalidOperationException("The controls no longer belong to the requested image.");
    }

    private static SavedLookEdit? Changed(Guid selected, VariantLook? before, VariantLook after, string name) =>
        before is not null && !VariantLookStore.Equivalent(before, after) ? new(selected, before, after, name) : null;
}
