using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;

internal static class DisplayProfileDiagnostic
{
    internal enum Surface { Unknown, Viewer, MainWindow }

    internal readonly record struct Presentation(Surface Source, WindowsDisplayColorMode Mode, string? AssociatedIccSha256,
        string? CaptureOneIccSha256);

    // Report the Windows association and the profile observed in Capture One
    // independently. Neither field measures the pixels after composition.
    internal static Presentation Read(object window, (nint Handle, string? CaptureOneProfile) viewer)
    {
        if (viewer.Handle != 0)
        {
            var device = Screen.FromHandle(viewer.Handle).DeviceName;
            return new(Surface.Viewer, WindowsDisplayColor.Read(device), ReadAssociatedIccSha256(device),
                HashInstalledIcc(viewer.CaptureOneProfile));
        }
        if (window is not Form { IsDisposed: false, IsHandleCreated: true } form) return default;
        var fallback = Screen.FromHandle(form.Handle).DeviceName;
        return new(Surface.MainWindow, WindowsDisplayColor.Read(fallback), ReadAssociatedIccSha256(fallback), null);
    }

    private static string? ReadAssociatedIccSha256(string device)
    {
        var context = CreateDCW(device, device, null, IntPtr.Zero);
        if (context == IntPtr.Zero) return null;
        try
        {
            uint characters = 0;
            GetICMProfileW(context, ref characters, null);
            if (characters is 0 or > 32768) return null;
            var name = new StringBuilder((int)characters);
            if (!GetICMProfileW(context, ref characters, name)) return null;
            return HashInstalledIcc(name.ToString());
        }
        finally { DeleteDC(context); }
    }

    private static string? HashInstalledIcc(string? profile)
    {
        if (profile is null || !Path.IsPathFullyQualified(profile)) return null;
        try
        {
            profile = Path.GetFullPath(profile);
            var profileDirectory = Path.Combine(Environment.SystemDirectory, "spool", "drivers", "color");
            if (!string.Equals(Path.GetDirectoryName(profile), profileDirectory, StringComparison.OrdinalIgnoreCase))
                return null;
            using var stream = File.OpenRead(profile);
            if (stream.Length is < 128 or > 16 * 1024 * 1024) return null;
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr CreateDCW(string driver, string device, string? output, IntPtr deviceMode);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetICMProfileW(IntPtr context, ref uint characters, StringBuilder? fileName);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr context);
}
