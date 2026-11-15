using System.Text;
using System.Xml;
using MannyConnect.Core.Model;
using MannyConnect.Core.Serialization;
using Xunit;

namespace MannyConnect.Tests;

/// <summary>Damaged, hostile or unusual connection files must fail cleanly, never crash or hang.</summary>
public class RobustnessTests
{
    private static ConnectionFile SampleFile(int connections, string password = "S3cret!")
    {
        var file = new ConnectionFile();
        var folder = new ConnectionNode("Servers", true);
        file.Root.Add(folder);
        for (var i = 0; i < connections; i++)
        {
            var n = new ConnectionNode($"server-{i}");
            n.Set("Protocol", "RDP");
            n.Set("Hostname", $"10.0.0.{i + 1}");
            n.Set("Username", "admin");
            n.Set("Password", password + i);
            folder.Add(n);
        }
        return file;
    }

    [Fact]
    public void Truncated_file_gives_a_clear_error()
    {
        var xml = ConfConsSerializer.Serialize(SampleFile(3));
        var truncated = xml[..(xml.Length / 2)];
        var ex = Record.Exception(() => ConfConsSerializer.Parse(truncated, _ => null));
        Assert.NotNull(ex);
        Assert.True(ex is ConnectionFileException or XmlException, ex.GetType().Name);
    }

    [Fact]
    public void Deeply_nested_folders_load_without_stack_problems()
    {
        var file = new ConnectionFile();
        var parent = file.Root;
        for (var i = 0; i < 200; i++)
        {
            var f = new ConnectionNode($"level-{i}", true);
            parent.Add(f);
            parent = f;
        }
        var leaf = new ConnectionNode("deep");
        leaf.Set("Hostname", "deep.example");
        parent.Add(leaf);

        var reloaded = ConfConsSerializer.Parse(ConfConsSerializer.Serialize(file), _ => null);
        var node = reloaded.Root;
        for (var i = 0; i < 200; i++) node = Assert.Single(node.Children);
        Assert.Equal("deep.example", Assert.Single(node.Children).Hostname);
    }

    [Fact]
    public void Corrupted_password_is_dropped_but_the_rest_of_the_file_loads()
    {
        var xml = ConfConsSerializer.Serialize(SampleFile(2));
        var doc = System.Xml.Linq.XDocument.Parse(xml);
        var first = doc.Descendants().First(e => e.Attribute("Name")?.Value == "server-0");
        var cipher = first.Attribute("Password")!.Value;
        var bytes = Convert.FromBase64String(cipher);
        bytes[^1] ^= 0xFF; // flip bits in the authentication tag
        first.SetAttributeValue("Password", Convert.ToBase64String(bytes));

        var file = ConfConsSerializer.Parse(doc.ToString(), _ => null);
        var nodes = file.Root.Children[0].Children;
        Assert.Equal("", nodes[0].Password);          // tampered value rejected by AES-GCM
        Assert.Equal("S3cret!1", nodes[1].Password);  // other values still fine
        Assert.Equal("10.0.0.1", nodes[0].Hostname);
    }

    [Fact]
    public void Wrong_file_password_is_refused_and_right_one_works()
    {
        var file = SampleFile(1);
        file.CustomPassword = "correct horse";
        var xml = ConfConsSerializer.Serialize(file);

        Assert.ThrowsAny<Exception>(() => ConfConsSerializer.Parse(xml, attempt => attempt < 3 ? "wrong" : null));
        var ok = ConfConsSerializer.Parse(xml, _ => "correct horse");
        Assert.Equal("S3cret!0", ok.Root.Children[0].Children[0].Password);
    }

    [Fact]
    public void New_files_use_stronger_key_derivation_and_old_counts_are_kept()
    {
        var fresh = ConfConsSerializer.Serialize(SampleFile(1));
        Assert.Contains($"KdfIterations=\"{ConnectionFile.DefaultKdfIterations}\"", fresh);

        // A file saved with 10,000 rounds (e.g. by mRemoteNG or an older MannyConnect) keeps that count.
        var old = SampleFile(1);
        old.KdfIterations = 10000;
        var oldXml = ConfConsSerializer.Serialize(old);
        var reloaded = ConfConsSerializer.Parse(oldXml, _ => null);
        Assert.Equal(10000, reloaded.KdfIterations);
        Assert.Contains("KdfIterations=\"10000\"", ConfConsSerializer.Serialize(reloaded));
    }

    [Fact]
    public void Many_passwords_round_trip_with_parallel_decryption()
    {
        var file = SampleFile(40);
        file.KdfIterations = ConnectionFile.MinimumKdfIterations; // keep the test quick
        var reloaded = ConfConsSerializer.Parse(ConfConsSerializer.Serialize(file), _ => null);
        var nodes = reloaded.Root.Children[0].Children;
        for (var i = 0; i < 40; i++) Assert.Equal("S3cret!" + i, nodes[i].Password);
    }

    [Fact]
    public void Huge_attribute_values_do_not_break_loading()
    {
        var file = SampleFile(1);
        file.Root.Children[0].Children[0].Set("Description", new string('x', 1_000_000));
        var reloaded = ConfConsSerializer.Parse(ConfConsSerializer.Serialize(file), _ => null);
        Assert.Equal(1_000_000, reloaded.Root.Children[0].Children[0].Get("Description").Length);
    }

    [Fact]
    public void New_rdp_connections_warn_on_failed_server_authentication()
    {
        Assert.Equal("WarnOnFailedAuth", new ConnectionNode("new").Get("RDPAuthenticationLevel"));
    }
}
