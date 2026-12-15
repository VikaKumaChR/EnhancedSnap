using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using EnhancedSnap.Core.Settings;
using EnhancedSnap.Core.Updates;

namespace EnhancedSnap.Core.Tests;

public class GitHubUpdatesTests
{
    private const string Repo = "https://github.com/VikaKumaChR/EnhancedSnap";

    private static string Metadata(string tag = "v1.2.0", string? assetUrl = null, long size = 1024, string preview = "false", string draft = "false") =>
        $$"""
        {
          "tag_name":"{{tag}}", "draft":{{draft}}, "prerelease":{{preview}}, "html_url":"{{Repo}}/releases/tag/{{tag}}",
          "assets":[
            {"name":"EnhancedSnap-1.2.0-x64.msi","size":{{size}},"browser_download_url":"{{assetUrl ?? Repo + "/releases/download/" + tag + "/EnhancedSnap-1.2.0-x64.msi"}}"},
            {"name":"SHA256SUMS.txt","size":160,"browser_download_url":"{{Repo}}/releases/download/{{tag}}/SHA256SUMS.txt"}
          ]
        }
        """;

    [Theory]
    [InlineData("1.1.10", "x64", true, true)]
    [InlineData("1.1.10", "arm64", true, false)]
    [InlineData("1.1.10", null, true, false)]
    [InlineData("1.2.0", "x64", false, false)]
    [InlineData("2.0.0", "x64", false, false)]
    public void Selects_only_newer_and_matching_architecture(string installed, string? arch, bool hasUpdate, bool hasMsi)
    {
        using var json = JsonDocument.Parse(Metadata());
        var update = GitHubUpdates.ParseRelease(json.RootElement, installed, arch);
        Assert.Equal(hasUpdate, update is not null);
        Assert.Equal(hasMsi, update?.Installer is not null);
    }

    [Theory]
    [InlineData("v1.2.0-beta.1", "false", "false")]
    [InlineData("v1.2.0", "true", "false")]
    [InlineData("v1.2.0", "false", "true")]
    [InlineData("v1.2.0.1", "false", "false")]
    public void Rejects_non_stable_or_malformed_release(string tag, string preview, string draft)
    {
        using var json = JsonDocument.Parse(Metadata(tag: tag, preview: preview, draft: draft));
        Assert.Null(GitHubUpdates.ParseRelease(json.RootElement, "1.1.10", "x64"));
    }

    [Theory]
    [InlineData("https://github.com/VikaKumaChR/EnhancedSnap/releases/download/v1.2.0/EnhancedSnap-1.2.0-x64.msi", 0)]
    [InlineData("https://github.com/VikaKumaChR/EnhancedSnap/releases/download/v1.2.0/EnhancedSnap-1.2.0-x64.msi", 999999999)]
    [InlineData("https://github.com/CoderLeoX/EnhancedSnap/releases/download/v1.2.0/EnhancedSnap-1.2.0-x64.msi", 1024)]
    [InlineData("http://github.com/VikaKumaChR/EnhancedSnap/releases/download/v1.2.0/EnhancedSnap-1.2.0-x64.msi", 1024)]
    [InlineData("https://github.com.evil.test/VikaKumaChR/EnhancedSnap/releases/download/v1.2.0/EnhancedSnap-1.2.0-x64.msi", 1024)]
    public void Rejects_asset_with_unexpected_url_or_size(string url, long size)
    {
        using var json = JsonDocument.Parse(Metadata(assetUrl: url, size: size));
        Assert.Throws<InvalidDataException>(() => GitHubUpdates.ParseRelease(json.RootElement, "1.1.10", "x64"));
    }

    [Theory]
    [InlineData("https://release-assets.githubusercontent.com/file?signature=x", true)]
    [InlineData("http://release-assets.githubusercontent.com/file", false)]
    [InlineData("https://release-assets.githubusercontent.com.evil.test/file", false)]
    [InlineData("https://user@release-assets.githubusercontent.com/file", false)]
    [InlineData("https://release-assets.githubusercontent.com:444/file", false)]
    public void Allows_only_known_https_github_asset_cdn(string uri, bool allowed) =>
        Assert.Equal(allowed, GitHubUpdates.IsAssetRedirect(new Uri(uri)));

    [Fact]
    public void Accepts_exact_filename_and_single_well_formed_sha256()
    {
        string hex = new string('a', 64);
        string line = hex + "  EnhancedSnap-1.2.0-x64.msi";
        Assert.Equal(Convert.FromHexString(hex), GitHubUpdates.ParseChecksum(line + "\r\n", "EnhancedSnap-1.2.0-x64.msi"));
        Assert.Throws<InvalidDataException>(() => GitHubUpdates.ParseChecksum(line, "other.msi"));
        Assert.Throws<InvalidDataException>(() => GitHubUpdates.ParseChecksum(line + "\n" + line, "EnhancedSnap-1.2.0-x64.msi"));
        Assert.Throws<InvalidDataException>(() => GitHubUpdates.ParseChecksum("z" + line[1..], "EnhancedSnap-1.2.0-x64.msi"));
    }

    [Fact]
    public async Task Rejects_damaged_or_replaced_installer()
    {
        string path = Path.GetTempFileName();
        try
        {
            byte[] correct = Encoding.UTF8.GetBytes("good");
            await File.WriteAllBytesAsync(path, correct);
            var prepared = new PreparedInstaller(path, SHA256.HashData(correct), correct.Length);
            await using (var stream = await prepared.OpenVerifiedAsync(default))
                Assert.Equal(0, stream.Position);
            await File.WriteAllTextAsync(path, "evil");
            await Assert.ThrowsAsync<InvalidDataException>(async () => { await using var _ = await prepared.OpenVerifiedAsync(default); });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void Elevated_downloads_require_an_explicit_manual_request(bool elevated, bool interactive, bool allowed) =>
        Assert.Equal(allowed, GitHubUpdates.DownloadAllowed(elevated, interactive));

    [Fact]
    public void Elevated_cache_acls_allow_only_system_and_administrators()
    {
        var folder = ProtectedUpdateCache.DirectoryAcl();
        var file = ProtectedUpdateCache.FileAcl();
        Assert.True(ProtectedUpdateCache.IsProtected(folder));
        Assert.True(ProtectedUpdateCache.IsProtected(file));
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        folder.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.Write, AccessControlType.Allow));
        Assert.False(ProtectedUpdateCache.IsProtected(folder));
        file.SetOwner(users);
        Assert.False(ProtectedUpdateCache.IsProtected(file));
    }

    [Fact]
    public void Elevated_cache_creates_a_real_protected_file_when_running_as_admin()
    {
        // CI Windows runners with an elevated token exercise the operating-system ACL APIs, not only descriptors.
        if (!GitHubUpdates.IsElevated) return;
        string dir = Path.Combine(Path.GetTempPath(), "EnhancedSnap-protected-test-" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(dir, "sample.msi");
        var directory = new DirectoryInfo(dir);
        try
        {
            directory.Create(ProtectedUpdateCache.DirectoryAcl());
            using (var stream = ProtectedUpdateCache.CreateFile(file)) stream.WriteByte(42);
            ProtectedUpdateCache.ValidateFile(file);
            Assert.True(ProtectedUpdateCache.IsProtected(new FileInfo(file).GetAccessControl()));
        }
        finally
        {
            if (File.Exists(file)) File.Delete(file);
            if (directory.Exists) directory.Delete();
        }
    }

    [Fact]
    public void Installation_paths_match_without_case_or_trailing_separator_differences()
    {
        Assert.True(GitHubUpdates.SameInstallFolder(@"C:\Users\User\AppData\Local\Programs\Enhanced Snap", @"c:\users\user\AppData\Local\Programs\Enhanced Snap\"));
        Assert.False(GitHubUpdates.SameInstallFolder(@"C:\Users\User\Downloads\Enhanced Snap", @"C:\Users\User\AppData\Local\Programs\Enhanced Snap"));
        Assert.False(GitHubUpdates.SameInstallFolder("Enhanced Snap", @"C:\Enhanced Snap"));
    }

    [Fact]
    public void Automatic_updates_are_off_by_default_and_persist_when_selected()
    {
        var settings = JsonSerializer.Deserialize("{}", SettingsJsonContext.Default.AppSettings)!;
        Assert.Equal(UpdateMode.Manual, settings.Updates);
        settings.Updates = UpdateMode.Download;
        Assert.Equal(UpdateMode.Download, settings.Clone().Updates);
        settings.Updates = (UpdateMode)123;
        settings.Normalize();
        Assert.Equal(UpdateMode.Manual, settings.Updates);
    }
}
