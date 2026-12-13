using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Pdc.Core.Api;

/// <summary>
/// Trust-on-first-use certificate validation. A certificate that the OS trusts is always accepted;
/// otherwise its SHA-256 fingerprint must match the pinned one. When it does not, the fingerprint is
/// recorded in <see cref="LastRejectedFingerprint"/> so the UI can ask the user to trust it.
/// </summary>
public sealed class CertificatePinning
{
    public string? PinnedFingerprint { get; set; }
    public string? LastRejectedFingerprint { get; private set; }
    public string? LastRejectedSubject { get; private set; }

    public CertificatePinning(string? pinnedFingerprint) => PinnedFingerprint = pinnedFingerprint;

    public static string Fingerprint(X509Certificate2 cert) =>
        Convert.ToHexString(SHA256.HashData(cert.RawData)).Chunk(2)
            .Select(c => new string(c)).Aggregate((a, b) => a + ":" + b);

    public static bool FingerprintsMatch(string? a, string? b) =>
        a is not null && b is not null &&
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string s) => s.Replace(":", "").Replace(" ", "").Trim();

    public bool Validate(X509Certificate2? cert, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (cert is null) return false;
        var fp = Fingerprint(cert);
        if (FingerprintsMatch(fp, PinnedFingerprint)) return true;
        LastRejectedFingerprint = fp;
        LastRejectedSubject = cert.Subject;
        return false;
    }

    public HttpClientHandler CreateHandler() => new()
    {
        ServerCertificateCustomValidationCallback = (_, cert, _, errors) => Validate(cert, errors),
        UseCookies = false,
    };
}

/// <summary>Thrown when the server presents a certificate the user has not trusted yet.</summary>
public sealed class UntrustedCertificateException(string fingerprint, string? subject, Exception inner)
    : Exception($"The server certificate is not trusted. SHA-256 fingerprint: {fingerprint}", inner)
{
    public string Fingerprint { get; } = fingerprint;
    public string? Subject { get; } = subject;
}
