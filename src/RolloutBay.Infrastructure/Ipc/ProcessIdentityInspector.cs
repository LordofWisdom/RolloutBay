using System.Runtime.InteropServices;
using System.Security.Principal;

namespace RolloutBay.Infrastructure.Ipc;

/// <summary>
/// Queries the OS kernel for the Windows user SID owning a given process ID.
/// Used by the elevated <c>RolloutBay.Worker</c> to grant least-privilege Named Pipe
/// access specifically to the launching standard-user Desktop process during
/// Azure Entra ID / Active Directory Over-the-Shoulder (OTS) UAC elevation.
/// </summary>
public static class ProcessIdentityInspector
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenUserClass = 1;

    public static SecurityIdentifier? TryGetProcessUserSid(int processId)
    {
        if (!OperatingSystem.IsWindows() || processId <= 0)
        {
            return null;
        }

        var processHandle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (processHandle == IntPtr.Zero)
        {
            return null;
        }

        var tokenHandle = IntPtr.Zero;
        var buffer = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(processHandle, TokenQuery, out tokenHandle) || tokenHandle == IntPtr.Zero)
            {
                return null;
            }

            _ = GetTokenInformation(tokenHandle, TokenUserClass, IntPtr.Zero, 0, out var requiredLength);
            if (requiredLength <= 0 || requiredLength > 4096)
            {
                return null;
            }

            buffer = Marshal.AllocHGlobal(requiredLength);
            if (!GetTokenInformation(tokenHandle, TokenUserClass, buffer, requiredLength, out _))
            {
                return null;
            }

            // TOKEN_USER begins with SID_AND_ATTRIBUTES { IntPtr Sid; uint Attributes; }
            var sidPtr = Marshal.ReadIntPtr(buffer);
            return sidPtr == IntPtr.Zero ? null : new SecurityIdentifier(sidPtr);
        }
        catch (Exception ex) when (ex is ArgumentException or SystemException)
        {
            return null;
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            if (tokenHandle != IntPtr.Zero) _ = CloseHandle(tokenHandle);
            _ = CloseHandle(processHandle);
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        int tokenInformationLength,
        out int returnLength);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
