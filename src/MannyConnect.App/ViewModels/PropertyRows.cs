using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using MannyConnect.Core.Model;

namespace MannyConnect.App.ViewModels;

public sealed class PropertyGroup
{
    public PropertyGroup(string name) => Name = name;
    public string Name { get; }
    public ObservableCollection<PropertyRow> Rows { get; } = new();
}

/// <summary>One editable row in the property inspector, generated from a <see cref="PropertyDef"/>.</summary>
public abstract class PropertyRow : ObservableObject
{
    protected PropertyRow(PropertyDef def, ConnectionNode node, Action<PropertyRow> changed)
    {
        Def = def;
        Node = node;
        Changed = changed;
    }

    public PropertyDef Def { get; }
    public ConnectionNode Node { get; }
    protected Action<PropertyRow> Changed { get; }

    public string Label => Def.Label;
    public string? Help => Def.Help;
    public bool CanInherit => Def.Inheritable;

    public string InheritTip => Node.Parent is { IsRoot: false } p
        ? $"Inherit from \"{p.Name}\""
        : "Inherit the default value";

    public bool IsInherited
    {
        get => Node.IsInherited(Def.Key);
        set
        {
            if (value == IsInherited) return;
            Node.SetInherited(Def.Key, value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsEditable));
            Refresh();
            Changed(this);
        }
    }

    public bool IsEditable => !IsInherited;

    protected string Raw
    {
        get => Node.Get(Def.Key);
        set
        {
            if (IsInherited || Node.Get(Def.Key) == value) return;
            Node.Set(Def.Key, value);
            Changed(this);
        }
    }

    /// <summary>Re-reads the effective value (after inheritance or a sibling change).</summary>
    public abstract void Refresh();

    public static PropertyRow Create(PropertyDef def, ConnectionNode node, Action<PropertyRow> changed) => def.Kind switch
    {
        PropertyKind.Bool => new BoolRow(def, node, changed),
        PropertyKind.Integer => new IntRow(def, node, changed),
        PropertyKind.Choice => new ChoiceRow(def, node, changed),
        PropertyKind.Password => new PasswordRow(def, node, changed),
        _ => new TextRow(def, node, changed),
    };
}

public class TextRow : PropertyRow
{
    public TextRow(PropertyDef def, ConnectionNode node, Action<PropertyRow> changed) : base(def, node, changed) { }

    public string Value
    {
        get => Raw;
        set { Raw = value ?? ""; OnPropertyChanged(); }
    }

    public override void Refresh() => OnPropertyChanged(nameof(Value));
}

public sealed class PasswordRow : TextRow
{
    public PasswordRow(PropertyDef def, ConnectionNode node, Action<PropertyRow> changed) : base(def, node, changed) { }

    public bool SavingDisabled => MannyConnect.Core.Settings.Policy.Current.DisableSavingPasswords;
    public bool CanEditPassword => IsEditable && !SavingDisabled;
    public string? Placeholder => SavingDisabled ? "Not saved (organisation policy) – you'll be asked when connecting" : null;
}

public sealed class BoolRow : PropertyRow
{
    public BoolRow(PropertyDef def, ConnectionNode node, Action<PropertyRow> changed) : base(def, node, changed) { }

    public bool Value
    {
        get => Raw == "true";
        set { Raw = value ? "true" : "false"; OnPropertyChanged(); }
    }

    public override void Refresh() => OnPropertyChanged(nameof(Value));
}

public sealed class IntRow : PropertyRow
{
    public IntRow(PropertyDef def, ConnectionNode node, Action<PropertyRow> changed) : base(def, node, changed) { }

    public decimal? Value
    {
        get => decimal.TryParse(Raw, out var d) ? d : 0;
        set { Raw = ((int)(value ?? 0)).ToString(); OnPropertyChanged(); }
    }

    public override void Refresh() => OnPropertyChanged(nameof(Value));
}

public sealed class ChoiceRow : PropertyRow
{
    public ChoiceRow(PropertyDef def, ConnectionNode node, Action<PropertyRow> changed) : base(def, node, changed)
    {
        Choices = def.Choices ?? Array.Empty<Choice>();
    }

    public IReadOnlyList<Choice> Choices { get; }

    public Choice? Value
    {
        get
        {
            var raw = Raw;
            return Choices.FirstOrDefault(c => string.Equals(c.Value, raw, StringComparison.OrdinalIgnoreCase))
                   ?? (raw.Length > 0 ? new Choice(raw, raw) : null);
        }
        set
        {
            if (value is null) return;
            Raw = value.Value;
            OnPropertyChanged();
        }
    }

    public override void Refresh() => OnPropertyChanged(nameof(Value));
}
