using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace YouTubeMusicDownloader.Desktop;

public sealed record UpdateRelease(Version Version, string Tag, string ZipUrl, string ChecksumUrl, string PageUrl)
{
    public string Label => "v" + Version.ToString(3);
}

/// <summary>Checks GitHub releases and installs a newer portable build over this one.</summary>
public static class AppUpdates
{
    public const string Repository = "huyxs2005/ytmusic-cookie-downloader";
    public const string ReleasesPage = "https://github.com/" + Repository + "/releases/latest";
    private const string LatestApi = "https://api.github.com/repos/" + Repository + "/releases/latest";
    private const string LauncherName = "YouTubeMusicDownloader.Desktop.exe";
    public const string StagingFolderName = ".update-staging";

    public static Version Current { get; } = ParseVersion(
        typeof(AppUpdates).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion)
        ?? Normalize(typeof(AppUpdates).Assembly.GetName().Version ?? new Version(0, 0, 0));
    public static string CurrentLabel => "v" + Current.ToString(3);

    /// <summary>The folder holding the launcher and app folder, or null when not running from a portable package.</summary>
    public static string? InstallFolder {
        get {
            string folder = BackendClient.ApplicationFolder;
            return Path.GetFullPath(folder).TrimEnd('\\') == Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\') ? null : folder;
        }
    }

    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string value = text.Trim().TrimStart('v', 'V');
        int cut = value.IndexOfAny(['+', '-', ' ']);
        if (cut >= 0) value = value[..cut];
        return Version.TryParse(value, out var version) ? Normalize(version) : null;
    }
    private static Version Normalize(Version version) => new(version.Major, Math.Max(version.Minor, 0), Math.Max(version.Build, 0));

    public static UpdateRelease? ParseRelease(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) return null;
        if (root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True) return null;
        string tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        var version = ParseVersion(tag);
        if (version == null || !root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        var urls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in assets.EnumerateArray())
            if (asset.TryGetProperty("name", out var name) && asset.TryGetProperty("browser_download_url", out var url) &&
                name.GetString() is { } n && url.GetString() is { } u)
                urls[n] = u;
        string? zip = urls.Keys.FirstOrDefault(n => n.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase));
        if (zip == null || !urls.TryGetValue(zip + ".sha256", out var checksum)) return null;
        string page = root.TryGetProperty("html_url", out var html) ? html.GetString() ?? ReleasesPage : ReleasesPage;
        return new UpdateRelease(version, tag, urls[zip], checksum, page);
    }

    public static bool IsNewer(UpdateRelease release) => release.Version > Current;

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"YouTubeMusicDownloader/{Current.ToString(3)}");
        return client;
    }

    public static async Task<UpdateRelease?> FetchLatestAsync(CancellationToken cancellationToken = default)
    {
        using var client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestApi);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return ParseRelease(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    public static string ExpectedChecksum(string checksumFile)
    {
        string first = checksumFile.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (first.Length != 64 || !first.All(Uri.IsHexDigit)) throw new InvalidDataException("The release checksum file is not valid.");
        return first.ToLowerInvariant();
    }

    /// <summary>Downloads, verifies and unpacks the release beside the current install. Returns the staged package folder.</summary>
    public static async Task<string> PrepareAsync(UpdateRelease release, string installFolder, IProgress<double>? progress, CancellationToken cancellationToken = default)
    {
        using var client = CreateClient();
        string expected = ExpectedChecksum(await client.GetStringAsync(release.ChecksumUrl, cancellationToken));
        string staging = Path.Combine(installFolder, StagingFolderName);
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(staging);
        string archive = Path.Combine(staging, "update.zip");
        using (var response = await client.GetAsync(release.ZipUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)) {
            response.EnsureSuccessStatusCode();
            long? total = response.Content.Headers.ContentLength;
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var target = File.Create(archive);
            var buffer = new byte[1 << 16];
            long done = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0) {
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                done += read;
                if (total > 0) progress?.Report(done * 100.0 / total.Value);
            }
        }
        string actual;
        await using (var stream = File.OpenRead(archive))
            actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
        if (actual != expected) throw new InvalidDataException("The downloaded update did not match its checksum. Nothing was changed.");
        string extracted = Path.Combine(staging, "package");
        ZipFile.ExtractToDirectory(archive, extracted);
        File.Delete(archive);
        string package = FindPackage(extracted) ?? throw new InvalidDataException("The update package is missing the app folder.");
        return package;
    }

    public static string? FindPackage(string extracted)
    {
        foreach (string folder in Directory.EnumerateDirectories(extracted).Prepend(extracted))
            if (File.Exists(Path.Combine(folder, LauncherName)) && File.Exists(Path.Combine(folder, "app", LauncherName)))
                return folder;
        return null;
    }

    /// <summary>The script that swaps the app folder once this process has exited, then restarts the app.</summary>
    public static string InstallerScript() => """
        param([int]$WaitPid, [string]$Package, [string]$Target)
        $ErrorActionPreference = 'Stop'
        $log = Join-Path $Target 'update-error.log'
        $app = Join-Path $Target 'app'
        $previous = Join-Path $Target 'app.previous'
        $launcher = Join-Path $Target 'YouTubeMusicDownloader.Desktop.exe'
        try {
            Wait-Process -Id $WaitPid -Timeout 120 -ErrorAction SilentlyContinue
            if (Test-Path -LiteralPath $previous) { Remove-Item -LiteralPath $previous -Recurse -Force }
            $moved = $false
            for ($i = 0; $i -lt 30 -and -not $moved; $i++) {
                try { Rename-Item -LiteralPath $app -NewName 'app.previous'; $moved = $true } catch { Start-Sleep -Seconds 1 }
            }
            if (-not $moved) { throw 'The app folder is still in use. Close the app and try again.' }
            try {
                Move-Item -LiteralPath (Join-Path $Package 'app') -Destination $app
                Copy-Item -LiteralPath (Join-Path $Package 'YouTubeMusicDownloader.Desktop.exe') -Destination $launcher -Force
            } catch {
                if (Test-Path -LiteralPath $app) { Remove-Item -LiteralPath $app -Recurse -Force }
                Rename-Item -LiteralPath $previous -NewName 'app'
                throw
            }
            Remove-Item -LiteralPath $previous -Recurse -Force -ErrorAction SilentlyContinue
            if (Test-Path -LiteralPath $log) { Remove-Item -LiteralPath $log -Force }
        } catch {
            "$(Get-Date -Format s) Update failed: $($_.Exception.Message)" | Out-File -LiteralPath $log -Encoding utf8
        } finally {
            Remove-Item -LiteralPath (Join-Path $Target '.update-staging') -Recurse -Force -ErrorAction SilentlyContinue
            Start-Process -FilePath $launcher -WorkingDirectory $Target
            Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
        }
        """;

    /// <summary>Starts the hidden installer; the caller must exit right after so the app folder can be replaced.</summary>
    public static void StartInstaller(string package, string installFolder)
    {
        string script = Path.Combine(Path.GetTempPath(), $"YouTubeMusicDownloader-update-{Guid.NewGuid():N}.ps1");
        File.WriteAllText(script, InstallerScript(), new UTF8Encoding(true));
        var start = new ProcessStartInfo("powershell.exe") {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            // Never inherit the app folder as working directory: that would lock it and block the swap.
            WorkingDirectory = Path.GetTempPath()
        };
        foreach (string arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-File", script,
                     "-WaitPid", Environment.ProcessId.ToString(), "-Package", package, "-Target", installFolder })
            start.ArgumentList.Add(arg);
        Process.Start(start)?.Dispose();
    }

    public static void OpenReleasePage(string? url = null)
    {
        try { Process.Start(new ProcessStartInfo(url ?? ReleasesPage) { UseShellExecute = true })?.Dispose(); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }
}
