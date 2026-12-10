using System.Text.Json;

namespace MannyConnect.Core.Settings;

/// <summary>
/// Whether this user has been shown MannyConnect's license (GPL v2). As is usual for GPL software it's shown for
/// review, not accepted: the GPL says users don't need to accept it to run the program. The MSI shows it in its
/// setup wizard; the portable Windows executable has no setup, so it shows it once per user on first start and
/// remembers that in <see cref="FilePath"/>, next to the rest of that user's settings.
/// </summary>
public sealed class LicenseNotice
{
    /// <summary>SPDX id of the license shown. If the project's license ever changes, it's shown again.</summary>
    public const string CurrentLicense = "GPL-2.0-only";

    /// <summary>Written by the MSI (HKLM, 64-bit view): the folder it installed MannyConnect.exe into.</summary>
    public const string InstallRegistryKey = @"SOFTWARE\MannyConnect";
    public const string InstallDirValue = "InstallDir";

    public string License { get; set; } = "";
    public DateTime ShownUtc { get; set; }
    /// <summary>The MannyConnect version that showed the license.</summary>
    public string? AppVersion { get; set; }
    /// <summary>Where that copy ran from (the portable executable's folder).</summary>
    public string? ExecutableFolder { get; set; }

    public static string FilePath => Path.Combine(AppSettings.Folder, "license-notice.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>True when this user has seen the current license (per the file at <paramref name="path"/>).</summary>
    public static bool WasShown(string? path = null)
    {
        try
        {
            path ??= FilePath;
            if (!File.Exists(path)) return false;
            var record = JsonSerializer.Deserialize<LicenseNotice>(File.ReadAllText(path), JsonOptions);
            return record?.License == CurrentLicense;
        }
        catch (Exception)
        {
            return false; // unreadable or damaged: show it again
        }
    }

    /// <summary>Records that this user has seen the current license. False if it couldn't be saved.</summary>
    public static bool RecordShown(string? appVersion, string? executableFolder, string? path = null)
    {
        try
        {
            path ??= FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var record = new LicenseNotice
            {
                License = CurrentLicense,
                ShownUtc = DateTime.UtcNow,
                AppVersion = appVersion,
                ExecutableFolder = executableFolder,
            };
            File.WriteAllText(path, JsonSerializer.Serialize(record, JsonOptions));
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// True when the app should show the license before starting: on Windows, when this copy wasn't installed by the
    /// MSI (whose wizard already showed it) and this user hasn't seen it yet.
    /// </summary>
    public static bool MustShow(string executableFolder)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (SameFolder(executableFolder, ReadMsiInstallFolder())) return false;
        return !WasShown();
    }

    /// <summary>Compares two folder paths, ignoring case, a trailing separator and "..".</summary>
    public static bool SameFolder(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        try
        {
            static string Normal(string p) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p.Trim().Trim('"')));
            return string.Equals(Normal(a), Normal(b), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? ReadMsiInstallFolder()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
            using var key = hklm.OpenSubKey(InstallRegistryKey);
            return key?.GetValue(InstallDirValue) as string;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
