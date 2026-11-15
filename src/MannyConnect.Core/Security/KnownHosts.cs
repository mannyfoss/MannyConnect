namespace MannyConnect.Core.Security;

public enum HostKeyStatus { Trusted, Unknown, Changed }

/// <summary>
/// Remembers SSH host keys (trust on first use), like OpenSSH's known_hosts.
/// Stored as "host:port algorithm SHA256-fingerprint" lines in the MannyConnect settings folder.
/// </summary>
public sealed class KnownHosts
{
    private readonly string _path;
    private readonly object _lock = new();

    private readonly string _header;

    public KnownHosts(string path, string header = "MannyConnect known SSH host keys: host:port algorithm SHA256-fingerprint")
    {
        _path = path;
        _header = header;
    }

    private static string Key(string host, int port) => $"{host.Trim().ToLowerInvariant()}:{port}";

    private Dictionary<string, (string Algorithm, string Fingerprint)> Load()
    {
        var map = new Dictionary<string, (string, string)>();
        if (!File.Exists(_path)) return map;
        foreach (var line in File.ReadAllLines(_path))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 3 && !line.StartsWith('#')) map[parts[0]] = (parts[1], parts[2]);
        }
        return map;
    }

    public HostKeyStatus Check(string host, int port, string algorithm, string fingerprint)
    {
        lock (_lock)
        {
            var map = Load();
            if (!map.TryGetValue(Key(host, port), out var known)) return HostKeyStatus.Unknown;
            return known.Fingerprint == fingerprint ? HostKeyStatus.Trusted : HostKeyStatus.Changed;
        }
    }

    public void Remember(string host, int port, string algorithm, string fingerprint)
    {
        lock (_lock)
        {
            var map = Load();
            map[Key(host, port)] = (algorithm, fingerprint);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllLines(_path, new[] { "# " + _header }
                .Concat(map.Select(kv => $"{kv.Key} {kv.Value.Item1} {kv.Value.Item2}")));
        }
    }
}
