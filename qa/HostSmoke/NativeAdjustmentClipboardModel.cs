using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;

public static partial class StartupHook
{
    private static void TestNativeAdjustmentClipboardModel(Assembly panel, object window)
    {
        var core = AppDomain.CurrentDomain.GetAssemblies().Single(item => item.GetName().Name == "P1.C1.Core");
        var host = window.GetType().Assembly;
        var selection = panel.GetType("HostProfile", true)!.GetMethod("ReadSelection", Flags)!.Invoke(null, new[] { window })!;
        var variant = Prop(selection, "Variant")!;
        var engine = core.GetType("P1.C1.Core.ICoreVariant", true)!.GetProperty("ProcessingEngine")!.GetValue(variant)!;
        var listType = core.GetType("P1.C1.Core.Adjustments.AdjustmentsClipboardEntryList", true)!;
        var entryType = core.GetType("P1.C1.Core.Adjustments.Entries.AdjustmentsClipboardEntry", true)!;
        var model = host.GetType("P1.C1.Tools.Adjustments.AdjustmentModel", true)!;
        var groups = (IEnumerable)model.GetMethod("CreateGroups", Flags)!.Invoke(null, new object?[] { null, null, false, false, false })!;
        var known = groups.Cast<object>().SelectMany(group => (string[])Prop(group, "Properties")!).First();
        var specimenType = core.GetType("P1.C1.Core.Adjustments.Entries.AdjustmentsClipboardListMetadataEntry", true)!;
        var native = Activator.CreateInstance(specimenType, known, false)!;
        const string name = "Spektrafilm for Capture One";
        // This record is inert. The fixture never assigns its list to the global clipboard or calls Paste.
        var custom = Activator.CreateInstance(specimenType, name, false)!;
        var active = entryType.GetProperty("IsActive")!;
        active.SetValue(native, true);
        active.SetValue(custom, true);
        var temporary = Activator.CreateInstance(listType, engine)!;
        var add = listType.GetMethod("Add", Flags, null, new[] { entryType }, null)!;
        add.Invoke(temporary, new[] { native });
        add.Invoke(temporary, new[] { custom });
        var buildTree = model.GetMethod("CreateCheckboxTreeViewModel", Flags)!;
        object Build(string[]? include) => buildTree.Invoke(null, new object?[] { temporary, include, null, false, false, false })!;
        static object[] Children(object node) => ((IEnumerable)Prop(node, "Children")!).Cast<object>().ToArray();
        static IEnumerable<object> Walk(object node) => Children(node).SelectMany(child => Walk(child).Prepend(child));
        static object? Entry(object node) => node.GetType().GetField("m_adjustmentsClipboardEntry", Flags)?.GetValue(node);
        var root = Build(null);
        var standardRows = Walk(root).Select(Entry).Where(item => item is not null).ToArray();
        Check(standardRows.Contains(native), "the real native builder includes a recognized clipboard key");
        var filteredRows = Walk(Build(new[] { name })).Select(Entry).ToArray();
        Check(!standardRows.Contains(custom) && !filteredRows.Contains(custom),
            "an arbitrary new clipboard entry is absent from the normal and include-filtered native trees");

        File.WriteAllText(Path.Combine(folder, "native-adjustment-clipboard-model.json"), JsonSerializer.Serialize(new
        {
            knownKey = known,
            standardBuilderContainsKnownKey = standardRows.Contains(native),
            standardBuilderContainsCustom = standardRows.Contains(custom),
            filteredBuilderContainsCustom = filteredRows.Contains(custom),
        }));
        File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} native adjustment clipboard model assertions");
    }
}
