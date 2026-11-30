using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace FakeFullscreen.Services;

/// <summary>The colour controls AMD's driver exposes per display (Adrenalin → Display →
/// Custom Color). Values are the ADL flag bits.</summary>
public enum ColorKind
{
    Brightness = 1 << 0,
    Contrast = 1 << 1,
    Saturation = 1 << 2,
    Hue = 1 << 3,
    Temperature = 1 << 4
}

public readonly record struct ColorRange(int Current, int Default, int Min, int Max, int Step);

/// <summary>Display colour control through AMD Display Library (atiadlxx.dll, ships with the
/// driver) — the same calls VibranceGUI uses on Radeon. The setting lives in the driver, not
/// in this process, so it survives a crash: callers must restore it themselves.</summary>
public sealed class AmdColorService : IDisposable
{
    public static readonly ColorKind[] AllKinds =
    {
        ColorKind.Saturation, ColorKind.Brightness, ColorKind.Contrast,
        ColorKind.Hue, ColorKind.Temperature
    };

    /// <summary>One physical output: which ADL adapter/display index drives it, and the
    /// Windows device name ("\\.\DISPLAY1") so it can be matched to a monitor.</summary>
    public sealed record Display(int AdapterIndex, int DisplayIndex, string DeviceName, string Name);

    private IntPtr _context;
    private readonly List<Display> _displays = new();

    public bool IsAvailable => _context != IntPtr.Zero && _displays.Count > 0;
    public string Error { get; private set; } = "";
    public IReadOnlyList<Display> Displays => _displays;

    public AmdColorService()
    {
        try
        {
            if (Adl.ADL2_Main_Control_Create(Adl.Malloc, 1, out _context) != Adl.ADL_OK)
            {
                _context = IntPtr.Zero;
                Error = "AMD driver library did not initialise.";
                return;
            }
            EnumerateDisplays();
            if (_displays.Count == 0)
                Error = "No display connected to an AMD GPU was found.";
        }
        catch (DllNotFoundException)
        {
            _context = IntPtr.Zero;
            Error = "AMD driver library (atiadlxx.dll) not found — this needs a Radeon GPU.";
        }
        catch (EntryPointNotFoundException)
        {
            _context = IntPtr.Zero;
            Error = "This AMD driver does not expose display colour control.";
        }
    }

    private void EnumerateDisplays()
    {
        if (Adl.ADL2_Adapter_NumberOfAdapters_Get(_context, out int count) != Adl.ADL_OK || count <= 0)
            return;

        int size = Marshal.SizeOf<Adl.AdapterInfo>();
        IntPtr buffer = Marshal.AllocHGlobal(size * count);
        var adapters = new List<Adl.AdapterInfo>();
        try
        {
            for (int i = 0; i < count; i++)
            {
                // ADL validates iSize on every entry
                Marshal.WriteInt32(buffer + i * size, size);
            }
            if (Adl.ADL2_Adapter_AdapterInfo_Get(_context, buffer, size * count) != Adl.ADL_OK)
                return;
            for (int i = 0; i < count; i++)
                adapters.Add(Marshal.PtrToStructure<Adl.AdapterInfo>(buffer + i * size));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        // The same physical display is reported once per adapter entry — dedupe it
        var seen = new HashSet<(int, int)>();
        foreach (var adapter in adapters)
        {
            if (adapter.iPresent == 0) continue;
            if (Adl.ADL2_Display_DisplayInfo_Get(_context, adapter.iAdapterIndex, out int n,
                    out IntPtr infos, 0) != Adl.ADL_OK || infos == IntPtr.Zero)
                continue;
            try
            {
                int infoSize = Marshal.SizeOf<Adl.ADLDisplayInfo>();
                for (int j = 0; j < n; j++)
                {
                    var info = Marshal.PtrToStructure<Adl.ADLDisplayInfo>(infos + j * infoSize);
                    const int connectedAndMapped = Adl.ADL_DISPLAY_DISPLAYINFO_DISPLAYCONNECTED |
                                                   Adl.ADL_DISPLAY_DISPLAYINFO_DISPLAYMAPPED;
                    if ((info.iDisplayInfoValue & connectedAndMapped) != connectedAndMapped) continue;

                    int adapterIndex = info.displayID.iDisplayLogicalAdapterIndex;
                    int displayIndex = info.displayID.iDisplayLogicalIndex;
                    if (!seen.Add((adapterIndex, displayIndex))) continue;

                    // Device name comes from the adapter entry the display is mapped to
                    var owner = adapters.FirstOrDefault(a => a.iAdapterIndex == adapterIndex);
                    _displays.Add(new Display(adapterIndex, displayIndex,
                        owner.strDisplayName ?? "", info.strDisplayName ?? ""));
                }
            }
            finally
            {
                Marshal.FreeHGlobal(infos);
            }
        }
    }

    /// <summary>Displays a call should touch: the one matching a Windows device name, or every
    /// AMD display when the name is null or matches nothing.</summary>
    public IEnumerable<Display> Resolve(string? deviceName)
    {
        if (deviceName != null)
        {
            var match = _displays.Where(d =>
                d.DeviceName.Equals(deviceName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (match.Count > 0) return match;
        }
        return _displays;
    }

    public ColorRange? GetRange(Display d, ColorKind kind)
    {
        if (_context == IntPtr.Zero) return null;
        return Adl.ADL2_Display_Color_Get(_context, d.AdapterIndex, d.DisplayIndex, (int)kind,
                   out int cur, out int def, out int min, out int max, out int step) == Adl.ADL_OK
            ? new ColorRange(cur, def, min, max, step)
            : null;
    }

    /// <summary>Kinds the driver reports as adjustable on this display.</summary>
    public IReadOnlyList<ColorKind> SupportedKinds(Display d)
    {
        if (_context == IntPtr.Zero) return Array.Empty<ColorKind>();
        if (Adl.ADL2_Display_ColorCaps_Get(_context, d.AdapterIndex, d.DisplayIndex,
                out int caps, out int valid) != Adl.ADL_OK)
            return AllKinds.Where(k => GetRange(d, k) != null).ToList();
        return AllKinds.Where(k => (caps & valid & (int)k) != 0).ToList();
    }

    /// <summary>Saturation ceiling offered past the driver's reported 200. The driver accepts
    /// and stores higher values without complaint; whether they look stronger depends on the
    /// display pipeline, so the UI marks them as beyond the driver's range.</summary>
    public const int SaturationBoostMax = 400;

    /// <summary>Highest value the app lets this control reach.</summary>
    public static int MaxFor(ColorKind kind, ColorRange range) =>
        kind == ColorKind.Saturation ? Math.Max(range.Max, SaturationBoostMax) : range.Max;

    /// <summary>Set one control, clamped to the app's range for it. Skips the driver call when
    /// the value is already current. Returns false if the driver refused.</summary>
    public bool Set(Display d, ColorKind kind, int value)
    {
        if (GetRange(d, kind) is not { } r) return false;
        value = Math.Clamp(value, r.Min, MaxFor(kind, r));
        if (value == r.Current) return true;
        return Adl.ADL2_Display_Color_Set(_context, d.AdapterIndex, d.DisplayIndex, (int)kind, value)
               == Adl.ADL_OK;
    }

    public void Dispose()
    {
        if (_context != IntPtr.Zero)
        {
            Adl.ADL2_Main_Control_Destroy(_context);
            _context = IntPtr.Zero;
        }
    }

    private static class Adl
    {
        public const int ADL_OK = 0;
        public const int ADL_MAX_PATH = 256;
        public const int ADL_DISPLAY_DISPLAYINFO_DISPLAYCONNECTED = 0x1;
        public const int ADL_DISPLAY_DISPLAYINFO_DISPLAYMAPPED = 0x2;

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate IntPtr MallocCallback(int size);

        // ADL allocates result arrays through this; we free them with FreeHGlobal.
        // Static so the delegate can never be garbage-collected while ADL holds it.
        public static readonly MallocCallback Malloc = size => Marshal.AllocHGlobal(size);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        public struct AdapterInfo
        {
            public int iSize;
            public int iAdapterIndex;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)] public string strUDID;
            public int iBusNumber;
            public int iDeviceNumber;
            public int iFunctionNumber;
            public int iVendorID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)] public string strAdapterName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)] public string strDisplayName;
            public int iPresent;
            public int iExist;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)] public string strDriverPath;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)] public string strDriverPathExt;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)] public string strPNPString;
            public int iOSDisplayIndex;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ADLDisplayID
        {
            public int iDisplayLogicalIndex;
            public int iDisplayPhysicalIndex;
            public int iDisplayLogicalAdapterIndex;
            public int iDisplayPhysicalAdapterIndex;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        public struct ADLDisplayInfo
        {
            public ADLDisplayID displayID;
            public int iDisplayControllerIndex;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)] public string strDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)] public string strDisplayManufacturerName;
            public int iDisplayType;
            public int iDisplayOutputType;
            public int iDisplayConnector;
            public int iDisplayInfoMask;
            public int iDisplayInfoValue;
        }

        private const string Dll = "atiadlxx.dll";

        [DllImport(Dll)] public static extern int ADL2_Main_Control_Create(MallocCallback callback, int enumConnectedAdapters, out IntPtr context);
        [DllImport(Dll)] public static extern int ADL2_Main_Control_Destroy(IntPtr context);
        [DllImport(Dll)] public static extern int ADL2_Adapter_NumberOfAdapters_Get(IntPtr context, out int count);
        [DllImport(Dll)] public static extern int ADL2_Adapter_AdapterInfo_Get(IntPtr context, IntPtr info, int inputSize);
        [DllImport(Dll)] public static extern int ADL2_Display_DisplayInfo_Get(IntPtr context, int adapterIndex, out int numDisplays, out IntPtr info, int forceDetect);
        [DllImport(Dll)] public static extern int ADL2_Display_ColorCaps_Get(IntPtr context, int adapterIndex, int displayIndex, out int caps, out int valids);
        [DllImport(Dll)] public static extern int ADL2_Display_Color_Get(IntPtr context, int adapterIndex, int displayIndex, int colorType, out int current, out int @default, out int min, out int max, out int step);
        [DllImport(Dll)] public static extern int ADL2_Display_Color_Set(IntPtr context, int adapterIndex, int displayIndex, int colorType, int current);
    }
}
