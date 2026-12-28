using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Paneo.Device.Tests;

public class CertInfoTests
{
    static Validity ValidityOf(int daysBefore, int daysAfter)
    {
        var now = DateTimeOffset.UtcNow;
        return new Validity(now.AddDays(-daysBefore), now.AddDays(daysAfter));
    }

    [Fact]
    public void RenewalAfterTwoThirds()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.False(ValidityOf(100, 265).RenewalDue(now)); // 100 of 365 days passed
        Assert.True(ValidityOf(250, 115).RenewalDue(now));  // 250 of 365 days passed
        Assert.False(ValidityOf(250, 115).ExpiredAt(now));
        Assert.True(ValidityOf(400, 0).ExpiredAt(now.AddSeconds(1)));
    }

    [Fact]
    public void ParsesGeneratedCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=device-1", key, HashAlgorithmName.SHA256);
        using var cert = req.CreateSelfSigned(
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var v = Validity.OfPem(cert.ExportCertificatePem());
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_767_225_600), v.NotBefore);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_798_761_600), v.NotAfter);
        Assert.True(v.RenewalDueAt > v.NotBefore && v.RenewalDueAt < v.NotAfter);
    }
}
