using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using P1.C1.Controls.Sliders;
using P1.C1.WPF.Styles;

internal sealed class NativeSlider : Grid
{
    private static readonly Uri StyleSource = new("/CaptureOne;component/WPF/Styles/DefaultStyle.xaml", UriKind.Relative);
    private const string ResetShortcut = "Alt+Home";
    private readonly ToolSliderWPF control;
    private readonly decimal displayScale;
    private readonly double defaultValue;
    private TextBox? editor;
    private Action? cancelNumericEdit;
    private Key? heldAdjustmentKey;
    private double publishedValue;
    private bool requiresInteger;

    internal NativeSlider(string automationId, string title, double minimum, double maximum, double initial, double step,
        string unit = "", double displayScale = 1, int? decimalPlaces = null)
    {
        this.displayScale = (decimal)displayScale;
        defaultValue = initial;
        publishedValue = initial;
        Margin = new Thickness(0, 2, 0, 2);
        Resources.MergedDictionaries.Add(new SharedResourceDictionary { Source = StyleSource });

        var increment = (decimal)step * this.displayScale;
        var places = decimalPlaces ?? DecimalPlacesFor(increment);
        control = new ToolSliderWPF
        {
            LabelText = title,
            Minimum = ToDisplay(minimum),
            Maximum = ToDisplay(maximum),
            Increment = increment,
            DecimalPlaces = places,
            Unit = unit,
            Value = ToDisplay(initial),
        };
        // The standard box is 40 DIPs. Very small optical settings need more space.
        if (places > 4)
            control.UpDownWidth += (places - 4) * 8;
        AutomationProperties.SetAutomationId(control, automationId);
        AutomationProperties.SetName(control, title);
        var displayUnit = string.IsNullOrEmpty(unit) ? "" : " " + unit;
        var help = $"Default {ToDisplay(initial)}{displayUnit}. Type a value or use the arrow keys to adjust. Double-click the label or slider to reset.";
        AutomationProperties.SetHelpText(control, help);
        control.Loaded += (_, _) =>
        {
            editor = null;
            cancelNumericEdit = null;
            if (control.Template?.FindName("PART_Input", control) is not Control input) return;
            input.ApplyTemplate();
            if (FindNumericEditor(input) is not { } numericEditor) return;
            editor = numericEditor;
            cancelNumericEdit = input.GetType().GetMethod("CancelEdit", Type.EmptyTypes)?.CreateDelegate<Action>(input);
            var shortcut = cancelNumericEdit is null ? string.Empty : ResetShortcut;
            var accessibleHelp = cancelNumericEdit is null ? help : help + $" Press {ResetShortcut} to reset from the numeric field.";
            AutomationProperties.SetAcceleratorKey(control, shortcut);
            AutomationProperties.SetHelpText(control, accessibleHelp);
            AutomationProperties.SetAutomationId(numericEditor, automationId + "-value");
            AutomationProperties.SetName(numericEditor, title);
            AutomationProperties.SetHelpText(numericEditor, accessibleHelp);
            AutomationProperties.SetAcceleratorKey(numericEditor, shortcut);
            AutomationProperties.SetItemStatus(numericEditor, AutomationProperties.GetItemStatus(control));
        };
        ToolTip = title;
        Children.Add(control);
        control.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ToolSliderWPF.Value))
                PublishValue();
        };
        control.SliderPointerDown += (_, _) =>
        {
            EndKeyboardAdjustment();
            DragStarted?.Invoke(this, EventArgs.Empty);
        };
        control.SliderPointerUp += (_, _) => DragCompleted?.Invoke(this, EventArgs.Empty);
        control.SliderMouseDoubleClick += (_, args) =>
        {
            ResetToDefault();
            args.Handled = true;
        };
        PreviewMouseLeftButtonDown += ResetOnDoubleClick;
        PreviewKeyDown += EditFromKeyboard;
        AddHandler(Keyboard.KeyUpEvent, new KeyEventHandler((_, args) =>
        {
            if (args.Key == heldAdjustmentKey) EndKeyboardAdjustment();
        }), handledEventsToo: true);
        IsKeyboardFocusWithinChanged += (_, args) =>
        {
            if (args.NewValue is false) EndKeyboardAdjustment();
        };
        IsEnabledChanged += (_, args) =>
        {
            if (args.NewValue is false) EndKeyboardAdjustment();
        };
        Unloaded += (_, _) => EndKeyboardAdjustment();
    }

    internal double Value
    {
        get => (double)(control.Value / displayScale);
        set => control.Value = ToDisplay(Math.Clamp(Normalize(value), Minimum, Maximum));
    }

    internal double Minimum => (double)(control.Minimum / displayScale);
    internal double Maximum => (double)(control.Maximum / displayScale);
    internal double Initial => defaultValue;
    internal double Increment => (double)(control.Increment / displayScale);

    internal event EventHandler? ValueChanged;
    internal event EventHandler? DragStarted;
    internal event EventHandler? DragCompleted;
    internal event Action<bool>? KeyboardAdjustment;

    internal void BindRenderer(RendererParameters renderer, string key, bool? expectedInteger = null)
    {
        requiresInteger = renderer.VerifyNumericControl(key, Minimum, Maximum, Initial, Increment, expectedInteger);
        PublishValue();
    }

    internal void ResetToDefault() => Value = defaultValue;

    internal void SetAvailabilityHint(string? reason)
    {
        var status = reason ?? string.Empty;
        AutomationProperties.SetItemStatus(control, status);
        if (editor is not null)
            AutomationProperties.SetItemStatus(editor, status);
    }

    private double Normalize(double value) => RendererParameters.NormalizeNumericControl(value, requiresInteger);

    private void PublishValue()
    {
        var value = Value;
        var normalized = Normalize(value);
        if (value != normalized)
        {
            // The native numeric box can assign fractional values directly.
            // Publish only the corrected value from the resulting notification.
            Value = normalized;
            return;
        }
        if (publishedValue == value)
            return;
        publishedValue = value;
        ValueChanged?.Invoke(this, EventArgs.Empty);
    }

    private decimal ToDisplay(double value) => (decimal)value * displayScale;

    private static int DecimalPlacesFor(decimal increment)
    {
        var places = 0;
        while (decimal.Truncate(increment) != increment)
        {
            increment *= 10;
            places++;
        }
        return places;
    }

    private void ResetOnDoubleClick(object sender, MouseButtonEventArgs args)
    {
        if (args.ClickCount != 2 || args.OriginalSource is not Visual source || control.Template is not { } template)
            return;

        if (IsWithin(source, template.FindName("PART_Label", control))
            || IsWithin(source, template.FindName("PART_Slider", control)))
        {
            ResetToDefault();
            args.Handled = true;
        }
    }

    private void EditFromKeyboard(object sender, KeyEventArgs args)
    {
        if (!IsEnabled || editor?.IsKeyboardFocused != true)
            return;
        var key = args.Key == Key.System ? args.SystemKey : args.Key;
        if (key is Key.LeftShift or Key.RightShift)
            return;
        if (key is Key.Up or Key.Down && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift
            && Mouse.LeftButton != MouseButtonState.Pressed)
        {
            if (heldAdjustmentKey == key) return;
            EndKeyboardAdjustment();
            heldAdjustmentKey = key;
            KeyboardAdjustment?.Invoke(true);
            return; // Capture One owns each increment and its numeric validation.
        }
        EndKeyboardAdjustment();
        if (key != Key.Home || Keyboard.Modifiers != ModifierKeys.Alt
            || cancelNumericEdit is not { } cancelEdit)
            return;

        // The committed value may already be the default. Discard the
        // uncommitted text even when setting the slider raises no change event.
        cancelEdit();
        ResetToDefault();
        args.Handled = true;
    }

    private void EndKeyboardAdjustment()
    {
        if (heldAdjustmentKey is null) return;
        heldAdjustmentKey = null;
        KeyboardAdjustment?.Invoke(false);
    }

    private static bool IsWithin(Visual source, object? part) =>
        part is Visual visual && (visual == source || visual.IsAncestorOf(source));

    private static TextBox? FindNumericEditor(DependencyObject root)
    {
        if (root is TextBox editor) return editor;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (FindNumericEditor(VisualTreeHelper.GetChild(root, index)) is { } child)
                return child;
        return null;
    }
}
