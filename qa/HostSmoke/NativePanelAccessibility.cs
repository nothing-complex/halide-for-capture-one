using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

public static partial class StartupHook
{
    private static IEnumerable<DependencyObject> PanelElements(DependencyObject element)
    {
        yield return element;
        foreach (var child in LogicalTreeHelper.GetChildren(element).OfType<DependencyObject>())
            foreach (var descendant in PanelElements(child))
                yield return descendant;
    }

    private static void TestPanelTabOrder(FrameworkElement panel, string placement)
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
        File.WriteAllText(Path.Combine(folder, $"tab-order-{placement}.json"), JsonSerializer.Serialize(new
        {
            expected, actual, startFocused, enable.IsEnabled, enable.IsVisible,
            expanded = PanelElements(panel).OfType<Expander>().Count(section => section.IsExpanded),
        }));
        Check(ReferenceEquals(rows.FirstOrDefault(), enable) && rows.Length > 35 && startFocused,
            $"the {placement} panel starts on the master switch and has active advanced controls ({rows.Length} controls, focused {startFocused})");
        var mismatch = expected.Zip(actual).FirstOrDefault(pair => pair.First != pair.Second);
        Check(actual.SequenceEqual(expected), $"Tab follows all {rows.Length} active {placement} controls in display order"
            + (mismatch.First is null ? "" : $" (expected {mismatch.First}, got {mismatch.Second})"));
        Check(expected.Contains("input-color") && expected.Contains("viewer-resolution") && expected.Contains("film-exposure-value")
            && expected.Contains("print-exposure-value") && expected.Contains("optics-metering")
            && !expected.Contains("auto-exposure-meter") && expected.Contains("action:Export 65-point LUT…"),
            "the focus campaign reaches Viewer, optical and preset controls and skips inactive metering");
        var inactiveMeter = PanelElements(panel).OfType<ComboBox>()
            .Single(control => AutomationProperties.GetAutomationId(control) == "auto-exposure-meter");
        var meterPeer = UIElementAutomationPeer.CreatePeerForElement(inactiveMeter);
        Check(!inactiveMeter.IsEnabled && meterPeer?.GetName() == "Metering"
            && meterPeer.GetHelpText() == "Default Center weighted."
            && meterPeer.GetItemStatus().Contains("Enable automatic film exposure", StringComparison.Ordinal),
            "the disabled metering choice retains its accessible default and explains how to enable it");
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
}
