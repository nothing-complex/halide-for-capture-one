using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Controls;

public static partial class StartupHook
{
    private static void TestNativeVariantLineage(object hosted, object panel, object window, object store)
    {
        var phase = File.ReadAllText(Path.Combine(folder, "phase.txt"));
        var output = Path.Combine(folder, "native-variant-lineage.json");
        var profile = panel.GetType().Assembly.GetType("HostProfile", true)!;
        var selection = profile.GetMethod("ReadSelection", Flags)!;
        var target = profile.GetMethod("CaptureTarget", Flags)!;
        void Select(Guid primary, params Guid[] members) => new FixtureSelection(panel, limit: 40).Select(primary, members);
        JsonNode? Read(Guid id) => Call(store, "Read", id) is { } look ? JsonSerializer.SerializeToNode(look, look.GetType()) : null;
        JsonNode? Identity(Guid id)
        {
            var path = Path.Combine(folder, "Look recovery", (string)Prop(store, "CatalogIdentity")!, $"{id:N}.identity.json");
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) : null;
        }
        object Selected() => Prop(selection.Invoke(null, new[] { window })!, "Variant")!;
        Guid Current() => (Guid)Prop(target.Invoke(null, new[] { window })!, "VariantId")!;
        var core = AppDomain.CurrentDomain.GetAssemblies().Single(assembly => assembly.GetName().Name == "P1.C1.Core");
        var nativeVariant = core.GetType("P1.C1.Core.ICoreVariant", true)!;
        var imageProperty = nativeVariant.GetProperty("CoreImage")!;
        var variantsProperty = imageProperty.PropertyType.GetProperty("CoreVariants")!;
        var uuid = nativeVariant.GetProperty("UUID")!;
        Guid[] RawVariants() => ((IEnumerable)variantsProperty.GetValue(imageProperty.GetValue(Selected()))!)
            .Cast<object>().Select(variant => (Guid)uuid.GetValue(variant)!).ToArray();
        void Execute(string name, bool multiple)
        {
            var command = Field(Field(window, "mCommands")!, name)!;
            var execute = command.GetType().GetMethod("Execute", Flags, null, new[] { typeof(bool) }, null)
                ?? throw new MissingMethodException(command.GetType().FullName, "Execute(Boolean)");
            execute.Invoke(command, new object[] { multiple });
            Call(panel, "SyncSelection");
        }

        var cloneHook = Field(hosted, "cloneHook") as IDisposable;
        Check(cloneHook is not null, "the exact native Clone callback is bound");
        if (phase == "restart")
        {
            var expected = JsonNode.Parse(File.ReadAllText(output))!.AsObject();
            var native = new HashSet<Guid>();
            foreach (var raw in expected["Sources"]!.AsArray())
            {
                var id = raw!.GetValue<Guid>();
                Select(id, id);
                native.UnionWith(RawVariants());
            }
            foreach (var entry in expected["Looks"]!.AsObject())
            {
                var id = Guid.Parse(entry.Key);
                Check(native.Contains(id) && JsonNode.DeepEquals(Read(id), entry.Value),
                    "restart retains the exact native variant and expected independent Spektrafilm look");
            }
            foreach (var entry in expected["Identities"]!.AsObject())
                Check(JsonNode.DeepEquals(Identity(Guid.Parse(entry.Key)), entry.Value),
                    "restart retains the exact native document, variant and RAW identity");
            File.WriteAllText(Path.Combine(folder, phase + ".passed"), $"PASS {checks} native variant lineage assertions");
            return;
        }

        var originals = new FixtureSelection(panel).Variants;
        Check(originals.Length == 4, "the variant lineage test uses the disposable four-RAW fixture");
        var first = originals[0];
        var second = originals[1];
        var change = Field(panel, "exposure")!;
        var toggle = (CheckBox)Field(panel, "enableSpektraFilm")!;
        void Apply(Guid id, double ev, bool enabled)
        {
            Select(id, id);
            toggle.IsChecked = true;
            change.GetType().GetProperty("Value", Flags)!.SetValue(change, ev);
            toggle.IsChecked = enabled;
        }

        Apply(first, 1.31, enabled: false);
        Apply(second, -.72, enabled: true);
        var firstLook = Read(first)!;
        var secondLook = Read(second)!;
        Select(first, first, second);
        var firstBefore = RawVariants();
        Select(second, second);
        var secondBefore = RawVariants();
        Select(first, first, second);
        Execute("CloneVariant", multiple: false);
        var one = Current();
        Check(RawVariants().Except(firstBefore).SequenceEqual(new[] { one })
            && JsonNode.DeepEquals(Read(one), firstLook) && toggle.IsChecked == false,
            "single native Clone copies the primary RAW look including its disabled master");
        var nativeExposure = nativeVariant.GetProperty("Exposure")!;
        nativeExposure.SetValue(Selected(), .5f);
        Execute("ResetVariant", multiple: false);
        Check(Current() == one && nativeExposure.GetValue(Selected()) is float updated && updated != .5f
            && JsonNode.DeepEquals(Read(one), firstLook), "native Reset resets Capture One exposure on the clone and preserves its saved Spektrafilm look");
        Select(second, second);
        Check(RawVariants().SequenceEqual(secondBefore), "single Clone honors the native Edit Selected policy");

        Select(first, first, second);
        var firstMultiBefore = RawVariants();
        Execute("CloneVariant", multiple: true);
        Select(first, first);
        var firstClone = RawVariants().Except(firstMultiBefore).Single();
        Select(second, second);
        var secondClone = RawVariants().Except(secondBefore).Single();
        Check(JsonNode.DeepEquals(Read(firstClone), firstLook) && JsonNode.DeepEquals(Read(secondClone), secondLook),
            "real multi-variant Clone inherits distinct looks by RAW and preserves each master switch");

        Select(first, first);
        var beforeNew = RawVariants();
        Execute("NewVariant", multiple: false);
        var newVariant = Current();
        Check(RawVariants().Except(beforeNew).SequenceEqual(new[] { newVariant }) && Read(newVariant) is null,
            "native New Variant has fresh Spektrafilm defaults and no inherited look");
        Apply(newVariant, 2.4, enabled: true);
        var newLook = Read(newVariant);
        var document = Field(panel, "document")!;
        var affectedVariants = core.GetType("P1.C1.Core.Selection.SelectionHelper", true)!.GetMethods(Flags)
            .Single(method => method.Name == "GetAffectedVariants" && method.GetParameters() is [var owner, _, _]
                && owner.ParameterType.IsInstanceOfType(document));
        void SetNativeExposure(Guid id, float value)
        {
            Select(id, id);
            nativeExposure.SetValue(Selected(), value);
        }
        (Guid[] Sources, Guid[] Clones) CloneSiblings(Guid primary, params Guid[] members)
        {
            Select(primary, members);
            var sources = ((IEnumerable)affectedVariants.Invoke(null, [document, true, false])!)
                .Cast<object>().Select(item => (Guid)uuid.GetValue(item)!).ToArray();
            Check(sources.Length == members.Length && sources.ToHashSet().SetEquals(members),
                "Capture One reports the full affected set before cloning siblings of one RAW");
            var before = RawVariants();
            Execute("CloneVariant", multiple: true);
            var after = RawVariants();
            Check(after.Length == before.Length + sources.Length && after.Take(before.Length).SequenceEqual(before),
                "the native command preserves the variant prefix and appends one clone per source");
            return (sources, after[before.Length..]);
        }
        SetNativeExposure(first, -.4f);
        SetNativeExposure(newVariant, .6f);
        var marked = CloneSiblings(newVariant, first, newVariant);
        for (var i = 0; i < marked.Clones.Length; i++)
        {
            var isFirst = marked.Sources[i] == first;
            Select(marked.Clones[i], marked.Clones[i]);
            Check(Equals(nativeExposure.GetValue(Selected()), isFirst ? -.4f : .6f)
                && JsonNode.DeepEquals(Read(marked.Clones[i]), isFirst ? firstLook : newLook),
                "native exposure independently identifies the source of each same-RAW film look");
        }
        SetNativeExposure(first, 0f);
        SetNativeExposure(newVariant, 0f);
        Select(first, first);
        Execute("NewVariant", multiple: false);
        var bare = Current();
        SetNativeExposure(bare, 0f);
        Check(Read(bare) is null, "the additional source has no saved film look");
        var matchingExposure = CloneSiblings(first, newVariant, bare, first);
        foreach (var (source, clone) in matchingExposure.Sources.Zip(matchingExposure.Clones))
        {
            var expected = source == first ? firstLook : source == newVariant ? newLook : null;
            Select(clone, clone);
            Check(Equals(nativeExposure.GetValue(Selected()), 0f) && JsonNode.DeepEquals(Read(clone), expected),
                "same-RAW sources with equal native exposure keep their own look or fresh default");
        }
        Check(JsonNode.DeepEquals(Read(first), firstLook) && JsonNode.DeepEquals(Read(second), secondLook)
            && JsonNode.DeepEquals(Read(newVariant), newLook), "all original variants retain their own saved look after cloning and creating variants");

        var saved = new[] { first, second, one, firstClone, secondClone, newVariant }
            .Concat(marked.Clones).Concat(matchingExposure.Clones.Where((_, i) => matchingExposure.Sources[i] != bare)).ToArray();
        var defaults = new[] { bare, matchingExposure.Clones[Array.IndexOf(matchingExposure.Sources, bare)] };
        var receipt = new JsonObject(saved.Concat(defaults).Select(id => new KeyValuePair<string, JsonNode?>(id.ToString(), Read(id))));
        var documentId = (Guid)document.GetType().GetInterface("P1.C1.Core.ModelEntities.ICaptureOneDocument")!
            .GetProperty("UUID")!.GetValue(document)!;
        var identities = new JsonObject();
        foreach (var id in saved)
        {
            Select(id, id);
            var native = target.Invoke(null, new[] { window })!;
            var proof = Identity(id);
            Check(proof is not null && proof["Version"]!.GetValue<int>() == 1
                && proof["Document"]!.GetValue<Guid>() == documentId && proof["Variant"]!.GetValue<Guid>() == id
                && Equals(proof["Image"]!.GetValue<Guid>(), Prop(native, "ImageId")),
                "the saved look records the matching live native document, variant and RAW IDs");
            identities[id.ToString()] = proof;
        }
        Check(defaults.All(id => Identity(id) is null), "default sources and clones have no inferred look identities");
        var binding = Field(cloneHook!, "binding")!;
        var callbackField = (System.Reflection.FieldInfo)binding.GetType().GetField("Callbacks", Flags)!.GetValue(null)!;
        var cloneCommand = Field(binding, "command")!;
        var wrapper = (Delegate)Field(binding, "wrapper")!;
        var original = (Delegate)Prop(binding, "Original")!;
        var previous = ((Delegate)callbackField.GetValue(cloneCommand)!).GetInvocationList();
        cloneHook!.Dispose();
        var restored = ((Delegate)callbackField.GetValue(cloneCommand)!).GetInvocationList();
        Check(previous.Count(item => item.Equals(wrapper)) == 1
            && restored.SequenceEqual(previous.Select(item => item.Equals(wrapper) ? original : item)),
            "disposing the native Clone hook restores the original callback in place");
        File.WriteAllText(output, new JsonObject { ["Sources"] = JsonSerializer.SerializeToNode(new[] { first, second }),
            ["Looks"] = receipt, ["Identities"] = identities, ["NewVariant"] = newVariant.ToString(),
            ["MarkedSiblings"] = JsonSerializer.SerializeToNode(new { marked.Sources, marked.Clones }),
            ["EqualExposureSiblings"] = JsonSerializer.SerializeToNode(new { matchingExposure.Sources, matchingExposure.Clones }),
        }.ToJsonString());
        File.WriteAllText(Path.Combine(folder, phase + ".passed"), $"PASS {checks} native variant lineage assertions");
    }
}
