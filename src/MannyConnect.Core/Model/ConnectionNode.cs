using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MannyConnect.Core.Model;

/// <summary>
/// A connection or a folder (mRemoteNG "Container") in the connection tree.
/// Property values are stored as strings keyed by <see cref="PropertyDef.Key"/>, which keeps
/// the XML round-trip lossless and lets the editor be generated from metadata.
/// </summary>
public class ConnectionNode : INotifyPropertyChanged
{
    private readonly Dictionary<string, string> _values = new();
    private readonly HashSet<string> _inherited = new();
    private string _name;
    private bool _isExpanded;
    private bool _isVisible = true;
    private int _openSessions;

    public ConnectionNode(string name, bool isFolder = false)
    {
        _name = name;
        IsFolder = isFolder;
        Id = Guid.NewGuid().ToString();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised on this node and every ancestor whenever something in the subtree changes.</summary>
    public event EventHandler<ConnectionNode>? TreeChanged;

    public string Id { get; set; }
    public bool IsFolder { get; }
    public bool IsRoot { get; init; }
    public ConnectionNode? Parent { get; private set; }
    public ObservableCollection<ConnectionNode> Children { get; } = new();

    /// <summary>Attributes we did not recognise (e.g. from a newer mRemoteNG). Written back unchanged.</summary>
    public Dictionary<string, string> ExtraAttributes { get; } = new();

    public string Name
    {
        get => _name;
        set
        {
            if (_name == value) return;
            _name = value;
            OnPropertyChanged();
            NotifyTreeChanged();
        }
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Used by the tree search filter.</summary>
    public bool IsVisible
    {
        get => _isVisible;
        set
        {
            if (_isVisible == value) return;
            _isVisible = value;
            OnPropertyChanged();
        }
    }

    public int OpenSessions
    {
        get => _openSessions;
        set
        {
            if (_openSessions == value) return;
            _openSessions = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsConnected));
        }
    }

    public bool IsConnected => _openSessions > 0;

    // ---------- Convenience accessors (effective values, inheritance applied)

    public ProtocolType Protocol => ProtocolInfo.Parse(Get("Protocol"));
    public string Hostname => Get("Hostname");
    public string Username => Get("Username");
    public string Password => Get("Password");
    public string Domain => Get("Domain");
    public string Description => Get("Description");

    public int Port
    {
        get
        {
            var raw = Get("Port");
            return int.TryParse(raw, out var p) && p > 0 ? p : ProtocolInfo.DefaultPort(Protocol);
        }
    }

    /// <summary>Port stored on this node only (0 if none).</summary>
    private int OwnPort
    {
        get
        {
            var raw = _values.TryGetValue("Port", out var v) ? v : "";
            return int.TryParse(raw, out var p) ? p : 0;
        }
    }

    public string Badge => IsFolder ? "" : ProtocolInfo.Badge(Protocol);

    public string Subtitle
    {
        get
        {
            if (IsFolder)
            {
                var count = CountConnections();
                return count == 1 ? "1 connection" : $"{count} connections";
            }
            var host = Hostname;
            if (string.IsNullOrEmpty(host)) return ProtocolInfo.DisplayName(Protocol);
            var port = Port;
            return port == ProtocolInfo.DefaultPort(Protocol) || port == 0 ? host : $"{host}:{port}";
        }
    }

    // ---------- Values and inheritance

    /// <summary>Effective value, following inheritance up to the root (whose values are the defaults).</summary>
    public string Get(string key)
    {
        var value = GetCore(key);
        if (key == "Port" && (string.IsNullOrEmpty(value) || value == "0"))
            return ProtocolInfo.DefaultPort(Protocol).ToString();
        return value;
    }

    private string GetCore(string key)
    {
        var def = Props.ByKey.TryGetValue(key, out var d) ? d : null;
        if (def is not null && def.Inheritable && _inherited.Contains(key) && !IsRoot)
        {
            if (Parent is not null && !Parent.IsRoot) return Parent.Get(key);
            return Defaults.Get(key);
        }
        if (_values.TryGetValue(key, out var v)) return v;
        return Defaults.Get(key);
    }

    /// <summary>The value stored on this node, ignoring inheritance.</summary>
    public string GetOwn(string key) => _values.TryGetValue(key, out var v) ? v : Defaults.Get(key);

    public bool HasOwn(string key) => _values.ContainsKey(key);

    public void Set(string key, string? value)
    {
        value ??= "";
        if (_values.TryGetValue(key, out var old) && old == value) return;

        if (key == "Protocol")
        {
            // Like mRemoteNG: if the port was the old protocol's default, move it to the new default.
            var oldProtocol = Protocol;
            var newProtocol = ProtocolInfo.Parse(value);
            if (!IsInherited("Port") && (OwnPort == 0 || OwnPort == ProtocolInfo.DefaultPort(oldProtocol)))
                _values["Port"] = ProtocolInfo.DefaultPort(newProtocol).ToString();
        }

        _values[key] = value;
        AfterValueChanged();
    }

    /// <summary>Set without side effects (used by the loader).</summary>
    public void SetRaw(string key, string value) => _values[key] = value;

    public bool IsInherited(string key) => _inherited.Contains(key);

    public void SetInherited(string key, bool inherited)
    {
        var changed = inherited ? _inherited.Add(key) : _inherited.Remove(key);
        if (changed) AfterValueChanged();
    }

    public void SetInheritedRaw(string key, bool inherited)
    {
        if (inherited) _inherited.Add(key);
        else _inherited.Remove(key);
    }

    /// <summary>Turns inheritance on or off for every inheritable property.</summary>
    public void SetInheritAll(bool inherited)
    {
        foreach (var def in Props.All.Where(p => p.Inheritable))
            SetInheritedRaw(def.Key, inherited);
        AfterValueChanged();
    }

    private void AfterValueChanged()
    {
        RefreshDisplayRecursive();
        NotifyTreeChanged();
    }

    /// <summary>Re-evaluates computed display properties here and in every descendant.</summary>
    public void RefreshDisplayRecursive()
    {
        OnPropertyChanged(nameof(Protocol));
        OnPropertyChanged(nameof(Badge));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(Hostname));
        OnPropertyChanged(nameof(Description));
        foreach (var c in Children) c.RefreshDisplayRecursive();
        Parent?.OnPropertyChanged(nameof(Subtitle));
    }

    // ---------- Tree operations

    public void Add(ConnectionNode child, int index = -1)
    {
        if (!IsFolder && !IsRoot) throw new InvalidOperationException("Only folders can contain connections.");
        child.Parent?.Children.Remove(child);
        child.Parent = this;
        if (index < 0 || index > Children.Count) Children.Add(child);
        else Children.Insert(index, child);
        child.RefreshDisplayRecursive();
        OnPropertyChanged(nameof(Subtitle));
        NotifyTreeChanged();
    }

    public void Remove(ConnectionNode child)
    {
        if (Children.Remove(child))
        {
            child.Parent = null;
            OnPropertyChanged(nameof(Subtitle));
            NotifyTreeChanged();
        }
    }

    public bool IsAncestorOf(ConnectionNode node)
    {
        for (var p = node.Parent; p is not null; p = p.Parent)
            if (ReferenceEquals(p, this)) return true;
        return false;
    }

    public IEnumerable<ConnectionNode> Descendants()
    {
        foreach (var c in Children)
        {
            yield return c;
            foreach (var d in c.Descendants()) yield return d;
        }
    }

    public int CountConnections() => Descendants().Count(n => !n.IsFolder);

    public string Path
    {
        get
        {
            var parts = new List<string>();
            for (var n = this; n is not null && !n.IsRoot; n = n.Parent) parts.Insert(0, n.Name);
            return string.Join(" / ", parts);
        }
    }

    /// <summary>Deep copy with fresh ids. The copy has no parent.</summary>
    public ConnectionNode Clone(string? newName = null)
    {
        var copy = new ConnectionNode(newName ?? Name, IsFolder);
        CopyValuesTo(copy);
        foreach (var c in Children) copy.Add(c.Clone());
        return copy;
    }

    public void CopyValuesTo(ConnectionNode target)
    {
        foreach (var kv in _values) target._values[kv.Key] = kv.Value;
        foreach (var k in _inherited) target._inherited.Add(k);
        foreach (var kv in ExtraAttributes) target.ExtraAttributes[kv.Key] = kv.Value;
    }

    public void NotifyTreeChanged()
    {
        for (var n = this; n is not null; n = n.Parent)
            n.TreeChanged?.Invoke(n, this);
    }

    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public override string ToString() => Name;
}

/// <summary>Default values for new connections and for anything inheriting from the root.</summary>
public static class Defaults
{
    private static readonly Dictionary<string, string> Overrides = new();

    public static string Get(string key)
    {
        if (Overrides.TryGetValue(key, out var v)) return v;
        return Props.ByKey.TryGetValue(key, out var def) ? def.Default : "";
    }

    public static void Set(string key, string value) => Overrides[key] = value;
}
