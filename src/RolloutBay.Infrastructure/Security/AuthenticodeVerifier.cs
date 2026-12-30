using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using RolloutBay.Domain.Abstractions;

namespace RolloutBay.Infrastructure.Security;

/// <summary>
/// Verifies Windows Authenticode digital signatures using WinVerifyTrust
/// and optionally validates the signing certificate subject against an expected publisher.
/// </summary>
public sealed class AuthenticodeVerifier : IAuthenticodeVerifier
{
    private static readonly Guid WintrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    private const uint WtdUiNone = 2;
    private const uint WtdRevocationCheckNone = 0x00000000;
    private const uint WtdRevokeWholeChain = 0x00000001;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionVerify = 0x00000001;
    private const uint WtdStateActionClose = 0x00000002;
    private const uint WtdSaferFlag = 0x00000100;
    private const uint WtdCacheOnlyUrlRetrieval = 0x00001000;
    private const uint WtdRevocationCheckChainExcludeRoot = 0x00000080;
    private const int IncompleteChain = unchecked((int)0x800B010A);
    private const int UnknownRoot = unchecked((int)0x800B0109);
    private const int RevocationFailure = unchecked((int)0x800B010E);
    private const int RevocationOffline = unchecked((int)0x80092013);
    private const int NoRevocationCheck = unchecked((int)0x80092012);

    /// <summary>Windows could not build the chain up to a root that it knows.</summary>
    public static bool IsCertificateMissing(int winTrustStatus) => winTrustStatus is IncompleteChain or UnknownRoot;

    /// <summary>The second check, after the signature itself was fine. Only an unanswered question is tolerated.</summary>
    public static bool IsDistrusted(int winTrustStatus) =>
        winTrustStatus is not (0 or RevocationFailure or RevocationOffline or NoRevocationCheck);

    public AuthenticodeVerificationResult VerifyFile(string filePath, string? expectedPublisher = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (!File.Exists(filePath))
        {
            return new AuthenticodeVerificationResult(
                IsTrusted: false,
                WinTrustStatusCode: -1,
                SignerSubject: null,
                PublisherMatches: false,
                Message: $"File not found for Authenticode verification: '{filePath}'.");
        }

        if ((File.GetAttributes(filePath) & FileAttributes.ReparsePoint) != 0)
        {
            return new AuthenticodeVerificationResult(
                IsTrusted: false,
                WinTrustStatusCode: -1,
                SignerSubject: null,
                PublisherMatches: false,
                Message: $"Reparse point / symlink rejected during Authenticode verification: '{filePath}'.");
        }

        if (!OperatingSystem.IsWindows())
        {
            return new AuthenticodeVerificationResult(
                IsTrusted: false,
                WinTrustStatusCode: -1,
                SignerSubject: null,
                PublisherMatches: false,
                Message: "Authenticode verification is only supported on Windows.");
        }

        var hasNetwork = NetworkInterface.GetIsNetworkAvailable();
        var statusCode = VerifyWithWinTrust(filePath, askForRevocation: false, mayDownload: false);
        if (hasNetwork && IsCertificateMissing(statusCode))
        {
            // A new Windows does not have every certificate yet and gets them when it is allowed to ask.
            statusCode = VerifyWithWinTrust(filePath, askForRevocation: false, mayDownload: true);
        }

        if (statusCode != 0)
        {
            return new AuthenticodeVerificationResult(
                IsTrusted: false,
                WinTrustStatusCode: statusCode,
                SignerSubject: null,
                PublisherMatches: false,
                Message: $"Authenticode signature verification failed (WinVerifyTrust status: 0x{statusCode:X8}).");
        }

        var signerSubject = TryExtractSignerSubject(filePath);
        var publisherMatches = string.IsNullOrWhiteSpace(expectedPublisher) || MatchesPublisherRdn(signerSubject, expectedPublisher);
        if (publisherMatches)
        {
            // Asked separately: "could not ask" must stay different from every other result.
            var revocationStatus = VerifyWithWinTrust(filePath, askForRevocation: true, mayDownload: hasNetwork);
            if (IsDistrusted(revocationStatus))
            {
                return new AuthenticodeVerificationResult(
                    IsTrusted: false,
                    WinTrustStatusCode: revocationStatus,
                    SignerSubject: signerSubject,
                    PublisherMatches: true,
                    Message: $"Authenticode signature verification failed: the certificate of '{signerSubject ?? "Unknown"}' was revoked or is no longer trusted (0x{revocationStatus:X8}).");
            }
        }

        if (publisherMatches && SignatureBlock.HasDataAfterSignature(filePath))
        {
            return new AuthenticodeVerificationResult(
                IsTrusted: false,
                WinTrustStatusCode: 0,
                SignerSubject: signerSubject,
                PublisherMatches: true,
                Message: "Authenticode signature verification failed: the file contains data that the signature does not cover.",
                HasDataAfterSignature: true);
        }

        if (string.IsNullOrWhiteSpace(expectedPublisher))
        {
            return new AuthenticodeVerificationResult(
                IsTrusted: true,
                WinTrustStatusCode: 0,
                SignerSubject: signerSubject,
                PublisherMatches: true,
                Message: $"Authenticode signature verified. Signer: {signerSubject ?? "Unknown"}.");
        }

        if (!publisherMatches)
        {
            return new AuthenticodeVerificationResult(
                IsTrusted: false,
                WinTrustStatusCode: 0,
                SignerSubject: signerSubject,
                PublisherMatches: false,
                Message: $"Authenticode publisher mismatch. Expected '{expectedPublisher}', found '{signerSubject ?? "None"}'.");
        }

        return new AuthenticodeVerificationResult(
            IsTrusted: true,
            WinTrustStatusCode: 0,
            SignerSubject: signerSubject,
            PublisherMatches: true,
            Message: $"Authenticode signature and publisher verified ({signerSubject}).");
    }

    /// <summary>
    /// Validates an expected publisher strictly against parsed X.509 <c>CN</c> or <c>O</c>
    /// Distinguished Name attributes. The whole name must match: "Zoom" does not accept "Zoomify LLC", and spoofed <c>OU</c>/<c>L</c>/<c>STREET</c> fields cannot bypass verification.
    /// </summary>
    public static bool MatchesPublisherRdn(string? signerSubject, string? expectedPublisher)
    {
        if (string.IsNullOrWhiteSpace(signerSubject) || string.IsNullOrWhiteSpace(expectedPublisher))
        {
            return false;
        }

        var target = expectedPublisher.Trim();
        var rdns = ParseDistinguishedNameAttributes(signerSubject);
        foreach (var (key, value) in rdns)
        {
            if ((key.Equals("CN", StringComparison.OrdinalIgnoreCase) || key.Equals("O", StringComparison.OrdinalIgnoreCase))
                && value.Equals(target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static List<(string Key, string Value)> ParseDistinguishedNameAttributes(string subject)
    {
        var results = new List<(string Key, string Value)>();
        var i = 0;
        while (i < subject.Length)
        {
            while (i < subject.Length && (subject[i] == ',' || char.IsWhiteSpace(subject[i]))) i++;
            if (i >= subject.Length) break;

            var eq = subject.IndexOf('=', i);
            if (eq <= i) break;

            var key = subject[i..eq].Trim();
            i = eq + 1;
            while (i < subject.Length && char.IsWhiteSpace(subject[i])) i++;

            string value;
            if (i < subject.Length && subject[i] == '"')
            {
                i++;
                var start = i;
                // A doubled quote is an escaped quote inside the value, not its end.
                while (i < subject.Length && (subject[i] != '"' || (i + 1 < subject.Length && subject[i + 1] == '"')))
                {
                    i += subject[i] == '"' ? 2 : 1;
                }

                value = subject[start..i].Replace("\"\"", "\"", StringComparison.Ordinal).Trim();
                if (i < subject.Length) i++;
            }
            else
            {
                var comma = subject.IndexOf(',', i);
                if (comma < 0)
                {
                    value = subject[i..].Trim();
                    i = subject.Length;
                }
                else
                {
                    value = subject[i..comma].Trim();
                    i = comma + 1;
                }
            }

            if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(value))
            {
                results.Add((key, value));
            }
        }

        return results;
    }

    private static int VerifyWithWinTrust(string filePath, bool askForRevocation, bool mayDownload)
    {
        var fileInfo = new WinTrustFileInfo
        {
            StructSize = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
            FilePathPointer = Marshal.StringToCoTaskMemUni(filePath),
            FileHandle = IntPtr.Zero,
            KnownSubjectPointer = IntPtr.Zero
        };

        var fileInfoPtr = IntPtr.Zero;
        try
        {
            fileInfoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WinTrustFileInfo>());
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);

            var trustData = new WinTrustData
            {
                StructSize = (uint)Marshal.SizeOf<WinTrustData>(),
                PolicyCallbackData = IntPtr.Zero,
                SipClientData = IntPtr.Zero,
                UiChoice = WtdUiNone,
                RevocationChecks = askForRevocation ? WtdRevokeWholeChain : WtdRevocationCheckNone,
                UnionChoice = WtdChoiceFile,
                FileInfoPointer = fileInfoPtr,
                StateAction = WtdStateActionVerify,
                StateData = IntPtr.Zero,
                UrlReference = IntPtr.Zero,
                ProviderFlags = WtdSaferFlag
                    | (askForRevocation ? WtdRevocationCheckChainExcludeRoot : 0)
                    // Without a network, Windows still knows the answers that it got earlier.
                    | (mayDownload ? 0 : WtdCacheOnlyUrlRetrieval),
                UiContext = 0
            };

            var action = WintrustActionGenericVerifyV2;
            var result = WinVerifyTrust(IntPtr.Zero, ref action, ref trustData);

            // Release WinVerifyTrust state handle.
            trustData.StateAction = WtdStateActionClose;
            _ = WinVerifyTrust(IntPtr.Zero, ref action, ref trustData);

            return result;
        }
        finally
        {
            if (fileInfoPtr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(fileInfoPtr);
            }

            if (fileInfo.FilePathPointer != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(fileInfo.FilePathPointer);
            }
        }
    }

    private static string? TryExtractSignerSubject(string filePath)
    {
        try
        {
#pragma warning disable SYSLIB0057 // CreateFromSignedFile is the standard .NET API for PE Authenticode signer inspection
            using var baseCert = X509Certificate.CreateFromSignedFile(filePath);
#pragma warning restore SYSLIB0057
            using var cert2 = new X509Certificate2(baseCert);
            return cert2.Subject;
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int WinVerifyTrust(
        IntPtr hwnd,
        ref Guid pgActionID,
        ref WinTrustData pWVTData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint StructSize;
        public IntPtr FilePathPointer;
        public IntPtr FileHandle;
        public IntPtr KnownSubjectPointer;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustData
    {
        public uint StructSize;
        public IntPtr PolicyCallbackData;
        public IntPtr SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public IntPtr FileInfoPointer;
        public uint StateAction;
        public IntPtr StateData;
        public IntPtr UrlReference;
        public uint ProviderFlags;
        public uint UiContext;
    }
}
