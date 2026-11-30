using System;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

internal sealed class NativeLookShortcuts : Forms.IMessageFilter, IDisposable
{
    private readonly Forms.Form window;
    private readonly Dispatcher dispatcher;
    private readonly Action copy;
    private readonly Action apply;
    private bool disposed;

    internal NativeLookShortcuts(Forms.Form window, Dispatcher dispatcher, Action copy, Action apply)
    {
        this.window = window;
        this.dispatcher = dispatcher;
        this.copy = copy;
        this.apply = apply;
        Forms.Application.AddMessageFilter(this);
    }

    public bool PreFilterMessage(ref Forms.Message message)
    {
        if (message.Msg is not (0x0100 or 0x0104) // WM_KEYDOWN or WM_SYSKEYDOWN
            || (Forms.Keys)(int)message.WParam is not (Forms.Keys.C or Forms.Keys.V)
            || Forms.Control.ModifierKeys != (Forms.Keys.Control | Forms.Keys.Alt)
            || !window.IsHandleCreated || GetAncestor(message.HWnd, 2) != window.Handle)
            return false;
        return Dispatch((Forms.Keys)(int)message.WParam == Forms.Keys.C,
            (message.LParam.ToInt64() & (1L << 30)) != 0);
    }

    internal void OnFloatingKeyDown(object sender, KeyEventArgs args)
    {
        var key = args.Key == Key.System ? args.SystemKey : args.Key;
        if (key is (Key.C or Key.V) && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt))
            args.Handled = Dispatch(key == Key.C, args.IsRepeat);
    }

    private bool Dispatch(bool copying, bool repeated)
    {
        // Right Alt can be AltGr on the customer's keyboard.
        if (disposed || !window.Enabled || dispatcher.HasShutdownStarted || GetKeyState(0xa5) < 0)
            return false;
        if (!repeated)
            _ = dispatcher.InvokeAsync(() => { if (!disposed) (copying ? copy : apply)(); }, DispatcherPriority.Input);
        return true;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Forms.Application.RemoveMessageFilter(this);
    }

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int virtualKey);
}
