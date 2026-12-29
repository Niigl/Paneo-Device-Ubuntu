// Validity of the device certificate: when to renew, whether it already expired.

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Paneo.Device.Core;

public readonly record struct Validity(DateTimeOffset NotBefore, DateTimeOffset NotAfter)
{
    public static Validity OfPem(string certPem)
    {
        try
        {
            using var cert = X509Certificate2.CreateFromPem(certPem);
            return new Validity(
                new DateTimeOffset(cert.NotBefore.ToUniversalTime(), TimeSpan.Zero),
                new DateTimeOffset(cert.NotAfter.ToUniversalTime(), TimeSpan.Zero));
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException)
        {
            throw new InvalidDataException($"invalid certificate PEM: {e.Message}", e);
        }
    }

    public bool ExpiredAt(DateTimeOffset now) => now >= NotAfter;

    /// <summary>Renew once two thirds of the lifetime have passed (same rule as worker and master).</summary>
    public DateTimeOffset RenewalDueAt
    {
        get
        {
            var lifetime = NotAfter - NotBefore;
            if (lifetime < TimeSpan.Zero)
                lifetime = TimeSpan.Zero;
            return NotBefore + lifetime * (2.0 / 3.0);
        }
    }

    public bool RenewalDue(DateTimeOffset now) => now >= RenewalDueAt;

    /// <summary>RFC 3339 timestamp for log output.</summary>
    public static string Format(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
}
