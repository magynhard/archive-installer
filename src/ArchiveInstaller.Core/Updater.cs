using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using ArchiveInstaller.Core.Platform;
using ArchiveInstaller.Core.Subprocess;

namespace ArchiveInstaller.Core;

public enum RuntimeKind
{
    AppImage,
    Flatpak,
    Native,
}

public sealed record SoftwareCenterInfo(string Name, IReadOnlyList<string> Command);

public sealed record UpdateReleaseInfo(
    string Version,
    string TagName,
    string ReleaseUrl,
    string Notes,
    string? AssetName,
    string? AssetUrl,
    string? Sha256Url,
    ulong AssetSize = 0)
{
    public bool CanSelfUpdate => AssetUrl is not null && Sha256Url is not null;
}

public sealed record UpdateCheckResult(
    string CurrentVersion,
    bool UpdateAvailable,
    UpdateReleaseInfo? Release,
    RuntimeKind Runtime,
    string? AppImagePath)
{
    public bool CanSelfUpdate =>
        Runtime == RuntimeKind.AppImage &&
        UpdateAvailable &&
        AppImagePath is not null &&
        Release?.CanSelfUpdate == true;
}

public sealed record UpdateProgress(string Stage, double Fraction, string Detail = "");

public static partial class Updater
{
    public const string AppId = VersionInfo.AppId;
    public const string GitHubRepo = "magynhard/archive-installer";
    public const string LatestReleaseApiUrl = $"https://api.github.com/repos/{GitHubRepo}/releases/latest";
    public const string ReleasesPageUrl = $"https://github.com/{GitHubRepo}/releases";
    public static readonly TimeSpan AutoCheckInterval = TimeSpan.FromHours(24);
    public static string UserAgent => $"Archive-Installer/{VersionInfo.Version}";

    private static readonly Dictionary<string, string> CLocaleEnv = new()
    {
        ["LC_ALL"] = "C",
        ["LANG"] = "C",
    };

    [GeneratedRegex(@"^(\d+)")]
    private static partial Regex LeadingDigitsRegex();

    [GeneratedRegex(@"^([0-9a-fA-F]{64})(?:\s+[*]?(.+))?$")]
    private static partial Regex Sha256LineRegex();

    [GeneratedRegex(@"^[0-9a-f]{64}$")]
    private static partial Regex Sha256HexRegex();

    public static string CurrentArch =>
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "aarch64" : "x86_64";

    public static RuntimeKind DetectRuntime(
        string? appImageEnv = null,
        bool? sandboxed = null,
        bool envProvided = false)
    {
        var isSandboxed = sandboxed ?? PrivilegedRunner.IsSandboxed();
        if (isSandboxed)
        {
            return RuntimeKind.Flatpak;
        }

        var env = envProvided ? appImageEnv : Environment.GetEnvironmentVariable("APPIMAGE");
        return ResolveAppImagePath(env, envProvided: true) is not null
            ? RuntimeKind.AppImage
            : RuntimeKind.Native;
    }

    public static string? ResolveAppImagePath(string? appImageEnv = null, bool envProvided = false)
    {
        var raw = (envProvided ? appImageEnv : Environment.GetEnvironmentVariable("APPIMAGE"))?.Trim();
        if (string.IsNullOrEmpty(raw) || !UnixFs.SafeFileExists(raw))
        {
            return null;
        }

        return UnixFs.ResolveRealPath(raw) ?? Path.GetFullPath(raw);
    }

    public static SoftwareCenterInfo? DetectSoftwareCenter(
        bool? sandboxed = null,
        bool? hostSpawn = null,
        string hostRootPrefix = "/run/host/root")
    {
        try
        {
            var isSandboxed = sandboxed ?? PrivilegedRunner.IsSandboxed();
            var canHostSpawn = hostSpawn ?? PrivilegedRunner.IsHostSpawnAvailable();

            (string Label, string Bin, string[] Args)[] candidates =
            [
                ("GNOME Software", "gnome-software", [$"--details={AppId}"]),
                ("Discover", "plasma-discover", [$"appstream://{AppId}"]),
            ];

            foreach (var (label, bin, args) in candidates)
            {
                if (isSandboxed)
                {
                    if (!canHostSpawn)
                    {
                        continue;
                    }

                    var found = new[] { $"/usr/bin/{bin}", $"/usr/local/bin/{bin}", $"/run/current-system/sw/bin/{bin}" }
                        .Any(hostPath =>
                        {
                            var candidate = $"{hostRootPrefix}{hostPath}";
                            return UnixFs.SafeFileExists(candidate) && UnixFs.IsExecutable(candidate);
                        });

                    if (!found)
                    {
                        var res = SubprocessOutput.Run(
                            ["flatpak-spawn", "--host", "/bin/sh", "-c", "command -v \"$1\" >/dev/null 2>&1", "--", bin],
                            CLocaleEnv);
                        found = res.Success;
                    }

                    if (found)
                    {
                        return new SoftwareCenterInfo(label, ["flatpak-spawn", "--host", bin, .. args]);
                    }
                }
                else if (UnixFs.FindExecutable(bin) is { } path)
                {
                    return new SoftwareCenterInfo(label, [path, .. args]);
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    public static bool LaunchSoftwareCenter(SoftwareCenterInfo info)
    {
        if (info.Command.Count == 0)
        {
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = info.Command[0],
                UseShellExecute = false,
            };
            for (var i = 1; i < info.Command.Count; i++)
            {
                psi.ArgumentList.Add(info.Command[i]);
            }

            Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsCheckDue(string? lastCheckedAt, DateTimeOffset? now = null, TimeSpan? interval = null)
    {
        var raw = lastCheckedAt?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return true;
        }

        if (!UnixFs.TryParseRfc3339(raw, out var last))
        {
            return true;
        }

        var effectiveNow = now ?? DateTimeOffset.UtcNow;
        var effectiveInterval = interval ?? AutoCheckInterval;
        return (effectiveNow - last) >= effectiveInterval;
    }

    public static List<int> ParseVersionTuple(string raw)
    {
        var cleaned = raw.Trim().TrimStart('v', 'V');
        var core = cleaned.Split('-', 2)[0].Split('+', 2)[0];
        var parts = new List<int>();
        foreach (var segment in core.Split('.'))
        {
            var m = LeadingDigitsRegex().Match(segment);
            if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num))
            {
                parts.Add(num);
            }
        }

        return parts.Count == 0 ? [0] : parts;
    }

    public static bool IsVersionNewer(string candidate, string current)
    {
        var candClean = candidate.Trim().TrimStart('v', 'V');
        var currClean = current.Trim().TrimStart('v', 'V');
        if (string.IsNullOrEmpty(candClean) || candClean == currClean)
        {
            return false;
        }

        var a = ParseVersionTuple(candClean);
        var b = ParseVersionTuple(currClean);
        var maxLen = Math.Max(a.Count, b.Count);
        for (var i = 0; i < maxLen; i++)
        {
            var va = i < a.Count ? a[i] : 0;
            var vb = i < b.Count ? b[i] : 0;
            if (va > vb)
            {
                return true;
            }

            if (va < vb)
            {
                return false;
            }
        }

        var candPre = candClean.Contains('-');
        var currPre = currClean.Contains('-');
        return !candPre && currPre;
    }

    public static bool IsAllowedDownloadUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        return host == "github.com" ||
               host == "api.github.com" ||
               host.EndsWith(".githubusercontent.com", StringComparison.Ordinal);
    }

    public static UpdateReleaseInfo? ParseGitHubRelease(
        string jsonText,
        string? arch = null,
        bool allowAnyHttps = false)
    {
        try
        {
            var effectiveArch = arch ?? CurrentArch;
            using var doc = JsonDocument.Parse(jsonText);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new UpdateError("Release metadata is not a JSON object.");
            }

            if (root.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True)
            {
                return null;
            }

            if (root.TryGetProperty("prerelease", out var preProp) && preProp.ValueKind == JsonValueKind.True)
            {
                return null;
            }

            var tag = root.TryGetProperty("tag_name", out var tagProp) && tagProp.ValueKind == JsonValueKind.String
                ? tagProp.GetString()?.Trim()
                : null;
            if (string.IsNullOrEmpty(tag))
            {
                return null;
            }

            var version = tag.TrimStart('v', 'V').Trim();
            if (string.IsNullOrEmpty(version))
            {
                return null;
            }

            var rawHtml = root.TryGetProperty("html_url", out var htmlProp) && htmlProp.ValueKind == JsonValueKind.String
                ? htmlProp.GetString()?.Trim()
                : null;
            var releaseUrl = !string.IsNullOrEmpty(rawHtml) &&
                             (allowAnyHttps ? rawHtml.StartsWith("https://", StringComparison.Ordinal) : IsAllowedDownloadUrl(rawHtml))
                ? rawHtml
                : $"{ReleasesPageUrl}/tag/{tag}";

            var notes = (root.TryGetProperty("body", out var bodyProp) && bodyProp.ValueKind == JsonValueKind.String
                ? bodyProp.GetString()
                : null)?.Trim() ?? string.Empty;

            string? assetName = null;
            string? assetUrl = null;
            string? sha256Url = null;
            ulong assetSize = 0;

            if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
            {
                var expectedSuffix = $"-{effectiveArch}.appimage";
                var assets = assetsProp.EnumerateArray().ToList();
                var chosen = assets.FirstOrDefault(item =>
                {
                    var name = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                        ? n.GetString() ?? string.Empty
                        : string.Empty;
                    return name.ToLowerInvariant().EndsWith(expectedSuffix, StringComparison.Ordinal);
                });

                if (chosen.ValueKind == JsonValueKind.Object)
                {
                    var candName = chosen.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                    var candUrl = chosen.TryGetProperty("browser_download_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                    var urlOk = candUrl is not null &&
                                (allowAnyHttps
                                    ? candUrl.StartsWith("https://", StringComparison.Ordinal) || candUrl.StartsWith("http://", StringComparison.Ordinal)
                                    : IsAllowedDownloadUrl(candUrl));

                    if (candName is not null && candUrl is not null && urlOk)
                    {
                        assetName = candName;
                        assetUrl = candUrl;
                        if (chosen.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number && sz.TryGetInt64(out var szI64) && szI64 > 0)
                        {
                            assetSize = (ulong)szI64;
                        }

                        var expectedShaName = candName + ".sha256";
                        var shaAsset = assets.FirstOrDefault(item =>
                        {
                            var name = item.TryGetProperty("name", out var sn) && sn.ValueKind == JsonValueKind.String
                                ? sn.GetString() ?? string.Empty
                                : string.Empty;
                            return name.Equals(expectedShaName, StringComparison.OrdinalIgnoreCase);
                        });

                        if (shaAsset.ValueKind == JsonValueKind.Object &&
                            shaAsset.TryGetProperty("browser_download_url", out var su) &&
                            su.ValueKind == JsonValueKind.String &&
                            su.GetString() is { } candShaUrl)
                        {
                            var shaOk = allowAnyHttps
                                ? candShaUrl.StartsWith("https://", StringComparison.Ordinal) || candShaUrl.StartsWith("http://", StringComparison.Ordinal)
                                : IsAllowedDownloadUrl(candShaUrl);
                            if (shaOk)
                            {
                                sha256Url = candShaUrl;
                            }
                        }
                    }
                }
            }

            return new UpdateReleaseInfo(version, tag, releaseUrl, notes, assetName, assetUrl, sha256Url, assetSize);
        }
        catch (UpdateError)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new UpdateError($"Failed to parse release metadata: {ex.Message}", ex);
        }
    }

    public static string? ParseSha256File(string content, string? expectedFilename = null)
    {
        var entries = new List<(string Hex, string? Filename)>();
        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
            {
                continue;
            }

            var m = Sha256LineRegex().Match(line);
            if (m.Success)
            {
                var hex = m.Groups[1].Value.ToLowerInvariant();
                var fname = m.Groups[2].Success ? m.Groups[2].Value.Trim() : null;
                entries.Add((hex, fname));
            }
        }

        if (entries.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(expectedFilename))
        {
            var targetBase = Path.GetFileName(expectedFilename).ToLowerInvariant();
            foreach (var (hex, fname) in entries)
            {
                if (!string.IsNullOrEmpty(fname) && Path.GetFileName(fname).ToLowerInvariant() == targetBase)
                {
                    return hex;
                }
            }
        }

        return entries[0].Hex;
    }

    public static string ComputeSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        var hash = SHA256.HashData(stream);
        return Convert.ToHexStringLower(hash);
    }

    public static bool VerifySha256(string filePath, string expectedHex)
    {
        try
        {
            var expected = expectedHex.Trim().ToLowerInvariant();
            if (!Sha256HexRegex().IsMatch(expected))
            {
                return false;
            }

            return ComputeSha256(filePath) == expected;
        }
        catch
        {
            return false;
        }
    }

    public static UpdateCheckResult CheckForUpdate(
        string? currentVersion = null,
        string apiUrl = LatestReleaseApiUrl,
        string? arch = null,
        RuntimeKind? runtime = null,
        string? appImagePath = null,
        bool appImagePathProvided = false,
        CancellationToken cancellationToken = default,
        int timeoutSeconds = 8,
        Func<string, string>? fetcher = null)
    {
        var effectiveVersion = currentVersion ?? VersionInfo.Version;
        var effectiveArch = arch ?? CurrentArch;
        var effectiveRuntime = runtime ?? DetectRuntime();
        var effectiveAppImagePath = appImagePathProvided ? appImagePath : ResolveAppImagePath();

        var jsonText = fetcher is not null
            ? fetcher(apiUrl)
            : FetchText(apiUrl, timeoutSeconds, cancellationToken);

        var release = ParseGitHubRelease(jsonText, effectiveArch, allowAnyHttps: fetcher is not null);
        var available = release is not null && IsVersionNewer(release.Version, effectiveVersion);

        return new UpdateCheckResult(
            effectiveVersion,
            available,
            release,
            effectiveRuntime,
            effectiveAppImagePath);
    }

    public static string InstallAppImageUpdate(
        UpdateReleaseInfo release,
        string targetAppImage,
        Action<UpdateProgress> onProgress,
        PrivilegedRunner? runner = null,
        CancellationToken cancellationToken = default,
        Action<string, string>? downloader = null,
        Func<string, string>? textFetcher = null)
    {
        runner ??= new PrivilegedRunner();
        var assetUrl = release.AssetUrl
            ?? throw new UpdateError($"This release does not provide an AppImage package for {CurrentArch}.");
        var sha256Url = release.Sha256Url
            ?? throw new UpdateError("This release is missing the SHA-256 checksum file required for verification.");

        var resolvedTarget = ResolveAppImagePath(targetAppImage, envProvided: true)
            ?? throw new UpdateError($"Current AppImage file was not found: {targetAppImage}");

        if (downloader is null)
        {
            if (!IsAllowedDownloadUrl(assetUrl))
            {
                throw new UpdateError($"Refusing untrusted download URL: {assetUrl}");
            }

            if (!IsAllowedDownloadUrl(sha256Url))
            {
                throw new UpdateError($"Refusing untrusted checksum URL: {sha256Url}");
            }
        }

        onProgress(new UpdateProgress("downloading", 0.02, "Fetching SHA-256 checksum..."));
        var shaText = textFetcher is not null
            ? textFetcher(sha256Url)
            : FetchText(sha256Url, timeoutSeconds: 15, cancellationToken: cancellationToken);
        var expectedSha = ParseSha256File(shaText, release.AssetName)
            ?? throw new UpdateError("Could not parse SHA-256 checksum from release metadata.");

        if (cancellationToken.IsCancellationRequested)
        {
            throw new UpdateError("Update cancelled.");
        }

        var targetDir = Path.GetDirectoryName(resolvedTarget) ?? UnixFs.TempDir;
        var stagingDir = Directory.Exists(targetDir) && UnixFs.IsWritable(targetDir) ? targetDir : UnixFs.TempDir;
        var tmpFile = Path.Combine(stagingDir, $".archive-installer-update-{Environment.ProcessId}-{Random.Shared.Next(100_000)}.AppImage");

        try
        {
            onProgress(new UpdateProgress("downloading", 0.05, $"Downloading {release.AssetName ?? "AppImage"}..."));
            if (downloader is not null)
            {
                downloader(assetUrl, tmpFile);
                onProgress(new UpdateProgress("downloading", 0.85, "Download complete."));
            }
            else
            {
                DownloadFile(assetUrl, tmpFile, pct =>
                {
                    var frac = Math.Clamp(0.05 + (pct / 100.0) * 0.80, 0.05, 0.85);
                    onProgress(new UpdateProgress("downloading", frac, $"{(int)Math.Round(pct)}%"));
                }, cancellationToken);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw new UpdateError("Update cancelled.");
            }

            if (!File.Exists(tmpFile) || new FileInfo(tmpFile).Length == 0)
            {
                throw new UpdateError("Downloaded AppImage file is missing or empty.");
            }

            onProgress(new UpdateProgress("verifying", 0.88, "Verifying SHA-256 checksum..."));
            if (!VerifySha256(tmpFile, expectedSha))
            {
                throw new UpdateError("SHA-256 checksum verification failed. The downloaded file was discarded.");
            }

            onProgress(new UpdateProgress("installing", 0.95, "Replacing AppImage..."));
            var existingMode = UnixFs.TryGetFileMode(resolvedTarget) is { } unixMode
                ? ((int)unixMode & 0xFFF) | 0x1ED
                : 0x1ED;

            runner.RunReplaceAppImage(tmpFile, resolvedTarget, existingMode);
            onProgress(new UpdateProgress("done", 1.0, $"Updated to {release.Version}."));
            return resolvedTarget;
        }
        finally
        {
            if (File.Exists(tmpFile))
            {
                try
                {
                    File.Delete(tmpFile);
                }
                catch
                {
                }
            }
        }
    }

    public static bool RelaunchAppImage(string path)
    {
        var resolved = ResolveAppImagePath(path, envProvided: true);
        if (resolved is null)
        {
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = resolved,
                UseShellExecute = false,
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string FetchText(string url, int timeoutSeconds = 10, CancellationToken cancellationToken = default)
    {
        try
        {
            using var client = CreateHttpClient(TimeSpan.FromSeconds(timeoutSeconds * 2));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var resp = client.Send(req, HttpCompletionOption.ResponseContentRead, cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                throw new UpdateError($"Network request failed (HTTP {(int)resp.StatusCode}).");
            }

            return resp.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new UpdateError("Update cancelled.");
        }
        catch (UpdateError)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new UpdateError($"Network request failed: {ex.Message}", ex);
        }
    }

    public static void DownloadFile(
        string url,
        string destPath,
        Action<double> onPercent,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var client = CreateHttpClient(TimeSpan.FromMinutes(10));
            using var resp = client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode)
            {
                throw new UpdateError($"Download failed (HTTP {(int)resp.StatusCode}).");
            }

            var totalBytes = resp.Content.Headers.ContentLength;
            using var src = resp.Content.ReadAsStream(cancellationToken);
            using var dst = File.Create(destPath);

            var buffer = new byte[65_536];
            long received = 0;
            var lastPct = -1.0;

            while (true)
            {
                var n = src.ReadAsync(buffer, cancellationToken).GetAwaiter().GetResult();
                if (n <= 0)
                {
                    break;
                }

                dst.Write(buffer, 0, n);
                received += n;
                if (totalBytes is > 0)
                {
                    var pct = Math.Clamp((double)received / totalBytes.Value * 100.0, 0.0, 100.0);
                    if (pct - lastPct >= 1.0)
                    {
                        lastPct = pct;
                        onPercent(pct);
                    }
                }
            }

            if (lastPct < 100.0)
            {
                onPercent(100.0);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new UpdateError("Update cancelled.");
        }
        catch (UpdateError)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new UpdateError($"Download failed: {ex.Message}", ex);
        }
    }

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AllowAutoRedirect = true,
        };
        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = timeout,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return client;
    }
}
