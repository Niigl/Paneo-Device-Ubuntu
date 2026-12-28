using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;

namespace Paneo.Device.Tests;

public class IdentityTests
{
    [Fact]
    public void CreatesAndReloadsIdentity()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"paneo-identity-test-{Guid.NewGuid():N}");
        try
        {
            var store = Store.Open(dir);
            var first = Identity.LoadOrCreate(store, "device-1", NullLogger.Instance);
            Assert.Equal(64, first.FingerprintFull.Length);
            Assert.Equal(first.FingerprintFull[..8], first.Fingerprint);
            Assert.Contains("BEGIN CERTIFICATE REQUEST", first.CsrPem);
            Assert.Contains("BEGIN PRIVATE KEY", first.KeyPem);

            var second = Identity.LoadOrCreate(store, "device-1", NullLogger.Instance);
            Assert.Equal(first.FingerprintFull, second.FingerprintFull);
            Assert.Equal(first.CsrPem, second.CsrPem);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void FingerprintMatchesCsrPublicKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = Identity.CreateCsr(key, "foyer");
        var parsed = System.Security.Cryptography.X509Certificates.CertificateRequest.LoadSigningRequestPem(
            csr, HashAlgorithmName.SHA256);
        Assert.Equal("CN=foyer", parsed.SubjectName.Name);
        var spki = parsed.PublicKey.ExportSubjectPublicKeyInfo();
        Assert.Equal(Convert.ToHexString(SHA256.HashData(spki)), Identity.FingerprintOf(key));
    }
}
