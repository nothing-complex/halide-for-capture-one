using System;
using System.Reflection;

internal sealed class NativeExportDialog<TFactory, TDialog> where TFactory : class where TDialog : class
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private readonly Func<TFactory, TDialog?> read;
    private readonly PropertyInfo? mainFormSlot;

    internal NativeExportDialog(Type mainForm)
    {
        var slot = mainForm.GetProperty("ExportDialogWindow", Instance);
        var legacyWindow = typeof(TFactory).GetField("ExportDialogWindow", BindingFlags.Instance | BindingFlags.Public);
        if (slot is not null && legacyWindow is not null)
        {
            if (!slot.PropertyType.IsAssignableFrom(typeof(TDialog)) || slot.GetMethod is null || slot.SetMethod is null
                || !typeof(TDialog).IsAssignableFrom(legacyWindow.FieldType))
                throw new InvalidOperationException("Capture One’s main-form Export dialog binding has an unsupported shape.");
            mainFormSlot = slot;
            read = factory => (TDialog?)legacyWindow.GetValue(factory);
            return;
        }

        // Factory-owned modal identified by tkawecki in Spektrafilm Darkroom for Capture One.
        // https://github.com/tkawecki/spektrafilm-darkroom-capture-one/blob/2a3ad6a/NativePanel/ExportHook.cs#L173-L195
        var field = typeof(TFactory).GetField("m_exportDialogWindow", Instance);
        if (field is null || !typeof(TDialog).IsAssignableFrom(field.FieldType))
            throw new MissingMemberException(typeof(TFactory).FullName, "m_exportDialogWindow");
        read = factory => (TDialog?)field.GetValue(factory);
    }

    internal TDialog Read(TFactory factory) => read(factory)
        ?? throw new InvalidOperationException("Capture One did not create the Export dialog.");

    internal void RequireAvailable(object mainForm)
    {
        if (mainFormSlot?.GetValue(mainForm) is not null)
            throw new InvalidOperationException("Close Capture One’s other Export window before exporting with Spektrafilm.");
    }

    internal void Register(object mainForm, TDialog dialog)
    {
        RequireAvailable(mainForm);
        mainFormSlot?.SetValue(mainForm, dialog);
    }

    internal void Release(object mainForm, TDialog dialog)
    {
        if (mainFormSlot is not null && ReferenceEquals(mainFormSlot.GetValue(mainForm), dialog))
            mainFormSlot.SetValue(mainForm, null);
    }
}
