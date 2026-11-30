using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

public static partial class StartupHook
{
    private static async Task TestNativeToolHeader(object hosted, FrameworkElement panel, object spatial, object store, Guid variant)
    {
        var tool = (FrameworkElement)Prop(hosted, "Tool")!;
        var basis = tool.GetType().BaseType!;
        var dockedHeader = (FrameworkElement)basis.GetField("ToolHeader", Flags)!.GetValue(tool)!;
        var expander = (FrameworkElement)basis.GetField("Expander", Flags)!.GetValue(tool)!;
        var holder = (ContentControl)Prop(hosted, "Holder")!;
        var viewer = Field(spatial, "viewer")!;
        var enabled = (CheckBox)Field(panel, "enableSpektraFilm")!;
        var picker = (ComboBox)Field(spatial, "previewSize")!;
        var exposure = Field(panel, "exposure")!;
        var lookPath = (string)Call(store, "GetPath", variant)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(28));
        picker.SelectedItem = OpticalOption(picker, "1200");
        enabled.IsChecked = true;
        exposure.GetType().GetProperty("Value", Flags)!.SetValue(exposure, .63d);
        while (!panel.IsVisible || Field(spatial, "frameCurrent") is not true || Prop(viewer, "HasPainted") is not true)
            await Task.Delay(25, timeout.Token);
        var saved = File.ReadAllBytes(lookPath);
        var command = Prop(tool.DataContext, "ToggleExpanded");
        var toggle = Descendants(expander).OfType<ButtonBase>().FirstOrDefault(button => ReferenceEquals(button.Command, command))
            ?? Descendants(expander).OfType<ToggleButton>().First(button => ReferenceEquals(button.TemplatedParent, expander));
        var errors = new List<string>();
        var palette = ((System.Windows.Forms.Form)Field(hosted, "mainWindow")!).GetType().GetProperty("InspectorPaletteViewModel", Flags)!
            .GetValue(Field(hosted, "mainWindow"))!;
        var filmTab = Prop(palette, "Current")!;
        var otherTab = ((IEnumerable)Prop(palette, "Tabs")!).Cast<object>().First(item => !ReferenceEquals(item, filmTab));
        var nativeHook = hosted.GetType().Assembly.GetType("StartupHook", true)!;
        void Select(object tab) => nativeHook.GetMethod("SelectTab", Flags)!.Invoke(null, new[] { palette, tab });

        Observe("start", HasRoom());
        await ClickToggle();
        Observe("collapse", !panel.IsVisible && toggle.IsVisible && tool.ActualHeight <= dockedHeader.ActualHeight + 2);
        await ClickToggle();
        Observe("expand", HasRoom());
        await ClickToggle();
        InvokeMenu(dockedHeader, "Float Tool");
        await Idle();
        var floating = (Window)Field(hosted, "floating")!;
        Observe("float", floating is { IsVisible: true } && panel.IsVisible && holder.Content is null);
        var floatHeader = Descendants(floating).OfType<FrameworkElement>().Single(item => item.GetType() == dockedHeader.GetType());
        Select(otherTab);
        await Idle();
        Check(ReferenceEquals(Prop(palette, "Current"), otherTab) && floating.IsVisible,
            "a different native tool tab can be selected while Spektrafilm floats");
        InvokeMenu(floatHeader, "Dock Tool");
        await Idle();
        Observe("dock", Field(hosted, "floating") is null && HasRoom() && ReferenceEquals(Prop(palette, "Current"), filmTab));
        await ClickToggle();
        await ClickToggle();
        Observe("expand after dock", HasRoom());
        if (errors.Count != 0) throw new InvalidOperationException(string.Join("; ", errors));

        bool HasRoom() => panel.IsVisible && ReferenceEquals(holder.Content, panel)
            && tool.ActualHeight > dockedHeader.ActualHeight + 60 && holder.ActualHeight > 60;
        async Task Idle() => await tool.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, timeout.Token);
        async Task ClickToggle()
        {
            Call(toggle, "OnClick");
            await Idle();
        }
        void Observe(string step, bool expected)
        {
            var layout = Prop(tool, "DockingLogic")!;
            var line = $"{step}: expected={expected}, panel visible={panel.IsVisible}, toggle visible={toggle.IsVisible}, "
                + $"collapsed={Prop(layout, "Collapsed")}, tool height={tool.ActualHeight}, requested height={tool.Height}, "
                + $"holder height={holder.ActualHeight}, expander height={expander.ActualHeight}, "
                + $"enabled={enabled.IsChecked}, painted={Prop(viewer, "HasPainted")}, holder={ReferenceEquals(holder.Content, panel)}";
            File.AppendAllText(Path.Combine(folder, "inspector-header.log"), line + Environment.NewLine);
            if (expected && enabled.IsChecked == true && Prop(viewer, "HasPainted") is true
                && File.ReadAllBytes(lookPath).SequenceEqual(saved))
                Check(true, step + " preserves the native Viewer and exact saved look");
            else errors.Add(line);
        }
    }

    private static void InvokeMenu(FrameworkElement header, string label)
    {
        Check(header.IsVisible, "the inspector menu header remains visible");
        var menu = ((IEnumerable)Call(header.DataContext, "GenerateActionMenuItems")!).Cast<object>();
        var entry = menu.Single(item => Equals(Prop(item, "DisplayName"), label));
        var command = (ICommand)Prop(entry, "Command")!;
        Check(command.CanExecute(null), "the native inspector menu offers " + label);
        command.Execute(null);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
