using System;
using System.Collections;
using System.Reflection;
using System.Windows;
using System.Windows.Forms.Integration;
using P1.C1.ViewModels.Menu;
using Forms = System.Windows.Forms;

internal static class NativeToolRevealMenu
{
    internal const string Caption = "Show Spektrafilm Tool";
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    internal static Action? Attach(Forms.Form form, Action show)
    {
        var type = form.GetType();
        if (type.GetField("isExperimentalWPFMenuOn", Instance)?.GetValue(form) is true)
        {
            if (type.GetField("m_mainMenuHost", Instance)?.GetValue(form) is not ElementHost { Child: FrameworkElement view }
                || view.DataContext is not { } model
                || model.GetType().GetProperty("WindowMenuItem", Instance)?.GetValue(model) is not { } window
                || window.GetType().GetProperty("SubItems", Instance)?.GetValue(window) is not IList { IsReadOnly: false, IsFixedSize: false } items)
                return null;
            var command = new CommandMenuItemViewModel(Caption, show);
            items.Add(command);
            return () => items.Remove(command);
        }

        if (type.GetField("windowToolStripMenuItem", Instance)?.GetValue(form) is not Forms.ToolStripMenuItem windowMenu)
            return null;
        var item = new Forms.ToolStripMenuItem(Caption) { Name = "SpektrafilmRevealTool" };
        item.Click += (_, _) => show();
        windowMenu.DropDownItems.Add(item);
        return () =>
        {
            windowMenu.DropDownItems.Remove(item);
            item.Dispose();
        };
    }
}
