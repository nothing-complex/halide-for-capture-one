using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Controls;

public static partial class StartupHook
{
    private static void SaveGrainFixtureImages(object panel)
    {
        var document = Field(panel, "document")!;
        var catalog = document.GetType().GetInterface("P1.C1.Core.ModelEntities.ICaptureOneDocument")!;
        var save = catalog.GetMethod("SaveDirtyImages", Type.EmptyTypes)
            ?? throw new MissingMethodException(catalog.FullName, "SaveDirtyImages()");
        save.Invoke(document, null);
    }

    private static void ProbeNativeGrainNotifications(Assembly plugin, object window, Guid id)
    {
        var exportSource = plugin.GetType("HostImageSource", true)!;
        var revision = exportSource.GetMethod("GetRevision", Flags)!;
        string ReadRevision() => revision.Invoke(null, new[] { window, (object)id })!.ToString()!;
        var profile = plugin.GetType("HostProfile", true)!;
        var selection = profile.GetMethod("ReadSelection", Flags)!.Invoke(null, new[] { window })!;
        var variant = Prop(selection, "Variant")!;
        var core = variant.GetType().GetInterface("P1.C1.Core.ICoreVariant")!;
        var settings = core.GetProperty("Settings")!.GetValue(variant)!;
        var observation = core.GetInterfaces().Single(type => type.Name == "INotifyPropertyChangedWithOldNewChangeNotification");
        var changed = observation.GetEvent("PropertyChangedOldNewVal")!;
        var fromVariant = new NativePropertyTransitions();
        var fromSettings = new NativePropertyTransitions();
        var variantHandler = changed.EventHandlerType!;
        var callback = typeof(NativePropertyTransitions).GetMethod(nameof(NativePropertyTransitions.Observe))!;
        var variantListener = Delegate.CreateDelegate(variantHandler, fromVariant, callback);
        var settingsListener = Delegate.CreateDelegate(variantHandler, fromSettings, callback);
        changed.AddEventHandler(variant, variantListener);
        try
        {
            changed.AddEventHandler(settings, settingsListener);
            try
            {
                var grains = RoundTrip("FilmGrainAmount", low: 31f, high: 59f);
                var exposure = RoundTrip("Exposure", low: -0.25f, high: 0.35f);
                var granularity = RoundTrip("FilmGrainGranularity", low: 31f, high: 59f);
                var sharpening = RoundTrip("UnsharpMaskAmount", low: 31f, high: 59f);
                File.WriteAllText(Path.Combine(folder, "native-grain-transitions.json"), JsonSerializer.Serialize(new
                {
                    grains, exposure, granularity, sharpening,
                }, new JsonSerializerOptions { WriteIndented = true }));
                Check(grains.OriginalValueRestored && exposure.OriginalValueRestored && granularity.OriginalValueRestored
                    && sharpening.OriginalValueRestored,
                    "native notification probe restores each independently observed setting");
            }
            finally { changed.RemoveEventHandler(settings, settingsListener); }
        }
        finally { changed.RemoveEventHandler(variant, variantListener); }

        object Read(string name) => core.GetProperty(name)!.GetValue(variant)!;
        NativePropertyRoundTrip RoundTrip(string name, float low, float high)
        {
            fromVariant.Changes.Clear();
            fromSettings.Changes.Clear();
            var property = core.GetProperty(name)!;
            var original = (float)Read(name);
            var before = ReadRevision();
            string edited;
            try
            {
                property.SetValue(variant, original == low ? high : low);
                edited = ReadRevision();
            }
            finally { property.SetValue(variant, original); }
            var returned = ReadRevision();
            return new(Read(name).Equals(original), before, edited, returned, fromVariant.Changes.ToArray(), fromSettings.Changes.ToArray());
        }
    }

    private sealed record NativePropertyRoundTrip(bool OriginalValueRestored, string Before, string Edited, string Returned,
        string[] VariantEvents, string[] SettingsEvents);

    private sealed class NativePropertyTransitions
    {
        internal List<string> Changes { get; } = new();
        public void Observe(object sender, string name, object? oldValue, object? newValue)
        {
            Changes.Add($"{name}: {oldValue} -> {newValue}");
        }
    }

    private static async Task TestNativeGrainOutsideEditRestart(Type grain, object window, object panel, object store,
        Guid primary, bool restart)
    {
        var selection = new FixtureSelection(panel);
        var variant = selection.Variants.First(id => id != primary);
        selection.Select(variant, variant);
        try
        {
            var reads = grain.GetMethod("Read", Flags)!;
            var hasApplied = grain.GetMethod("HasApplied", Flags)!;
            var receiptStore = Prop(store, "GrainReceipts")!;
            var evidence = Path.Combine(folder, "grain-outside-values.json");
            var current = reads.Invoke(null, new[] { window })!;
            string Serialize(object values) => JsonSerializer.Serialize(values, values.GetType());
            if (restart)
            {
                Check(Equals(Prop(Call(receiptStore, "Read", variant)!, "Version"), 3)
                    && Serialize(current) == File.ReadAllText(evidence)
                    && hasApplied.Invoke(null, new[] { window, store, (object)variant }) is false,
                    "a fresh Capture One process refuses Restore at the exact same values after a recorded outside edit");
                return;
            }
            grain.GetMethod("Apply", Flags)!.Invoke(null, new[] { window, store, (object)variant, 2, 43d, 61d });
            var nativeVariant = grain.Assembly.GetType("HostProfile", true)!.GetMethod("ReadSelection", Flags)!
                .Invoke(null, new[] { window })!;
            var native = Prop(nativeVariant, "Variant")!;
            var core = native.GetType().GetInterface("P1.C1.Core.ICoreVariant")!;
            var amount = core.GetProperty("FilmGrainAmount")!;
            var applied = reads.Invoke(null, new[] { window })!;
            var key = (string)Prop(store, "CatalogIdentity")!;
            var path = Path.Combine(folder, "Look recovery", key, $"{variant:N}.grain.json");
            var before = File.ReadAllBytes(path);
            using (var locked = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                amount.SetValue(native, 63f);
                amount.SetValue(native, 43f);
            }
            Check(before.SequenceEqual(File.ReadAllBytes(path))
                && hasApplied.Invoke(null, new[] { window, store, (object)variant }) is false,
                "an exclusive Windows lock leaves the receipt bytes intact and denies Restore immediately");
            // Leave the variant while its recovery write is still pending.
            selection.Select(primary, primary);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!Equals(Prop(Call(receiptStore, "Read", variant)!, "Version"), 3) && DateTime.UtcNow < deadline)
                await Task.Delay(50);
            selection.Select(variant, variant);
            Check(Equals(Prop(Call(receiptStore, "Read", variant)!, "Version"), 3)
                && Serialize(reads.Invoke(null, new[] { window })!) == Serialize(applied)
                && hasApplied.Invoke(null, new[] { window, store, (object)variant }) is false,
                "the queued restriction retries after unlock even when another variant is selected");
            File.WriteAllText(evidence, Serialize(applied));
        }
        finally { selection.Select(primary, primary); }
    }

    private static void TestCollapsedGrainObservation(Type grain, object window, object panel, object store, Guid primary, bool restart)
    {
        var selection = new FixtureSelection(panel);
        var variant = selection.Variants.Where(id => id != primary).Skip(1).First();
        ((Expander)Field(panel, "nativeGrainSection")!).IsExpanded = false;
        selection.Select(variant, variant);
        try
        {
            if (!restart)
            {
                grain.GetMethod("Apply", Flags)!.Invoke(null, new[] { window, store, (object)variant, 2, 44d, 62d });
                return;
            }
            var selectionInfo = grain.Assembly.GetType("HostProfile", true)!.GetMethod("ReadSelection", Flags)!
                .Invoke(null, new[] { window })!;
            var native = Prop(selectionInfo, "Variant")!;
            var amount = native.GetType().GetInterface("P1.C1.Core.ICoreVariant")!.GetProperty("FilmGrainAmount")!;
            var receipts = Prop(store, "GrainReceipts")!;
            Check(Equals(Prop(Call(receipts, "Read", variant)!, "Version"), 2),
                "the third variant has the previous session's active grain receipt");
            var prior = (float)amount.GetValue(native)!;
            amount.SetValue(native, prior == 54f ? 44f : 54f);
            amount.SetValue(native, prior);
            Check(Equals(Prop(Call(receipts, "Read", variant)!, "Version"), 3),
                "selecting a variant observes its first outside edit with the Spektrafilm grain controls collapsed");
        }
        finally { selection.Select(primary, primary); }
    }

    private static void TestNativeGrainReceiptIdentity(Type grain, object window, object panel, object store, Guid variant,
        Button apply, Button restore, TextBlock effective)
    {
        var key = (string)Prop(store, "CatalogIdentity")!;
        var path = Path.Combine(folder, "Look recovery", key, $"{variant:N}.grain.json");
        var bytes = File.ReadAllBytes(path);
        var selector = grain.Assembly.GetType("HostProfile", true)!.GetMethod("ReadSelection", Flags)!;
        var selected = selector.Invoke(null, new[] { window })!;
        var nativeDocument = (Guid)Prop(Prop(selected, "Document")!, "UUID")!;
        var nativeImage = (Guid)Prop(Prop(Prop(selected, "Variant")!, "CoreImage")!, "UUID")!;
        var current = grain.GetMethod("Read", Flags)!.Invoke(null, new[] { window });
        var receipt = JsonNode.Parse(bytes)!.AsObject();
        Check(receipt["Version"]!.GetValue<int>() == 2 && receipt["Target"]!["Document"]!.GetValue<Guid>() == nativeDocument
            && receipt["Target"]!["Image"]!.GetValue<Guid>() == nativeImage,
            "the saved grain receipt identifies this exact native catalog and source image");

        try
        {
            foreach (var field in new[] { "Document", "Image" })
            {
                var foreign = receipt.DeepClone();
                foreign["Target"]![field] = Guid.NewGuid();
                var altered = System.Text.Encoding.UTF8.GetBytes(foreign.ToJsonString());
                File.WriteAllBytes(path, altered);
                Call(panel, "RefreshNativeGrain", true);
                Check(!apply.IsEnabled && !restore.IsEnabled && effective.Text.Contains("different Capture One catalog or source image", StringComparison.Ordinal),
                    $"the native grain tool explains and blocks a mismatched {field} identity");
                Reject("Apply", new[] { window, store, (object)variant, 2, 88d, 67d });
                Reject("Restore", new[] { window, store, (object)variant });
                Check(Equals(current, grain.GetMethod("Read", Flags)!.Invoke(null, new[] { window }))
                    && altered.SequenceEqual(File.ReadAllBytes(path)),
                    $"blocked grain commands preserve the native values and exact {field} receipt bytes");
            }
        }
        finally
        {
            File.WriteAllBytes(path, bytes);
            Call(panel, "RefreshNativeGrain", true);
        }
        Check(apply.IsEnabled && restore.IsEnabled, "the original identity restores the native grain commands");

        void Reject(string operation, object[] args)
        {
            try
            {
                grain.GetMethod(operation, Flags)!.Invoke(null, args);
                throw new InvalidOperationException(operation + " accepted another native grain identity.");
            }
            catch (TargetInvocationException error) when (error.InnerException is InvalidOperationException invalid
                && invalid.Message.Contains("different Capture One catalog or source image", StringComparison.Ordinal)) { }
        }
    }

    private static void TestNativeGrainFaultBoundaries(Type grain, object window, object panel, object store, Guid variant)
    {
        var selection = new FixtureSelection(panel);
        var alternate = selection.Variants.First(id => id != variant);
        var profile = grain.Assembly.GetType("HostProfile", true)!;
        var readSelection = profile.GetMethod("ReadSelection", Flags)!;
        object Selected() => Prop(readSelection.Invoke(null, new[] { window })!, "Variant")!;
        var native = Selected();
        var type = native.GetType().GetInterface("P1.C1.Core.ICoreVariant")!;
        var settings = new[] { "FilmGrainType", "FilmGrainGranularity", "FilmGrainAmount" }
            .Select(name => type.GetProperty(name)!).ToArray();
        object?[] Read(object item) => settings.Select(property => property.GetValue(item)).ToArray();
        var original = Read(native);
        var changed = new object[]
        {
            Enum.ToObject(settings[0].PropertyType, Convert.ToInt32(original[0]) == 2 ? 3 : 2),
            (float)original[1]! < 65 ? 85f : 40f,
            (float)original[2]! < 65 ? 80f : 42f,
        };
        var manager = Field(panel, "nativeUndo")!;
        var model = AppDomain.CurrentDomain.GetAssemblies().Single(item => item.GetName().Name == "P1.C1.ModelEntities");
        var history = model.GetType("P1.C1.ModelEntities.UndoInterfaces.IUndoManager", true)!;
        var grouping = model.GetType("P1.C1.ModelEntities.UndoInterfaces.IGroupingUndoManager", true)!;
        var name = history.GetProperty("TryGetUndoActionName")!;
        var beforeUndo = name.GetValue(manager);
        var open = grouping.GetMethod("NoUndoScope")!;
        var close = open.ReturnType.GetMethod("EndScope")!;
        Action OpenScope()
        {
            var scope = open.Invoke(manager, new object[] { "Spektrafilm disposable grain fault fixture" })!;
            return () => close.Invoke(scope, null);
        }
        var receipts = Prop(store, "GrainReceipts")!;
        var baselineReceipt = Call(receipts, "Read", variant);
        var observation = grain.GetMethod("Observe", Flags)!.Invoke(null, new[] { readSelection.Invoke(null, new[] { window }), receipts })!;
        var transaction = grain.Assembly.GetType("NativeAdjustmentTransaction", true)!;
        var execute = transaction.GetMethod("Execute", Flags)!;
        var step = transaction.GetNestedType("Step", BindingFlags.NonPublic)!;
        var constructor = step.GetConstructor(Flags, null, new[] { typeof(string), typeof(Action), typeof(Action) }, null)!;

        void Inject(int setter, bool switchVariant, bool failClose)
        {
            var steps = Array.CreateInstance(step, settings.Length);
            for (var index = 0; index < settings.Length; index++)
            {
                var position = index;
                Action apply = () =>
                {
                    settings[position].SetValue(native, changed[position]);
                    if (position == setter) throw new IOException("Synthetic failure after a real native setter");
                    if (position == 0 && switchVariant) selection.Select(alternate, alternate);
                };
                Action restore = () => settings[position].SetValue(native, original[position]);
                steps.SetValue(constructor.Invoke(new object[] { settings[position].Name, apply, restore }), index);
            }
            Action end = OpenScope();
            Action closeWithFault = () =>
            {
                end();
                if (failClose) throw new IOException("Synthetic failure after real native scope close");
            };
            Action<Action> compensate = restore =>
            {
                var endCompensation = OpenScope();
                try { restore(); }
                finally { endCompensation(); }
            };
            Action guard = () =>
            {
                if (selection.Identity(Selected()) != variant)
                    throw new OperationCanceledException("The real primary variant changed during the native transaction.");
            };
            Action change = () =>
            {
                try
                {
                    execute.Invoke(null, new object?[] { steps, closeWithFault, compensate, guard, null });
                    throw new InvalidOperationException("The native grain transaction lost its injected failure.");
                }
                catch (TargetInvocationException error) when (error.InnerException is IOException or OperationCanceledException) { }
            };
            Call(observation, "RunOwned", change);
        }

        for (var index = 0; index < settings.Length; index++)
        {
            Inject(index, switchVariant: false, failClose: false);
            Check(Read(native).SequenceEqual(original), $"fault after real {settings[index].Name} setter restores all native grain values");
        }
        Inject(-1, switchVariant: false, failClose: true);
        Check(Read(native).SequenceEqual(original), "compensation in an actual Capture One no-undo scope restores values after a close fault");

        var restoreSelection = OpenScope();
        try
        {
            selection.Select(alternate, alternate);
            var other = Selected();
            var untouched = Read(other);
            try
            {
                grain.GetMethod("Apply", Flags)!.Invoke(null, new[] { window, store, (object)variant, 2, 88d, 67d });
                throw new InvalidOperationException("Native grain accepted a stale variant.");
            }
            catch (TargetInvocationException error) when (error.InnerException is InvalidOperationException) { }
            selection.Select(variant, variant);
            Inject(-1, switchVariant: true, failClose: false);
            Check(selection.Identity(Selected()) == alternate && Read(native).SequenceEqual(original) && Read(other).SequenceEqual(untouched),
                "changing to another real variant stops subsequent setters and rollback only touches the captured variant");
        }
        finally
        {
            selection.Select(variant, variant);
            restoreSelection();
        }
        Check(Equals(beforeUndo, name.GetValue(manager)) && Equals(baselineReceipt, Call(receipts, "Read", variant)),
            "fault fixtures and stale selection rejection preserve native Undo and the captured ownership receipt");
    }
}
