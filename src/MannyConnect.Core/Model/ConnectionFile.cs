namespace MannyConnect.Core.Model;

/// <summary>An open connections file (confCons.xml) and its tree.</summary>
public sealed class ConnectionFile
{
    /// <summary>mRemoteNG's built-in key, used when the file is not password-protected.</summary>
    public const string DefaultPassword = "mR3m";

    public ConnectionFile(string name = "Connections")
    {
        Root = new ConnectionNode(name, isFolder: true) { IsRoot = true, IsExpanded = true };
    }

    public ConnectionNode Root { get; }
    public string? FilePath { get; set; }

    /// <summary>User-chosen password protecting the file, or null when unprotected.</summary>
    public string? CustomPassword { get; set; }

    public bool IsPasswordProtected => !string.IsNullOrEmpty(CustomPassword);
    public string EncryptionPassword => IsPasswordProtected ? CustomPassword! : DefaultPassword;

    public bool FullFileEncryption { get; set; }
    /// <summary>
    /// PBKDF2 rounds for encrypting saved passwords. mRemoteNG's default is 1000; MannyConnect uses at least
    /// <see cref="MinimumKdfIterations"/> when saving (mRemoteNG 1.75+ reads the value from the file).
    /// </summary>
    public int KdfIterations { get; set; } = MinimumKdfIterations;

    public const int MinimumKdfIterations = 10000;
    public string EncryptionEngine { get; set; } = "AES";
    public string BlockCipherMode { get; set; } = "GCM";

    /// <summary>ConfVersion of the file as it was loaded (informational).</summary>
    public double LoadedVersion { get; set; } = 2.6;

    public string Name
    {
        get => Root.Name;
        set => Root.Name = value;
    }
}
