using MannyConnect.Core.Settings;
using Xunit;

namespace MannyConnect.Tests;

public class LicenseNoticeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mc-license-" + Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(_dir, "sub", "license-notice.json");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void NotShownUntilRecorded()
    {
        Assert.False(LicenseNotice.WasShown(FilePath));
        Assert.True(LicenseNotice.RecordShown("0.6.0", @"D:\Tools\", FilePath));
        Assert.True(LicenseNotice.WasShown(FilePath));
        Assert.Contains(LicenseNotice.CurrentLicense, File.ReadAllText(FilePath));
    }

    [Fact]
    public void ShownAgainForADifferentLicenseOrDamagedFile()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, """{ "License": "MIT" }""");
        Assert.False(LicenseNotice.WasShown(FilePath));
        File.WriteAllText(FilePath, "not json");
        Assert.False(LicenseNotice.WasShown(FilePath));
    }

    [Fact]
    public void ComparesInstallFolders()
    {
        var folder = Path.Combine(_dir, "MannyConnect");
        Assert.True(LicenseNotice.SameFolder(folder + Path.DirectorySeparatorChar, folder));
        Assert.True(LicenseNotice.SameFolder(folder.ToUpperInvariant(), folder.ToLowerInvariant()));
        Assert.False(LicenseNotice.SameFolder(folder, Path.Combine(_dir, "Other")));
        Assert.False(LicenseNotice.SameFolder(folder, null));
        Assert.False(LicenseNotice.SameFolder(folder, ""));
    }

    [Fact]
    public void OnlyWindowsShowsIt()
    {
        if (!OperatingSystem.IsWindows()) Assert.False(LicenseNotice.MustShow(AppContext.BaseDirectory));
    }
}
