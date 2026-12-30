using System.Runtime.InteropServices;
using System.Security.Principal;

namespace RolloutBay.Infrastructure.Security;

public static class ElevationInfo
{
    private const int TokenElevationType = 18;
    private const int ElevationTypeFull = 2;

    /// <summary>
    /// True after "Run as administrator". The other programs of the same user then have fewer rights than this process, so
    /// settings that they can change must not decide what it starts. False when Windows makes no such difference (UAC is off).
    /// </summary>
    public static bool HasMoreRightsThanTheUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return !GetTokenInformation(identity.Token, TokenElevationType, out var type, sizeof(int), out _) || type == ElevationTypeFull;
    }

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr token, int informationClass, out int information, int length, out int returnLength);
}
