using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Serialization;

public static partial class StartupHook
{
    private sealed record WorkspaceOrder(string Fixture, string Original, string Left, string Right,
        string[] NativeTabs, double Exposure);
    private sealed record WorkspaceCopy(WorkspaceOrder First, WorkspaceOrder Copy);

    private static async Task TestNativeWorkspaceOrder(Type hook, object hosted, string fixture)
    {
        Check(File.Exists(Path.Combine(folder, "Capture One user.config.before-proofing"))
            && File.Exists(Path.Combine(folder, "native-workspace-backup.json")),
            "custom workspace verification starts from verified settings and workspace backups");
        var manager = Field(hosted, "workspaceManager")!;
        var contract = manager.GetType().GetInterface("P1.C1.ViewModels.Workspace.IWorkspaceManager")!;
        var active = contract.GetProperty("ActiveWorkspace")!;
        var custom = contract.GetProperty("CustomWorkspaces")!;
        var workspaceContract = active.PropertyType;
        var paletteSettingsProperty = workspaceContract.GetProperty("InspectorPaletteSettings")!;
        var save = contract.GetMethod("SaveActiveWorkspace")!;
        var apply = contract.GetMethod("ApplyWorkspace")!;
        var hostedField = hook.GetField("hostedTool", Flags)!;
        var paletteField = hook.GetField("owner", Flags)!;
        var tabField = hook.GetField("tab", Flags)!;
        var phase = File.ReadAllText(Path.Combine(folder, "phase.txt"));
        var receipt = Path.Combine(folder, "native-workspace-order.json");
        var copy = fixture + "Copy";
        string FixturePath(string name) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CaptureOne", "Workspaces130", name + ".xml");

        if (phase == "first")
        {
            var original = Selector(active.GetValue(manager)!);
            Check(new[] { fixture, copy }.All(name => !File.Exists(FixturePath(name)) && !Custom().Any(item => Selector(item) == name)),
                "the native workspace command will create two uniquely named private QA workspaces");
            ProbeWorkspaceFactory(Prop(Field(hosted, "panel")!, "Document")!);
            save.Invoke(manager, new object[] { fixture });
            VerifySavedFile(fixture);
            var (palette, tab, panel) = await SwitchTo(fixture);
            var existing = Tabs(palette).Cast<object>().Where(item => !ReferenceEquals(item, tab)).ToArray();
            Check(existing.Length >= 3, "the copied workspace exposes neighboring native tool tabs");
            var left = existing[0];
            var right = existing[1];
            Call(palette, "MoveTabBefore", right, tab);
            var names = existing.Select(Name).ToArray();
            Check(ReferenceEquals(Tabs(palette)[0], left) && ReferenceEquals(Tabs(palette)[1], tab)
                && ReferenceEquals(Tabs(palette)[2], right), "Capture One moves the same Spektrafilm tab between native neighbors");

            var exposure = Field(panel, "exposure")!;
            exposure.GetType().GetProperty("Value", Flags)!.SetValue(exposure, .63d);
            var savedOrder = new WorkspaceOrder(fixture, original, Name(left), Name(right), names, .63d);
            var selected = existing[2];
            hook.GetMethod("SelectTab", Flags)!.Invoke(null, new[] { palette, selected });
            save.Invoke(manager, new object[] { fixture });
            VerifySavedFile(fixture);
            VerifyNativeLayout(savedOrder, Name(selected));
            save.Invoke(manager, new object[] { copy });
            var copiedOrder = savedOrder with { Fixture = copy };
            VerifySavedFile(copy);
            VerifyNativeLayout(copiedOrder, Name(selected));
            Check(Selector(active.GetValue(manager)!) == fixture, "native Save Workspace creates the copy without switching away");
            var copyBytes = File.ReadAllBytes(FixturePath(copy));
            VerifyOrder(await SwitchTo(copy), copiedOrder);

            var first = await SwitchTo(fixture);
            var precedingTab = Tabs(first.Palette).Cast<object>().Single(item => Name(item) == names[1]);
            var nextTab = Tabs(first.Palette).Cast<object>().Single(item => Name(item) == names[2]);
            Call(first.Palette, "MoveTabBefore", nextTab, first.Tab);
            var changedOrder = savedOrder with { Left = Name(precedingTab), Right = Name(nextTab) };
            VerifyOrder(first, changedOrder);
            save.Invoke(manager, new object[] { fixture });
            Check(File.ReadAllBytes(FixturePath(copy)).SequenceEqual(copyBytes),
                "changing and saving the source workspace leaves the copied native workspace byte exact");
            File.Copy(FixturePath(copy), Path.Combine(folder, "saved-native-workspace.xml"));
            File.WriteAllText(receipt, JsonSerializer.Serialize(new WorkspaceCopy(changedOrder, copiedOrder)));

            _ = await SwitchTo(original);
            VerifyOrder(await SwitchTo(fixture), changedOrder);
            VerifyOrder(await SwitchTo(copy), copiedOrder);
        }
        else
        {
            var expected = JsonSerializer.Deserialize<WorkspaceCopy>(File.ReadAllText(receipt))!;
            Check(expected.First.Fixture == fixture && expected.Copy.Fixture == copy,
                "restart uses the exact workspace and placement fixture from the first process");
            VerifySavedFile(fixture);
            VerifySavedFile(copy);
            VerifyNativeLayout(expected.First);
            VerifyNativeLayout(expected.Copy);
            VerifyOrder(await SwitchTo(fixture), expected.First);
            VerifyOrder(await SwitchTo(copy), expected.Copy);
        }

        File.WriteAllText(Path.Combine(folder, phase + ".passed"), $"PASS {checks} native workspace order assertions");

        object[] Custom() => ((IEnumerable)custom.GetValue(manager)!).Cast<object>().ToArray();
        string Selector(object workspace) => Equals(Prop(workspace, "Name"), "CustomWorkspace")
            ? (string)Prop(workspace, "Text")! : (string)Prop(workspace, "Name")!;
        static IList Tabs(object palette) => (IList)Prop(palette, "Tabs")!;
        static string Name(object tab) => (string)Prop(tab, "Name")!;

        void VerifySavedFile(string name)
        {
            var fixturePath = FixturePath(name);
            Check(File.Exists(fixturePath) && !File.GetAttributes(fixturePath).HasFlag(FileAttributes.ReparsePoint),
                "Capture One wrote the regular XML file for the uniquely named fixture workspace");
            var savedXml = File.ReadAllText(fixturePath);
            File.WriteAllText(Path.Combine(folder, $"{phase}-{(name == copy ? "copied" : "source")}-workspace-under-test.xml"), savedXml);
            Check(!savedXml.Contains("Spektrafilm for Capture One", StringComparison.Ordinal)
                && !savedXml.Contains("DummyInspectorTool", StringComparison.Ordinal),
                "the actual Capture One workspace file contains no transient Spektrafilm tab or injected tool");
        }

        void VerifyNativeLayout(WorkspaceOrder expected, string? selected = null)
        {
            var saved = Custom().Single(item => Selector(item) == expected.Fixture);
            var settings = paletteSettingsProperty.GetValue(saved)!;
            var serializedTabs = ((IEnumerable)Prop(settings, "PaletteTabs")!).Cast<object>().ToArray();
            Check(serializedTabs.Select(Name).SequenceEqual(expected.NativeTabs),
                "the saved native workspace retains the original order and identities of its other tabs");
            if (selected is null) return;
            var index = (int)Prop(settings, "SelectedTab")!;
            Check(index >= 0 && index < serializedTabs.Length && Name(serializedTabs[index]) == selected,
                "removing the transient tab from the native save retains the selected native tab");
        }

        void VerifyOrder((object Palette, object Tab, object Panel) live, WorkspaceOrder expected)
        {
            var tabs = Tabs(live.Palette);
            var index = tabs.IndexOf(live.Tab);
            Check(index > 0 && index + 1 < tabs.Count && Name(tabs[index - 1]!) == expected.Left
                && Name(tabs[index + 1]!) == expected.Right && tabs.Cast<object>().Count(item => item.GetType() == live.Tab.GetType()) == 1,
                "opening the native workspace restores one Spektrafilm tab between the saved native neighbors");
            Check(Equals(Prop(Field(live.Panel, "exposure")!, "Value"), expected.Exposure)
                && Prop(live.Panel, "ExportBridgeStatus")?.ToString() == "Connected",
                "the restored layout retains the exact saved image look and native Export binding");
        }

        async Task<(object Palette, object Tab, object Panel)> SwitchTo(string selector)
        {
            if (Selector(active.GetValue(manager)!) != selector) apply.Invoke(manager, new object[] { selector });
            var started = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(15))
            {
                if (Selector(active.GetValue(manager)!) == selector && hostedField.GetValue(null) is { } current
                    && Field(current, "workspaceKey") is string key && (
                        Equals(Prop(active.GetValue(manager)!, "Name"), "CustomWorkspace")
                            ? key.EndsWith("|CustomWorkspace|" + selector, StringComparison.Ordinal)
                            : key.EndsWith("|" + selector, StringComparison.Ordinal))
                    && Field(current, "panel") is { } panel && Prop(panel, "StocksReady") is true
                    && paletteField.GetValue(null) is { } palette && tabField.GetValue(null) is { } tab && Tabs(palette).Contains(tab))
                    return (palette, tab, panel);
                await Task.Delay(75);
            }
            throw new TimeoutException("The native workspace did not settle on the selected preset.");
        }
    }

    private static void ProbeWorkspaceFactory(object document)
    {
        var app = AppDomain.CurrentDomain.GetAssemblies().Single(assembly => assembly.GetName().Name == "CaptureOne");
        var program = app.GetType("P1.C1.Program", true)!;
        var normal = program.GetProperty("InspectorToolFactory", Flags)!.GetValue(null)!;
        var factoryType = normal.GetType();
        var probeFactory = Activator.CreateInstance(factoryType, nonPublic: true)!;
        var dummy = app.GetType("P1.C1.Controls.Inspector.Dummy.DummyInspectorTool", true)!;
        var baseConstructor = dummy.GetConstructors().Single();
        var factoryCreate = factoryType.GetMethod("CreateInspectorTool", Flags)!;
        var inputs = factoryCreate.GetParameters();

        // A harmless native WPF tool with the factory's requested constructor.
        // Registration is scoped to the disposable factory, outside Program.
        var dynamicAssembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("SpektrafilmWorkspaceAudit"), AssemblyBuilderAccess.Run);
        var type = dynamicAssembly.DefineDynamicModule("WorkspaceAudit").DefineType(
            "Spektrafilm.Audit.WorkspaceProbeTool", TypeAttributes.Public | TypeAttributes.Sealed, dummy);
        var constructor = type.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard,
            [inputs[1].ParameterType, baseConstructor.GetParameters()[0].ParameterType, inputs[2].ParameterType]);
        var code = constructor.GetILGenerator();
        code.Emit(OpCodes.Ldarg_0);
        code.Emit(OpCodes.Ldarg_2);
        code.Emit(OpCodes.Call, baseConstructor);
        code.Emit(OpCodes.Ret);
        var toolType = type.CreateType()!;
        var register = factoryType.GetMethods(Flags).Single(method => method.Name == "RegisterInspectorTool"
            && method.IsGenericMethodDefinition && method.GetParameters().Length == 4).MakeGenericMethod(toolType);
        var signature = register.GetParameters();
        register.Invoke(probeFactory, ["Spektrafilm workspace audit", Array.Empty<string>(),
            Enum.ToObject(signature[2].ParameterType, 0), Array.CreateInstance(signature[3].ParameterType.GetElementType()!, 0)]);
        Check(Equals(Call(probeFactory, "GetInspectorToolType", toolType.Name), toolType)
            && Call(probeFactory, "GetInspectorToolType", toolType.FullName) is null,
            "the native registry resolves only the short CLR name for the namespaced tool prototype");

        var settingsType = app.GetType("P1.C1.Tools.InspectorToolSettings", true)!;
        var loader = app.GetType("P1.C1.Tools.InspectorToolSettingsFactory", true)!
            .GetMethod("CreateInspectorTool_ForTestingOnly", Flags)!;
        var area = Enum.Parse(loader.GetParameters()[3].ParameterType, "ScrollableArea");
        var settings = Activator.CreateInstance(settingsType, toolType)!;
        Check(Equals(Prop(settings, "Name"), toolType.Name), "the native tool settings record only the short CLR name");
        var serializer = new XmlSerializer(settingsType);
        var filename = Path.Combine(folder, "probe-native-tool-settings.xml");
        using (var file = File.Create(filename)) serializer.Serialize(file, settings);
        using var source = File.OpenRead(filename);
        var restored = serializer.Deserialize(source);
        Check(loader.Invoke(null, [restored, document, normal, area]) is null,
            "Capture One's ordinary workspace loader skips the unregistered probe identity in the XML");
        try
        {
            using var instance = (IDisposable)loader.Invoke(null, [restored, document, probeFactory, area])!;
            Check(instance.GetType() == toolType, "the isolated workspace loader instantiates the registered probe");
        }
        catch (TargetInvocationException error) when (
            error.GetBaseException().Message.Contains(toolType.FullName!, StringComparison.Ordinal)
            && error.GetBaseException().Message.Contains("inspectortoolwpf.xaml", StringComparison.Ordinal))
        {
            File.WriteAllText(Path.Combine(folder, "probe-native-tool-load-refusal.txt"), error.ToString());
            Check(true, "the registered external subclass reaches Capture One's native tool resource guard");
        }
    }
}
