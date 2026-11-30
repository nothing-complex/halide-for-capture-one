using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Controls;
using Forms = System.Windows.Forms;

public static partial class StartupHook
{
    private static async Task TestNativeQuickLook(object hosted, object panel, object spatial, object store)
    {
        var selection = new FixtureSelection(panel);
        var phase = File.ReadAllText(Path.Combine(folder, "phase.txt"));
        var ids = selection.Variants;
        Check(ids.Length == 4, "quick look fixture contains four original RAW variants");
        var toggle = (CheckBox)Field(panel, "enableSpektraFilm")!;
        var exposure = Field(panel, "exposure")!;
        JsonNode? Saved(Guid id) => Call(store, "Read", id) is { } value ? JsonSerializer.SerializeToNode(value, value.GetType()) : null;
        bool Enabled(Guid id) => Saved(id)?["Enabled"]?.GetValue<bool>() == true;
        void Select(int index, params int[] others) => selection.Select(ids[index], others.Prepend(index).Select(i => ids[i]).ToArray());
        var receipt = Path.Combine(folder, "quick-look.json");
        if (phase == "restart")
        {
            var snapshot = JsonNode.Parse(File.ReadAllText(receipt))!.AsObject();
            foreach (var id in ids)
                Check(JsonNode.DeepEquals(snapshot[id.ToString()], Saved(id)), "reopen preserves the exact saved state of " + selection.Format(id));
            Select(1);
            Check(toggle.IsChecked is true && Prop(hosted, "IsSpektraExportActive") is true, "pasted enabled look survives reopen");
            Select(2);
            Check(toggle.IsChecked is false && Saved(ids[2]) is not null, "explicitly disabled pasted look keeps its recipe on reopen");
            Select(3);
            Check(toggle.IsChecked is false && Saved(ids[3]) is null, "untouched variant stays disabled without creating a look file");
        }
        else
        {
            Select(0);
            Check(toggle.IsChecked is false && toggle.IsEnabled && Saved(ids[0]) is null
                && Prop(hosted, "IsSpektraExportActive") is false
                && ids.All(id => Call(hosted, "NeedsBatchLook", id) is false),
                "a new catalog variant starts off and both single and batch Export use ordinary routing");
            Select(1);
            Check(toggle.IsChecked is false && Saved(ids[1]) is null && Field(spatial, "enabled") is false,
                "selecting an untouched variant never turns on the Viewer film layer");
            Select(0);
            toggle.IsChecked = true;
            exposure.GetType().GetProperty("Value", Flags)!.SetValue(exposure, .93d);
            var chosen = Saved(ids[0])!;
            Check(Enabled(ids[0]) && chosen["Look"]!["Exposure"]!.GetValue<double>() == .93d,
                "enabling and editing immediately persist the current source look");
            Check(Field(hosted, "nativeClipboard") is not null, "the active host observes its own Adjustments Clipboard");
            var command = Field(Field(Field(hosted, "mainWindow")!, "mCommands")!, "CopyAdjustments")!;
            void NativeCopy() => command.GetType().GetMethod("Execute", Flags, null, Type.EmptyTypes, null)!.Invoke(command, null);
            NativeCopy();
            Select(1);
            var main = (Forms.Form)Field(hosted, "mainWindow")!;
            Check(!FilterLookKey(main, Forms.Keys.V, alt: false), "Ctrl+Shift+V remains available to Capture One");
            Check(FilterLookKey(main, Forms.Keys.V, alt: true), "Capture One's Windows message filter handles Ctrl+Alt+V");
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (!Enabled(ids[1]) || Field(panel, "batchWork") is not null)
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException("Native Copy Adjustments did not reach quick Apply. "
                        + ((TextBlock)Field(panel, "status")!).Text + " " + ((TextBlock)Field(panel, "batchStatus")!).Text);
                await Task.Delay(25);
            }
            Check(JsonNode.DeepEquals(chosen, Saved(ids[1])) && toggle.IsChecked is true
                && Call(hosted, "NeedsBatchLook", ids[1]) is true,
                "native Copy Adjustments followed by Ctrl+Alt+V pastes the entire look and enables the destination");

            var undo = Field(panel, "nativeUndo")!;
            var undoContract = undo.GetType().GetInterface("P1.C1.ModelEntities.UndoInterfaces.IUndoManager")!;
            undoContract.GetMethod("Undo", new[] { typeof(bool) })!.Invoke(undo, new object[] { true });
            Check(toggle.IsChecked is false && !Enabled(ids[1]), "one native Undo restores the destination's off state");

            Task<int> Paste(Func<int, bool> confirm) => (Task<int>)Call(panel, "ApplyQuickLookAsync", confirm)!;
            Select(1, 2);
            Check(await Paste(_ => false) == 0 && !Enabled(ids[1]) && Saved(ids[2]) is null,
                "declining quick batch Apply writes neither destination");
            var count = 0;
            Check(await Paste(targets => { count = targets; return true; }) == 2 && count == 2
                && JsonNode.DeepEquals(chosen, Saved(ids[1])) && JsonNode.DeepEquals(chosen, Saved(ids[2])),
                "one confirmed paste gives both selected RAWs the exact film, optics and enabled flag");
            undoContract.GetMethod("Undo", new[] { typeof(bool) })!.Invoke(undo, new object[] { true });
            Check(!Enabled(ids[1]) && !Enabled(ids[2]) && Enabled(ids[0]), "grouped native Undo restores both destinations without changing the source");
            Check(await Paste(_ => true) == 2, "paste can be applied again after Undo");
            Select(2);
            toggle.IsChecked = false;
            Check(Saved(ids[2]) is { } disabled && JsonNode.DeepEquals(chosen["Look"], disabled["Look"])
                && Call(hosted, "NeedsBatchLook", ids[2]) is false, "toggling off keeps the pasted recipe and routes export natively");
            Select(3);
            NativeCopy();
            Select(2);
            Check(await Paste(_ => true) == 0 && !Enabled(ids[2]), "copying native adjustments from an untouched RAW clears the previous quick film copy");
            Select(0);
            Call(panel, "CopyQuickLook");
            Select(1);
            toggle.IsChecked = false;
            Check(await Paste(_ => true) == 1 && JsonNode.DeepEquals(chosen, Saved(ids[1])),
                "dedicated Copy Look and Apply Look also work without the native clipboard");
            File.WriteAllText(receipt, new JsonObject(ids.Select(id => new System.Collections.Generic.KeyValuePair<string, JsonNode?>(
                id.ToString(), Saved(id)))).ToJsonString());
        }
        File.WriteAllText(Path.Combine(folder, phase + ".passed"), $"PASS {checks} native quick-look assertions");
    }

    private static bool FilterLookKey(Forms.Form window, Forms.Keys key, bool alt)
    {
        var prior = new byte[256];
        if (!GetKeyboardState(prior)) throw new InvalidOperationException("Cannot capture thread keyboard state.");
        var modifiers = (byte[])prior.Clone();
        foreach (var code in new[] { 0x10, 0x11, 0x12, 0xa0, 0xa1, 0xa2, 0xa3, 0xa4, 0xa5 }) modifiers[code] = 0;
        modifiers[0x11] = modifiers[0xa2] = 0x80;
        modifiers[alt ? 0x12 : 0x10] = modifiers[alt ? 0xa4 : 0xa0] = 0x80;
        try
        {
            if (!SetKeyboardState(modifiers)) throw new InvalidOperationException("Cannot set thread-local fixture modifiers.");
            var message = Forms.Message.Create(window.Handle, alt ? 0x0104 : 0x0100, (nint)key, 0);
            return Forms.Application.FilterMessage(ref message);
        }
        finally
        {
            if (!SetKeyboardState(prior)) throw new InvalidOperationException("Cannot restore thread keyboard state.");
        }
    }

    [DllImport("user32.dll")]
    private static extern bool GetKeyboardState([Out] byte[] keys);

    [DllImport("user32.dll")]
    private static extern bool SetKeyboardState(byte[] keys);
}
