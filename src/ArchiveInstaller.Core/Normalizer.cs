using System.Text.RegularExpressions;

namespace ArchiveInstaller.Core;

public sealed record NormalizedNameResult(
    string FolderName,
    string DisplayName,
    string? DetectedVersion);

public static partial class Normalizer
{
    public static readonly string[] SupportedExtensions =
    [
        ".tar.gz",
        ".tgz",
        ".tar.xz",
        ".txz",
        ".tar.zst",
        ".tzst",
        ".tar.bz2",
        ".tbz2",
        ".tbz",
        ".tar",
        ".zip",
        ".deb",
    ];

    public static readonly HashSet<string> NoiseTokens = new(StringComparer.Ordinal)
    {
        "linux", "gnu", "glibc", "musl", "unknown", "pc",
        "x86_64", "x86-64", "x86", "x64", "amd64", "aarch64", "arm64",
        "armv7", "armv7l", "armv6", "armhf", "i686", "i586", "i386",
        "riscv64", "ppc64le", "s390x", "32bit", "64bit", "32-bit", "64-bit",
        "static", "portable", "standalone", "release", "dist", "bin", "binary",
        "binaries", "bundle", "bundled", "pkg", "package", "tarball",
        "gtk", "gtk3", "gtk4", "qt", "qt5", "qt6", "wayland", "x11",
        "official", "universal", "prebuilt", "archive",
    };

    public static readonly HashSet<string> PrereleaseTokens = new(StringComparer.Ordinal)
    {
        "alpha", "beta", "rc", "pre", "dev", "nightly", "snapshot", "canary",
        "preview", "testing", "test", "final", "stable", "lts", "ga", "ce", "ee",
        "ic", "iu", "eap",
    };

    private static readonly HashSet<string> EditionMarkers = new(StringComparer.Ordinal)
    {
        "ic", "iu", "ce", "ee", "oss", "pro", "lts",
    };

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")]
    private static partial Regex ValidFolderRegex();

    [GeneratedRegex(@"[^a-z0-9._-]+")]
    private static partial Regex SlugInvalidRegex();

    [GeneratedRegex(@"-{2,}")]
    private static partial Regex MultiDashRegex();

    [GeneratedRegex(@"[-_\s+]+")]
    private static partial Regex TokenSplitRegex();

    // Keep version-first regexes ordered before name+dot splits so tokens like
    // v1.0.4 and go1.23.1.linux are never mis-split.
    [GeneratedRegex(@"^(v?\d+(?:\.\d+)+(?:(?:alpha|beta|rc|pre|dev|post|p|b|a)\d*)?)(?:\.([A-Za-z][A-Za-z0-9]*))?$", RegexOptions.IgnoreCase)]
    private static partial Regex VersionFirstRegex();

    [GeneratedRegex(@"^([A-Za-z][A-Za-z-]*?)(v?\d+(?:\.\d+)+)(?:\.([A-Za-z][A-Za-z0-9]*))?$", RegexOptions.IgnoreCase)]
    private static partial Regex EmbeddedVersionRegex();

    [GeneratedRegex(@"^([A-Za-z][A-Za-z0-9]*)\.(v?\d+(?:\.\d+)+)(?:\.([A-Za-z][A-Za-z0-9]*))?$", RegexOptions.IgnoreCase)]
    private static partial Regex DotVersionRegex();

    [GeneratedRegex(@"^(rc|beta|alpha|pre|dev|b|a|p|r)\d+$")]
    private static partial Regex PrereleaseNumberedRegex();

    [GeneratedRegex(@"^(rc|beta|alpha|pre|dev)\d*$")]
    private static partial Regex PrereleaseAppendRegex();

    [GeneratedRegex(@"^[0-9a-f]{7,}$")]
    private static partial Regex HexHashRegex();

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex AllDigitsRegex();

    [GeneratedRegex(@"^([A-Za-z][A-Za-z-]{1,})(v?\d+(?:\.\d+)+)$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingVersionRegex();

    [GeneratedRegex(@"^v?(\d+\.\d+(?:\.\d+)*(?:(?:alpha|beta|rc|pre|dev|post|p|b|a)\d*)?)$", RegexOptions.IgnoreCase)]
    private static partial Regex SemverRegex();

    [GeneratedRegex(@"^20\d{6}$")]
    private static partial Regex DateStampRegex();

    [GeneratedRegex(@"^v(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ShortVersionRegex();

    [GeneratedRegex(@"^\d{2,}$")]
    private static partial Regex MultiDigitRegex();

    public static bool IsSupportedArchive(string path)
    {
        var lower = Path.GetFileName(path).ToLowerInvariant();
        return SupportedExtensions.Any(ext => lower.EndsWith(ext, StringComparison.Ordinal));
    }

    public static bool IsZipArchive(string path) =>
        Path.GetFileName(path).EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    public static bool IsDebianPackage(string path) => path.EndsWith(".deb", StringComparison.OrdinalIgnoreCase);

    public static string StripArchiveExtension(string filename)
    {
        var baseName = Path.GetFileName(filename);
        var lower = baseName.ToLowerInvariant();
        foreach (var ext in SupportedExtensions)
        {
            if (lower.EndsWith(ext, StringComparison.Ordinal))
            {
                return baseName[..(baseName.Length - ext.Length)];
            }
        }

        return baseName;
    }

    public static string FormatLabel(string path)
    {
        var lower = Path.GetFileName(path).ToLowerInvariant();
        if (lower.EndsWith(".tar.gz", StringComparison.Ordinal) || lower.EndsWith(".tgz", StringComparison.Ordinal))
        {
            return "TAR.GZ";
        }

        if (lower.EndsWith(".tar.xz", StringComparison.Ordinal) || lower.EndsWith(".txz", StringComparison.Ordinal))
        {
            return "TAR.XZ";
        }

        if (lower.EndsWith(".tar.zst", StringComparison.Ordinal) || lower.EndsWith(".tzst", StringComparison.Ordinal))
        {
            return "TAR.ZST";
        }

        if (lower.EndsWith(".tar.bz2", StringComparison.Ordinal) ||
            lower.EndsWith(".tbz2", StringComparison.Ordinal) ||
            lower.EndsWith(".tbz", StringComparison.Ordinal))
        {
            return "TAR.BZ2";
        }

        if (lower.EndsWith(".zip", StringComparison.Ordinal))
        {
            return "ZIP";
        }

        return IsDebianPackage(path) ? "DEB" : "TAR";
    }

    public static NormalizedNameResult Normalize(string archiveFilename, string? singleRootDir = null)
    {
        var archiveStem = StripArchiveExtension(archiveFilename);
        var rootStem = singleRootDir?.Trim('/');

        var primarySource = !string.IsNullOrEmpty(rootStem) ? rootStem : archiveStem;
        var (nameTokens, versionFromPrimary) = ExtractNameAndVersion(primarySource);
        var (_, versionFromArchive) = ExtractNameAndVersion(archiveStem);

        if (nameTokens.Count == 0 && primarySource != archiveStem)
        {
            (nameTokens, _) = ExtractNameAndVersion(archiveStem);
        }

        var detectedVersion = versionFromPrimary ?? versionFromArchive;
        var folder = SanitizeSlug(string.Join('-', nameTokens));
        if (string.IsNullOrEmpty(folder))
        {
            folder = "application";
        }

        var display = PrettifyDisplayName(nameTokens.Count == 0 ? [folder] : nameTokens);
        return new NormalizedNameResult(folder, display, detectedVersion);
    }

    public static bool IsValidFolderName(string name)
    {
        if (string.IsNullOrEmpty(name) || name == "." || name == "..")
        {
            return false;
        }

        if (name.StartsWith('.') || name.Contains('/') || name.Contains('\\'))
        {
            return false;
        }

        if (name.Contains(".bak.", StringComparison.Ordinal) ||
            name.EndsWith(".bak", StringComparison.Ordinal) ||
            name.Contains(".installing.", StringComparison.Ordinal))
        {
            return false;
        }

        return ValidFolderRegex().IsMatch(name);
    }

    public static string SanitizeSlug(string raw)
    {
        var cleaned = SlugInvalidRegex().Replace(raw.ToLowerInvariant(), "-");
        cleaned = MultiDashRegex().Replace(cleaned, "-");
        return cleaned.Trim('-', '.', '_');
    }

    private static (List<string> Kept, string? Version) ExtractNameAndVersion(string source)
    {
        var rawTokens = TokenSplitRegex().Split(source).Where(t => t.Length > 0);
        var tokens = new List<string>();

        foreach (var tok in rawTokens)
        {
            var m1 = VersionFirstRegex().Match(tok);
            if (m1.Success)
            {
                tokens.Add(m1.Groups[1].Value);
                if (m1.Groups[2].Success)
                {
                    tokens.Add(m1.Groups[2].Value);
                }

                continue;
            }

            var m2 = EmbeddedVersionRegex().Match(tok);
            if (m2.Success)
            {
                tokens.Add(m2.Groups[1].Value);
                tokens.Add(m2.Groups[2].Value);
                if (m2.Groups[3].Success)
                {
                    tokens.Add(m2.Groups[3].Value);
                }

                continue;
            }

            var m3 = DotVersionRegex().Match(tok);
            if (m3.Success)
            {
                tokens.Add(m3.Groups[1].Value);
                tokens.Add(m3.Groups[2].Value);
                if (m3.Groups[3].Success)
                {
                    tokens.Add(m3.Groups[3].Value);
                }

                continue;
            }

            tokens.Add(tok);
        }

        string? version = null;
        var kept = new List<string>();
        var versionSeen = false;

        for (var idx = 0; idx < tokens.Count; idx++)
        {
            var token = tokens[idx];
            var lower = token.ToLowerInvariant();

            if (NoiseTokens.Contains(lower))
            {
                continue;
            }

            var ver = ParseVersionToken(token, idx > 0);
            if (ver is not null)
            {
                version ??= ver;
                versionSeen = true;
                continue;
            }

            if (versionSeen)
            {
                if (PrereleaseTokens.Contains(lower) ||
                    PrereleaseNumberedRegex().IsMatch(lower) ||
                    HexHashRegex().IsMatch(lower) ||
                    AllDigitsRegex().IsMatch(lower))
                {
                    if ((PrereleaseTokens.Contains(lower) || PrereleaseAppendRegex().IsMatch(lower)) &&
                        version is not null &&
                        !version.Contains('-'))
                    {
                        version = $"{version}-{lower}";
                    }
                }

                continue;
            }

            var trailing = TrailingVersionRegex().Match(token);
            if (trailing.Success)
            {
                kept.Add(trailing.Groups[1].Value);
                version ??= trailing.Groups[2].Value.TrimStart('v', 'V');
                versionSeen = true;
                continue;
            }

            if (kept.Count > 0 && idx + 1 < tokens.Count && ParseVersionToken(tokens[idx + 1], true) is not null)
            {
                if (EditionMarkers.Contains(lower))
                {
                    kept.Add(token);
                    continue;
                }
            }

            kept.Add(token);
        }

        return (kept, version);
    }

    private static string? ParseVersionToken(string token, bool allowShort)
    {
        var clean = token.Trim();
        var semver = SemverRegex().Match(clean);
        if (semver.Success)
        {
            return semver.Groups[1].Value;
        }

        if (allowShort && DateStampRegex().IsMatch(clean))
        {
            return $"{clean[..4]}-{clean[4..6]}-{clean[6..8]}";
        }

        if (allowShort)
        {
            var shortVer = ShortVersionRegex().Match(clean);
            if (shortVer.Success)
            {
                return shortVer.Groups[1].Value;
            }

            if (MultiDigitRegex().IsMatch(clean))
            {
                return clean;
            }
        }

        return null;
    }

    private static string PrettifyDisplayName(IEnumerable<string> tokens)
    {
        return string.Join(' ', tokens.Select(tok =>
        {
            var hasUpper = tok.Any(char.IsUpper);
            var hasLower = tok.Any(char.IsLower);
            if (tok.Length <= 3 && tok == tok.ToUpperInvariant() && hasUpper)
            {
                return tok;
            }

            if (hasUpper && hasLower)
            {
                return tok;
            }

            if (tok.Length == 0)
            {
                return tok;
            }

            return char.ToUpperInvariant(tok[0]) + tok[1..].ToLowerInvariant();
        }));
    }
}
