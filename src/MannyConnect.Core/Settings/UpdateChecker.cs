using System.Net.Http.Headers;
using System.Text.Json;

namespace MannyConnect.Core.Settings;

public sealed record AvailableUpdate(Version Version, string Tag, string Name, string Url, bool IsPreRelease);

/// <summary>
/// Looks for a newer release on GitHub. It only reads the public list of releases (one HTTPS request to
/// api.github.com, no account or personal data); it never downloads or installs anything. The user is
/// shown the release page and decides what to do. Can be turned off in Settings or by policy.
/// </summary>
public static class UpdateChecker
{
    public const string Repository = "mannyfoss/MannyConnect";
    public static string ReleasesPage => $"https://github.com/{Repository}/releases";

    /// <summary>Returns the newest release that is newer than <paramref name="current"/>, or null.</summary>
    public static async Task<AvailableUpdate?> CheckAsync(Version current, CancellationToken ct = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("MannyConnect", current.ToString(3)));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        var json = await http.GetStringAsync($"https://api.github.com/repos/{Repository}/releases?per_page=20", ct);
        return Newest(json, current);
    }

    /// <summary>Picks the newest published release above <paramref name="current"/> from GitHub's JSON.</summary>
    public static AvailableUpdate? Newest(string releasesJson, Version current)
    {
        using var doc = JsonDocument.Parse(releasesJson);
        AvailableUpdate? best = null;
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            if (r.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            var tag = r.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            if (ParseVersion(tag) is not { } version || version <= Normalise(current)) continue;
            var url = r.TryGetProperty("html_url", out var u) ? u.GetString() ?? "" : "";
            // Only ever send the user to this repository's own pages.
            if (!url.StartsWith($"https://github.com/{Repository}/", StringComparison.OrdinalIgnoreCase)) url = ReleasesPage;
            var name = r.TryGetProperty("name", out var n) && n.GetString() is { Length: > 0 } s ? s : tag;
            var pre = r.TryGetProperty("prerelease", out var p) && p.GetBoolean();
            if (best is null || version > best.Version) best = new AvailableUpdate(version, tag, name, url, pre);
        }
        return best;
    }

    /// <summary>"v0.4.4", "0.4.4" or "MannyConnect-0.4.4" → 0.4.4.0.</summary>
    public static Version? ParseVersion(string tag)
    {
        var s = tag.Trim();
        var start = s.IndexOfAny("0123456789".ToCharArray());
        if (start < 0) return null;
        s = s[start..];
        var end = 0;
        while (end < s.Length && (char.IsDigit(s[end]) || s[end] == '.')) end++;
        return Version.TryParse(s[..end].TrimEnd('.'), out var v) ? Normalise(v) : null;
    }

    private static Version Normalise(Version v) => new(v.Major, Math.Max(v.Minor, 0), Math.Max(v.Build, 0));
}
