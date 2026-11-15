using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace MannyConnect.Core.Security;

/// <summary>What MannyConnect found when it checked a web server's TLS certificate itself.</summary>
public sealed record CertificateProbe(
    bool Reachable,
    bool SystemTrusted,
    string Host,
    int Port,
    string Subject,
    string Issuer,
    DateTime NotBefore,
    DateTime NotAfter,
    string Fingerprint,
    IReadOnlyList<string> Problems,
    string? Error)
{
    public string HostAndPort => Port == 443 ? Host : $"{Host}:{Port}";
}

/// <summary>
/// Checks HTTPS certificates before the built-in browser loads a page, so a self-signed certificate
/// (normal on switches, printers, iLO/iDRAC and other admin pages) can be confirmed by the user
/// instead of ending in a dead-end error page.
/// </summary>
public static class WebCertificateProbe
{
    public static async Task<CertificateProbe> ProbeAsync(string host, int port, CancellationToken ct = default)
    {
        X509Certificate2? leaf = null;
        var errors = SslPolicyErrors.None;
        X509ChainStatusFlags chainFlags = X509ChainStatusFlags.NoError;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, port, timeout.Token);
            await using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                // Capture the certificate and the system's verdict; the decision is made by the caller.
                RemoteCertificateValidationCallback = (_, cert, chain, policy) =>
                {
                    if (cert is not null) leaf = new X509Certificate2(cert);
                    errors = policy;
                    if (chain is not null)
                        foreach (var s in chain.ChainStatus) chainFlags |= s.Status;
                    return true;
                },
            }, timeout.Token);
        }
        catch (Exception ex) when (leaf is null)
        {
            return new CertificateProbe(false, false, host, port, "", "", default, default, "", [], Describe(ex));
        }
        catch (Exception)
        {
            // The handshake failed after we saw the certificate (e.g. the server wants a client certificate);
            // the certificate is still worth showing.
        }

        if (leaf is null)
            return new CertificateProbe(false, false, host, port, "", "", default, default, "", [], "The server didn't present a certificate.");

        var problems = new List<string>();
        var now = DateTime.Now;
        if (leaf.NotAfter < now) problems.Add($"It expired on {leaf.NotAfter:d MMM yyyy}.");
        else if (leaf.NotBefore > now) problems.Add($"It isn't valid until {leaf.NotBefore:d MMM yyyy}.");
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
            problems.Add($"It was issued for {Names(leaf)}, not {host}.");
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
        {
            if (leaf.SubjectName.RawData.AsSpan().SequenceEqual(leaf.IssuerName.RawData) ||
                chainFlags.HasFlag(X509ChainStatusFlags.UntrustedRoot) && leaf.Subject == leaf.Issuer)
                problems.Add("It is self-signed, so no certificate authority vouches for it.");
            else if (chainFlags.HasFlag(X509ChainStatusFlags.UntrustedRoot) || chainFlags.HasFlag(X509ChainStatusFlags.PartialChain))
                problems.Add("It was issued by an authority this computer doesn't trust.");
            else if (chainFlags.HasFlag(X509ChainStatusFlags.Revoked))
                problems.Add("It has been revoked by its issuer.");
            else if (!chainFlags.HasFlag(X509ChainStatusFlags.NotTimeValid))
                problems.Add("Its certificate chain couldn't be verified.");
        }
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))
            problems.Add("The server didn't present a certificate.");

        return new CertificateProbe(true, errors == SslPolicyErrors.None, host, port,
            leaf.GetNameInfo(X509NameType.SimpleName, false), leaf.GetNameInfo(X509NameType.SimpleName, true),
            leaf.NotBefore, leaf.NotAfter, Fingerprint(leaf.RawData), problems, null);
    }

    /// <summary>SHA-256 of the DER certificate, as colon-separated hex (the format browsers show).</summary>
    public static string Fingerprint(ReadOnlySpan<byte> der) =>
        string.Join(':', SHA256.HashData(der).Select(b => b.ToString("X2")));

    private static string Names(X509Certificate2 cert)
    {
        var names = new List<string>();
        foreach (var ext in cert.Extensions)
            if (ext is X509SubjectAlternativeNameExtension san)
            {
                names.AddRange(san.EnumerateDnsNames());
                names.AddRange(san.EnumerateIPAddresses().Select(ip => ip.ToString()));
            }
        if (names.Count == 0) names.Add(cert.GetNameInfo(X509NameType.SimpleName, false));
        return names.Count <= 3 ? string.Join(", ", names) : string.Join(", ", names.Take(3)) + "…";
    }

    private static string Describe(Exception ex) => ex switch
    {
        OperationCanceledException => "The server didn't respond in time.",
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => "The server refused the connection.",
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData } => "The host name wasn't found.",
        _ => ex.Message,
    };
}

/// <summary>
/// Certificates the user has chosen to trust for the built-in browser: remembered ones (stored like SSH
/// known hosts) and ones trusted for this session only. Only the exact certificate approved is accepted.
/// </summary>
public sealed class WebCertificateTrust
{
    private const string Algorithm = "x509-sha256";
    private readonly KnownHosts _store;
    private readonly HashSet<string> _session = new();
    private readonly object _lock = new();

    public WebCertificateTrust(string path) =>
        _store = new KnownHosts(path, "MannyConnect trusted web certificates (built-in browser): host:port x509-sha256 fingerprint");

    public static string NormaliseHost(string host) => host.Trim().Trim('[', ']').ToLowerInvariant();

    public HostKeyStatus Check(string host, int port, string fingerprint)
    {
        host = NormaliseHost(host);
        lock (_lock)
            if (_session.Contains($"{host}:{port} {fingerprint}")) return HostKeyStatus.Trusted;
        return _store.Check(host, port, Algorithm, fingerprint);
    }

    public bool IsApproved(string host, int port, string fingerprint) =>
        Check(host, port, fingerprint) == HostKeyStatus.Trusted;

    public void Approve(string host, int port, string fingerprint, bool remember)
    {
        host = NormaliseHost(host);
        lock (_lock) _session.Add($"{host}:{port} {fingerprint}");
        if (remember) _store.Remember(host, port, Algorithm, fingerprint);
    }
}
