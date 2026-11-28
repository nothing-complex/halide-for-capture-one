using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

public static partial class StartupHook
{
    private static IEnumerable<DependencyObject> PanelElements(DependencyObject element)
    {
        yield return element;
        foreach (var child in LogicalTreeHelper.GetChildren(element).OfType<DependencyObject>())
            foreach (var descendant in PanelElements(child))
                yield return descendant;
    }

    private static string[] TestPanelTabOrder(FrameworkElement panel, string placement, bool printing = true, bool metering = false,
        bool checkReverse = false)
    {
        var enable = (CheckBox)Field(panel, "enableSpektraFilm")!;
        enable.BringIntoView();
        panel.UpdateLayout();
        var rows = ExpectedRows((DependencyObject)((ContentControl)panel).Content).ToArray();
        var startFocused = enable.Focus() && enable.IsKeyboardFocused;
        var expected = rows.Select(Identity).ToArray();
        var visited = new List<FrameworkElement>();
        for (var index = 0; index < rows.Length && Keyboard.FocusedElement is FrameworkElement focused; index++)
        {
            visited.Add(focused);
            if (index < rows.Length - 1 && !focused.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next))) break;
        }

        var actual = visited.Select(FocusedRow).ToArray();
        var reverse = new List<string>();
        if (checkReverse)
            for (var index = 0; index < rows.Length && Keyboard.FocusedElement is FrameworkElement focused; index++)
            {
                reverse.Add(FocusedRow(focused));
                if (index < rows.Length - 1 && !focused.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous))) break;
            }
        File.WriteAllText(Path.Combine(folder, $"tab-order-{placement}.json"), JsonSerializer.Serialize(new
        {
            expected, actual, reverse, startFocused, enable.IsEnabled, enable.IsVisible,
            expanded = PanelElements(panel).OfType<Expander>().Count(section => section.IsExpanded),
        }));
        Check(ReferenceEquals(rows.FirstOrDefault(), enable) && rows.Length > 35 && startFocused,
            $"the {placement} panel starts on the master switch and has active advanced controls ({rows.Length} controls, focused {startFocused})");
        var mismatch = expected.Zip(actual).FirstOrDefault(pair => pair.First != pair.Second);
        Check(actual.SequenceEqual(expected), $"Tab follows all {rows.Length} active {placement} controls in display order"
            + (mismatch.First is null ? "" : $" (expected {mismatch.First}, got {mismatch.Second})"));
        if (checkReverse)
            Check(reverse.SequenceEqual(expected.Reverse()), $"Shift+Tab returns through all {rows.Length} active {placement} controls");
        Check(expected.Contains("input-color") && expected.Contains("viewer-resolution") && expected.Contains("film-exposure-value")
            && expected.Contains("print-exposure-value") == printing && expected.Contains("enlarger-and-print") == printing
            && expected.Contains("optics-metering") && expected.Contains("auto-exposure-meter") == metering
            && expected.Contains("action:Export 65-point LUT…"),
            "the focus campaign reaches Viewer and presets and respects mode and optical availability");
        var meter = PanelElements(panel).OfType<ComboBox>()
            .Single(control => AutomationProperties.GetAutomationId(control) == "auto-exposure-meter");
        var meterPeer = UIElementAutomationPeer.CreatePeerForElement(meter);
        Check(meter.IsEnabled == metering && meterPeer?.GetName() == "Metering"
            && meterPeer.GetHelpText() == "Default Center weighted."
            && (metering ? string.IsNullOrEmpty(meterPeer.GetItemStatus())
                : meterPeer.GetItemStatus().Contains("Enable automatic film exposure", StringComparison.Ordinal)),
            "metering retains its accessible default and announces its prerequisite only when unavailable");
        var halation = rows.OfType<Expander>().Single(row => AutomationProperties.GetAutomationId(row) == "optics-halation");
        var expandPeer = UIElementAutomationPeer.CreatePeerForElement(halation);
        Check(expandPeer?.GetName() == "Halation and scatter" && expandPeer.GetPattern(PatternInterface.ExpandCollapse)
            is System.Windows.Automation.Provider.IExpandCollapseProvider,
            "an advanced section exposes its full name and the native expand and collapse action");
        var toggle = rows.OfType<CheckBox>().Single(row => AutomationProperties.GetAutomationId(row) == "auto-exposure");
        var togglePeer = UIElementAutomationPeer.CreatePeerForElement(toggle);
        Check(togglePeer?.GetName() == "Automatic film exposure" && togglePeer.GetHelpText() == "Off by default."
            && togglePeer.GetPattern(PatternInterface.Toggle) is System.Windows.Automation.Provider.IToggleProvider,
            "an optical checkbox exposes its default and native toggle action");
        foreach (var editor in visited.OfType<TextBox>())
        {
            var peer = UIElementAutomationPeer.CreatePeerForElement(editor);
            Check(peer is not null && peer.GetAutomationId().EndsWith("-value", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(peer.GetName()) && peer.GetHelpText().StartsWith("Default ", StringComparison.Ordinal)
                && peer.GetPattern(PatternInterface.Value) is System.Windows.Automation.Provider.IValueProvider { IsReadOnly: false },
                $"the {placement} numeric editor exposes its stable identifier, default and editable value ({Identity(editor)})");
        }
        return actual;

        static IEnumerable<FrameworkElement> ExpectedRows(DependencyObject element)
        {
            if (element is FrameworkElement { IsEnabled: false } or FrameworkElement { IsVisible: false }) yield break;
            if (element is Expander section)
            {
                yield return section;
                if (section.IsExpanded && section.Content is DependencyObject content)
                    foreach (var child in ExpectedRows(content))
                        yield return child;
            }
            else if (element is ComboBox or ButtonBase) yield return (FrameworkElement)element;
            else if (element.GetType().Name == "NativeSlider")
            {
                if (Field(element, "control") is not Control control || Prop(control, "Input") is not Control input
                    || FindEditor(input) is not { } editor)
                    throw new InvalidOperationException("An active native slider has no numeric editor.");
                yield return editor;
            }
            else
            {
                foreach (var child in LogicalTreeHelper.GetChildren(element).OfType<DependencyObject>())
                    foreach (var row in ExpectedRows(child))
                        yield return row;
            }
        }

        static string FocusedRow(FrameworkElement focused)
        {
            if (focused is ToggleButton { TemplatedParent: Expander section })
                return Identity(section);
            return Identity(focused);
        }

        static string Identity(FrameworkElement control)
        {
            var key = AutomationProperties.GetAutomationId(control);
            if (!string.IsNullOrEmpty(key)) return key;
            if (control is ButtonBase { Content: string title }) return "action:" + title;
            return "unidentified:" + control.GetType().Name + "/" + control.Name;
        }
    }

    private static async Task TestScanTabOrder(FrameworkElement panel)
    {
        T Control<T>(string id) where T : FrameworkElement => PanelElements(panel).OfType<T>()
            .Single(control => AutomationProperties.GetAutomationId(control) == id);
        void Select(string control, string item)
        {
            var choice = Control<ComboBox>(control);
            choice.SelectedItem = choice.Items.Cast<object>().Single(option => Equals(Prop(option, "Id"), item));
        }

        var prior = Call(panel, "CaptureLook")!;
        var cameraDiffusion = Control<Expander>("optics-camera-diffusion");
        try
        {
            Select("processing-mode", "scan");
            Control<CheckBox>("auto-exposure").IsChecked = true;
            Control<CheckBox>("scanner-enabled").IsChecked = true;
            Control<CheckBox>("scanner-white").IsChecked = true;
            var halation = PanelElements(panel).Single(element => element.GetType().Name == "NativeSlider"
                && Field(element, "control") is Control slider && AutomationProperties.GetAutomationId(slider) == "halation-amount");
            halation.GetType().GetProperty("Value", Flags)!.SetValue(halation, .25);
            Control<CheckBox>("custom-halation-rgb").IsChecked = true;
            Select("camera-diffusion-family", "black_pro_mist");
            await panel.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var advanced = TestPanelTabOrder(panel, "scan-with-optics", printing: false, metering: true, checkReverse: true);
            Check(advanced.Contains("scan-invert") && advanced.Contains("camera-diffusion-strength-value")
                && advanced.Contains("halation-red-value") && advanced.Contains("scanner-white-level-value")
                && !advanced.Contains("print-stock") && !advanced.Contains("optics-print-diffusion"),
                "Scan includes invert, camera diffusion, halation and scanner controls while skipping print-only actions");
            const string printHint = "Available in Print Simulation mode.";
            Check(new FrameworkElement[] { Control<ComboBox>("print-stock"), Control<Expander>("enlarger-and-print"),
                Control<Expander>("optics-print-diffusion") }.All(control => !control.IsEnabled
                && UIElementAutomationPeer.CreatePeerForElement(control)?.GetItemStatus() == printHint),
                "unavailable print controls explain their prerequisite through Windows UI Automation");

            cameraDiffusion.IsExpanded = false;
            Control<CheckBox>("scanner-white").IsChecked = false;
            Control<CheckBox>("auto-exposure").IsChecked = false;
            await panel.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var collapsed = TestPanelTabOrder(panel, "scan-collapsed", printing: false, checkReverse: true);
            Check(collapsed.Contains("optics-camera-diffusion") && !collapsed.Contains("camera-diffusion-family")
                && !collapsed.Contains("scanner-white-level-value") && collapsed.Contains("scanner-mtf-value"),
                "Tab skips collapsed controls and the disabled white point while retaining the other scanner controls");
        }
        finally
        {
            cameraDiffusion.IsExpanded = true;
            Call(panel, "ApplyControls", Prop(prior, "Look"), Prop(prior, "Optics"), Prop(prior, "Enabled"), Prop(prior, "Grain"));
            Call(panel, "SaveLook");
        }
        var restored = Call(panel, "CaptureLook")!;
        Check(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(prior, prior.GetType()),
            JsonSerializer.SerializeToNode(restored, restored.GetType())), "restoring Print Simulation preserves the staged look exactly");
    }
}
