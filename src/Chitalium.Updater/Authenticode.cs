using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;

namespace Chitalium.Updater;

/// <summary>Проверка на Authenticode подпис чрез WinVerifyTrust.</summary>
[SupportedOSPlatform("windows")]
internal static class Authenticode
{
    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private const uint WtdUiNone = 2;
    private const uint WtdRevokeNone = 0;
    private const uint WtdRevokeWholeChain = 1;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionVerify = 1;
    private const uint WtdStateActionClose = 2;
    private const uint WtdRevocationCheckChainExcludeRoot = 0x80;
    private const uint WtdCacheOnlyUrlRetrieval = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct WintrustFileInfo
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WintrustData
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

    [DllImport("wintrust.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionId, ref WintrustData pWvtData);

    // Кодове на WinVerifyTrust (winerror.h).
    private const uint TrustEProviderUnknown = 0x800B0001;
    private const uint TrustESubjectFormUnknown = 0x800B0003;
    private const uint TrustENoSignature = 0x800B0100;
    private const uint CertERevocationFailure = 0x800B010E;
    private const uint CryptERevocationOffline = 0x80092013;
    private const uint CryptENoRevocationCheck = 0x80092012;

    /// <summary>
    /// Състоянието на подписа, заедно с проверка дали сертификатът е оттеглен. Ако сървърът за оттеглени сертификати
    /// не отговаря, подписът се приема по останалите проверки – иначе спрян чужд сървър би спрял всички обновявания.
    /// </summary>
    public static SignatureInfo Inspect(string file)
    {
        var code = Verify(file, revocation: true);
        if (code is CertERevocationFailure or CryptERevocationOffline or CryptENoRevocationCheck)
            code = Verify(file, revocation: false);
        return code switch
        {
            0 => GetSignerSubject(file) is { } signer ? new(SignatureStatus.Valid, signer) : new(SignatureStatus.Invalid),
            TrustENoSignature or TrustESubjectFormUnknown or TrustEProviderUnknown => SignatureInfo.None,
            _ => new(SignatureStatus.Invalid, GetSignerSubject(file))
        };
    }

    private static uint Verify(string file, bool revocation)
    {
        var pathPtr = Marshal.StringToCoTaskMemUni(file);
        var fileInfoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WintrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(new WintrustFileInfo
            {
                cbStruct = (uint)Marshal.SizeOf<WintrustFileInfo>(),
                pcwszFilePath = pathPtr
            }, fileInfoPtr, false);

            var data = new WintrustData
            {
                cbStruct = (uint)Marshal.SizeOf<WintrustData>(),
                dwUIChoice = WtdUiNone,
                fdwRevocationChecks = revocation ? WtdRevokeWholeChain : WtdRevokeNone,
                dwUnionChoice = WtdChoiceFile,
                pFile = fileInfoPtr,
                dwStateAction = WtdStateActionVerify,
                dwProvFlags = revocation ? WtdRevocationCheckChainExcludeRoot : WtdCacheOnlyUrlRetrieval
            };
            var action = GenericVerifyV2;
            var result = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            data.dwStateAction = WtdStateActionClose;
            WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            return unchecked((uint)result);
        }
        finally
        {
            Marshal.FreeCoTaskMem(fileInfoPtr);
            Marshal.FreeCoTaskMem(pathPtr);
        }
    }

    private static string? GetSignerSubject(string file)
    {
        try
        {
#pragma warning disable SYSLIB0057 // няма алтернатива за четене на сертификата на подписан изпълним файл
            using var cert = X509Certificate.CreateFromSignedFile(file);
#pragma warning restore SYSLIB0057
            return cert.Subject;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }
}
