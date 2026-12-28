using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;

namespace EnhancedSnap.Core.Updates;

public sealed record ReleaseAsset(string Name, long Size, Uri DownloadUrl);

public sealed record UpdateRelease(Version Version, Uri ReleaseUrl, ReleaseAsset? Installer, ReleaseAsset? Checksums);

public sealed class PreparedInstaller
{
    internal PreparedInstaller(string path, byte[] hash, long size, bool protectedCache = false) =>
        (Path, _hash, _size, _protectedCache) = (path, hash, size, protectedCache);
    public string Path { get; }
    private readonly byte[] _hash;
    private readonly long _size;
    private readonly bool _protectedCache;

    /// <summary>Verify again on the actual file and keep a read-lock until Windows accepts the launch.</summary>
    public async Task<FileStream> OpenVerifiedAsync(CancellationToken token)
    {
        if (_protectedCache) ProtectedUpdateCache.ValidateFile(Path);
        var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        try
        {
            if (stream.Length != _size || !CryptographicOperations.FixedTimeEquals(
                await SHA256.HashDataAsync(stream, token).ConfigureAwait(false), _hash))
                throw new InvalidDataException("Installer was changed after download.");

            stream.Position = 0;
            return stream;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

/// <summary>Only handles stable update artifacts distributed by the project.</summary>
public static class GitHubUpdates
{
    private const string RepositoryPath = "/VikaKumaChR/EnhancedSnap";
    private const string LatestApi = "https://api.github.com/repos/VikaKumaChR/EnhancedSnap/releases/latest";
    private const int MaxMetadataBytes = 1024 * 1024;
    private const int MaxChecksumBytes = 64 * 1024;
    private const long MaxInstallerBytes = 150L * 1024 * 1024;
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    /// <summary>Detect elevated settings/engine processes. Only explicitly requested updates may use the protected cache.</summary>
    public static bool IsElevated
    {
        get
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch (System.Security.SecurityException)
            {
                return true; // fail closed
            }
        }
    }

    public static bool IsMsiInstall
    {
        get
        {
            if (AppInfo.IsPackaged) return false;
            try
            {
                using var registry = Registry.CurrentUser.OpenSubKey(@"Software\EnhancedSnap");
                if (registry?.GetValue("InstallFolder") is string folder && Path.IsPathFullyQualified(folder))
                    return SameInstallFolder(folder, AppInfo.BaseDirectory) && File.Exists(AppInfo.EngineExePath);

                // Older/broken MSI registrations may have lost the custom marker. Do not mistake an arbitrary
                // portable copy for an MSI: require the normal per-user install path AND its Windows Installer entry.
                string defaultFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs", AppInfo.ProductName);
                if (!SameInstallFolder(defaultFolder, AppInfo.BaseDirectory) || !File.Exists(AppInfo.EngineExePath)) return false;

                using var uninstall = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
                foreach (string key in uninstall?.GetSubKeyNames() ?? [])
                {
                    using var product = uninstall!.OpenSubKey(key);
                    if (product?.GetValue("WindowsInstaller") is int flag && flag == 1
                        && string.Equals(product.GetValue("DisplayName") as string, AppInfo.ProductName, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(product.GetValue("DisplayVersion") as string, AppInfo.Version, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return false;
            }
        }
    }

    internal static bool SameInstallFolder(string left, string right) =>
        Path.IsPathFullyQualified(left) && Path.IsPathFullyQualified(right)
            && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), StringComparison.OrdinalIgnoreCase);

    internal static bool DownloadAllowed(bool elevated, bool interactive) => !elevated || interactive;

    public static async Task<UpdateRelease?> CheckAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var content = await ReadLimitedAsync(new Uri(LatestApi), MaxMetadataBytes, false, timeout.Token).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(content, cancellationToken: timeout.Token).ConfigureAwait(false);
        string? arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => null,
        };
        return ParseRelease(json.RootElement, AppInfo.Version, arch);
    }

    internal static UpdateRelease? ParseRelease(JsonElement root, string currentVersion, string? arch)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False
            || !root.TryGetProperty("prerelease", out var preview) || preview.ValueKind != JsonValueKind.False
            || StringProperty(root, "tag_name") is not { } tag || !tag.StartsWith('v')
            || !TryVersion(tag, out var candidate)
            || !TryVersion(currentVersion, out var installed) || candidate <= installed)
            return null;

        string tagPath = RepositoryPath + "/releases/tag/" + tag;
        if (!TryExactUrl(StringProperty(root, "html_url"), "github.com", tagPath, out var releaseUri))
            throw new InvalidDataException("Release URL does not match the update repository.");

        string? installerName = arch is "x64" or "arm64" ? $"EnhancedSnap-{candidate}-{arch}.msi" : null;
        ReleaseAsset? installer = null;
        ReleaseAsset? checksums = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                string? name = StringProperty(asset, "name");
                if (name is null || (name != installerName && name != "SHA256SUMS.txt")) continue;
                if (!asset.TryGetProperty("size", out var length) || length.ValueKind != JsonValueKind.Number
                    || !length.TryGetInt64(out long bytes) || bytes <= 0 || bytes > (name == installerName ? MaxInstallerBytes : MaxChecksumBytes)
                    || !TryExactUrl(StringProperty(asset, "browser_download_url"), "github.com",
                        RepositoryPath + "/releases/download/" + tag + "/" + name, out var download))
                    throw new InvalidDataException("Update asset does not match the update repository or size limits.");
                var releaseAsset = new ReleaseAsset(name, bytes, download!);
                if (name == installerName)
                {
                    if (installer is not null) throw new InvalidDataException("Duplicate installer asset.");
                    installer = releaseAsset;
                }
                else
                {
                    if (checksums is not null) throw new InvalidDataException("Duplicate checksum asset.");
                    checksums = releaseAsset;
                }
            }
        }

        return new UpdateRelease(candidate!, releaseUri!, installer, checksums);
    }

    private static string? StringProperty(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    internal static bool TryVersion(string? value, out Version? version)
    {
        version = null;
        if (value is null || value.Length > 20) return false;
        if (value.StartsWith('v')) value = value[1..];
        if (!Version.TryParse(value, out var parsed) || parsed.Build < 0 || parsed.Revision >= 0 || parsed.ToString() != value)
            return false;
        version = parsed;
        return true;
    }

    private static bool TryExactUrl(string? value, string host, string path, out Uri? uri)
    {
        uri = null;
        string expected = "https://" + host + path;
        if (value != expected) return false;
        uri = new Uri(expected, UriKind.Absolute);
        return true;
    }

    internal static bool IsAssetRedirect(Uri? uri) => uri is { IsAbsoluteUri: true, Scheme: "https", Port: 443,
        UserInfo.Length: 0, Fragment.Length: 0 } && uri.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com";

    internal static byte[] ParseChecksum(string text, string file)
    {
        byte[]? expected = null;
        foreach (string raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length < 66 || line[64] != ' ' || line[65] is not (' ' or '*') || line[66..] != file) continue;
            if (expected is not null) throw new InvalidDataException("Duplicate checksum.");
            try { expected = Convert.FromHexString(line.AsSpan(0, 64)); }
            catch (FormatException ex) { throw new InvalidDataException("Invalid SHA-256 checksum.", ex); }
        }

        return expected ?? throw new InvalidDataException("No SHA-256 checksum for the installer.");
    }

    /// <summary>Download and verify but never execute the installer. Checksum is integrity, not publisher identity.</summary>
    public static async Task<PreparedInstaller> DownloadInstallerAsync(UpdateRelease release, CancellationToken cancellationToken,
        bool interactive = false, IProgress<int>? progress = null)
    {
        bool elevated = IsElevated;
        if (!DownloadAllowed(elevated, interactive) || !IsMsiInstall || release.Installer is not { } asset || release.Checksums is not { } checksums
            || !TryVersion(AppInfo.Version, out var installed) || release.Version <= installed)
            throw new InvalidOperationException("An applicable MSI update is not available.");

        string tag = "v" + release.Version.ToString();
        string prefix = RepositoryPath + "/releases/download/" + tag + "/";
        string? arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => null,
        };
        if (!TryExactUrl(asset.DownloadUrl.AbsoluteUri, "github.com", prefix + asset.Name, out _)
            || !TryExactUrl(checksums.DownloadUrl.AbsoluteUri, "github.com", prefix + "SHA256SUMS.txt", out _)
            || arch is null || asset.Name != $"EnhancedSnap-{release.Version}-{arch}.msi"
            || asset.Size <= 0 || asset.Size > MaxInstallerBytes || checksums.Size <= 0 || checksums.Size > MaxChecksumBytes)
            throw new InvalidDataException("Unsafe installer asset.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        using var checksumsStream = await ReadLimitedAsync(checksums.DownloadUrl, MaxChecksumBytes, true, token).ConfigureAwait(false);
        if (checksumsStream.Length != checksums.Size)
            throw new InvalidDataException("Checksum file size did not match.");
        using var reader = new StreamReader(checksumsStream);
        var expected = ParseChecksum(await reader.ReadToEndAsync(token).ConfigureAwait(false), asset.Name);

        // Never elevate a user-writable download. Elevated manual updates get their own administrator-only
        // Program Files directory; automatic elevated updates fail the guard above before any writes.
        string dir = elevated ? ProtectedUpdateCache.OpenDirectory() : Path.Combine(AppInfo.DataDirectory, "Updates");
        if (!elevated) Directory.CreateDirectory(dir);
        progress?.Report(0);
        // Include the verified digest in the filename; simultaneous downloads cannot replace a different hash.
        string file = Path.Combine(dir, $"{Convert.ToHexString(expected)}-{asset.Name}");
        if (File.Exists(file))
        {
            if (elevated) ProtectedUpdateCache.ValidateFile(file);
            if (await IsVerifiedAsync(file, expected, asset.Size, token).ConfigureAwait(false))
            {
                await MarkInternetFileAsync(file, token).ConfigureAwait(false);
                progress?.Report(100);
                return new PreparedInstaller(file, expected, asset.Size, elevated);
            }
        }

        string temporary = Path.Combine(dir, $"{Guid.NewGuid():N}.part");
        try
        {
            using var response = await RequestAsync(asset.DownloadUrl, true, token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength is long length && length != asset.Size)
                throw new InvalidDataException("Installer size did not match.");
            await using (var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
            await using (var output = elevated ? ProtectedUpdateCache.CreateFile(temporary)
                : new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                await CopyBoundedAsync(input, output, asset.Size, token, progress).ConfigureAwait(false);
            if (elevated) ProtectedUpdateCache.ValidateFile(temporary);
            if (!await IsVerifiedAsync(temporary, expected, asset.Size, token).ConfigureAwait(false))
                throw new InvalidDataException("Installer SHA-256 or length did not match.");
            await MarkInternetFileAsync(temporary, token).ConfigureAwait(false);
            File.Move(temporary, file, overwrite: true);
            if (elevated) ProtectedUpdateCache.ValidateFile(file);
            progress?.Report(100);
            return new PreparedInstaller(file, expected, asset.Size, elevated);
        }
        finally
        {
            try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static Task MarkInternetFileAsync(string path, CancellationToken token) =>
        File.WriteAllTextAsync(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", token);

    internal static async Task<bool> IsVerifiedAsync(string file, byte[] expected, long length, CancellationToken token)
    {
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return stream.Length == length && CryptographicOperations.FixedTimeEquals(
            await SHA256.HashDataAsync(stream, token).ConfigureAwait(false), expected);
    }

    private static async Task<MemoryStream> ReadLimitedAsync(Uri url, int maximum, bool assets, CancellationToken token)
    {
        using var response = await RequestAsync(url, assets, token).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength > maximum) throw new InvalidDataException("Response is too large.");
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var output = new MemoryStream();
        try
        {
            await CopyBoundedAsync(input, output, maximum, token).ConfigureAwait(false);
            output.Position = 0;
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    private static async Task CopyBoundedAsync(Stream input, Stream output, long maximum, CancellationToken token, IProgress<int>? progress = null)
    {
        byte[] buffer = new byte[81920];
        long count = 0;
        int lastPercent = 0;
        while (true)
        {
            int read = await input.ReadAsync(buffer, token).ConfigureAwait(false);
            if (read == 0) break;
            count += read;
            if (count > maximum) throw new InvalidDataException("Download exceeds its expected size.");
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            // Reserve 100% for the verified installer; avoid spamming UI with each chunk.
            int percent = (int)Math.Min(99, count * 100 / maximum);
            if (progress is not null && percent != lastPercent)
            {
                lastPercent = percent;
                progress.Report(percent);
            }
        }
    }

    private static async Task<HttpResponseMessage> RequestAsync(Uri url, bool allowAssetRedirect, CancellationToken token)
    {
        for (int hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("EnhancedSnapUpdater/1.0");
            if (url.Host == "api.github.com")
            {
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
                request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            }

            var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return response;
            Uri? target = response.Headers.Location;
            HttpStatusCode code = response.StatusCode;
            response.Dispose();
            if (hop == 0 && allowAssetRedirect && (int)code is >= 300 and < 400 && IsAssetRedirect(target))
            {
                url = target!;
                continue;
            }

            throw new HttpRequestException($"GitHub update request failed ({(int)code}).", null, code);
        }
    }

    /// <summary>Record an automatic attempt before contacting GitHub to back off on errors or restarts.</summary>
    public static bool BeginAutomaticCheck(DateTimeOffset now)
    {
        string stamp = Path.Combine(AppInfo.DataDirectory, "last-update-check.bin");
        try
        {
            Directory.CreateDirectory(AppInfo.DataDirectory);
            using var stream = new FileStream(stamp, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (stream.Length == 8)
            {
                using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
                long last = reader.ReadInt64();
                long elapsed = now.ToUnixTimeSeconds() - last;
                if (last > 0 && elapsed is >= 0 and < 86400) return false;
            }
            stream.Position = 0;
            using var writer = new BinaryWriter(stream);
            writer.Write(now.ToUnixTimeSeconds());
            stream.SetLength(8);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
