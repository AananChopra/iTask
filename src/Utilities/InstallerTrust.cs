using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace iTask.Utilities;

internal static class InstallerTrust
{
    public static bool Verify(string path, string expectedSigner)
    {
        var file = new TrustFile
        {
            Size = (uint)Marshal.SizeOf<TrustFile>(),
            Path = path,
        };
        IntPtr filePointer = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        Marshal.StructureToPtr(file, filePointer, false);
        var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
        var trust = new TrustData
        {
            Size = (uint)Marshal.SizeOf<TrustData>(),
            UIChoice = 2,        // WTD_UI_NONE
            UnionChoice = 1,     // WTD_CHOICE_FILE
            File = filePointer,
            StateAction = 1,    // WTD_STATEACTION_VERIFY
            ProviderFlags = 0x80, // Check chain revocation, excluding the root.
        };

        try
        {
            if (WinVerifyTrust(new IntPtr(-1), ref action, ref trust) != 0 || trust.StateData == IntPtr.Zero)
                return false;

            // Pin the certificate from the signature Windows actually verified.
            IntPtr provider = WTHelperProvDataFromStateData(trust.StateData);
            if (provider == IntPtr.Zero)
                return false;
            IntPtr signer = WTHelperGetProvSignerFromChain(provider, 0, false, 0);
            if (signer == IntPtr.Zero)
                return false;
            IntPtr cert = WTHelperGetProvCertFromChain(signer, 0);
            if (cert == IntPtr.Zero)
                return false;
            var context = Marshal.PtrToStructure<ProviderCertificate>(cert).Context;
            if (context == IntPtr.Zero)
                return false;
            using var certificate = new X509Certificate2(context);
            return certificate.GetCertHashString(HashAlgorithmName.SHA256)
                .Equals(expectedSigner, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            trust.StateAction = 2; // WTD_STATEACTION_CLOSE
            if (trust.StateData != IntPtr.Zero)
                WinVerifyTrust(new IntPtr(-1), ref action, ref trust);
            Marshal.DestroyStructure<TrustFile>(filePointer);
            Marshal.FreeHGlobal(filePointer);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustFile
    {
        public uint Size;
        public string Path;
        public IntPtr FileHandle;
        public IntPtr KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size;
        public IntPtr PolicyData;
        public IntPtr SipData;
        public uint UIChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public IntPtr File;
        public uint StateAction;
        public IntPtr StateData;
        public IntPtr UrlReference;
        public uint ProviderFlags;
        public uint UIContext;
        public IntPtr SignatureSettings;
    }

    // Leading fields of CRYPT_PROVIDER_CERT. The provider owns the context.
    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderCertificate
    {
        public uint Size;
        public IntPtr Context;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData trust);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr stateData);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint index,
        [MarshalAs(UnmanagedType.Bool)] bool countersigner, uint counterIndex);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint index);
}
