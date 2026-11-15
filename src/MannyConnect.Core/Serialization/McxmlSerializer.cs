using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using MannyConnect.Core.Model;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;

namespace MannyConnect.Core.Serialization;

/// <summary>The key for an .mcxml file, derived once from the file password.</summary>
internal sealed record McxmlKey(byte[] Key, byte[] Salt, int MemoryKiB, int Iterations, int Parallelism, string Password);

/// <summary>Thrown when an .mcxml file would store passwords but has no file password to protect them.</summary>
public sealed class FilePasswordRequiredException() :
    Exception("MannyConnect files (.mcxml) only store saved passwords when the file has a password. Set a file password, or remove the saved passwords.");

/// <summary>
/// MannyConnect's own connection file format (.mcxml).
///
/// The connection tree, properties and inheritance are the same as mRemoteNG's confCons.xml, so nothing is lost
/// converting either way. What differs is how secrets are protected:
/// <list type="bullet">
/// <item>The key is derived once per file from the file password with Argon2id (RFC 9106; by default 64 MiB,
///       3 passes, 4 lanes), instead of PBKDF2-HMAC-SHA1 per value. It is much harder to brute-force, and files
///       open in well under a second however many passwords they hold.</item>
/// <item>Each secret is encrypted with AES-256-GCM under that key, with a random 96-bit nonce. The connection's Id
///       and the property name are authenticated as associated data, so a value can't be moved to another
///       connection or field without detection.</item>
/// <item>There is no default key: a file that stores passwords must have a file password.</item>
/// <item>A known value encrypted under the key ("Check") tells a wrong password apart from a damaged file.</item>
/// <item>Optional full-file encryption hides host names and everything else as well.</item>
/// </list>
/// AES-256 and Argon2id are symmetric/hash-based, so they are considered resistant to quantum computers
/// (Grover's algorithm at most halves AES-256's strength, to about 128 bits).
/// </summary>
public static class McxmlSerializer
{
    public const string Extension = ".mcxml";
    public const int FormatVersion = 1;
    private const string RootName = "MannyConnect";

    // RFC 9106's second recommended option (memory-constrained environments).
    public const int DefaultMemoryKiB = 64 * 1024;
    public const int DefaultIterations = 3;
    public const int DefaultParallelism = 4;

    private const int KeyBytes = 32, NonceBytes = 12, TagBytes = 16, SaltBytes = 16;
    private static readonly byte[] CheckPlaintext = Encoding.UTF8.GetBytes("MannyConnect");

    public static bool IsMcxmlPath(string path) => path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the text is an .mcxml document (checked by its root element, not the file name).</summary>
    public static bool IsMcxml(string text)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            return reader.MoveToContent() == XmlNodeType.Element && reader.LocalName == RootName;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    // ----------------------------------------------------------------------------------------------- saving

    public static string Serialize(ConnectionFile file)
    {
        var key = KeyFor(file);
        if (key is null && HasSecrets(file.Root)) throw new FilePasswordRequiredException();

        var root = new XElement(RootName,
            new XAttribute("FormatVersion", FormatVersion),
            new XAttribute("Name", file.Name),
            new XAttribute("FullFileEncryption", file.FullFileEncryption && key is not null ? "true" : "false"));

        if (key is not null)
            root.Add(new XElement("Encryption",
                new XAttribute("Cipher", "AES-256-GCM"),
                new XAttribute("Kdf", "Argon2id"),
                new XAttribute("Memory", key.MemoryKiB),
                new XAttribute("Iterations", key.Iterations),
                new XAttribute("Parallelism", key.Parallelism),
                new XAttribute("Salt", Convert.ToBase64String(key.Salt)),
                new XAttribute("Check", Seal(key.Key, CheckPlaintext, "check"))));

        var nodes = file.Root.Children.Select(child => ConfConsSerializer.WriteNodeRecursive(child, (node, prop, plain) =>
            string.IsNullOrEmpty(plain) ? "" : Seal(key!.Key, Encoding.UTF8.GetBytes(plain), Aad(node.Id, prop)))).ToList();

        if (file.FullFileEncryption && key is not null)
        {
            var content = new XElement("Content", nodes);
            root.Add(new XElement("EncryptedContent", Seal(key.Key, Encoding.UTF8.GetBytes(content.ToString(SaveOptions.DisableFormatting)), "content")));
        }
        else
        {
            root.Add(nodes);
        }

        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>" + Environment.NewLine + root.ToString(SaveOptions.None) + Environment.NewLine;
    }

    /// <summary>The key for the file's current password, deriving a new one (with a fresh salt) only when needed.</summary>
    private static McxmlKey? KeyFor(ConnectionFile file)
    {
        if (!file.IsPasswordProtected) return null;
        if (file.McxmlKey is { } k && k.Password == file.CustomPassword) return k;
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var key = new McxmlKey(Derive(file.CustomPassword!, salt, DefaultMemoryKiB, DefaultIterations, DefaultParallelism),
            salt, DefaultMemoryKiB, DefaultIterations, DefaultParallelism, file.CustomPassword!);
        file.McxmlKey = key;
        return key;
    }

    private static bool HasSecrets(ConnectionNode node)
    {
        if (Settings.Policy.Current.DisableSavingPasswords) return false;
        foreach (var def in Props.All.Where(p => p.Encrypted))
            if (!string.IsNullOrEmpty(node.GetOwn(def.Key)) && !(def.Key == "Password" && node.IsInherited("Password")))
                return true;
        return node.Children.Any(HasSecrets);
    }

    // ---------------------------------------------------------------------------------------------- loading

    public static ConnectionFile Parse(string text, Func<int, string?> passwordPrompt)
    {
        var doc = SafeXml.Parse(text);
        var root = doc.Root ?? throw new ConnectionFileException("The file is empty.");
        if (root.Name.LocalName != RootName) throw new ConnectionFileException("This isn't a MannyConnect file.");
        var version = int.TryParse(root.Attribute("FormatVersion")?.Value, out var v) ? v : 0;
        if (version < 1) throw new ConnectionFileException("This MannyConnect file has no format version.");
        if (version > FormatVersion)
            throw new ConnectionFileException("This file was saved by a newer version of MannyConnect. Update MannyConnect to open it.");

        var file = new ConnectionFile(root.Attribute("Name")?.Value ?? "Connections")
        {
            Format = FileFormat.MannyConnect,
            FullFileEncryption = root.Attribute("FullFileEncryption")?.Value == "true",
        };

        McxmlKey? key = null;
        if (root.Element("Encryption") is { } enc)
        {
            key = Unlock(enc, passwordPrompt);
            file.CustomPassword = key.Password;
            file.McxmlKey = key;
        }

        IEnumerable<XElement> nodes = root.Elements("Node");
        if (root.Element("EncryptedContent") is { } encrypted)
        {
            if (key is null) throw new ConnectionFileException("The file's contents are encrypted but it has no key settings.");
            byte[] plain;
            try { plain = Open(key.Key, encrypted.Value, "content"); }
            catch (CryptographicException ex) { throw new ConnectionFileException("The file's contents are damaged or have been changed.", ex); }
            nodes = SafeXml.Parse(Encoding.UTF8.GetString(plain)).Root!.Elements("Node");
        }

        var pending = new List<ConfConsSerializer.PendingSecret>();
        foreach (var element in nodes)
            ConfConsSerializer.ReadNodeRecursive(element, file.Root, version: 2.8, pending);

        var damaged = 0;
        foreach (var (node, def, raw) in pending)
        {
            if (key is null) { damaged++; continue; }
            try { node.SetRaw(def.Key, Encoding.UTF8.GetString(Open(key.Key, raw, Aad(node.Id, def.Key)))); }
            catch (Exception ex) when (ex is CryptographicException or FormatException) { node.SetRaw(def.Key, ""); damaged++; }
        }
        file.UnreadableSecrets = damaged;
        return file;
    }

    private static McxmlKey Unlock(XElement enc, Func<int, string?> passwordPrompt)
    {
        if (enc.Attribute("Kdf")?.Value != "Argon2id" || enc.Attribute("Cipher")?.Value != "AES-256-GCM")
            throw new ConnectionFileException("The file uses encryption settings this version of MannyConnect doesn't support.");
        int Int(string name, int min, int max) =>
            int.TryParse(enc.Attribute(name)?.Value, out var n) && n >= min && n <= max
                ? n : throw new ConnectionFileException($"The file's {name} setting is invalid.");
        // Bounds keep a hostile file from making MannyConnect allocate gigabytes or spin for hours.
        var memory = Int("Memory", 8 * 1024, 1024 * 1024);
        var iterations = Int("Iterations", 1, 20);
        var parallelism = Int("Parallelism", 1, 16);
        byte[] salt, check;
        try
        {
            salt = Convert.FromBase64String(enc.Attribute("Salt")?.Value ?? "");
            check = Convert.FromBase64String(enc.Attribute("Check")?.Value ?? "");
        }
        catch (FormatException ex) { throw new ConnectionFileException("The file's encryption settings are damaged.", ex); }
        if (salt.Length < SaltBytes || check.Length < NonceBytes + TagBytes)
            throw new ConnectionFileException("The file's encryption settings are damaged.");

        for (var attempt = 1; ; attempt++)
        {
            var password = passwordPrompt(attempt) ?? throw new OperationCanceledException("No password was given.");
            var key = Derive(password, salt, memory, iterations, parallelism);
            try
            {
                if (Open(key, enc.Attribute("Check")!.Value, "check").AsSpan().SequenceEqual(CheckPlaintext))
                    return new McxmlKey(key, salt, memory, iterations, parallelism, password);
            }
            catch (CryptographicException) { }
            // Wrong password: ask again (the prompt shows the attempt number).
        }
    }

    // ------------------------------------------------------------------------------------------- crypto core

    internal static byte[] Derive(string password, byte[] salt, int memoryKiB, int iterations, int parallelism)
    {
        var parameters = new Argon2Parameters.Builder(Argon2Parameters.Argon2id)
            .WithVersion(Argon2Parameters.Version13)
            .WithSalt(salt)
            .WithMemoryAsKB(memoryKiB)
            .WithIterations(iterations)
            .WithParallelism(parallelism)
            .Build();
        var generator = new Argon2BytesGenerator();
        generator.Init(parameters);
        var key = new byte[KeyBytes];
        var pw = Encoding.UTF8.GetBytes(password);
        try { generator.GenerateBytes(pw, key); }
        finally { CryptographicOperations.ZeroMemory(pw); }
        return key;
    }

    private static string Aad(string nodeId, string property) => $"value\n{nodeId}\n{property}";

    /// <summary>AES-256-GCM: base64(nonce ‖ ciphertext ‖ tag), authenticating <paramref name="context"/>.</summary>
    private static string Seal(byte[] key, byte[] plain, string context)
    {
        var output = new byte[NonceBytes + plain.Length + TagBytes];
        var nonce = output.AsSpan(0, NonceBytes);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagBytes);
        aes.Encrypt(nonce, plain, output.AsSpan(NonceBytes, plain.Length), output.AsSpan(NonceBytes + plain.Length), Encoding.UTF8.GetBytes(context));
        return Convert.ToBase64String(output);
    }

    private static byte[] Open(byte[] key, string sealedBase64, string context)
    {
        var data = Convert.FromBase64String(sealedBase64);
        if (data.Length < NonceBytes + TagBytes) throw new CryptographicException("The value is too short.");
        var plain = new byte[data.Length - NonceBytes - TagBytes];
        using var aes = new AesGcm(key, TagBytes);
        aes.Decrypt(data.AsSpan(0, NonceBytes), data.AsSpan(NonceBytes, plain.Length), data.AsSpan(data.Length - TagBytes), plain,
            Encoding.UTF8.GetBytes(context));
        return plain;
    }
}
