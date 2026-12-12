using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;

namespace MannyConnect.Core.Ssh;

/// <summary>A key held by an SSH agent. The private key never leaves the agent.</summary>
public sealed record AgentIdentity(byte[] PublicKeyBlob, string Comment)
{
    /// <summary>The key type from the blob, e.g. "ssh-ed25519", "ssh-rsa" or "ecdsa-sha2-nistp256".</summary>
    public string Algorithm => SshAgentClient.ReadString(PublicKeyBlob, 0, out _) is { } b ? Encoding.ASCII.GetString(b) : "";

    /// <summary>OpenSSH-style SHA256 fingerprint, for the log.</summary>
    public string Fingerprint => "SHA256:" + Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(PublicKeyBlob)).TrimEnd('=');
}

/// <summary>
/// A minimal client for the SSH agent protocol (draft-miller-ssh-agent): list keys and sign with them. It talks to
/// OpenSSH's agent (and anything compatible, such as 1Password, Secretive or KeePassXC) through $SSH_AUTH_SOCK on
/// macOS and Linux, and through the Windows OpenSSH agent's named pipe on Windows.
/// </summary>
public sealed class SshAgentClient
{
    private const byte Failure = 5;
    private const byte RequestIdentities = 11;
    private const byte IdentitiesAnswer = 12;
    private const byte SignRequest = 13;
    private const byte SignResponse = 14;

    public const uint FlagRsaSha256 = 2;
    public const uint FlagRsaSha512 = 4;

    /// <summary>Answers larger than this are treated as an error, so a broken agent can't exhaust memory.</summary>
    private const int MaxMessage = 256 * 1024;

    public const string WindowsPipeName = "openssh-ssh-agent";

    private readonly Func<Stream> _open;

    public SshAgentClient(Func<Stream> open) => _open = open;

    /// <summary>Where the agent is on this computer, or null if none is running.</summary>
    public static string? DefaultLocation()
    {
        if (OperatingSystem.IsWindows())
            return File.Exists(@"\\.\pipe\" + WindowsPipeName) ? @"\\.\pipe\" + WindowsPipeName : null;
        var sock = Environment.GetEnvironmentVariable("SSH_AUTH_SOCK");
        return !string.IsNullOrEmpty(sock) && File.Exists(sock) ? sock : null;
    }

    /// <summary>An agent client for <paramref name="location"/> (a Unix socket path or a Windows pipe path).</summary>
    public static SshAgentClient ForLocation(string location) => new(() => OpenStream(location));

    private static Stream OpenStream(string location)
    {
        const string pipePrefix = @"\\.\pipe\";
        if (OperatingSystem.IsWindows() && location.StartsWith(pipePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var pipe = new NamedPipeClientStream(".", location[pipePrefix.Length..], PipeDirection.InOut);
            pipe.Connect(2000);
            return pipe;
        }
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Connect(new UnixDomainSocketEndPoint(location));
            return new NetworkStream(socket, ownsSocket: true) { ReadTimeout = 30000, WriteTimeout = 5000 };
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>The keys the agent holds.</summary>
    public IReadOnlyList<AgentIdentity> ListIdentities()
    {
        var reply = Exchange(new[] { RequestIdentities });
        if (reply.Length == 0 || reply[0] != IdentitiesAnswer) throw new IOException("The SSH agent didn't list its keys.");
        var pos = 1;
        var count = ReadUInt32(reply, ref pos);
        if (count > 1000) throw new IOException("The SSH agent's answer is malformed.");
        var list = new List<AgentIdentity>();
        for (var i = 0; i < count; i++)
        {
            var blob = ReadString(reply, pos, out pos) ?? throw new IOException("The SSH agent's answer is malformed.");
            var comment = ReadString(reply, pos, out pos) ?? throw new IOException("The SSH agent's answer is malformed.");
            list.Add(new AgentIdentity(blob, Encoding.UTF8.GetString(comment)));
        }
        return list;
    }

    /// <summary>
    /// Asks the agent to sign <paramref name="data"/> with the key whose public blob is <paramref name="keyBlob"/>.
    /// Returns the SSH signature blob (string algorithm, string signature). The agent may ask the user first
    /// (for example a confirmation or a Touch ID prompt) and may refuse.
    /// </summary>
    public byte[] Sign(byte[] keyBlob, byte[] data, uint flags)
    {
        var msg = new MemoryStream();
        msg.WriteByte(SignRequest);
        WriteString(msg, keyBlob);
        WriteString(msg, data);
        WriteUInt32(msg, flags);
        var reply = Exchange(msg.ToArray());
        if (reply.Length > 0 && reply[0] == SignResponse)
            return ReadString(reply, 1, out _) ?? throw new IOException("The SSH agent's signature is malformed.");
        if (reply.Length > 0 && reply[0] == Failure)
            throw new IOException("The SSH agent refused to sign (the key may need confirming, or was removed).");
        throw new IOException("The SSH agent gave an unexpected answer.");
    }

    private byte[] Exchange(byte[] message)
    {
        using var stream = _open();
        var frame = new byte[4 + message.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)message.Length);
        message.CopyTo(frame, 4);
        stream.Write(frame);
        stream.Flush();

        var header = new byte[4];
        stream.ReadExactly(header);
        var length = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (length == 0 || length > MaxMessage) throw new IOException("The SSH agent's answer is too large or empty.");
        var body = new byte[length];
        stream.ReadExactly(body);
        return body;
    }

    // ------------------------------------------------------------------ SSH wire encoding (RFC 4251 §5)

    internal static uint ReadUInt32(byte[] buffer, ref int pos)
    {
        if (pos + 4 > buffer.Length) throw new IOException("The SSH agent's answer is truncated.");
        var v = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(pos));
        pos += 4;
        return v;
    }

    /// <summary>Reads an SSH string at <paramref name="pos"/>; null if it runs past the end.</summary>
    public static byte[]? ReadString(byte[] buffer, int pos, out int next)
    {
        next = pos;
        if (pos < 0 || pos + 4 > buffer.Length) return null;
        var len = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(pos));
        if (len > (uint)(buffer.Length - pos - 4)) return null;
        next = pos + 4 + (int)len;
        return buffer.AsSpan(pos + 4, (int)len).ToArray();
    }

    public static void WriteString(Stream s, byte[] value)
    {
        WriteUInt32(s, (uint)value.Length);
        s.Write(value);
    }

    public static void WriteUInt32(Stream s, uint value)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, value);
        s.Write(b);
    }
}
