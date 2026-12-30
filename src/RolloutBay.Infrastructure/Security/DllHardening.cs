using System.Runtime.InteropServices;

namespace RolloutBay.Infrastructure.Security;

/// <summary>
/// Hardens the process DLL search order against DLL hijacking by restricting
/// implicit DLL loading to Windows System32.
/// </summary>
public static partial class DllHardening
{
    private const uint LoadLibrarySearchSystem32 = 0x00000800;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetDefaultDllDirectories(uint directoryFlags);

    public static bool Apply()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        return SetDefaultDllDirectories(LoadLibrarySearchSystem32);
    }
}
