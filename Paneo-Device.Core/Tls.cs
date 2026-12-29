// TLS helpers: custom trust anchors, fixed host resolution and the mTLS client certificate.

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace Paneo.Device.Core;

internal static class Tls
{
    /// <summary>
    /// Validation for the worker HTTP API: the system trust store, plus an optional extra CA
    /// (like reqwest's add_root_certificate). The host name must always match.
    /// </summary>
    public static RemoteCertificateValidationCallback SystemTrustPlus(X509Certificate2? extraCa) =>
        (_, certificate, _, errors) =>
        {
            if (errors == SslPolicyErrors.None)
                return true;
            if (extraCa is null || certificate is null || errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)
                || errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))
                return false;
            return ChainsTo(new X509Certificate2(certificate), extraCa);
        };

    /// <summary>
    /// Validation for the gRPC connection: only the master CA is trusted, and the certificate
    /// must be issued for <paramref name="expectedHost"/> (grpc_domain or the endpoint host).
    /// </summary>
    public static RemoteCertificateValidationCallback OnlyCa(X509Certificate2 ca, string expectedHost) =>
        (_, certificate, _, _) =>
        {
            if (certificate is null)
                return false;
            var cert = certificate as X509Certificate2 ?? new X509Certificate2(certificate);
            return ChainsTo(cert, ca) && cert.MatchesHostname(expectedHost, allowWildcards: true, allowCommonName: true);
        };

    static bool ChainsTo(X509Certificate2 certificate, X509Certificate2 root)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        return chain.Build(certificate);
    }

    /// <summary>Connects host names matching <paramref name="host"/> to a fixed IP (like curl --resolve).</summary>
    public static Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> ResolvingConnect(string host, IPAddress ip) =>
        async (ctx, ct) =>
        {
            var target = string.Equals(ctx.DnsEndPoint.Host, host, StringComparison.OrdinalIgnoreCase)
                ? new IPEndPoint(ip, ctx.DnsEndPoint.Port)
                : (EndPoint)ctx.DnsEndPoint;

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(target, ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        };

    /// <summary>Device certificate + private key for client authentication.</summary>
    public static X509Certificate2 ClientCertificate(string certPem, string keyPem)
    {
        var cert = X509Certificate2.CreateFromPem(certPem, keyPem);
        if (!OperatingSystem.IsWindows())
            return cert;
        // SChannel cannot use ephemeral keys: round-trip through PKCS#12.
        using (cert)
            return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12), null);
    }

    /// <summary>First certificate of a PEM file / string.</summary>
    public static X509Certificate2 CertificateFromPem(string pem) => X509Certificate2.CreateFromPem(pem);
}
