using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using MannyConnect.Core.Model;
using MannyConnect.Core.Security;

namespace MannyConnect.Core.Serialization;

public class ConnectionFileException : Exception
{
    public ConnectionFileException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>Thrown when the user cancels the password prompt.</summary>
public sealed class PasswordCancelledException : ConnectionFileException
{
    public PasswordCancelledException() : base("No password was entered.") { }
}

/// <summary>
/// Reads and writes mRemoteNG connection files (confCons.xml).
/// Writes ConfVersion 2.6, which mRemoteNG 1.76+ reads natively; reads 2.6 and later (unknown
/// attributes are kept and written back) and makes a best effort with older versions.
/// </summary>
/// <summary>XML parsing with DTDs disabled (no entity expansion or external resources).</summary>
public static class SafeXml
{
    private static readonly XmlReaderSettings Settings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
    };

    public static XDocument Parse(string text)
    {
        using var reader = XmlReader.Create(new StringReader(text), Settings);
        return XDocument.Load(reader, LoadOptions.None);
    }

    public static XDocument Load(string path) => Parse(File.ReadAllText(path));
}

public static class ConfConsSerializer
{
    public const string ConfVersion = "2.6";
    private static readonly XNamespace Ns = "http://mremoteng.org";
    private const string XmlDeclaration = "<?xml version=\"1.0\" encoding=\"utf-8\"?>";

    private static readonly HashSet<string> KnownNodeAttributes = BuildKnownAttributes();

    private static HashSet<string> BuildKnownAttributes()
    {
        var set = new HashSet<string>(StringComparer.Ordinal) { "Name", "Type", "Expanded", "Id", "Connected" };
        foreach (var p in Props.All)
        {
            set.Add(p.Xml);
            set.Add(p.InheritXml);
        }
        return set;
    }

    // =====================================================================================
    // Loading
    // =====================================================================================

    /// <param name="passwordPrompt">
    /// Called when the file is password-protected. Receives the attempt number (1-based) and returns
    /// the password, or null if the user cancels.
    /// </param>
    public static ConnectionFile Load(string path, Func<int, string?> passwordPrompt)
    {
        var text = File.ReadAllText(path, Encoding.UTF8);
        var file = Parse(text, passwordPrompt);
        file.FilePath = path;
        return file;
    }

    public static ConnectionFile Parse(string text, Func<int, string?> passwordPrompt)
    {
        text = text.TrimStart('﻿', ' ', '\r', '\n', '\t');
        if (McxmlSerializer.IsMcxml(text)) return McxmlSerializer.Parse(text, passwordPrompt);
        string? knownPassword = null;

        // Very old mRemote files encrypted the whole document with the legacy cipher.
        if (!text.StartsWith('<'))
        {
            var legacy = new LegacyRijndaelCryptoProvider();
            text = DecryptWithPrompt(s => legacy.Decrypt(text, s), passwordPrompt, ref knownPassword,
                plain => plain.TrimStart().StartsWith('<'));
        }

        XDocument doc;
        try
        {
            doc = SafeXml.Parse(text);
        }
        catch (XmlException ex)
        {
            throw new ConnectionFileException("This doesn't look like an mRemoteNG connections file (invalid XML).", ex);
        }

        var root = doc.Root ?? throw new ConnectionFileException("The connections file is empty.");
        if (root.Name.LocalName != "Connections")
            throw new ConnectionFileException($"Unexpected root element <{root.Name.LocalName}>; expected <Connections>.");

        var version = ParseVersion(Attr(root, "ConfVersion"));
        var file = new ConnectionFile(Attr(root, "Name")?.Trim() is { Length: > 0 } n ? n : "Connections")
        {
            LoadedVersion = version,
        };

        ICryptoProvider crypto;
        if (version >= 2.6)
        {
            file.EncryptionEngine = Attr(root, "EncryptionEngine") ?? "AES";
            file.BlockCipherMode = Attr(root, "BlockCipherMode") ?? "GCM";
            file.KdfIterations = int.TryParse(Attr(root, "KdfIterations"), out var it) && it >= 1000 ? it : 1000;
            crypto = new AeadCryptoProvider(file.EncryptionEngine, file.BlockCipherMode, file.KdfIterations);
        }
        else
        {
            crypto = new LegacyRijndaelCryptoProvider();
        }

        // ---- Password check ("Protected" attribute)
        var password = knownPassword ?? ConnectionFile.DefaultPassword;
        var protectedValue = Attr(root, "Protected");
        if (version > 1.3 && !string.IsNullOrEmpty(protectedValue))
        {
            var unprotected = TryDecrypt(crypto, protectedValue, ConnectionFile.DefaultPassword) == "ThisIsNotProtected";
            if (unprotected)
            {
                password = ConnectionFile.DefaultPassword;
            }
            else
            {
                password = DecryptWithPrompt(
                    pw => { crypto.Decrypt(protectedValue, pw); return pw; },
                    passwordPrompt, ref knownPassword, _ => true);
                file.CustomPassword = password;
            }
        }
        else if (knownPassword is not null && knownPassword != ConnectionFile.DefaultPassword)
        {
            file.CustomPassword = knownPassword;
        }

        // ---- Full-file encryption (2.6+)
        IEnumerable<XElement> topNodes = root.Elements();
        if (version >= 2.6 && bool.TryParse(Attr(root, "FullFileEncryption"), out var ffe) && ffe)
        {
            file.FullFileEncryption = true;
            string inner;
            try { inner = crypto.Decrypt(root.Value, password); }
            catch (DecryptionException ex) { throw new ConnectionFileException("Could not decrypt the file contents.", ex); }
            var wrapper = SafeXml.Parse("<wrapper>" + inner + "</wrapper>").Root!;
            topNodes = wrapper.Elements().ToList();
        }

        var pending = new List<PendingSecret>();
        foreach (var element in topNodes)
            ReadNodeRecursive(element, file.Root, version, pending);
        DecryptPending(pending, crypto, password);

        return file;
    }

    private static string DecryptWithPrompt(Func<string, string> attempt, Func<int, string?> prompt,
        ref string? knownPassword, Func<string, bool> looksValid)
    {
        if (knownPassword is not null)
        {
            try
            {
                var r = attempt(knownPassword);
                if (looksValid(r)) return r;
            }
            catch (DecryptionException) { }
        }

        try
        {
            var r = attempt(ConnectionFile.DefaultPassword);
            if (looksValid(r)) { knownPassword = ConnectionFile.DefaultPassword; return r; }
        }
        catch (DecryptionException) { }

        for (var attemptNo = 1; ; attemptNo++)
        {
            var pw = prompt(attemptNo);
            if (pw is null) throw new PasswordCancelledException();
            try
            {
                var r = attempt(pw);
                if (looksValid(r)) { knownPassword = pw; return r; }
            }
            catch (DecryptionException) { }
        }
    }

    private static string? TryDecrypt(ICryptoProvider crypto, string value, string password)
    {
        try { return crypto.Decrypt(value, password); }
        catch (DecryptionException) { return null; }
    }

    /// <summary>An encrypted value read from the file, decrypted after parsing (in parallel: each one runs PBKDF2).</summary>
    internal sealed record PendingSecret(ConnectionNode Node, PropertyDef Def, string Raw);

    private static void DecryptPending(List<PendingSecret> pending, ICryptoProvider crypto, string password)
    {
        var results = new string[pending.Count];
        Parallel.For(0, pending.Count, i =>
        {
            try { results[i] = crypto.Decrypt(pending[i].Raw, password); }
            catch (DecryptionException) { results[i] = ""; }
        });
        var settings = $"{crypto.Engine}/{crypto.Mode}/{crypto.KdfIterations}";
        for (var i = 0; i < pending.Count; i++)
        {
            var (node, def, raw) = pending[i];
            node.SetRaw(def.Key, results[i]);
            if (crypto is AeadCryptoProvider && results[i].Length > 0)
                lock (CipherCache)
                    CipherCache[(node.Id, def.Key)] = (results[i], password, settings, raw);
        }
    }

    /// <summary>Reads a Node element and its children. Encrypted values are collected in <paramref name="pending"/>.</summary>
    internal static void ReadNodeRecursive(XElement element, ConnectionNode parent, double version, List<PendingSecret> pending)
    {
        if (element.Name.LocalName != "Node") return;

        var type = Attr(element, "Type") ?? "Connection";
        var isFolder = type.Equals("Container", StringComparison.OrdinalIgnoreCase);
        var node = new ConnectionNode(Attr(element, "Name") ?? "New connection", isFolder);

        if (Attr(element, "Id") is { Length: > 0 } id) node.Id = id;
        if (isFolder) node.IsExpanded = bool.TryParse(Attr(element, "Expanded"), out var exp) && exp;

        foreach (var def in Props.All)
        {
            var raw = Attr(element, def.Xml);
            if (raw is not null)
            {
                string value = raw;
                if (def.Encrypted && raw.Length > 0)
                {
                    pending.Add(new PendingSecret(node, def, raw));
                    value = "";
                }
                else if (def.Kind == PropertyKind.Bool)
                {
                    value = bool.TryParse(raw, out var b) ? (b ? "true" : "false") : def.Default;
                }
                else if (def.Kind == PropertyKind.Choice && def.Choices is not null)
                {
                    // Normalise case, and map numeric enum values from very old files.
                    var match = def.Choices.FirstOrDefault(c => c.Value.Equals(raw, StringComparison.OrdinalIgnoreCase));
                    value = match?.Value ?? raw;
                }
                node.SetRaw(def.Key, value);
            }

            if (def.Inheritable)
            {
                var inh = Attr(element, def.InheritXml);
                if (inh is not null && bool.TryParse(inh, out var inherits) && inherits)
                    node.SetInheritedRaw(def.Key, true);
            }
        }

        // Pre-2.6 files may use the legacy "Inherit" catch-all attribute
        if (version < 1.3 && bool.TryParse(Attr(element, "Inherit"), out var all) && all)
            foreach (var def in Props.All.Where(p => p.Inheritable)) node.SetInheritedRaw(def.Key, true);

        foreach (var a in element.Attributes())
        {
            if (a.IsNamespaceDeclaration) continue;
            var name = a.Name.LocalName;
            if (!KnownNodeAttributes.Contains(name)) node.ExtraAttributes[name] = a.Value;
        }

        parent.Add(node);

        if (isFolder)
            foreach (var child in element.Elements())
                ReadNodeRecursive(child, node, version, pending);
    }

    private static string? Attr(XElement e, string name) => e.Attribute(name)?.Value;

    private static double ParseVersion(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0;
        return double.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    // =====================================================================================
    // Saving
    // =====================================================================================

    /// <summary>Saves as MannyConnect's own format when the path ends in .mcxml, otherwise as mRemoteNG's confCons.xml.</summary>
    public static void Save(ConnectionFile file, string path, bool makeBackup = true)
    {
        var native = McxmlSerializer.IsMcxmlPath(path);
        var xml = native ? McxmlSerializer.Serialize(file) : Serialize(file);
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        if (makeBackup && File.Exists(path))
        {
            var backup = path + ".backup";
            try { File.Copy(path, backup, overwrite: true); } catch (IOException) { /* best effort */ }
        }

        var tmp = path + ".tmp";
        File.WriteAllText(tmp, xml, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
        file.FilePath = path;
        file.Format = native ? FileFormat.MannyConnect : FileFormat.MRemoteNG;
    }

    public static string Serialize(ConnectionFile file)
    {
        // Always write AES-GCM (mRemoteNG's default) but keep the file's KDF iteration count.
        var iterations = Math.Max(file.KdfIterations, ConnectionFile.MinimumKdfIterations);
        var crypto = new AeadCryptoProvider(file.EncryptionEngine, file.BlockCipherMode, iterations);
        var password = file.EncryptionPassword;

        var root = new XElement(Ns + "Connections",
            new XAttribute(XNamespace.Xmlns + "mrng", Ns),
            new XAttribute("Name", file.Name),
            new XAttribute("Export", "false"),
            new XAttribute("EncryptionEngine", crypto.Engine),
            new XAttribute("BlockCipherMode", crypto.Mode),
            new XAttribute("KdfIterations", crypto.KdfIterations),
            new XAttribute("FullFileEncryption", file.FullFileEncryption ? "true" : "false"),
            new XAttribute("Protected", crypto.Encrypt(file.IsPasswordProtected ? "ThisIsProtected" : "ThisIsNotProtected", password)),
            new XAttribute("ConfVersion", ConfVersion));

        foreach (var child in file.Root.Children)
            root.Add(WriteNodeRecursive(child, (n, k, v) => EncryptCached(n, k, v, crypto, password)));

        if (file.FullFileEncryption)
        {
            var settings = new XmlWriterSettings { OmitXmlDeclaration = true, ConformanceLevel = ConformanceLevel.Fragment, Indent = false };
            var sb = new StringBuilder();
            using (var w = XmlWriter.Create(sb, settings))
                foreach (var n in root.Elements()) n.WriteTo(w);
            root.RemoveNodes();
            root.Value = crypto.Encrypt(sb.ToString(), password);
        }

        return XmlDeclaration + Environment.NewLine + root.ToString(SaveOptions.None) + Environment.NewLine;
    }

    // Re-encrypting every saved password on each (auto-)save costs a full key derivation per value. Reuse a
    // connection's previous ciphertext when neither the value nor the key settings changed. Keyed per connection and
    // property, so two connections with the same password still get different ciphertexts.
    private static readonly Dictionary<(string Id, string Key), (string Plain, string Password, string Settings, string Cipher)> CipherCache = new();

    private static string EncryptCached(ConnectionNode node, string key, string plain, ICryptoProvider crypto, string password)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        var settings = $"{crypto.Engine}/{crypto.Mode}/{crypto.KdfIterations}";
        lock (CipherCache)
        {
            if (CipherCache.TryGetValue((node.Id, key), out var c) && c.Plain == plain && c.Password == password && c.Settings == settings)
                return c.Cipher;
        }
        var cipher = crypto.Encrypt(plain, password);
        lock (CipherCache)
        {
            if (CipherCache.Count > 20000) CipherCache.Clear();
            CipherCache[(node.Id, key)] = (plain, password, settings, cipher);
        }
        return cipher;
    }

    /// <summary>Writes a Node element and its children; <paramref name="encrypt"/> turns a secret into its stored form.</summary>
    internal static XElement WriteNodeRecursive(ConnectionNode node, Func<ConnectionNode, string, string, string> encrypt)
    {
        var e = new XElement("Node");
        e.Add(new XAttribute("Name", node.Name));
        e.Add(new XAttribute("Type", node.IsFolder ? "Container" : "Connection"));
        if (node.IsFolder) e.Add(new XAttribute("Expanded", node.IsExpanded ? "true" : "false"));

        foreach (var key in Props.XmlOrder)
        {
            if (key == "@Id") { e.Add(new XAttribute("Id", node.Id)); continue; }
            if (key == "@Connected") { e.Add(new XAttribute("Connected", "false")); continue; }

            var def = Props.ByKey[key];
            var value = node.GetOwn(key);
            if (def.Key == "Port" && (string.IsNullOrEmpty(value) || value == "0"))
                value = ProtocolInfo.DefaultPort(ProtocolInfo.Parse(node.GetOwn("Protocol"))).ToString();

            if (def.Encrypted && MannyConnect.Core.Settings.Policy.Current.DisableSavingPasswords)
            {
                value = "";
            }
            else if (def.Encrypted)
            {
                // mRemoteNG leaves Password empty when it is inherited.
                value = def.Key == "Password" && node.IsInherited("Password") ? "" : encrypt(node, def.Key, value);
            }
            e.Add(new XAttribute(def.Xml, value));
        }

        foreach (var key in Props.InheritOrder)
            e.Add(new XAttribute("Inherit" + key, node.IsInherited(key) ? "true" : "false"));

        foreach (var extra in node.ExtraAttributes)
            if (e.Attribute(extra.Key) is null)
                e.Add(new XAttribute(extra.Key, extra.Value));

        if (node.IsFolder)
            foreach (var child in node.Children)
                e.Add(WriteNodeRecursive(child, encrypt));

        return e;
    }
}
