using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace OpenSkiTime.Desktop;

internal static class WindowsInstallerVerifier
{
    // One identity per line. A certificate pin binds the release to this project even when a publisher name is shared.
    internal const string ReleaseSigners = """
        1D3DB65248381C9A41DC006392ECBA30CA21A8B8
        """;

    public static void Verify(string path, string expectedVersion)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new UpdateDownloadException("Installer verification requires Windows.");
        }

        using var signer = ReadVerifiedSigner(path);
        RequireAllowedSigner(signer, ReleaseSigners);
        RequireVersion(FileVersionInfo.GetVersionInfo(path).ProductVersion, expectedVersion);
    }

    internal static void RequireVersion(string? actual, string expected)
    {
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            throw new UpdateDownloadException("The installer product version did not match the update offer.");
        }
    }

    internal static void RequireAllowedSigner(X509Certificate2 certificate, string allowlist)
    {
        var commonNames = certificate.SubjectName.EnumerateRelativeDistinguishedNames()
            .Where(name => !name.HasMultipleElements && name.GetSingleElementType().Value == "2.5.4.3")
            .Select(name => name.GetSingleElementValue()).ToArray();
        var commonName = commonNames.Length == 1 ? commonNames[0] : null;
        if (!IsAllowedSigner(commonName, certificate.Thumbprint, allowlist))
        {
            throw new UpdateDownloadException("The installer's signing certificate is not approved for OpenSkiTime updates.");
        }
    }

    internal static bool IsAllowedSigner(string? commonName, string thumbprint, string allowlist)
    {
        var normalizedThumbprint = NormalizeThumbprint(thumbprint);
        foreach (var line in allowlist.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var pin = NormalizeThumbprint(line);
            if (pin is not null
                ? string.Equals(pin, normalizedThumbprint, StringComparison.OrdinalIgnoreCase)
                : string.Equals(commonName, line, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string? NormalizeThumbprint(string value)
    {
        var hex = string.Concat(value.Where(c => !char.IsWhiteSpace(c) && c is not (':' or '-' or '\u200e' or '\u200f')));
        return hex.Length == 40 && hex.All(Uri.IsHexDigit) ? hex : null;
    }

    internal static X509Certificate2 ReadVerifiedSigner(string path)
    {
        var file = new TrustFile
        {
            Size = (uint)Marshal.SizeOf<TrustFile>(),
            Path = path
        };
        var filePointer = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        try
        {
            Marshal.StructureToPtr(file, filePointer, false);
            var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
            var data = new TrustData
            {
                Size = (uint)Marshal.SizeOf<TrustData>(),
                UiChoice = 2, // WTD_UI_NONE
                UnionChoice = 1, // WTD_CHOICE_FILE
                File = filePointer,
                StateAction = 1, // WTD_STATEACTION_VERIFY
                Flags = 0x3010 // WTD_DISABLE_MD2_MD4 | WTD_CACHE_ONLY_URL_RETRIEVAL | WTD_REVOCATION_CHECK_NONE
            };
            try
            {
                // WinVerifyTrust returns zero on success, not an HRESULT success range.
                if (WinVerifyTrust(new IntPtr(-1), ref action, ref data) != 0 || data.State == IntPtr.Zero)
                {
                    throw new UpdateDownloadException("Windows could not verify the installer's Authenticode signature.");
                }

                var provider = WTHelperProvDataFromStateData(data.State);
                var signerPointer = provider == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
                if (signerPointer != IntPtr.Zero)
                {
                    var signer = Marshal.PtrToStructure<ProviderSigner>(signerPointer);
                    if (signer.Error == 0 && signer.CertificateCount > 0 && signer.Certificates != IntPtr.Zero)
                    {
                        var leaf = Marshal.PtrToStructure<ProviderCertificate>(signer.Certificates);
                        if (leaf.Context != IntPtr.Zero)
                        {
                            return new X509Certificate2(leaf.Context);
                        }
                    }
                }

                throw new UpdateDownloadException("Windows did not return a verified installer signer.");
            }
            finally
            {
                if (data.State != IntPtr.Zero)
                {
                    data.StateAction = 2; // WTD_STATEACTION_CLOSE
                    _ = WinVerifyTrust(new IntPtr(-1), ref action, ref data);
                }
            }
        }
        finally
        {
            Marshal.DestroyStructure<TrustFile>(filePointer);
            Marshal.FreeHGlobal(filePointer);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustFile
    {
        public uint Size;
        public string Path;
        public IntPtr Handle;
        public IntPtr KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size;
        public IntPtr PolicyCallbackData;
        public IntPtr SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public IntPtr File;
        public uint StateAction;
        public IntPtr State;
        public IntPtr UrlReference;
        public uint Flags;
        public uint UiContext;
        public IntPtr SignatureSettings;
    }

    // Prefix of CRYPT_PROVIDER_SGNR through dwError.
    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderSigner
    {
        public uint Size;
        public System.Runtime.InteropServices.ComTypes.FILETIME VerifyAsOf;
        public uint CertificateCount;
        public IntPtr Certificates;
        public uint SignerType;
        public IntPtr SignerInfo;
        public uint Error;
    }

    // Prefix of CRYPT_PROVIDER_CERT through pCert.
    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderCertificate
    {
        public uint Size;
        public IntPtr Context;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint signerIndex,
        [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterSignerIndex);
}
