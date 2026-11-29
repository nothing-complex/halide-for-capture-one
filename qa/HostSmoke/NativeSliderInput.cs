using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

public static partial class StartupHook
{
    private static async Task TestNativeSliderInput(Type hook, object panel, object store, Guid variant, object exposure)
    {
        if (Field(exposure, "control") is not Control control) return;
        var palette = hook.GetField("owner", Flags)!.GetValue(null)!;
        var priorTab = Prop(palette, "Current");
        var ownTab = hook.GetField("tab", Flags)!.GetValue(null)!;
        var select = hook.GetMethod("SelectTab", Flags)!;
        var value = exposure.GetType().GetProperty("Value", Flags)!;
        var original = (double)value.GetValue(exposure)!;
        var saveError = (TextBlock)Field(panel, "saveError")!;

        void Confirm(double expected, string action)
        {
            var saved = Prop(Prop(Call(store, "Read", variant)!, "Look")!, "Exposure");
            Check(Equals(value.GetValue(exposure), expected) && Equals(saved, expected)
                && saveError.Visibility != Visibility.Visible, $"{action} (expected {expected}, slider {value.GetValue(exposure)}, saved {saved})");
        }

        try
        {
            select.Invoke(null, new[] { palette, ownTab });
            await control.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            control.ApplyTemplate();
            var label = (FrameworkElement)Prop(control, "Label")!;
            var slider = (FrameworkElement)Prop(control, "Slider")!;
            var input = (Control)Prop(control, "Input")!;
            Check(control.IsVisible && control.IsEnabled && label.IsVisible && slider.IsVisible,
                "Capture One created the visible native slider label, track and numeric editor");
            var clickCount = typeof(MouseButtonEventArgs).GetProperty("ClickCount", Flags)!.GetSetMethod(nonPublic: true)!;
            void DoubleClick(FrameworkElement target)
            {
                var click = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = Mouse.PreviewMouseDownEvent,
                    Source = target,
                };
                clickCount.Invoke(click, new object[] { 2 });
                target.RaiseEvent(click);
            }

            value.SetValue(exposure, 1.4);
            DoubleClick(label);
            Confirm(0, "native label double click resets film exposure and durably saves its default");
            value.SetValue(exposure, -1.1);
            DoubleClick(slider);
            Confirm(0, "native slider track double click resets film exposure and durably saves its default");

            input.ApplyTemplate();
            var editor = FindEditor(input) ?? throw new InvalidOperationException("The live native slider has no numeric text box.");
            editor.Focus();
            var presentation = PresentationSource.FromVisual(editor)
                ?? throw new InvalidOperationException("The numeric editor is detached from the native presentation source.");
            Check(AutomationProperties.GetName(control) == "Film exposure" && AutomationProperties.GetHelpText(control).Contains("Double-click", StringComparison.Ordinal),
                "visible film slider provides its full accessible name and reset instructions");
            var peer = UIElementAutomationPeer.CreatePeerForElement(editor);
            Check(peer?.GetPattern(PatternInterface.Value) is System.Windows.Automation.Provider.IValueProvider provider && !provider.IsReadOnly,
                "the actual Capture One numeric editor exposes the editable UI Automation Value pattern");
            Check(peer?.GetName() == "Film exposure" && peer.GetHelpText().Contains("Default 0 EV", StringComparison.Ordinal),
                "the focused text-box automation peer exposes the control name and displayed default");
            var culture = input.GetType().GetProperty("CultureInfo", Flags)!;
            var previousCulture = culture.GetValue(input);
            void RaiseKey(RoutedEvent routedEvent, Key key) =>
                editor.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, presentation, Environment.TickCount, key)
                {
                    RoutedEvent = routedEvent,
                    Source = editor,
                });
            void PressArrow(Key key)
            {
                RaiseKey(Keyboard.PreviewKeyDownEvent, key);
                RaiseKey(Keyboard.KeyDownEvent, key);
            }
            async Task RouteKey(string text, Key key)
            {
                editor.SetCurrentValue(TextBox.TextProperty, text);
                foreach (var routedEvent in new[] { Keyboard.PreviewKeyDownEvent, Keyboard.KeyDownEvent, Keyboard.KeyUpEvent })
                    RaiseKey(routedEvent, key);
                await editor.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            }
            try
            {
                foreach (var (language, number, expected) in new[] { ("da-DK", "1,4", 1.4), ("en-US", "-0.8", -0.8) })
                {
                    culture.SetValue(input, CultureInfo.GetCultureInfo(language));
                    await RouteKey(number, Key.Enter);
                    Confirm(expected, $"native Enter commits a {language} decimal to the durable film look");
                }
                await RouteKey("8", Key.Enter);
                Confirm(8, "native editor accepts the exact positive exposure bound");
                await RouteKey("-8", Key.Enter);
                Confirm(-8, "native editor accepts the exact negative exposure bound");
                var path = (string)Call(store, "GetPath", variant)!;
                var before = File.ReadAllBytes(path);
                await RouteKey("2.4", Key.Escape);
                Confirm(-8, "Escape discards uncommitted numeric text");
                Check(File.ReadAllBytes(path).SequenceEqual(before), "canceling a numeric change keeps the committed bytes");
                foreach (var invalid in new[] { "NaN", "Infinity", "exposure?" })
                {
                    await RouteKey(invalid, Key.Enter);
                    Confirm(-8, $"native editor rejects malformed value {invalid}");
                }
                Check(File.ReadAllBytes(path).SequenceEqual(before), "invalid numeric text never writes a saved look");

                await RouteKey("0", Key.Enter);
                await RouteKey("0", Key.Up);
                Confirm(.1, "the native numeric editor increments film exposure by one tick");
                await RouteKey("0.1", Key.Down);
                Confirm(0, "the native numeric editor decrements film exposure by one tick");

                var defaults = FindButton((DependencyObject)panel, "Defaults")
                    ?? throw new InvalidOperationException("The visible panel has no Defaults command.");
                Check(editor.Focus() && editor.IsKeyboardFocused, "the numeric editor receives keyboard focus before editing");
                editor.SetCurrentValue(TextBox.TextProperty, "0.6");
                Check(defaults.Focus(), "keyboard focus can move directly from the editor to the Defaults button");
                await defaults.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                Confirm(.6, "leaving the numeric editor commits the pending film exposure");

                object Snapshot() => Call(panel, "CaptureLook")!;
                bool Same(object left, object right) => JsonNode.DeepEquals(JsonSerializer.SerializeToNode(left, left.GetType()),
                    JsonSerializer.SerializeToNode(right, right.GetType()));
                var previous = Snapshot();
                defaults.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Confirm(0, "clicking Defaults resets the durable exposure through the real button");
                var reset = Snapshot();
                var undo = Field(panel, "nativeUndo")!;
                var model = AppDomain.CurrentDomain.GetAssemblies().Single(item => item.GetName().Name == "P1.C1.ModelEntities");
                var contract = model.GetType("P1.C1.ModelEntities.UndoInterfaces.IUndoManager", true)!;
                var revert = contract.GetMethod("Undo", new[] { typeof(bool) })!;
                Check(contract.GetProperty("TryGetUndoActionName")!.GetValue(undo) is "Spektrafilm defaults",
                    "the Defaults button registered one named native undo action");
                revert.Invoke(undo, new object[] { true });
                Check(Same(Snapshot(), previous), "Undo restores the look captured before Defaults");
                contract.GetMethod("Redo")!.Invoke(undo, null);
                Check(Same(Snapshot(), reset), "Redo restores the complete native Defaults result");
                revert.Invoke(undo, new object[] { false });

                if (Environment.GetEnvironmentVariable("SPEKTRAFILM_HOST_SLIDER_INTERACTION") == "1")
                {
                    await TestWheelAndFocus();
                }

                async Task TestWheelAndFocus()
                {
                    Check(editor.Focus() && editor.IsKeyboardFocused, "Film exposure receives focus for the keyboard reset");
                    Check(peer?.GetAcceleratorKey() == "Alt+Home" && peer.GetHelpText().Contains("Alt+Home", StringComparison.Ordinal),
                        "the live numeric editor exposes the reset shortcut to assistive technology");
                    var automation = await Task.Run(() =>
                    {
                        var focused = AutomationElement.FocusedElement;
                        if (focused is null || focused.Current.ProcessId != Environment.ProcessId)
                            return false;
                        return focused.Current.AutomationId == "film-exposure-value" && focused.Current.Name == "Film exposure"
                            && focused.Current.AcceleratorKey == "Alt+Home"
                            && focused.Current.HelpText.Contains("Default 0 EV", StringComparison.Ordinal)
                            && focused.TryGetCurrentPattern(ValuePattern.Pattern, out var valuePattern)
                            && valuePattern is ValuePattern { Current.IsReadOnly: false };
                    }).WaitAsync(TimeSpan.FromSeconds(5));
                    Check(automation, "Windows UI Automation exposes the focused Film exposure name, default, shortcut and editable value");

                    SetValue(1.7);
                    var printExposure = Field(panel, "printExposure")!;
                    var printBefore = Prop(printExposure, "Value");
                    PressKeyboardReset("3.6");
                    Confirm(0, "Alt+Home cancels the draft and durably resets only Film exposure");
                    Check(Equals(Prop(printExposure, "Value"), printBefore) && editor.IsKeyboardFocused,
                        "the keyboard reset retains focus and leaves the neighboring control unchanged");
                    var durable = (string)Call(store, "GetPath", variant)!;
                    var resetBytes = File.ReadAllBytes(durable);
                    PressKeyboardReset("5.3");
                    defaults.Focus();
                    await editor.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    Check(File.ReadAllBytes(durable).SequenceEqual(resetBytes),
                        "resetting an existing default cancels draft text and focus loss never publishes it");
                    revert.Invoke(undo, new object[] { true });
                    Confirm(1.7, "one native Undo reverses the keyboard reset, including after the no-op reset");
                    contract.GetMethod("Redo")!.Invoke(undo, null);
                    Confirm(0, "native Redo restores the keyboard reset result");

                    Check(editor.Focus(), "Film exposure receives focus for a held arrow adjustment");
                    foreach (var next in new[] { .1, .2, .3 })
                    {
                        PressArrow(Key.Up);
                        Confirm(next, "an arrow repeat is durable before the key is released");
                    }
                    Check(Field(Field(panel, "opticalPreview")!, "dragging") is false,
                        "keyboard history grouping keeps the normal Viewer refresh mode");
                    RaiseKey(Keyboard.KeyUpEvent, Key.Up);
                    Check(contract.GetProperty("TryGetUndoActionName")!.GetValue(undo) is "Spektrafilm slider",
                        "releasing the arrow closes one named native Undo gesture");
                    revert.Invoke(undo, new object[] { true });
                    Confirm(0, "one native Undo reverses all three held-arrow increments");
                    contract.GetMethod("Redo")!.Invoke(undo, null);
                    Confirm(.3, "one native Redo restores the final held-arrow increment");

                    SetValue(0);
                    Check(editor.Focus(), "the editor can start another keyboard gesture after Undo");
                    PressArrow(Key.Down);
                    PressArrow(Key.Down);
                    Confirm(-.2, "another held arrow saves both steps before focus moves");
                    Check(defaults.Focus(), "focus can leave the active keyboard gesture before KeyUp");
                    revert.Invoke(undo, new object[] { true });
                    Confirm(0, "focus loss ends the gesture and one Undo reverses both steps");

                    SetValue(8);
                    Check(editor.Focus(), "the editor accepts a key at the current upper bound");
                    PressArrow(Key.Up);
                    RaiseKey(Keyboard.KeyUpEvent, Key.Up);
                    Confirm(8, "a held arrow respects the exact upper bound");
                    revert.Invoke(undo, new object[] { true });
                    Confirm(0, "a no-op held arrow creates no extra Undo entry");

                    var settingsType = control.GetType().Assembly.GetType("P1.C1.ApplicationSettings", true)!;
                    var settings = settingsType.GetProperty("Default", Flags)!.GetValue(null)!;
                    var wheelPriority = settingsType.GetProperty("InputElementHasPriorityOverScrollViewer", Flags)!;
                    var originalPriority = wheelPriority.GetValue(settings);
                    Check(File.Exists(Path.Combine(folder, "Capture One user.config.before-proofing")),
                        "the slider preference is tested under a verified preferences backup");
                    void Scroll(int delta) => slider.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
                    {
                        RoutedEvent = Mouse.PreviewMouseWheelEvent,
                        Source = slider,
                    });
                    try
                    {
                        SetValue(0);
                        wheelPriority.SetValue(settings, false);
                        Scroll(120);
                        Confirm(0, "the default wheel-scroll preference leaves film exposure untouched");
                        wheelPriority.SetValue(settings, true);
                        Scroll(120);
                        Confirm(.1, "the wheel preference uses one native slider increment and durably saves it");
                        revert.Invoke(undo, new object[] { true });
                        Confirm(0, "one native Undo reverts one wheel detent");
                        contract.GetMethod("Redo")!.Invoke(undo, null);
                        Confirm(.1, "native Redo restores the wheel adjustment");
                        WithSliderModifier(ModifierKeys.Alt, () => Scroll(-120));
                        Confirm(.1, "Alt leaves the wheel available for scrolling the tool");

                        SetValue(0);
                        WithSliderModifier(ModifierKeys.Shift, () => Scroll(120));
                        Confirm(1, "Shift with the wheel uses the native larger increment");
                        SetValue(7.9);
                        WithSliderModifier(ModifierKeys.Shift, () => Scroll(120));
                        Confirm(8, "large wheel increments respect the exact upper limit");
                        SetValue(-7.9);
                        WithSliderModifier(ModifierKeys.Shift, () => Scroll(-120));
                        Confirm(-8, "large wheel increments respect the exact lower limit");
                    }
                    finally { wheelPriority.SetValue(settings, originalPriority); }

                    SetValue(0);
                    Check(editor.Focus(), "the wheel fixture returns keyboard focus to Film exposure");
                    editor.SetCurrentValue(TextBox.TextProperty, "0.7");
                    var visited = new System.Collections.Generic.List<string>();
                    var current = editor as UIElement;
                    for (var step = 0; step < 12 && current?.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)) == true; step++)
                    {
                        await editor.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        current = Keyboard.FocusedElement as UIElement;
                        if (current is TextBox field)
                        {
                            var name = AutomationProperties.GetName(field);
                            visited.Add(name);
                            if (name == "Look strength") break;
                        }
                    }
                    Check(visited.SequenceEqual(new[] { "Print exposure", "Look strength" }),
                        "Tab reaches Print exposure and Look strength in visual order: " + string.Join(", ", visited));
                    Confirm(.7, "Tab traversal commits Film exposure before moving to the next slider");

                    Call(panel, "UpdateHistoryGesture", true);
                    SetValue(.9);
                    Confirm(.9, "the first movement in a grouped edit is saved immediately");
                    SetValue(1.3);
                    Confirm(1.3, "the second movement in a grouped edit is saved immediately");
                    Call(panel, "UpdateHistoryGesture", false);
                    Check(contract.GetProperty("TryGetUndoActionName")!.GetValue(undo) is "Spektrafilm slider",
                        "the finished gesture contributes one native history action");
                    revert.Invoke(undo, new object[] { true });
                    Confirm(.7, "one native Undo restores the starting value of the entire gesture");
                    contract.GetMethod("Redo")!.Invoke(undo, null);
                    Confirm(1.3, "one native Redo restores the ending value of the entire gesture");
                    revert.Invoke(undo, new object[] { false });

                    var sections = PanelElements((FrameworkElement)panel).OfType<Expander>()
                        .Select(section => (Section: section, WasExpanded: section.IsExpanded)).ToArray();
                    var owner = hook.GetField("hostedTool", Flags)!.GetValue(null)!;
                    var editSession = Field(panel, "lookEdits") ?? throw new InvalidOperationException("The panel has no look edit session.");
                    var spatial = Field(panel, "opticalPreview")!;
                    var renderState = ViewerRenderState(spatial);
                    try
                    {
                        foreach (var (section, _) in sections) section.IsExpanded = true;
                        await editor.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        TestPanelTabOrder((FrameworkElement)panel, "docked");
                        Call(owner, "ShowFloating");
                        var floating = (Window)Field(owner, "floating")!;
                        try
                        {
                            floating.Width = Math.Max(floating.MinWidth, 320);
                            await floating.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                            var scroll = (ScrollViewer)Field(owner, "floatingScroll")!;
                            var position = editor.TranslatePoint(new Point(0, 0), scroll);
                            Check(floating.IsVisible && editor.IsVisible && editor.ActualWidth > 0
                                && position.X >= -1 && position.X + editor.ActualWidth <= scroll.ActualWidth + 1,
                                "the native numeric editor stays horizontally visible at the narrow floating width");
                            Check(UIElementAutomationPeer.CreatePeerForElement(editor)?.GetName() == "Film exposure",
                                "the native editor keeps its accessible name when floated");
                            Check(editor.Focus() && editor.IsKeyboardFocused, "the floating editor receives keyboard focus");
                            PressKeyboardReset("2.9");
                            Confirm(0, "the focused floating editor uses the same native keyboard reset");
                            Check(ReferenceEquals(Field(Field(owner, "panel")!, "lookEdits"), editSession),
                                "floating the tool retains the same variant editing session");
                            Check(ReferenceEquals(Field(Field(owner, "panel")!, "opticalPreview"), spatial)
                                && ReferenceEquals(ViewerRenderState(spatial), renderState),
                                "floating retains the same live Viewer and render ownership");
                            TestPanelTabOrder((FrameworkElement)panel, "floating");
                        }
                        finally { floating.Close(); }
                        await editor.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        Check(ReferenceEquals(Field(Field(owner, "panel")!, "lookEdits"), editSession),
                            "redocking retains the same variant editing session");
                        Check(ReferenceEquals(Field(Field(owner, "panel")!, "opticalPreview"), spatial)
                            && ReferenceEquals(ViewerRenderState(spatial), renderState),
                            "redocking retains the same live Viewer and render ownership");
                        await TestScanTabOrder((FrameworkElement)panel);
                    }
                    finally
                    {
                        foreach (var (section, wasExpanded) in sections) section.IsExpanded = wasExpanded;
                        await editor.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    }

                    void SetValue(double amount) => value.SetValue(exposure, amount);

                    void PressKeyboardReset(string draft)
                    {
                        editor.SetCurrentValue(TextBox.TextProperty, draft);
                        var source = PresentationSource.FromVisual(editor)
                            ?? throw new InvalidOperationException("The focused editor has no native presentation source.");
                        var resetKey = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Home)
                        {
                            RoutedEvent = Keyboard.PreviewKeyDownEvent,
                            Source = editor,
                        };
                        WithSliderModifier(ModifierKeys.Alt, () => editor.RaiseEvent(resetKey));
                        Check(resetKey.Handled && editor.Text != draft, "the focused numeric editor handles Alt+Home and clears its draft");
                    }
                }
            }
            finally { culture.SetValue(input, previousCulture); }
        }
        finally
        {
            value.SetValue(exposure, original);
            select.Invoke(null, new[] { palette, priorTab });
        }
        Confirm(original, "native input fixture restored the selected image's original film exposure");
    }

    private static void WithSliderModifier(ModifierKeys modifier, Action gesture)
    {
        var original = new byte[256];
        if (!GetSliderKeyboardState(original))
            throw new InvalidOperationException("Could not read the fixture thread's keyboard state.");
        var state = (byte[])original.Clone();
        switch (modifier)
        {
            case ModifierKeys.Alt: state[0x12] |= 0x80; state[0xA4] |= 0x80; break;
            case ModifierKeys.Shift: state[0x10] |= 0x80; state[0xA0] |= 0x80; break;
            default: throw new ArgumentOutOfRangeException(nameof(modifier));
        }
        if (!SetSliderKeyboardState(state))
            throw new InvalidOperationException("Could not set the fixture thread's keyboard state.");
        try
        {
            Check(Keyboard.Modifiers.HasFlag(modifier), "the native WPF input device observes " + modifier + " on the fixture thread");
            gesture();
        }
        finally
        {
            if (!SetSliderKeyboardState(original))
                throw new InvalidOperationException("Could not restore the fixture thread's keyboard state.");
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetKeyboardState", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSliderKeyboardState([Out] byte[] state);

    [DllImport("user32.dll", EntryPoint = "SetKeyboardState", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetSliderKeyboardState(byte[] state);

    private static TextBox? FindEditor(DependencyObject root)
    {
        if (root is TextBox editor) return editor;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (FindEditor(VisualTreeHelper.GetChild(root, index)) is { } child) return child;
        return null;
    }

    private static Button? FindButton(DependencyObject root, string content)
    {
        if (root is Button button && Equals(button.Content, content)) return button;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (FindButton(VisualTreeHelper.GetChild(root, index), content) is { } child) return child;
        return null;
    }
}
