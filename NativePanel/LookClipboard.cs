using System;
using System.IO;
using System.Text.Json.Serialization;

internal sealed record CopiedLook([property: JsonRequired] int Version, [property: JsonRequired] LookSections Sections,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LookSettings? Film,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SpatialPreview.Settings? Optics,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GrainControls? Grain,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Enabled)
{
    internal LookPreset ToPreset(VariantLook defaults) => new(Film ?? defaults.Look, Optics, SchemaVersion: 2, Enabled: Enabled, Grain: Grain);

    internal void Validate()
    {
        if (Version != 1 || Sections == LookSections.None || (Sections & ~LookSections.All) != 0
            || Sections.HasFlag(LookSections.Film) != (Film is not null)
            || Sections.HasFlag(LookSections.Optics) != (Optics is not null)
            || Sections.HasFlag(LookSections.Grain) != (Grain is not null)
            || Sections.HasFlag(LookSections.Enabled) != (Enabled is not null))
            throw new InvalidDataException("The copied Spektrafilm settings have an invalid version or section list.");
        if (Film is not null) LookStateValidation.ValidateLook(Film);
        if (Optics is not null) LookStateValidation.ValidateOptics(Optics);
        LookStateValidation.ValidateGrain(Grain);
    }
}

internal sealed class LookClipboard(string path)
{
    internal CopiedLook? Read()
    {
        try
        {
            var value = PanelFiles.ReadPreset<CopiedLook>(path);
            value.Validate();
            return value;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static CopiedLook Capture(VariantLook look, LookSections sections)
    {
        var value = new CopiedLook(1, sections,
            sections.HasFlag(LookSections.Film) ? look.Look : null,
            sections.HasFlag(LookSections.Optics) ? look.Optics : null,
            sections.HasFlag(LookSections.Grain) ? look.Grain : null,
            sections.HasFlag(LookSections.Enabled) ? look.Enabled : null);
        value.Validate();
        return value;
    }

    internal void Write(VariantLook look, LookSections sections)
    {
        var value = Capture(look, sections);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = PanelFiles.EncodeCompactPreset(value);
        PanelFiles.WriteAtomically(path, stream => stream.Write(bytes), discardOnProcessExit: true);
    }
}
