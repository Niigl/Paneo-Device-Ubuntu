// Private key, CSR and fingerprint of this device.

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;

namespace Paneo.Device.Core;

public sealed class Identity
{
    /// <summary>
    /// Number of hex characters of the SHA-256 hash that form the short
    /// fingerprint shown in the log and compared by the admin on approval.
    /// </summary>
    public const int FingerprintLength = 8;

    /// <summary>Private key, PKCS#8 PEM.</summary>
    public required string KeyPem { get; init; }
    public required string CsrPem { get; init; }
    /// <summary>Full SHA-256 over the DER encoded public key (SubjectPublicKeyInfo), hex upper-case.</summary>
    public required string FingerprintFull { get; init; }
    /// <summary>First <see cref="FingerprintLength"/> characters of <see cref="FingerprintFull"/>.</summary>
    public required string Fingerprint { get; init; }

    /// <summary>Loads key + CSR from the store, or generates and persists new ones.</summary>
    public static Identity LoadOrCreate(Store store, string deviceName, ILogger log)
    {
        using var key = ECDsa.Create();
        var pem = store.ReadKey();
        if (pem is not null)
        {
            try
            {
                key.ImportFromPem(pem);
            }
            catch (Exception e) when (e is ArgumentException or CryptographicException)
            {
                throw new InvalidOperationException($"stored private key is invalid: {e.Message}", e);
            }
        }
        else
        {
            log.LogInformation("no private key found, generating a new ECDSA P-256 key");
            key.GenerateKey(ECCurve.NamedCurves.nistP256);
            store.WriteKey(key.ExportPkcs8PrivateKeyPem());
            // A new key invalidates any CSR / registration made with an old one.
            store.ClearCsr();
            store.ClearRegistration();
        }

        var csr = store.ReadCsr();
        if (csr is null)
        {
            csr = CreateCsr(key, deviceName);
            store.WriteCsr(csr);
        }

        var full = FingerprintOf(key);
        return new Identity
        {
            KeyPem = key.ExportPkcs8PrivateKeyPem(),
            CsrPem = csr,
            FingerprintFull = full,
            Fingerprint = full[..FingerprintLength],
        };
    }

    internal static string CreateCsr(ECDsa key, string deviceName)
    {
        var subject = new X500DistinguishedNameBuilder();
        subject.AddCommonName(deviceName);
        var request = new CertificateRequest(subject.Build(), key, HashAlgorithmName.SHA256);
        return request.CreateSigningRequestPem() + "\n";
    }

    /// <summary>
    /// SHA-256 over the public key (SubjectPublicKeyInfo DER) of the CSR.
    /// The master can recompute the same value from the CSR it receives.
    /// </summary>
    internal static string FingerprintOf(ECDsa key) =>
        Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));
}
