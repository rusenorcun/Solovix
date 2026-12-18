using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace Solovix.Bootstrapper;

/// <summary>
/// Checks that a file carries a valid Authenticode signature (WinVerifyTrust: intact, chains to a trusted root,
/// not expired at signing time) and that the signer is Microsoft Corporation. Used on the .NET runtime installer
/// before it is run elevated. No unsafe code: also compiled into the tests.
/// </summary>
public static class Authenticode
{
    public sealed record Result(bool Valid, string? Signer, string Reason);

    public static Result VerifyMicrosoft(string path, bool checkRevocation)
    {
        var trust = WinVerifyTrustFile(path, checkRevocation);
        if (trust != 0) return new Result(false, null, $"Signature check failed (0x{trust:X8}).");

        string subject, issuer;
        try
        {
#pragma warning disable SYSLIB0057 // the signer certificate of a signed file has no X509CertificateLoader equivalent
            using var cert = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            subject = cert.Subject;
            issuer = cert.Issuer;
        }
        catch (Exception ex)
        {
            return new Result(false, null, "No signer certificate: " + ex.Message);
        }

        return IsMicrosoft(subject, issuer)
            ? new Result(true, subject, "OK")
            : new Result(false, subject, $"Not signed by Microsoft Corporation (issuer: {issuer}).");
    }

    /// <summary>
    /// The signer belongs to Microsoft and its certificate comes from Microsoft's code-signing CA, e.g. the .NET
    /// installers: subject "CN=.NET, O=Microsoft Corporation, ...", issuer "CN=Microsoft Code Signing PCA 2024,
    /// O=Microsoft Corporation, C=US". (WinVerifyTrust has already checked the chain up to a trusted root.)
    /// </summary>
    public static bool IsMicrosoft(string subject, string issuer)
    {
        static List<string> Parts(string dn) => dn.Split(',').Select(p => p.Trim()).ToList();
        var s = Parts(subject);
        var i = Parts(issuer);
        return s.Contains("O=Microsoft Corporation", StringComparer.Ordinal)
               && i.Contains("O=Microsoft Corporation", StringComparer.Ordinal)
               && i.Any(p => p.StartsWith("CN=Microsoft Code Signing PCA", StringComparison.Ordinal));
    }

    private static uint WinVerifyTrustFile(string path, bool checkRevocation)
    {
        var pathPtr = Marshal.StringToHGlobalUni(path);
        var fileInfoPtr = IntPtr.Zero;
        try
        {
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Unsafe.SizeOf<WINTRUST_FILE_INFO>(),
                pcwszFilePath = pathPtr
            };
            fileInfoPtr = Marshal.AllocHGlobal(Unsafe.SizeOf<WINTRUST_FILE_INFO>());
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);

            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Unsafe.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = WTD_UI_NONE,
                fdwRevocationChecks = checkRevocation ? WTD_REVOKE_WHOLECHAIN : WTD_REVOKE_NONE,
                dwUnionChoice = WTD_CHOICE_FILE,
                pFile = fileInfoPtr,
                dwStateAction = WTD_STATEACTION_VERIFY,
                dwProvFlags = checkRevocation ? 0 : WTD_REVOCATION_CHECK_NONE
            };
            var action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
            var result = WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            data.dwStateAction = WTD_STATEACTION_CLOSE;
            WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            return result;
        }
        finally
        {
            if (fileInfoPtr != IntPtr.Zero) Marshal.FreeHGlobal(fileInfoPtr);
            Marshal.FreeHGlobal(pathPtr);
        }
    }

    private static readonly Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private const uint WTD_UI_NONE = 2;
    private const uint WTD_REVOKE_NONE = 0;
    private const uint WTD_REVOKE_WHOLECHAIN = 1;
    private const uint WTD_CHOICE_FILE = 1;
    private const uint WTD_STATEACTION_VERIFY = 1;
    private const uint WTD_STATEACTION_CLOSE = 2;
    private const uint WTD_REVOCATION_CHECK_NONE = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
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

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern uint WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WINTRUST_DATA data);
}
