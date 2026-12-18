using System.Reflection;
using System.Runtime.InteropServices;

namespace EdTouchPanel.VJoy;

/// <summary>
/// Raw P/Invoke declarations for vJoy's native vJoyInterface.dll.
///
/// Deliberately NOT using the vendor's vJoyInterfaceWrap.dll here: that
/// wrapper is an old C++/CLI "mixed-mode" assembly built against the
/// .NET Framework CLR, and mixed-mode assemblies like that generally do
/// not load inside modern .NET (Core/5+/10) processes. Calling the plain
/// native DLL directly via P/Invoke works identically on .NET Framework
/// and on .NET 10, and is exactly what other language bindings (e.g.
/// Python's pyvjoy) do under the hood.
///
/// Signatures taken from vJoy's public vjoyinterface.h. All exported
/// functions use the __cdecl calling convention.
///
/// vJoy's installer puts this DLL in its own Program Files folder, which
/// is not on the default DLL search path (that's just the app's own
/// folder, System32, and PATH) - a plain [DllImport("vJoyInterface.dll")]
/// fails to find it from anywhere else. The static constructor below
/// registers a resolver that checks vJoy's standard install locations
/// before giving up, so this works regardless of where the app itself is
/// run from, with no manual DLL copying required.
/// </summary>
internal static class VJoyNative
{
    private const string Dll = "vJoyInterface.dll";

    static VJoyNative()
    {
        NativeLibrary.SetDllImportResolver(typeof(VJoyNative).Assembly, ResolveDll);
    }

    private static IntPtr ResolveDll(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, Dll, StringComparison.OrdinalIgnoreCase))
            return IntPtr.Zero; // not ours - let the default resolver handle it

        foreach (var candidate in CandidatePaths())
        {
            if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var handle))
                return handle;
        }

        return IntPtr.Zero; // none found - falls through to normal resolution (-> DllNotFoundException)
    }

    private static IEnumerable<string> CandidatePaths()
    {
        // Right next to the app, in case someone does copy it there manually.
        yield return Path.Combine(AppContext.BaseDirectory, Dll);

        // vJoy's actual default install layout (confirmed: BrunnerInnovation
        // v2.2.2.0 puts the 64-bit DLL at "...\vJoy\x64\vJoyInterface.dll").
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        yield return Path.Combine(programFiles, "vJoy", "x64", Dll);
        yield return Path.Combine(programFiles, "vJoy", Dll);
        yield return Path.Combine(programFilesX86, "vJoy", "x86", Dll);
        yield return Path.Combine(programFilesX86, "vJoy", Dll);
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern bool vJoyEnabled();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int GetVJDStatus(uint rID);

    /// <summary>How many buttons vJoyConf currently has configured for this
    /// device - NOT a fixed constant, it's whatever the user last set
    /// "Number of Buttons" to. Returns 0 (or a negative value) if the
    /// device doesn't exist/isn't configured.</summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int GetVJDButtonNumber(uint rID);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern bool AcquireVJD(uint rID);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void RelinquishVJD(uint rID);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern bool ResetVJD(uint rID);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern bool SetAxis(int value, uint rID, uint axis);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern bool SetBtn(bool value, uint rID, byte nBtn);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern bool DriverMatch(ref ushort dllVer, ref ushort drvVer);

    // VjdStat enum values, per vJoy's header (VJD_STAT_OWN = 0 ... VJD_STAT_UNKN = 4)
    public const int VJD_STAT_OWN = 0;
    public const int VJD_STAT_FREE = 1;
    public const int VJD_STAT_BUSY = 2;
    public const int VJD_STAT_MISS = 3;

    // HID Generic Desktop page usage IDs (USB-IF standard), as vJoy exposes axes.
    public const uint HID_USAGE_X = 0x30;
    public const uint HID_USAGE_Y = 0x31;
    public const uint HID_USAGE_Z = 0x32;
    public const uint HID_USAGE_RX = 0x33;
    public const uint HID_USAGE_RY = 0x34;
    public const uint HID_USAGE_RZ = 0x35;
    public const uint HID_USAGE_SL0 = 0x36;
    public const uint HID_USAGE_SL1 = 0x37;

    public static uint AxisUsageFor(string name) => name.ToUpperInvariant() switch
    {
        "X" => HID_USAGE_X,
        "Y" => HID_USAGE_Y,
        "Z" => HID_USAGE_Z,
        "RX" => HID_USAGE_RX,
        "RY" => HID_USAGE_RY,
        "RZ" => HID_USAGE_RZ,
        "SL0" => HID_USAGE_SL0,
        "SL1" => HID_USAGE_SL1,
        _ => throw new ArgumentException($"Unknown vJoy axis name: {name}"),
    };
}
