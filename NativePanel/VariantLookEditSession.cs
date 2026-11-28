using System;

internal sealed record SavedLookEdit(Guid Variant, VariantLook Before, VariantLook After, string Name);

internal sealed class VariantLookEditSession(VariantLookStore store)
{
    private Guid? variant;
    private VariantLook? current;
    private VariantLook? gestureStart;

    internal bool IsDisabled(Guid selected) => variant == selected && current is { Enabled: false };

    internal void Bind(Guid selected, VariantLook? loaded)
    {
        variant = selected;
        current = loaded;
        gestureStart = null;
    }

    internal void Clear()
    {
        variant = null;
        current = null;
        gestureStart = null;
    }

    internal SavedLookEdit? Queue(Guid selected, VariantLook look, string name)
    {
        if (variant != selected)
            throw new InvalidOperationException("The controls no longer belong to the requested image.");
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

    private static SavedLookEdit? Changed(Guid selected, VariantLook? before, VariantLook after, string name) =>
        before is not null && !VariantLookStore.Equivalent(before, after) ? new(selected, before, after, name) : null;
}
