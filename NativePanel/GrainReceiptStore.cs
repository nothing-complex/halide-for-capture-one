using System;
using System.IO;
using System.Text.Json.Serialization;

internal readonly record struct GrainValues([property: JsonRequired] int Type, [property: JsonRequired] double Impact,
    [property: JsonRequired] double Granularity)
{
    internal bool IsValid => Type is >= 0 and <= 5 && double.IsFinite(Impact) && Impact is >= 0 and <= 100
        && double.IsFinite(Granularity) && Granularity is >= 0 and <= 100;
}

internal readonly record struct GrainTarget([property: JsonRequired] Guid Document, [property: JsonRequired] Guid Image)
{
    internal bool IsValid => Document != Guid.Empty && Image != Guid.Empty;
}

internal sealed record GrainReceipt([property: JsonRequired] int Version, [property: JsonRequired] Guid Variant,
    [property: JsonRequired] GrainValues Original, [property: JsonRequired] GrainValues Applied, GrainValues? PreviousApplied,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GrainTarget? Target = null)
{
    internal bool IsFor(GrainTarget target) => Version == 1 || Target == target;
    internal bool OwnershipRevoked => Version == 3;
    internal bool Matches(GrainValues current) =>
        !OwnershipRevoked && current != Original && (current == Applied || current == PreviousApplied);
}

internal sealed class GrainReceiptStore(string directory)
{
    internal GrainReceipt? Read(Guid variant)
    {
        GrainReceipt receipt;
        try { receipt = PanelFiles.ReadPreset<GrainReceipt>(PathFor(variant)); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        Validate(variant, receipt);
        return receipt;
    }

    internal GrainReceipt Prepare(Guid variant, GrainTarget target, GrainValues current, GrainValues next, bool retainOriginal = true)
    {
        var previous = Read(variant);
        if (previous?.IsFor(target) == false)
            throw new InvalidOperationException("The saved grain record belongs to a different Capture One catalog or source image.");
        var owned = retainOriginal && previous?.Matches(current) == true;
        var receipt = new GrainReceipt(2, variant, owned ? previous!.Original : current, next, owned ? current : null, target);
        Save(receipt);
        return receipt;
    }

    internal void Save(GrainReceipt receipt)
    {
        Validate(receipt.Variant, receipt);
        Directory.CreateDirectory(directory);
        PanelFiles.WriteCompactPreset(PathFor(receipt.Variant), receipt);
    }

    private string PathFor(Guid variant) => Path.Combine(directory, variant.ToString("N") + ".grain.json");

    private static void Validate(Guid variant, GrainReceipt receipt)
    {
        var targetValid = receipt.Version switch
        {
            1 => receipt.Target is null,
            2 or 3 => receipt.Target is { IsValid: true },
            _ => false,
        };
        if (variant == Guid.Empty || receipt.Variant != variant || !targetValid
            || !receipt.Original.IsValid || !receipt.Applied.IsValid || receipt.PreviousApplied is { IsValid: false })
            throw new InvalidDataException("The native grain restore record has an invalid identity, version or value.");
    }
}
