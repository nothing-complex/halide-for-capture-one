using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;

internal static class HostBindingInspection
{
    internal static int Run(string hostDirectory)
    {
        var path = Path.Combine(Path.GetFullPath(hostDirectory), "CaptureOne.dll");
        using var input = File.OpenRead(path);
        var sha256 = Convert.ToHexString(SHA256.HashData(input));
        input.Position = 0;
        using var image = new PEReader(input);
        var reader = image.GetMetadataReader();
        var assembly = reader.GetAssemblyDefinition();
        if (reader.GetString(assembly.Name) != "CaptureOne")
            throw new InvalidDataException("Select an application directory containing Capture One's managed assembly.");

        var names = new SignatureNames();
        var types = reader.TypeDefinitions.ToDictionary(handle => names.GetTypeFromDefinition(reader, handle, 0));
        var findings = new List<Binding>();
        const string program = "P1.C1.Program";
        const string form = "P1.C1.MainForm";
        const string viewer = "P1.C1.Tools.Viewer.WPFViewing.CompareCapableVariantGridItem";
        const string factory = "P1.C1.Components.ExportDialog.ExportDialogFactory";
        const string dialog = "P1.C1.Components.ExportDialog.ExportDialog";

        var documentManager = Property(program, "DocumentManager", isStatic: true);
        var mainForm = Method(program, "GetMainForm", "ICaptureOneDocument");
        var compareManager = Property(program, "VariantViewToggleManager", isStatic: true);
        var compareMode = Property(viewer, "CompareMode");
        var compareView = Field(viewer, "CompareView");
        var registration = Property(form, "ExportDialogWindow", writable: true);
        var legacyField = Field(factory, "ExportDialogWindow", publicOnly: true, fieldType: dialog);
        var factoryField = Field(factory, "m_exportDialogWindow", fieldType: dialog);
        var modalShape = registration && legacyField ? "main-form-slot"
            : factoryField ? "factory-owned" : "unresolved";
        var framework = reader.AssemblyReferences.Select(reader.GetAssemblyReference)
            .Where(reference => reader.GetString(reference.Name) == "System.Runtime")
            .Select(reference => reference.Version.ToString()).FirstOrDefault();
        var complete = documentManager && mainForm && compareManager && compareMode && compareView && modalShape != "unresolved";
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Evidence = "managed metadata only",
            FileVersion = FileVersionInfo.GetVersionInfo(path).FileVersion,
            AssemblyVersion = assembly.Version.ToString(),
            AssemblySha256 = sha256,
            SystemRuntimeReference = framework,
            ExportModalShape = modalShape,
            Bindings = findings,
        }, new JsonSerializerOptions { WriteIndented = true }));
        return complete ? 0 : 1;

        bool Property(string type, string name, bool isStatic = false, bool writable = false)
        {
            var signature = Find(type, definition =>
            {
                foreach (var handle in definition.GetProperties())
                {
                    var property = reader.GetPropertyDefinition(handle);
                    if (reader.GetString(property.Name) != name) continue;
                    var accessors = property.GetAccessors();
                    if (accessors.Getter.IsNil || writable && accessors.Setter.IsNil) continue;
                    var attributes = reader.GetMethodDefinition(accessors.Getter).Attributes;
                    if (attributes.HasFlag(MethodAttributes.Static) != isStatic) continue;
                    return SignatureNames.Format(property.DecodeSignature(names, null));
                }
                return null;
            });
            return Record(type, name, "property", signature);
        }

        bool Method(string type, string name, string argument)
        {
            var signature = Find(type, definition =>
            {
                foreach (var handle in definition.GetMethods())
                {
                    var method = reader.GetMethodDefinition(handle);
                    if (reader.GetString(method.Name) != name || !method.Attributes.HasFlag(MethodAttributes.Static))
                        continue;
                    var decoded = method.DecodeSignature(names, null);
                    if (decoded.ParameterTypes is [var parameter] && parameter.EndsWith("." + argument, StringComparison.Ordinal))
                        return SignatureNames.Format(decoded);
                }
                return null;
            });
            return Record(type, name, "method", signature);
        }

        bool Field(string type, string name, bool publicOnly = false, string? fieldType = null)
        {
            var signature = Find(type, definition =>
            {
                foreach (var handle in definition.GetFields())
                {
                    var field = reader.GetFieldDefinition(handle);
                    if (reader.GetString(field.Name) != name || field.Attributes.HasFlag(FieldAttributes.Static)
                        || publicOnly && (field.Attributes & FieldAttributes.FieldAccessMask) != FieldAttributes.Public)
                        continue;
                    var decoded = field.DecodeSignature(names, null);
                    if (fieldType is null || decoded == "class " + fieldType || decoded == fieldType)
                        return decoded;
                }
                return null;
            });
            return Record(type, name, "field", signature);
        }

        string? Find(string type, Func<TypeDefinition, string?> match) =>
            types.TryGetValue(type, out var handle) ? match(reader.GetTypeDefinition(handle)) : null;

        bool Record(string owner, string name, string kind, string? signature)
        {
            findings.Add(new(owner, name, kind, signature));
            return signature is not null;
        }
    }

    private sealed record Binding(string Owner, string Name, string Kind, string? Signature);
}
