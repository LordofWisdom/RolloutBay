using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace RolloutBay.Infrastructure.Security;

/// <summary>
/// Dependency-free Windows DPAPI (CryptProtectData / CryptUnprotectData) wrapper
/// for protecting per-user anti-tamper anchors and brute-force throttle counters.
/// </summary>
internal static class DpapiHelper
{
    private const int CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    public static byte[] ProtectCurrentUser(byte[] plaintext, byte[]? optionalEntropy = null)
    {
        ArgumentNullException.ThrowIfNull(plaintext);

        var inputBlob = default(DataBlob);
        var entropyBlob = default(DataBlob);
        var outputBlob = default(DataBlob);

        try
        {
            inputBlob = AllocateBlob(plaintext);
            if (optionalEntropy is { Length: > 0 })
            {
                entropyBlob = AllocateBlob(optionalEntropy);
            }

            var ok = CryptProtectData(
                ref inputBlob,
                "RolloutBay Security Anchor",
                ref entropyBlob,
                IntPtr.Zero,
                IntPtr.Zero,
                CryptProtectUiForbidden,
                out outputBlob);

            if (!ok)
            {
                throw new CryptographicException("Windows DPAPI CryptProtectData failed.", new Win32Exception(Marshal.GetLastWin32Error()));
            }

            var result = new byte[outputBlob.cbData];
            if (outputBlob.cbData > 0 && outputBlob.pbData != IntPtr.Zero)
            {
                Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
            }

            return result;
        }
        finally
        {
            FreeInputBlob(ref inputBlob);
            FreeInputBlob(ref entropyBlob);
            if (outputBlob.pbData != IntPtr.Zero)
            {
                _ = LocalFree(outputBlob.pbData);
            }
        }
    }

    public static byte[] UnprotectCurrentUser(byte[] ciphertext, byte[]? optionalEntropy = null)
    {
        ArgumentNullException.ThrowIfNull(ciphertext);

        var inputBlob = default(DataBlob);
        var entropyBlob = default(DataBlob);
        var outputBlob = default(DataBlob);

        try
        {
            inputBlob = AllocateBlob(ciphertext);
            if (optionalEntropy is { Length: > 0 })
            {
                entropyBlob = AllocateBlob(optionalEntropy);
            }

            var ok = CryptUnprotectData(
                ref inputBlob,
                IntPtr.Zero,
                ref entropyBlob,
                IntPtr.Zero,
                IntPtr.Zero,
                CryptProtectUiForbidden,
                out outputBlob);

            if (!ok)
            {
                throw new CryptographicException("Windows DPAPI CryptUnprotectData failed.", new Win32Exception(Marshal.GetLastWin32Error()));
            }

            var result = new byte[outputBlob.cbData];
            if (outputBlob.cbData > 0 && outputBlob.pbData != IntPtr.Zero)
            {
                Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
            }

            return result;
        }
        finally
        {
            FreeInputBlob(ref inputBlob);
            FreeInputBlob(ref entropyBlob);
            if (outputBlob.pbData != IntPtr.Zero)
            {
                if (outputBlob.cbData > 0)
                {
                    ZeroUnmanaged(outputBlob.pbData, outputBlob.cbData);
                }

                _ = LocalFree(outputBlob.pbData);
            }
        }
    }

    private static DataBlob AllocateBlob(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return default;
        }

        var ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return new DataBlob { cbData = bytes.Length, pbData = ptr };
    }

    private static void FreeInputBlob(ref DataBlob blob)
    {
        if (blob.pbData == IntPtr.Zero)
        {
            return;
        }

        if (blob.cbData > 0)
        {
            ZeroUnmanaged(blob.pbData, blob.cbData);
        }

        Marshal.FreeHGlobal(blob.pbData);
        blob.pbData = IntPtr.Zero;
        blob.cbData = 0;
    }

    private static void ZeroUnmanaged(IntPtr ptr, int length)
    {
        var zeros = new byte[Math.Min(length, 4096)];
        var offset = 0;
        while (offset < length)
        {
            var chunk = Math.Min(zeros.Length, length - offset);
            Marshal.Copy(zeros, 0, IntPtr.Add(ptr, offset), chunk);
            offset += chunk;
        }
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
