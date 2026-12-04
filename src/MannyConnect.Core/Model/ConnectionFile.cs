namespace MannyConnect.Core.Model;

public enum FileFormat
{
    /// <summary>mRemoteNG's confCons.xml (PBKDF2 per value; default key when there is no file password).</summary>
    MRemoteNG,
    /// <summary>MannyConnect's .mcxml (Argon2id once per file, AES-256-GCM per value, no default key).</summary>
    MannyConnect,
}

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
    /// PBKDF2 rounds for encrypting saved passwords; mRemoteNG 1.75+ reads the value from the file, so any count
    /// stays compatible. New files use <see cref="DefaultKdfIterations"/>; files opened from disk keep their own
    /// count (at least <see cref="MinimumKdfIterations"/>) until a file password is set or changed.
    /// Each saved password has its own salt and its own PBKDF2 run, so this is a trade-off with open time.
    /// </summary>
    public int KdfIterations { get; set; } = DefaultKdfIterations;

    public const int MinimumKdfIterations = 10000;
    public const int DefaultKdfIterations = 50000;
    public string EncryptionEngine { get; set; } = "AES";
    public string BlockCipherMode { get; set; } = "GCM";

    /// <summary>The format the file was loaded from or last saved as.</summary>
    public FileFormat Format { get; set; } = FileFormat.MRemoteNG;

    /// <summary>The .mcxml key derived from <see cref="CustomPassword"/> (kept so saving doesn't re-run Argon2).</summary>
    internal Serialization.McxmlKey? McxmlKey { get; set; }

    /// <summary>
    /// True when an .mcxml file was opened with its connections unencrypted (made by an older MannyConnect, before
    /// every .mcxml file was fully encrypted). Everything is encrypted the next time it is saved.
    /// </summary>
    public bool WasUnencrypted { get; set; }

    /// <summary>Saved passwords that couldn't be decrypted when the file was loaded (damaged or tampered with).</summary>
    public int UnreadableSecrets { get; set; }

    /// <summary>ConfVersion of the file as it was loaded (informational).</summary>
    public double LoadedVersion { get; set; } = 2.6;

    public string Name
    {
        get => Root.Name;
        set => Root.Name = value;
    }
}
