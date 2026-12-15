using System.Net;
using System.Security.Authentication;
using FluentFTP;
using FluentFTP.Exceptions;
using MannyConnect.Core.Model;
using MannyConnect.Core.Security;

namespace MannyConnect.App.Sessions;

/// <summary>FTP and FTPS (explicit or implicit TLS) for the file panel, using FluentFTP.</summary>
internal sealed class FtpFiles : IRemoteFiles
{
    private readonly FtpClient _ftp;

    private FtpFiles(FtpClient ftp, string kind)
    {
        _ftp = ftp;
        Kind = kind;
    }

    public string Kind { get; }
    public bool IsConnected => _ftp.IsConnected;
    public string Home { get; private set; } = "/";

    /// <summary>
    /// Connects and logs in, asking for a password when none is saved and about certificates the system doesn't
    /// trust. Runs on a background thread.
    /// </summary>
    /// <param name="askCertificate">(host, port, label, fingerprint, changed) → 0 reject, 1 once, 2 remember.</param>
    internal static FtpFiles Connect(ConnectionNode node, ISessionPrompter prompter,
        Func<string, int, string, string, bool, Task<int>> askCertificate, WebCertificateTrust trust, CancellationToken ct)
    {
        var host = node.Hostname.Trim();
        var mode = node.Get("FtpEncryption") switch
        {
            "None" => FtpEncryptionMode.None,
            "Implicit" => FtpEncryptionMode.Implicit,
            _ => FtpEncryptionMode.Explicit,
        };
        var port = node.Port is > 0 and not 21 ? node.Port : mode == FtpEncryptionMode.Implicit ? 990 : 21;
        var user = node.Username.Trim();
        var password = node.Password;
        var kind = mode == FtpEncryptionMode.None ? "FTP" : "FTPS";
        if (user.Length == 0) { user = "anonymous"; password = "anonymous@"; }

        string? approved = null; // fingerprint the user accepted for this connection
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(password))
            {
                password = prompter.AskTextAsync($"{user}@{host}", $"{kind} password:", secret: true, ct).GetAwaiter().GetResult();
                if (password is null) throw new OperationCanceledException();
            }

            var config = new FtpConfig
            {
                EncryptionMode = mode,
                DataConnectionEncryption = mode != FtpEncryptionMode.None,
                DataConnectionType = string.Equals(node.Get("FtpPassive"), "false", StringComparison.OrdinalIgnoreCase)
                    ? FtpDataConnectionType.PORT : FtpDataConnectionType.AutoPassive,
                SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                ConnectTimeout = 15000,
                ReadTimeout = 30000,
                DataConnectionConnectTimeout = 15000,
                DataConnectionReadTimeout = 30000,
            };
            var ftp = new FtpClient(host, new NetworkCredential(user, password), port, config);
            (string Fingerprint, bool Changed, string Subject)? unknown = null;
            ftp.ValidateCertificate += (_, e) =>
            {
                if (e.PolicyErrors == System.Net.Security.SslPolicyErrors.None) { e.Accept = true; return; }
                var fingerprint = WebCertificateProbe.Fingerprint(e.Certificate.GetRawCertData());
                var status = trust.Check(host, port, fingerprint);
                e.Accept = status == HostKeyStatus.Trusted || fingerprint == approved;
                if (!e.Accept) unknown = (fingerprint, status == HostKeyStatus.Changed, e.Certificate.Subject);
            };

            try
            {
                ftp.Connect();
                var files = new FtpFiles(ftp, kind);
                try { files.Home = Normalise(ftp.GetWorkingDirectory()); } catch (Exception) { }
                return files;
            }
            catch (Exception) when (unknown is { } cert && attempt < 3)
            {
                ftp.Dispose();
                // Ask with no connection open, then connect again (as for SSH host keys).
                var label = $"{cert.Subject}\nFTPS certificate (SHA-256)";
                var choice = askCertificate(host, port, label, cert.Fingerprint, cert.Changed).GetAwaiter().GetResult();
                if (choice == 0) throw new AuthenticationException("The server's certificate was not accepted.");
                trust.Approve(host, port, cert.Fingerprint, remember: choice == 2);
                approved = cert.Fingerprint;
            }
            catch (FtpAuthenticationException) when (attempt < 3 && user != "anonymous")
            {
                ftp.Dispose();
                password = null; // wrong or missing: ask again
            }
            catch
            {
                ftp.Dispose();
                throw;
            }
        }
    }

    private static string Normalise(string? path) => string.IsNullOrEmpty(path) ? "/" : path.StartsWith('/') ? path : "/" + path;

    public IReadOnlyList<RemoteEntry> List(string path, CancellationToken ct)
    {
        var list = new List<RemoteEntry>();
        foreach (var item in _ftp.GetListing(path))
        {
            ct.ThrowIfCancellationRequested();
            if (item.Name is "." or ".." or "") continue;
            var isDir = item.Type == FtpObjectType.Directory;
            var isLink = item.Type == FtpObjectType.Link;
            list.Add(new RemoteEntry(item.Name, Normalise(item.FullName), isDir, isLink, Math.Max(0, item.Size),
                item.Modified == DateTime.MinValue ? default : item.Modified));
        }
        return list;
    }

    public bool Exists(string path) => _ftp.FileExists(path) || _ftp.DirectoryExists(path);
    public void Download(string path, Stream destination, CancellationToken ct)
    {
        if (!_ftp.DownloadStream(destination, path)) throw new IOException($"Couldn't download {path}.");
    }
    public void Upload(Stream source, string path, CancellationToken ct)
    {
        if (_ftp.UploadStream(source, path, FtpRemoteExists.Overwrite, createRemoteDir: false) != FtpStatus.Success)
            throw new IOException($"Couldn't upload {path}.");
    }
    public void CreateDirectory(string path) => _ftp.CreateDirectory(path);
    public void Rename(string from, string to) => _ftp.Rename(from, to);
    public void DeleteFile(string path) => _ftp.DeleteFile(path);
    public void DeleteDirectory(string path) => _ftp.DeleteDirectory(path);

    public void Dispose()
    {
        try { _ftp.Disconnect(); } catch (Exception) { }
        _ftp.Dispose();
    }
}
