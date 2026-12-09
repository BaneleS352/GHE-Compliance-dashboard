using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace GheDiagnostics;

/// <summary>
/// Certificate validation for diagnostics: the system trust store, optionally
/// extended with one operator-supplied private CA. Hostname verification is
/// never relaxed, and no diagnostic can disable TLS validation entirely.
/// </summary>
public static class CertificateTrust
{
    public static X509Certificate2? LoadCa(string? caFile)
    {
        if (string.IsNullOrWhiteSpace(caFile))
        {
            return null;
        }

        if (!File.Exists(caFile))
        {
            throw new InvalidOperationException("The --ca file does not exist.");
        }

        return X509CertificateLoader.LoadCertificateFromFile(caFile);
    }

    public static bool Validate(
        X509Certificate? certificate, SslPolicyErrors errors, X509Certificate2? customCa)
    {
        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        if (certificate is null || customCa is null ||
            (errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
        {
            return false;
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(customCa);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(new X509Certificate2(certificate));
    }
}
