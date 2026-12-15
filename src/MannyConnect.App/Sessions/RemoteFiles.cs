using Renci.SshNet;

namespace MannyConnect.App.Sessions;

/// <summary>One file or folder on a server, as the file panel shows it.</summary>
public sealed record RemoteEntry(string Name, string FullName, bool IsDirectory, bool IsLink, long Size, DateTime Modified);

/// <summary>
/// A file system on a server (SFTP, FTP, SMB…) as the file panel uses it. Paths always use '/', start with '/' and
/// are passed back exactly as <see cref="RemoteEntry.FullName"/> and <see cref="Home"/> give them. Calls come from
/// one background thread at a time.
/// </summary>
public interface IRemoteFiles : IDisposable
{
    /// <summary>Short name for messages and the log, e.g. "SFTP" or "FTPS".</summary>
    string Kind { get; }

    bool IsConnected { get; }

    /// <summary>The folder to show first.</summary>
    string Home { get; }

    IReadOnlyList<RemoteEntry> List(string path, CancellationToken ct);
    bool Exists(string path);
    void Download(string path, Stream destination, CancellationToken ct);
    void Upload(Stream source, string path, CancellationToken ct);
    void CreateDirectory(string path);
    void Rename(string from, string to);
    void DeleteFile(string path);

    /// <summary>Deletes an empty folder.</summary>
    void DeleteDirectory(string path);

    /// <summary>False for folders that can't hold files (such as SMB's list of shares).</summary>
    bool CanWriteIn(string path) => true;
}

// ===================================================================================== SFTP

internal sealed class SftpFiles : IRemoteFiles
{
    private readonly SftpClient _sftp;

    public SftpFiles(SftpClient sftp) => _sftp = sftp;

    public string Kind => "SFTP";
    public bool IsConnected => _sftp.IsConnected;
    public string Home => _sftp.WorkingDirectory;

    public IReadOnlyList<RemoteEntry> List(string path, CancellationToken ct)
    {
        var list = new List<RemoteEntry>();
        foreach (var f in _sftp.ListDirectory(path))
        {
            ct.ThrowIfCancellationRequested();
            if (f.Name is "." or "..") continue;
            var isDir = f.IsDirectory;
            if (f.IsSymbolicLink)
            {
                try { isDir = _sftp.Get(f.FullName).IsDirectory; } catch (Exception) { }
            }
            list.Add(new RemoteEntry(f.Name, f.FullName, isDir, f.IsSymbolicLink, f.Length, f.LastWriteTime));
        }
        return list;
    }

    public bool Exists(string path) => _sftp.Exists(path);
    public void Download(string path, Stream destination, CancellationToken ct) => _sftp.DownloadFile(path, destination);
    public void Upload(Stream source, string path, CancellationToken ct) => _sftp.UploadFile(source, path, canOverride: true);
    public void CreateDirectory(string path) => _sftp.CreateDirectory(path);
    public void Rename(string from, string to) => _sftp.RenameFile(from, to);
    public void DeleteFile(string path) => _sftp.DeleteFile(path);
    public void DeleteDirectory(string path) => _sftp.DeleteDirectory(path);

    public void Dispose()
    {
        try { _sftp.Disconnect(); } catch (Exception) { }
        _sftp.Dispose();
    }
}
