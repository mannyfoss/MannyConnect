using System.Xml.Linq;
using MannyConnect.Core.Model;
using MannyConnect.Core.Serialization;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Xunit;

namespace MannyConnect.Tests;

public class McxmlTests
{
    private static ConnectionFile Sample(string? filePassword = "correct horse battery staple")
    {
        var file = new ConnectionFile("School");
        var folder = new ConnectionNode("Servers", true);
        folder.Set("Username", "svc-admin");
        folder.Set("Password", "FolderPw!");
        file.Root.Add(folder);
        var a = new ConnectionNode("dc-01");
        a.Set("Protocol", "RDP");
        a.Set("Hostname", "dc-01.school.internal");
        a.Set("Password", "DcPassword1");
        a.SetInherited("Username", true);
        folder.Add(a);
        var b = new ConnectionNode("sw-01");
        b.Set("Protocol", "SSH2");
        b.Set("Hostname", "10.0.0.2");
        b.Set("Password", "SwitchPw2");
        b.Set("RDGatewayPassword", "GatewayPw3");
        folder.Add(b);
        file.CustomPassword = filePassword;
        return file;
    }

    private static ConnectionFile Reload(string text, string password = "correct horse battery staple") =>
        ConfConsSerializer.Parse(text, _ => password);

    [Fact]
    public void Argon2id_matches_the_RFC_9106_test_vector()
    {
        var p = new Argon2Parameters.Builder(Argon2Parameters.Argon2id).WithVersion(Argon2Parameters.Version13)
            .WithSalt(Enumerable.Repeat((byte)2, 16).ToArray()).WithSecret(Enumerable.Repeat((byte)3, 8).ToArray())
            .WithAdditional(Enumerable.Repeat((byte)4, 12).ToArray()).WithMemoryAsKB(32).WithIterations(3).WithParallelism(4).Build();
        var g = new Argon2BytesGenerator();
        g.Init(p);
        var tag = new byte[32];
        g.GenerateBytes(Enumerable.Repeat((byte)1, 32).ToArray(), tag);
        Assert.Equal("0d640df58d78766c08c037a34a8b53c9d01ef0452d75b65eb52520e96b01e659", Convert.ToHexString(tag).ToLowerInvariant());
    }

    [Fact]
    public void Round_trip_keeps_tree_values_inheritance_and_secrets()
    {
        var text = McxmlSerializer.Serialize(Sample());
        Assert.True(McxmlSerializer.IsMcxml(text));
        Assert.DoesNotContain("DcPassword1", text);
        Assert.Contains("Argon2id", text);

        var file = Reload(text);
        Assert.Equal(FileFormat.MannyConnect, file.Format);
        Assert.Equal("School", file.Name);
        var folder = Assert.Single(file.Root.Children);
        Assert.Equal("FolderPw!", folder.Password);
        var dc = folder.Children[0];
        Assert.Equal("DcPassword1", dc.Password);
        Assert.True(dc.IsInherited("Username"));
        Assert.Equal("svc-admin", dc.Username);
        Assert.Equal("GatewayPw3", folder.Children[1].Get("RDGatewayPassword"));
        Assert.Equal(0, file.UnreadableSecrets);
    }

    [Fact]
    public void Same_password_encrypts_differently_each_time()
    {
        var file = Sample();
        file.Root.Children[0].Children[1].Set("Password", "DcPassword1");
        var doc = XDocument.Parse(McxmlSerializer.Serialize(file));
        var values = doc.Descendants("Node").Select(n => n.Attribute("Password")?.Value).Where(v => !string.IsNullOrEmpty(v)).ToList();
        Assert.Equal(values.Count, values.Distinct().Count());
    }

    [Fact]
    public void Mcxml_files_always_need_a_real_file_password()
    {
        Assert.Throws<FilePasswordRequiredException>(() => McxmlSerializer.Serialize(Sample(filePassword: null)));
        Assert.Throws<FilePasswordRequiredException>(() => McxmlSerializer.Serialize(Sample(filePassword: "   ")));

        // Even a file with no saved passwords is encrypted.
        var noSecrets = new ConnectionFile();
        noSecrets.Root.Add(new ConnectionNode("printer") { });
        Assert.Throws<FilePasswordRequiredException>(() => McxmlSerializer.Serialize(noSecrets));
        noSecrets.CustomPassword = "a real passphrase";
        var text = McxmlSerializer.Serialize(noSecrets);
        Assert.NotNull(XDocument.Parse(text).Root!.Element("Encryption"));
        Assert.DoesNotContain("printer", text);
        Assert.Throws<OperationCanceledException>(() => ConfConsSerializer.Parse(text, _ => null));
        Assert.Single(ConfConsSerializer.Parse(text, _ => "a real passphrase").Root.Children);
    }

    [Fact]
    public void Mcxml_files_are_always_fully_encrypted()
    {
        var file = Sample();
        file.FullFileEncryption = false;
        var text = McxmlSerializer.Serialize(file);
        Assert.DoesNotContain("dc-01.school.internal", text);
        Assert.DoesNotContain("svc-admin", text);
        Assert.DoesNotContain("School", text);
        Assert.Empty(XDocument.Parse(text).Root!.Elements("Node"));
        var reloaded = Reload(text);
        Assert.Equal("School", reloaded.Name);
        Assert.False(reloaded.WasUnencrypted);
    }

    [Fact]
    public void Older_unencrypted_files_still_open_and_are_flagged()
    {
        // As written by earlier versions: no file password, tree in the clear.
        var plain = new XElement("MannyConnect", new XAttribute("FormatVersion", 1), new XAttribute("Name", "Old"),
            new XElement("Node", new XAttribute("Name", "printer"), new XAttribute("Type", "Connection"), new XAttribute("Id", Guid.NewGuid())));
        var old = ConfConsSerializer.Parse(plain.ToString(), _ => null);
        Assert.True(old.WasUnencrypted);
        Assert.Single(old.Root.Children);
        Assert.Throws<FilePasswordRequiredException>(() => McxmlSerializer.Serialize(old));
    }

    [Fact]
    public void Wrong_password_asks_again_and_cancel_stops()
    {
        var text = McxmlSerializer.Serialize(Sample());
        var attempts = new List<int>();
        var file = ConfConsSerializer.Parse(text, a => { attempts.Add(a); return a < 3 ? "wrong" : "correct horse battery staple"; });
        Assert.Equal([1, 2, 3], attempts);
        Assert.Equal("DcPassword1", file.Root.Children[0].Children[0].Password);

        Assert.Throws<OperationCanceledException>(() => ConfConsSerializer.Parse(text, _ => null));
    }

    [Fact]
    public void Swapping_in_content_from_another_file_is_rejected()
    {
        // Same password, different file (different salt and key): the content can't be transplanted.
        var a = XDocument.Parse(McxmlSerializer.Serialize(Sample()));
        var b = XDocument.Parse(McxmlSerializer.Serialize(Sample()));
        a.Root!.Element("EncryptedContent")!.Value = b.Root!.Element("EncryptedContent")!.Value;
        Assert.Throws<ConnectionFileException>(() => Reload(a.ToString()));
    }

    [Fact]
    public void Full_file_encryption_hides_host_names()
    {
        var file = Sample();
        file.FullFileEncryption = true;
        var text = McxmlSerializer.Serialize(file);
        Assert.DoesNotContain("dc-01.school.internal", text);
        Assert.DoesNotContain("svc-admin", text);

        var reloaded = Reload(text);
        Assert.True(reloaded.FullFileEncryption);
        Assert.Equal("dc-01.school.internal", reloaded.Root.Children[0].Children[0].Hostname);

        var tampered = XDocument.Parse(text);
        var content = tampered.Root!.Element("EncryptedContent")!;
        var bytes = Convert.FromBase64String(content.Value);
        bytes[20] ^= 1;
        content.Value = Convert.ToBase64String(bytes);
        Assert.Throws<ConnectionFileException>(() => Reload(tampered.ToString()));
    }

    [Fact]
    public void Saving_again_reuses_the_key_and_a_new_password_gets_a_new_salt()
    {
        var file = Sample();
        var salt1 = XDocument.Parse(McxmlSerializer.Serialize(file)).Root!.Element("Encryption")!.Attribute("Salt")!.Value;
        var salt2 = XDocument.Parse(McxmlSerializer.Serialize(file)).Root!.Element("Encryption")!.Attribute("Salt")!.Value;
        Assert.Equal(salt1, salt2);

        file.CustomPassword = "a different passphrase";
        var text = McxmlSerializer.Serialize(file);
        Assert.NotEqual(salt1, XDocument.Parse(text).Root!.Element("Encryption")!.Attribute("Salt")!.Value);
        Assert.Equal("DcPassword1", Reload(text, "a different passphrase").Root.Children[0].Children[0].Password);
    }

    [Fact]
    public void Hostile_key_settings_are_refused_before_any_work()
    {
        var doc = XDocument.Parse(McxmlSerializer.Serialize(Sample()));
        doc.Root!.Element("Encryption")!.SetAttributeValue("Memory", 64 * 1024 * 1024); // 64 GiB
        Assert.Throws<ConnectionFileException>(() => Reload(doc.ToString()));
    }

    [Fact]
    public void Newer_format_versions_are_refused_clearly()
    {
        var doc = XDocument.Parse(McxmlSerializer.Serialize(Sample()));
        doc.Root!.SetAttributeValue("FormatVersion", 99);
        var ex = Assert.Throws<ConnectionFileException>(() => ConfConsSerializer.Parse(doc.ToString(), _ => null));
        Assert.Contains("newer version", ex.Message);
    }

    [Fact]
    public void An_mRemoteNG_file_converts_to_mcxml_and_back_without_losing_passwords()
    {
        var original = ConfConsSerializer.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "confCons_v2_6.xml"), _ => null);
        var before = AllSecrets(original.Root);
        Assert.NotEmpty(before);

        original.CustomPassword = "new file password";
        var dir = Directory.CreateTempSubdirectory("mc-convert-").FullName;
        try
        {
            var mcxml = Path.Combine(dir, "school.mcxml");
            ConfConsSerializer.Save(original, mcxml);
            Assert.Equal(FileFormat.MannyConnect, original.Format);
            var asMc = ConfConsSerializer.Load(mcxml, _ => "new file password");
            Assert.Equal(before, AllSecrets(asMc.Root));

            var xml = Path.Combine(dir, "back.xml");
            ConfConsSerializer.Save(asMc, xml);
            Assert.Equal(FileFormat.MRemoteNG, asMc.Format);
            var back = ConfConsSerializer.Load(xml, _ => "new file password");
            Assert.Equal(before, AllSecrets(back.Root));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static List<string> AllSecrets(ConnectionNode n) =>
        new[] { n.GetOwn("Password") }.Where(s => s.Length > 0).Concat(n.Children.SelectMany(AllSecrets)).ToList();

    private static void ClearSecrets(ConnectionNode n)
    {
        foreach (var def in Props.All.Where(p => p.Encrypted)) n.Set(def.Key, "");
        foreach (var c in n.Children) ClearSecrets(c);
    }
}

internal static class TestExtensions
{
    public static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
