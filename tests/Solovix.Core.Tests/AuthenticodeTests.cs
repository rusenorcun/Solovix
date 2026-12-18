using Solovix.Bootstrapper;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class AuthenticodeTests
{
    [Fact]
    public void MicrosoftSignedFile_Passes()
    {
        // dotnet.exe is Authenticode-signed by Microsoft Corporation (embedded signature, not a catalog).
        var dotnet = Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", "..", "dotnet.exe");
        if (!File.Exists(dotnet)) return; // unusual layout (e.g. a zip-extracted SDK): nothing to check against
        var r = Authenticode.VerifyMicrosoft(Path.GetFullPath(dotnet), checkRevocation: false);
        Assert.True(r.Valid, r.Reason);
        Assert.Contains("O=Microsoft Corporation", r.Signer);
    }

    [Fact]
    public void UnsignedOrTamperedFile_Fails()
    {
        var file = Path.Combine(Path.GetTempPath(), $"solovix-unsigned-{Guid.NewGuid():N}.exe");
        try
        {
            File.WriteAllBytes(file, [0x4D, 0x5A, 0x90, 0x00, 1, 2, 3, 4]);
            Assert.False(Authenticode.VerifyMicrosoft(file, checkRevocation: false).Valid);

            // A copy of a signed file with one byte changed no longer verifies.
            var dotnet = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", "..", "dotnet.exe"));
            if (!File.Exists(dotnet)) return;
            var bytes = File.ReadAllBytes(dotnet);
            bytes[bytes.Length / 2] ^= 0xFF;
            File.WriteAllBytes(file, bytes);
            Assert.False(Authenticode.VerifyMicrosoft(file, checkRevocation: false).Valid);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private const string MsIssuer = "CN=Microsoft Code Signing PCA 2024, O=Microsoft Corporation, C=US";

    [Theory]
    [InlineData("CN=.NET, O=Microsoft Corporation, L=Redmond, S=Washington, C=US", MsIssuer, true)]
    [InlineData("CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US", "CN=Microsoft Code Signing PCA 2011, O=Microsoft Corporation, L=Redmond, S=Washington, C=US", true)]
    [InlineData("CN=.NET, O=Evil Ltd, C=US", MsIssuer, false)]
    [InlineData("CN=Contoso, O=Microsoft Corporation Ltd", MsIssuer, false)]
    [InlineData("CN=.NET, O=Microsoft Corporation, C=US", "CN=Some Public CA, O=Some CA Inc, C=US", false)]
    [InlineData("CN=.NET, O=Microsoft Corporation, C=US", "CN=Microsoft Code Signing PCA 2024, O=Not Microsoft, C=US", false)]
    public void SignerIdentity(string subject, string issuer, bool ok) => Assert.Equal(ok, Authenticode.IsMicrosoft(subject, issuer));

    [Fact]
    public void RealRuntimeInstaller_Passes_WhenCached()
    {
        // build.bat downloads it to .cache\ for the offline package; skip when it is not there (e.g. a fresh clone).
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Solovix.sln"))) dir = Path.GetDirectoryName(dir);
        var file = dir is null ? null : Path.Combine(dir, ".cache", "windowsdesktop-runtime-11-win-x64.exe");
        if (file is null || !File.Exists(file)) return;
        var r = Authenticode.VerifyMicrosoft(file, checkRevocation: false);
        Assert.True(r.Valid, r.Reason);
    }
}
