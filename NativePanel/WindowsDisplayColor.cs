using System;
using System.Runtime.InteropServices;

internal enum WindowsDisplayColorMode { Unknown, Sdr, WideColor, Hdr, AdvancedColor }

internal static class WindowsDisplayColor
{
    private const uint OnlyActivePaths = 2;
    private const int InsufficientBuffer = 122;
    private const uint GetSourceName = 1;
    private const uint GetAdvancedColorInfo = 9;
    private const uint GetAdvancedColorInfo2 = 15;

    // Use the display source's GDI name to match Screen.FromHandle. A
    // mirrored source can have more than one target, so require agreement.
    internal static WindowsDisplayColorMode Read(string displayDevice)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (GetDisplayConfigBufferSizes(OnlyActivePaths, out var pathCount, out var modeCount) != 0
                || pathCount is 0 or > 256 || modeCount is 0 or > 1024)
                return WindowsDisplayColorMode.Unknown;
            var paths = new PathInfo[pathCount];
            var modes = new ModeInfo[modeCount];
            var result = QueryDisplayConfig(OnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (result == InsufficientBuffer) continue;
            if (result != 0) break;

            WindowsDisplayColorMode? observed = null;
            foreach (var path in paths.AsSpan(0, (int)pathCount))
            {
                var name = new SourceName { Header = new(GetSourceName, (uint)Marshal.SizeOf<SourceName>(), path.Source.Adapter, path.Source.Id) };
                if (DisplayConfigGetDeviceInfo(ref name) != 0
                    || !string.Equals(name.Device, displayDevice, StringComparison.OrdinalIgnoreCase)) continue;
                var next = ReadTarget(path.Target);
                if (observed is { } previous && previous != next) return WindowsDisplayColorMode.Unknown;
                observed = next;
            }
            return observed ?? WindowsDisplayColorMode.Unknown;
        }
        return WindowsDisplayColorMode.Unknown;
    }

    private static WindowsDisplayColorMode ReadTarget(PathTarget target)
    {
        var state = new AdvancedColorInfo { Header = new(GetAdvancedColorInfo2, (uint)Marshal.SizeOf<AdvancedColorInfo>(), target.Adapter, target.Id) };
        if (DisplayConfigGetDeviceInfo(ref state) == 0) return ModernMode(state.Mode);

        // The legacy query does not identify the active mode. A negative
        // answer on Windows 11 cannot rule out automatic SDR management.
        state.Header = new(GetAdvancedColorInfo, (uint)Marshal.SizeOf<AdvancedColorInfo>() - sizeof(uint), target.Adapter, target.Id);
        return DisplayConfigGetDeviceInfo(ref state) == 0
            ? LegacyMode(state.Flags, OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            : WindowsDisplayColorMode.Unknown;
    }

    internal static WindowsDisplayColorMode ModernMode(uint activeMode) => activeMode switch
    {
        0 => WindowsDisplayColorMode.Sdr,
        1 => WindowsDisplayColorMode.WideColor,
        2 => WindowsDisplayColorMode.Hdr,
        _ => WindowsDisplayColorMode.Unknown,
    };

    internal static WindowsDisplayColorMode LegacyMode(uint flags, bool windows11)
    {
        const uint enabledOrWideColorEnforced = 0b110;
        if ((flags & enabledOrWideColorEnforced) != 0) return WindowsDisplayColorMode.AdvancedColor;
        return windows11 ? WindowsDisplayColorMode.Unknown : WindowsDisplayColorMode.Sdr;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct AdapterId(uint Low, int High);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct DeviceHeader(uint Type, uint Size, AdapterId Adapter, uint Id);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SourceName
    {
        internal DeviceHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        internal string? Device;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdvancedColorInfo
    {
        internal DeviceHeader Header;
        internal uint Flags, Encoding, BitsPerChannel, Mode;
    }

    // QueryDisplayConfig also returns mode records and path fields that this
    // read-only probe doesn't consume. Retain their wingdi.h sizes and alignment.
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct ModeInfo { [FieldOffset(0)] private ulong alignment; }

    [StructLayout(LayoutKind.Sequential, Size = 20)]
    private struct PathSource { internal AdapterId Adapter; internal uint Id; }

    [StructLayout(LayoutKind.Sequential, Size = 48)]
    private struct PathTarget { internal AdapterId Adapter; internal uint Id; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathInfo { internal PathSource Source; internal PathTarget Target; internal uint Flags; }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] PathInfo[] paths,
        ref uint modeCount, [Out] ModeInfo[] modes, IntPtr topology);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int DisplayConfigGetDeviceInfo(ref SourceName header);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int DisplayConfigGetDeviceInfo(ref AdvancedColorInfo header);
}
