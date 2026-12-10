using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace MannyConnect.App.Views;

/// <summary>Small modal dialogs, built in code so they stay consistent and easy to change.</summary>
public static class Dialogs
{
    private static Window CreateWindow(string title, double width = 440)
    {
        return new Window
        {
            Title = title,
            Width = width,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
    }

    private static StackPanel Body(params Control[] children)
    {
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20), Spacing = 12 };
        foreach (var c in children) panel.Children.Add(c);
        return panel;
    }

    private static TextBlock Heading(string text) => new()
    {
        Text = text,
        FontSize = 17,
        FontWeight = FontWeight.SemiBold,
        TextWrapping = TextWrapping.Wrap,
    };

    private static TextBlock Paragraph(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        Opacity = 0.85,
    };

    private static StackPanel Buttons(params Button[] buttons)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 8, 0, 0),
        };
        foreach (var b in buttons) row.Children.Add(b);
        return row;
    }

    private static Button MakeButton(string text, bool primary = false, bool isDefault = false, bool isCancel = false)
    {
        var b = new Button
        {
            Content = text,
            MinWidth = 88,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            IsDefault = isDefault,
            IsCancel = isCancel,
            CornerRadius = new CornerRadius(6),
        };
        if (primary) b.Classes.Add("accent");
        return b;
    }

    /// <summary>Shows <paramref name="w"/> modally; cancelling the token closes it as if the user cancelled.</summary>
    private static async Task ShowDialog(Window w, Window owner, CancellationToken cancellationToken)
    {
        await using var closeOnCancel = cancellationToken.Register(() => Dispatcher.UIThread.Post(w.Close));
        await w.ShowDialog(owner);
    }

    public static async Task<string?> PromptPassword(Window owner, string title, string message, string? error = null)
    {
        var w = CreateWindow(title);
        var box = new TextBox { PasswordChar = '•', PlaceholderText = "Password" };
        box.Classes.Add("revealPasswordButton");
        var ok = MakeButton("Unlock", primary: true, isDefault: true);
        var cancel = MakeButton("Cancel", isCancel: true);
        string? result = null;
        ok.Click += (_, _) => { result = box.Text ?? ""; w.Close(); };
        cancel.Click += (_, _) => w.Close();

        var body = Body(Heading(title), Paragraph(message));
        if (error is not null)
            body.Children.Add(new TextBlock { Text = error, Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(box);
        body.Children.Add(Buttons(cancel, ok));
        w.Content = body;
        w.Opened += (_, _) => box.Focus();
        await w.ShowDialog(owner);
        return result;
    }

    /// <summary>Asks for a password or other secret; returns null if cancelled.</summary>
    public static async Task<string?> PromptSecret(Window owner, string title, string message, CancellationToken cancellationToken = default)
    {
        var w = CreateWindow(title);
        var box = new TextBox { PasswordChar = '•' };
        box.Classes.Add("revealPasswordButton");
        var ok = MakeButton("OK", primary: true, isDefault: true);
        var cancel = MakeButton("Cancel", isCancel: true);
        string? result = null;
        ok.Click += (_, _) => { result = box.Text ?? ""; w.Close(); };
        cancel.Click += (_, _) => w.Close();
        w.Content = Body(Heading(title), Paragraph(message), box, Buttons(cancel, ok));
        w.Opened += (_, _) => box.Focus();
        await ShowDialog(w, owner, cancellationToken);
        return result;
    }

    /// <summary>Multi-line paste confirmation. Returns 0 = cancel, 1 = paste, 2 = paste as one line.</summary>
    public static async Task<int> ConfirmPaste(Window owner, string target, IReadOnlyList<string> lines, bool bracketed)
    {
        var w = CreateWindow($"Paste {lines.Count} lines?", 560);
        var result = 0;
        var paste = MakeButton($"Paste {lines.Count} lines", primary: true);
        var oneLine = MakeButton("Paste as one line");
        var cancel = MakeButton("Cancel", isCancel: true, isDefault: true);
        paste.Click += (_, _) => { result = 1; w.Close(); };
        oneLine.Click += (_, _) => { result = 2; w.Close(); };
        cancel.Click += (_, _) => w.Close();

        var message = bracketed
            ? $"You're pasting {lines.Count} lines into {target}."
            : $"You're pasting {lines.Count} lines into {target}. This server doesn't protect pastes, so each line " +
              "will run as a separate command as soon as it arrives.";
        const int maxPreview = 12;
        var preview = string.Join("\n", lines.Take(maxPreview));
        if (lines.Count > maxPreview) preview += $"\n… and {lines.Count - maxPreview} more line(s)";
        var text = new SelectableTextBlock
        {
            Text = preview,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace"),
            FontSize = 12,
            TextWrapping = TextWrapping.NoWrap,
        };
        var box = new Border
        {
            Padding = new Thickness(12, 8),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Color.Parse("#20808080")),
            MaxHeight = 260,
            Child = new ScrollViewer
            {
                Content = text,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            },
        };
        w.Content = Body(Heading($"Paste {lines.Count} lines?"), Paragraph(message), box,
            new TextBlock { Text = "You can change this in Settings → General.", FontSize = 11, Opacity = 0.6 },
            Buttons(cancel, oneLine, paste));
        await w.ShowDialog(owner);
        return result;
    }

    /// <summary>SSH host key confirmation. Returns 0 = reject, 1 = connect once, 2 = trust and remember.</summary>
    public static async Task<int> HostKey(Window owner, string host, int port, string algorithm, string fingerprint, bool changed,
        CancellationToken cancellationToken = default)
    {
        var w = CreateWindow(changed ? "Host key changed!" : "Unknown host key", 520);
        var result = 0;
        var remember = MakeButton(changed ? "Accept new key" : "Trust and connect", primary: !changed, isDefault: !changed);
        var once = MakeButton("Connect once");
        var cancel = MakeButton("Cancel", isCancel: true, isDefault: changed);
        remember.Click += (_, _) => { result = 2; w.Close(); };
        once.Click += (_, _) => { result = 1; w.Close(); };
        cancel.Click += (_, _) => w.Close();

        var hostText = port == 22 ? host : $"{host}:{port}";
        var message = changed
            ? $"The host key for {hostText} is different from the one MannyConnect saved before. This can mean someone is " +
              "intercepting the connection, or that the server was reinstalled. Only continue if you know why the key changed."
            : $"MannyConnect hasn't connected to {hostText} before. Check that this fingerprint matches the server's before trusting it.";
        var fp = new SelectableTextBlock
        {
            Text = $"{algorithm}\n{fingerprint}",
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace"),
            TextWrapping = TextWrapping.Wrap,
        };
        var heading = Heading(changed ? "⚠ Host key changed" : "Verify host key");
        if (changed) heading.Foreground = Brushes.OrangeRed;
        w.Content = Body(heading, Paragraph(message), new Border
        {
            Child = fp,
            Padding = new Thickness(12, 8),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Color.Parse("#20808080")),
        }, Buttons(cancel, once, remember));
        await ShowDialog(w, owner, cancellationToken);
        return result;
    }

    /// <summary>
    /// An HTTPS certificate the system doesn't trust. Returns 0 = cancel, 1 = continue once,
    /// 2 = trust and remember, 3 = open in the default browser instead.
    /// </summary>
    public static async Task<int> WebCertificate(Window owner, Core.Security.CertificateProbe probe, bool changed)
    {
        var w = CreateWindow(changed ? "Certificate changed!" : "Certificate not trusted", 540);
        var result = 0;
        var remember = MakeButton(changed ? "Trust new certificate" : "Trust and continue", primary: !changed, isDefault: !changed);
        var once = MakeButton("Continue once");
        var browser = MakeButton("Open in browser");
        var cancel = MakeButton("Cancel", isCancel: true, isDefault: changed);
        remember.Click += (_, _) => { result = 2; w.Close(); };
        once.Click += (_, _) => { result = 1; w.Close(); };
        browser.Click += (_, _) => { result = 3; w.Close(); };
        cancel.Click += (_, _) => w.Close();

        var site = probe.HostAndPort;
        var message = changed
            ? $"The certificate for {site} is different from the one you trusted before. This can mean someone is " +
              "intercepting the connection, or that the device's certificate was renewed or it was reset. " +
              "Only continue if you know why it changed."
            : $"Your computer doesn't trust the certificate for {site}. This is normal for switches, printers and other " +
              "devices with self-signed certificates. Check the details before trusting it.";
        var problems = string.Join("\n", probe.Problems.Select(p => "• " + p));

        var mono = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace");
        var details = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto") };
        void Row(int r, string label, string value, bool monospace = false)
        {
            var l = new TextBlock { Text = label, Opacity = 0.7, Margin = new Thickness(0, 2, 12, 2) };
            var v = new SelectableTextBlock { Text = value, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2) };
            if (monospace) { v.FontFamily = mono; v.FontSize = 12; }
            Grid.SetRow(l, r); Grid.SetRow(v, r); Grid.SetColumn(v, 1);
            details.Children.Add(l); details.Children.Add(v);
        }
        Row(0, "Issued to", probe.Subject);
        Row(1, "Issued by", probe.Issuer);
        Row(2, "Valid", $"{probe.NotBefore:d MMM yyyy} to {probe.NotAfter:d MMM yyyy}");
        Row(3, "SHA-256", probe.Fingerprint, monospace: true);

        var heading = Heading(changed ? "⚠ Certificate changed" : "Check this certificate");
        if (changed) heading.Foreground = Brushes.OrangeRed;
        var children = new List<Control> { heading, Paragraph(message) };
        if (problems.Length > 0) children.Add(Paragraph(problems));
        children.Add(new Border
        {
            Child = details,
            Padding = new Thickness(12, 8),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Color.Parse("#20808080")),
        });
        var buttons = Buttons(cancel, browser, once, remember);
        children.Add(buttons);
        w.Content = Body(children.ToArray());
        await w.ShowDialog(owner);
        return result;
    }

    /// <summary>The shortest file password accepted for new passwords.</summary>
    public const int MinimumFilePasswordLength = 8;

    /// <summary>Returns the new password, "" to remove protection, or null if cancelled.</summary>
    public static async Task<string?> SetFilePassword(Window owner, bool currentlyProtected, bool allowRemove = true)
    {
        var w = CreateWindow("Password protection");
        var p1 = new TextBox { PasswordChar = '•', PlaceholderText = "New password" };
        var p2 = new TextBox { PasswordChar = '•', PlaceholderText = "Confirm password" };
        p1.Classes.Add("revealPasswordButton");
        var error = new TextBlock { Foreground = Brushes.IndianRed, IsVisible = false, TextWrapping = TextWrapping.Wrap };
        var strength = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = 0.9 };
        void UpdateStrength()
        {
            var (label, hint, colour) = PasswordStrength(p1.Text ?? "");
            strength.Text = string.IsNullOrEmpty(p1.Text) ? "Tip: a few random words make a strong password that's easy to remember." : $"Strength: {label}. {hint}";
            strength.Foreground = string.IsNullOrEmpty(p1.Text) ? null : new SolidColorBrush(Color.Parse(colour));
        }
        p1.TextChanged += (_, _) => UpdateStrength();
        UpdateStrength();
        var ok = MakeButton("Set password", primary: true, isDefault: true);
        var remove = MakeButton("Remove protection");
        remove.IsVisible = currentlyProtected && allowRemove;
        var cancel = MakeButton("Cancel", isCancel: true);
        string? result = null;

        ok.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(p1.Text)) { error.Text = "Enter a password."; error.IsVisible = true; return; }
            if (p1.Text.Length < MinimumFilePasswordLength)
            {
                error.Text = $"Use at least {MinimumFilePasswordLength} characters.";
                error.IsVisible = true;
                return;
            }
            if (p1.Text != p2.Text) { error.Text = "The passwords don't match."; error.IsVisible = true; return; }
            result = p1.Text;
            w.Close();
        };
        remove.Click += (_, _) => { result = ""; w.Close(); };
        cancel.Click += (_, _) => w.Close();

        w.Content = Body(
            Heading("Protect this connections file"),
            Paragraph("Anyone opening the file will need this password. Saved passwords inside the file are encrypted with it. " +
                      "There's no way to recover a forgotten password."),
            p1, strength, p2, error,
            Buttons(remove, cancel, ok));
        w.Opened += (_, _) => p1.Focus();
        await w.ShowDialog(owner);
        return result;
    }

    /// <summary>
    /// A rough guide (not a guarantee): estimated entropy from length and character variety, with a penalty for
    /// very common passwords. Argon2id makes each guess expensive, but a weak password is still the weak link.
    /// </summary>
    internal static (string Label, string Hint, string Colour) PasswordStrength(string password)
    {
        string[] common = ["password", "123456", "qwerty", "letmein", "welcome", "admin", "school", "monkey", "dragon", "iloveyou"];
        var lower = password.ToLowerInvariant();
        if (password.Length < 8 || common.Any(c => lower.Contains(c)))
            return ("weak", "Use at least 12 characters, or 4 random words.", "#DC2626");
        var pool = 0;
        if (password.Any(char.IsLower)) pool += 26;
        if (password.Any(char.IsUpper)) pool += 26;
        if (password.Any(char.IsDigit)) pool += 10;
        if (password.Any(c => !char.IsLetterOrDigit(c))) pool += 33;
        var bits = password.Length * Math.Log2(Math.Max(pool, 10));
        return bits switch
        {
            < 50 => ("fair", "Longer is better: aim for 14+ characters or 4 random words.", "#D97706"),
            < 75 => ("good", "Fine for most uses.", "#16A34A"),
            _ => ("strong", "", "#16A34A"),
        };
    }

    public static async Task Message(Window owner, string title, string message)
    {
        var w = CreateWindow(title, 460);
        var ok = MakeButton("OK", primary: true, isDefault: true, isCancel: true);
        ok.Click += (_, _) => w.Close();
        var text = new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
        w.Content = Body(Heading(title), text, Buttons(ok));
        await w.ShowDialog(owner);
    }

    /// <summary>Yes = true, No = false, Cancel/close = null.</summary>
    public static async Task<bool?> Confirm(Window owner, string title, string message,
        string yes = "Yes", string no = "No", bool showCancel = false, bool destructive = false, string cancel = "Cancel")
    {
        var w = CreateWindow(title);
        bool? result = null;
        var yesButton = MakeButton(yes, primary: !destructive, isDefault: true);
        if (destructive)
        {
            yesButton.Background = new SolidColorBrush(Color.Parse("#DC2626"));
            yesButton.Foreground = Brushes.White;
        }
        var noButton = MakeButton(no, isCancel: !showCancel);
        var cancelButton = MakeButton(cancel, isCancel: true);
        cancelButton.IsVisible = showCancel;
        yesButton.Click += (_, _) => { result = true; w.Close(); };
        noButton.Click += (_, _) => { result = false; w.Close(); };
        cancelButton.Click += (_, _) => w.Close();
        w.Content = Body(Heading(title), Paragraph(message), Buttons(cancelButton, noButton, yesButton));
        await w.ShowDialog(owner);
        return result;
    }

    public static async Task<string?> PromptText(Window owner, string title, string label, string initial = "",
        CancellationToken cancellationToken = default)
    {
        var w = CreateWindow(title);
        var box = new TextBox { Text = initial };
        var ok = MakeButton("OK", primary: true, isDefault: true);
        var cancel = MakeButton("Cancel", isCancel: true);
        string? result = null;
        ok.Click += (_, _) => { result = box.Text; w.Close(); };
        cancel.Click += (_, _) => w.Close();
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { result = box.Text; w.Close(); } };
        w.Content = Body(Heading(title), Paragraph(label), box, Buttons(cancel, ok));
        w.Opened += (_, _) => { box.Focus(); box.SelectAll(); };
        await ShowDialog(w, owner, cancellationToken);
        return result;
    }
}
