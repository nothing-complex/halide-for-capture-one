using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

public static partial class StartupHook
{
    private static async Task TestNativeLookSession(object panel, object spatial, object window, object store,
        Guid variant, object exposure, CheckBox toggle)
    {
        var phase = File.ReadAllText(Path.Combine(folder, "phase.txt"));
        var checkpoint = Path.Combine(folder, "look-session-checkpoint.json");
        var lookPath = (string)Call(store, "GetPath", variant)!;
        string Hash() => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(lookPath)));
        if (phase == "first")
        {
            toggle.IsChecked = true;
            exposure.GetType().GetProperty("Value", Flags)!.SetValue(exposure, 1.2d);
            TestProductionUndo(panel, spatial, window, store, variant, exposure);
            TestPresetHistory(panel, window, store, variant, exposure, toggle);
            await TestLockedLook(panel, store, variant, exposure, toggle);
            TestDamagedJournalPredecessor(panel, store, variant, exposure, toggle);
            TestConflictingPendingEdit(panel, store, variant, exposure, toggle);
            TestBlockedLookInputs(panel, store, variant, exposure, toggle);
            toggle.IsChecked = false;
            File.WriteAllText(checkpoint, JsonSerializer.Serialize(new { variant, hash = Hash() }));
        }
        else
        {
            using var saved = JsonDocument.Parse(File.ReadAllText(checkpoint));
            Check(saved.RootElement.GetProperty("variant").GetGuid() == variant && Equals(Prop(panel, "DisplayedVariant"), variant),
                "the restarted native panel binds the original variant");
            Check(saved.RootElement.GetProperty("hash").GetString() == Hash()
                && toggle.IsEnabled && toggle.IsChecked == false && Prop(exposure, "Value") is 1.2d,
                "the restart restores the master switch and exposure from the exact saved look");
            var edits = Field(panel, "lookEdits")!;
            Check(Call(edits, "IsDisabled", variant) is true && Prop(edits, "AwaitingRead") is false,
                "the restarted edit session adopts the writable disabled look");
        }
        File.WriteAllText(Path.Combine(folder, phase + ".passed"), $"PASS {checks} native look session assertions");
    }

    private static void TestConflictingPendingEdit(object panel, object store, Guid variant, object exposure, CheckBox toggle)
    {
        var property = exposure.GetType().GetProperty("Value", Flags)!;
        var current = (double)property.GetValue(exposure)!;
        var primary = (string)Call(store, "GetPath", variant)!;
        var pending = (string)Call(store, "GetRecoveryPath", variant)!;
        var root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
        Check(new[] { primary, pending }.All(path => Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase))
            && !File.Exists(pending), "pending-edit conflict uses only the disposable catalog's look files");
        var before = File.ReadAllBytes(primary);
        var backup = Path.Combine(folder, "look-before-pending-conflict.json");
        File.WriteAllBytes(backup, before);
        Check(File.ReadAllBytes(backup).AsSpan().SequenceEqual(before), "the disposable baseline is backed up before the conflicting edit");
        var pendingLook = JsonNode.Parse(before)!;
        pendingLook["Look"]!["Exposure"] = current + .4;
        var checkpoint = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = 1,
            CatalogKey = Prop(store, "CatalogIdentity"),
            Variant = variant,
            BaseHash = Convert.ToHexString(SHA256.HashData(before)),
            Look = pendingLook,
        });
        var outside = JsonNode.Parse(before)!;
        outside["Look"]!["Exposure"] = current - .4;
        var outsideBytes = JsonSerializer.SerializeToUtf8Bytes(outside);
        File.WriteAllBytes(primary, outsideBytes);
        File.WriteAllBytes(pending, checkpoint);
        Call(panel, "InvalidateLookSelection");
        Call(panel, "SyncSelection");
        var button = (Button)Field(panel, "recoverSavedLook")!;
        var latest = Prop(Field(panel, "lookEdits")!, "VerifiedRecoveryLook");
        Check(latest is not null && !toggle.IsEnabled && Equals(property.GetValue(exposure), current + .4)
            && button.Visibility == Visibility.Visible && Equals(button.Content, "Restore pending edit…"),
            "the native controls show the protected pending movement and offer an explicit restore");
        Check(File.ReadAllBytes(primary).SequenceEqual(outsideBytes) && File.ReadAllBytes(pending).SequenceEqual(checkpoint),
            "opening pending recovery preserves both exact files");
        Call(panel, "RecoverSelectedLook", variant, latest);
        var archive = Directory.EnumerateFiles(Path.Combine(folder, "Look recovery"), "*.json", SearchOption.AllDirectories)
            .Select(File.ReadAllBytes).ToArray();
        Check(toggle.IsEnabled && Equals(property.GetValue(exposure), current + .4) && !File.Exists(pending)
            && archive.Any(bytes => bytes.SequenceEqual(checkpoint)) && archive.Any(bytes => bytes.SequenceEqual(outsideBytes)),
            "native pending restore saves the reviewed movement and keeps both originals available");
        property.SetValue(exposure, current);
    }

    private static void TestDamagedJournalPredecessor(object panel, object store, Guid variant, object exposure, CheckBox toggle)
    {
        var value = exposure.GetType().GetProperty("Value", Flags)!;
        var latestValue = (double)value.GetValue(exposure)!;
        value.SetValue(exposure, latestValue - .4);
        value.SetValue(exposure, latestValue);
        var primary = (string)Call(store, "GetPath", variant)!;
        var journal = (string)Call(Field(store, "generationJournal")!, "PathFor", variant)!;
        Check(Path.GetFullPath(journal).StartsWith(Path.GetFullPath(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            "damaged predecessor fixture only writes the verified disposable journal");
        var latest = File.ReadAllBytes(primary);
        var damaged = File.ReadAllBytes(journal);
        var backup = Path.Combine(folder, "journal-before-predecessor-damage.bin");
        File.WriteAllBytes(backup, damaged);
        Check(File.ReadAllBytes(backup).SequenceEqual(damaged), "the intact fixture pair is preserved before damage");
        damaged[64] ^= 1;
        File.WriteAllBytes(journal, damaged);
        Call(panel, "InvalidateLookSelection");
        Call(panel, "SyncSelection");
        var recovery = (Button)Field(panel, "recoverSavedLook")!;
        var verified = Prop(Field(panel, "lookEdits")!, "VerifiedRecoveryLook");
        Check(verified is not null && (double)value.GetValue(exposure)! == latestValue
            && !toggle.IsEnabled && (string)recovery.Content == "Restore latest saved look…",
            "damaged older entry shows the exact current controls read-only and offers to restore the latest edit");
        Check(File.ReadAllBytes(journal).SequenceEqual(damaged) && File.ReadAllBytes(primary).SequenceEqual(latest),
            "previewing the verified latest look leaves the damaged journal and current mirror untouched");
        Call(panel, "RecoverSelectedLook", variant, verified);
        Check(toggle.IsEnabled && File.ReadAllBytes(primary).SequenceEqual(latest) && !File.Exists(journal)
            && Directory.EnumerateFiles(Path.Combine(folder, "Look recovery"), "*.json", SearchOption.AllDirectories)
                .Any(file => File.ReadAllBytes(file).SequenceEqual(damaged)),
            "restoring the latest look re-enables editing and preserves the exact damaged journal in the recovery archive");
    }

    private static void TestBlockedLookInputs(object panel, object store, Guid variant, object exposure, CheckBox toggle)
    {
        var path = (string)Call(store, "GetPath", variant)!;
        var original = Call(store, "Read", variant)!;
        var before = File.ReadAllBytes(path);
        var backup = Path.Combine(folder, "format-recovery-" + File.ReadAllText(Path.Combine(folder, "phase.txt")) + ".json");
        File.WriteAllBytes(backup, before);
        Check(File.ReadAllBytes(backup).SequenceEqual(before), "verified format-recovery fixture backup before corrupting the disposable file");
        var value = exposure.GetType().GetProperty("Value", Flags)!;
        var recovery = (Button)Field(panel, "recoverSavedLook")!;
        var warning = (TextBlock)Field(panel, "saveError")!;
        var future = JsonNode.Parse(before)!;
        future["Version"] = 9999;
        var oldStock = JsonNode.Parse(before)!;
        oldStock["Look"]!["Film"] = "fixture_removed_stock";
        var malformedDictionary = JsonNode.Parse(before)!;
        malformedDictionary["Look"]!["Development"] = new JsonArray(1, 2, 3);
        var cases = new[]
        {
            ("future version", "Unsupported", Encoding.UTF8.GetBytes(future.ToJsonString())),
            ("unavailable film stock", "Unsupported", Encoding.UTF8.GetBytes(oldStock.ToJsonString())),
            ("truncated UTF-8", "Recovered", new byte[] { 0x7b, 0x22, 0xf0, 0x9f, 0x92 }),
            ("malformed development dictionary", "Recovered", Encoding.UTF8.GetBytes(malformedDictionary.ToJsonString())),
            ("oversized JSON", "Recovered", Enumerable.Repeat((byte)' ', 80 * 1024).ToArray()),
        };

        void Reload()
        {
            Call(panel, "InvalidateLookSelection");
            Call(panel, "SyncSelection");
        }

        var originalExposure = (double)value.GetValue(exposure)!;
        var changedExposure = originalExposure < 1 ? originalExposure + 1.2 : originalExposure - 1.2;
        value.SetValue(exposure, changedExposure);
        var previousPath = Path.ChangeExtension(path, ".previous.look");
        Check(File.Exists(previousPath) && File.ReadAllBytes(previousPath).AsSpan(52).SequenceEqual(before)
            && !File.ReadAllBytes(path).SequenceEqual(before),
            "a genuine slider edit publishes a distinct look and keeps its previous generation");
        foreach (var (name, expectedState, rejected) in cases)
        {
            File.WriteAllBytes(path, rejected);
            Reload();
            Check(Call(store, "IsBlocked", variant) is true && !toggle.IsEnabled
                && recovery.Visibility == Visibility.Visible && warning.Visibility == Visibility.Visible,
                $"licensed panel visibly protects {name} and offers explicit recovery");
            var outcome = Call(store, "ReadOutcome", variant)!;
            Check(Prop(outcome, "State")?.ToString() == expectedState, $"the protected {name} has the intended typed outcome");
            var previous = Prop(Field(panel, "lookEdits")!, "VerifiedRecoveryLook");
            if (expectedState == "Recovered")
                Check(previous is not null && (double)value.GetValue(exposure)! == originalExposure
                    && (string)recovery.Content == "Restore previous saved look…",
                    $"{name} displays the product-managed previous values and offers explicit restore");
            else
                Check(previous is null && (string)recovery.Content == "Recover saved look…",
                    $"{name} remains unsupported even when an older look is available");
            using (var report = JsonDocument.Parse((string)Call(panel, "BuildSupportDetails")!))
                Check(report.RootElement.GetProperty("LookStorage").GetString() == "RecoveryRequired",
                    $"support status identifies the protected {name}");
            value.SetValue(exposure, 2.3);
            Check(File.ReadAllBytes(path).SequenceEqual(rejected), $"an attempted edit leaves {name} byte for byte");
            if (previous is not null)
                Call(panel, "RecoverSelectedLook", variant, previous);
            else
            {
                Call(store, "ResetBlocked", variant, original);
                Reload();
            }
            Check(toggle.IsEnabled && toggle.IsChecked == true && File.ReadAllBytes(path).SequenceEqual(before),
                $"explicit recovery restores the previous valid look after {name}");
            var archives = Directory.EnumerateFiles(Path.Combine(folder, "Look recovery"), "*.json", SearchOption.AllDirectories);
            Check(archives.Any(file => File.ReadAllBytes(file).SequenceEqual(rejected)),
                $"explicit recovery archives the original {name} bytes");
        }

        future["Version"] = 10000;
        var resetInput = Encoding.UTF8.GetBytes(future.ToJsonString());
        File.WriteAllBytes(path, resetInput);
        Reload();
        try
        {
            Check(Call(store, "IsBlocked", variant) is true
                && Prop(Field(panel, "lookEdits")!, "VerifiedRecoveryLook") is null,
                "unsupported look requires explicit reset with no compatible previous look");
            Call(panel, "RecoverSelectedLook", variant, null);
            var defaults = Field(panel, "defaultLook")!;
            var stored = Call(store, "Read", variant)!;
            var displayed = Call(panel, "CaptureLook")!;
            var expected = JsonSerializer.SerializeToNode(defaults, defaults.GetType());
            Check(toggle.IsEnabled && toggle.IsChecked == true
                && JsonNode.DeepEquals(expected, JsonSerializer.SerializeToNode(stored, stored.GetType()))
                && JsonNode.DeepEquals(expected, JsonSerializer.SerializeToNode(displayed, displayed.GetType())),
                "explicit reset publishes the exact default snapshot and binds it to the native controls");
            Check(Directory.EnumerateFiles(Path.Combine(folder, "Look recovery"), "*.json", SearchOption.AllDirectories)
                .Any(file => File.ReadAllBytes(file).SequenceEqual(resetInput)),
                "the default reset archives its exact unsupported input");
        }
        finally
        {
            if (Call(store, "IsBlocked", variant) is true)
                Call(store, "ResetBlocked", variant, original);
            else
            {
                Call(store, "Queue", variant, original);
                Call(store, "FlushVariant", variant);
            }
            Reload();
        }
    }
}
