using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Stampezi.Service;

/// <summary>
/// Whether a downloaded installer really is ours. This is the security boundary of the
/// whole update feature: the file it approves is about to run as SYSTEM.
///
/// Two questions, both of which must be answered:
///   1. Is the file's signature intact over its current bytes? Only WinVerifyTrust can say.
///      Reading the embedded certificate alone would happily name the original signer of a
///      file somebody has since modified.
///   2. Is the signer OUR certificate? Any valid Authenticode signature satisfies (1) -
///      including one bought by an attacker - so the thumbprint has to be pinned.
/// </summary>
internal static class Authenticode
{
    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    private const uint WtdUiNone = 2;
    private const uint WtdRevokeNone = 0;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionVerify = 1;
    private const uint WtdStateActionClose = 2;
    private const uint WtdSaferFlag = 0x100;

    /// <summary>
    /// True when the signature covers the file as it stands. Revocation is deliberately not
    /// checked: it needs the network, and a shop PC that cannot reach a CRL responder must
    /// not hang here. Pinning the thumbprint is what carries the weight instead.
    /// </summary>
    public static bool IsSignatureValid(string path)
    {
        var fileInfo = new WinTrustFileInfo
        {
            cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
            pcwszFilePath = Marshal.StringToCoTaskMemUni(path)
        };

        var fileInfoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WinTrustFileInfo>());
        var dataPtr = IntPtr.Zero;

        try
        {
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, fDeleteOld: false);

            var data = new WinTrustData
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                dwUIChoice = WtdUiNone,
                fdwRevocationChecks = WtdRevokeNone,
                dwUnionChoice = WtdChoiceFile,
                pFile = fileInfoPtr,
                dwStateAction = WtdStateActionVerify,
                dwProvFlags = WtdSaferFlag
            };

            dataPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WinTrustData>());
            Marshal.StructureToPtr(data, dataPtr, fDeleteOld: false);

            var result = WinVerifyTrust(IntPtr.Zero, GenericVerifyV2, dataPtr);

            // The verify call allocates state that must be handed back, successful or not.
            var close = Marshal.PtrToStructure<WinTrustData>(dataPtr);
            close.dwStateAction = WtdStateActionClose;
            Marshal.StructureToPtr(close, dataPtr, fDeleteOld: true);
            WinVerifyTrust(IntPtr.Zero, GenericVerifyV2, dataPtr);

            return result == 0;
        }
        finally
        {
            if (dataPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(dataPtr);
            Marshal.FreeCoTaskMem(fileInfo.pcwszFilePath);
            Marshal.FreeCoTaskMem(fileInfoPtr);
        }
    }

    /// <summary>SHA1 thumbprint of the signing certificate, or null when unsigned.</summary>
    public static string? SignerThumbprint(string path)
    {
        try
        {
            using var certificate = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
            return certificate.Thumbprint;
        }
        catch (Exception e) when (e is CryptographicException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern int WinVerifyTrust(
        IntPtr window, [MarshalAs(UnmanagedType.LPStruct)] Guid actionId, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustFileInfo
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }
}
