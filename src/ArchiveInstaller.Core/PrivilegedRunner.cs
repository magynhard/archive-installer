using System.IO.Compression;
using System.Text.RegularExpressions;
using ArchiveInstaller.Core.Platform;
using ArchiveInstaller.Core.Subprocess;

namespace ArchiveInstaller.Core;

public sealed partial class PrivilegedRunner
{
    public const string HelperScript = """
        set -eu
        op="$1"
        shift

        assert_under_root() {
          root="$1"
          path="$2"
          case "$path" in
            "$root"/*) ;;
            *) echo "Refusing path outside $root: $path" >&2; exit 2 ;;
          esac
          case "$path" in
            */../*|*/..|../*|..) echo "Refusing traversal path: $path" >&2; exit 2 ;;
          esac
        }

        case "$op" in
          install)
            opt_root="$1"
            archive="$2"
            target="$3"
            staging="$4"
            backup="$5"
            single_root="$6"
            shift 6

            assert_under_root "$opt_root" "$target"
            assert_under_root "$opt_root" "$staging"
            if [ -n "$backup" ]; then
              assert_under_root "$opt_root" "$backup"
            fi
            case "$single_root" in
              */*|*..*) echo "Invalid single_root: $single_root" >&2; exit 2 ;;
            esac

            mkdir -p "$opt_root"
            rm -rf "$staging"
            mkdir -p "$staging"
            cleanup_staging() {
              if [ -e "$staging" ]; then
                rm -rf "$staging"
              fi
            }
            trap cleanup_staging EXIT

            case "$archive" in
              *.zip|*.ZIP)
                if command -v bsdtar >/dev/null 2>&1; then
                  bsdtar --no-same-owner -xf "$archive" -C "$staging"
                elif command -v python3 >/dev/null 2>&1; then
                  python3 -c '
        import os, shutil, stat, sys, zipfile
        src, dst = sys.argv[1], sys.argv[2]
        with zipfile.ZipFile(src, "r") as zf:
          for info in zf.infolist():
            out = os.path.join(dst, info.filename)
            full_mode = (info.external_attr >> 16) & 0xFFFF
            mode = full_mode & 0o7777
            if stat.S_ISLNK(full_mode):
              os.makedirs(os.path.dirname(out), exist_ok=True)
              if os.path.lexists(out): os.unlink(out)
              os.symlink(zf.read(info).decode("utf-8", "replace"), out)
            elif info.is_dir():
              os.makedirs(out, exist_ok=True)
            else:
              os.makedirs(os.path.dirname(out), exist_ok=True)
              with zf.open(info, "r") as r, open(out, "wb") as w:
                shutil.copyfileobj(r, w)
              if mode: os.chmod(out, mode)
        ' "$archive" "$staging"
                elif command -v unzip >/dev/null 2>&1; then
                  unzip -q -o "$archive" -d "$staging"
                else
                  echo "Extracting .zip archives requires bsdtar, python3, or unzip." >&2
                  exit 6
                fi
                ;;
              *)
                tar --auto-compress --no-same-owner -xf "$archive" -C "$staging"
                ;;
            esac

            extracted="$staging"
            if [ -n "$single_root" ] && [ -d "$staging/$single_root" ]; then
              extracted="$staging/$single_root"
            fi

            chmod -R a+rX "$extracted"

            if [ -e "$target" ]; then
              if [ -z "$backup" ]; then
                echo "Target exists without backup path" >&2
                exit 3
              fi
              mv "$target" "$backup"
            fi

            mv "$extracted" "$target"
            if [ -e "$staging" ]; then
              rm -rf "$staging"
            fi
            trap - EXIT

            for expired in "$@"; do
              assert_under_root "$opt_root" "$expired"
              case "$expired" in
                *.bak.*) rm -rf "$expired" ;;
              esac
            done
            ;;

          install-dir)
            opt_root="$1"
            source_dir="$2"
            target="$3"
            staging="$4"
            backup="$5"
            shift 5

            assert_under_root "$opt_root" "$target"
            assert_under_root "$opt_root" "$staging"
            if [ -n "$backup" ]; then
              assert_under_root "$opt_root" "$backup"
            fi
            case "$source_dir" in
              */../*|*/..|../*|..) echo "Refusing traversal source_dir: $source_dir" >&2; exit 2 ;;
            esac
            if [ ! -d "$source_dir" ]; then
              echo "Source directory does not exist: $source_dir" >&2
              exit 4
            fi

            mkdir -p "$opt_root"
            rm -rf "$staging"
            mkdir -p "$staging"
            cleanup_staging() {
              if [ -e "$staging" ]; then
                rm -rf "$staging"
              fi
            }
            trap cleanup_staging EXIT

            cp -a "$source_dir/." "$staging/"
            chmod -R a+rX "$staging"

            if [ -e "$target" ]; then
              if [ -z "$backup" ]; then
                echo "Target exists without backup path" >&2
                exit 3
              fi
              mv "$target" "$backup"
            fi

            mv "$staging" "$target"
            trap - EXIT

            for expired in "$@"; do
              assert_under_root "$opt_root" "$expired"
              case "$expired" in
                *.bak.*) rm -rf "$expired" ;;
              esac
            done
            ;;

          rollback)
            opt_root="$1"
            target="$2"
            backup="$3"
            stash="$4"

            assert_under_root "$opt_root" "$target"
            assert_under_root "$opt_root" "$backup"
            assert_under_root "$opt_root" "$stash"

            if [ ! -d "$backup" ]; then
              echo "Backup does not exist: $backup" >&2
              exit 4
            fi

            if [ -e "$target" ]; then
              mv "$target" "$stash"
            fi
            mv "$backup" "$target"
            ;;

          remove-paths)
            opt_root="$1"
            shift
            for p in "$@"; do
              assert_under_root "$opt_root" "$p"
              rm -rf "$p"
            done
            ;;

          sync-symlinks)
            opt_root="$1"
            bin_dir="$2"
            add_count="$3"
            shift 3

            mkdir -p "$bin_dir"
            i=0
            while [ "$i" -lt "$add_count" ]; do
              link_path="$1"
              target_path="$2"
              shift 2
              assert_under_root "$bin_dir" "$link_path"
              assert_under_root "$opt_root" "$target_path"
              if [ -e "$link_path" ] && [ ! -L "$link_path" ]; then
                echo "Refusing to overwrite non-symlink: $link_path" >&2
                exit 5
              fi
              ln -sfn "$target_path" "$link_path"
              i=$((i + 1))
            done

            for rem_path in "$@"; do
              assert_under_root "$bin_dir" "$rem_path"
              if [ -L "$rem_path" ]; then
                rm -f "$rem_path"
              fi
            done
            ;;

          replace-appimage)
            src_file="$1"
            target_file="$2"
            mode="$3"

            case "$src_file" in
              /*) ;;
              *) echo "Source path must be absolute: $src_file" >&2; exit 2 ;;
            esac
            case "$target_file" in
              /*) ;;
              *) echo "Target path must be absolute: $target_file" >&2; exit 2 ;;
            esac
            case "$src_file" in
              */../*|*/..|../*|..) echo "Refusing traversal path: $src_file" >&2; exit 2 ;;
            esac
            case "$target_file" in
              */../*|*/..|../*|..) echo "Refusing traversal path: $target_file" >&2; exit 2 ;;
            esac
            case "$mode" in
              [0-7][0-7][0-7]|[0-7][0-7][0-7][0-7]) ;;
              *) echo "Invalid file mode: $mode" >&2; exit 2 ;;
            esac

            if [ ! -f "$src_file" ] || [ -L "$src_file" ]; then
              echo "Source file is missing or invalid: $src_file" >&2
              exit 3
            fi
            if [ ! -f "$target_file" ] || [ -L "$target_file" ]; then
              echo "Target AppImage does not exist as a regular file: $target_file" >&2
              exit 3
            fi

            target_dir="$(dirname "$target_file")"
            staged="$target_dir/.$(basename "$target_file").updating.$$"
            cleanup_staged() {
              rm -f "$staged"
            }
            trap cleanup_staged EXIT
            cp -f "$src_file" "$staged"
            chmod "$mode" "$staged"
            mv -f "$staged" "$target_file"
            trap - EXIT
            rm -f "$src_file"
            ;;

          install-cli-wrapper)
            bin_dir="$1"
            cmd_name="$2"
            runtime_kind="$3"
            exec_target="$4"

            if [ "$cmd_name" != "archive-installer" ]; then
              echo "Refusing unexpected CLI command name: $cmd_name" >&2
              exit 2
            fi
            target="$bin_dir/$cmd_name"
            assert_under_root "$bin_dir" "$target"

            if [ -e "$target" ] || [ -L "$target" ]; then
              if [ -L "$target" ] || [ ! -f "$target" ] || ! grep -Fq "# Managed by Archive Installer" "$target" 2>/dev/null; then
                echo "Refusing to overwrite existing file at $target" >&2
                exit 5
              fi
            fi

            mkdir -p "$bin_dir"
            staged="$bin_dir/.${cmd_name}.tmp.$$"
            cleanup_cli_staged() {
              rm -f "$staged"
            }
            trap cleanup_cli_staged EXIT

            case "$runtime_kind" in
              flatpak)
                printf '%s\n' '#!/bin/sh' '# Managed by Archive Installer (flatpak)' 'exec flatpak run de.magynhard.ArchiveInstaller "$@"' > "$staged"
                ;;
              appimage|native)
                case "$exec_target" in
                  /*) ;;
                  *) echo "Executable target must be an absolute path: $exec_target" >&2; exit 2 ;;
                esac
                if [ "$(printf '%s\n' "$exec_target" | wc -l)" -ne 1 ]; then
                  echo "Executable target must not contain newlines" >&2
                  exit 2
                fi
                escaped=$(printf '%s' "$exec_target" | sed "s/'/'\\\\''/g")
                printf '#!/bin/sh\n# Managed by Archive Installer (%s)\nexec '\''%s'\'' "$@"\n' "$runtime_kind" "$escaped" > "$staged"
                ;;
              *)
                echo "Unknown runtime kind: $runtime_kind" >&2
                exit 2
                ;;
            esac

            chmod 755 "$staged"
            mv -f "$staged" "$target"
            trap - EXIT
            ;;

          remove-cli-wrapper)
            bin_dir="$1"
            cmd_name="$2"

            if [ "$cmd_name" != "archive-installer" ]; then
              echo "Refusing unexpected CLI command name: $cmd_name" >&2
              exit 2
            fi
            target="$bin_dir/$cmd_name"
            assert_under_root "$bin_dir" "$target"

            if [ -e "$target" ] || [ -L "$target" ]; then
              if [ -L "$target" ] || [ ! -f "$target" ] || ! grep -Fq "# Managed by Archive Installer" "$target" 2>/dev/null; then
                echo "Refusing to remove unmanaged file at $target" >&2
                exit 5
              fi
              rm -f "$target"
            fi
            ;;

          *)
            echo "Unknown helper operation: $op" >&2
            exit 2
            ;;
        esac
        """;

    internal const string ZipExtractPython = """
        import os, shutil, stat, sys, zipfile
        src, dst = sys.argv[1], sys.argv[2]
        with zipfile.ZipFile(src, "r") as zf:
          for info in zf.infolist():
            out = os.path.join(dst, info.filename)
            full_mode = (info.external_attr >> 16) & 0xFFFF
            mode = full_mode & 0o7777
            if stat.S_ISLNK(full_mode):
              os.makedirs(os.path.dirname(out), exist_ok=True)
              if os.path.lexists(out): os.unlink(out)
              os.symlink(zf.read(info).decode("utf-8", "replace"), out)
            elif info.is_dir():
              os.makedirs(out, exist_ok=True)
            else:
              os.makedirs(os.path.dirname(out), exist_ok=True)
              with zf.open(info, "r") as r, open(out, "wb") as w:
                shutil.copyfileobj(r, w)
              if mode: os.chmod(out, mode)
        """;

    private static readonly Dictionary<string, string> CLocaleEnv = new()
    {
        ["LC_ALL"] = "C",
        ["LANG"] = "C",
    };

    [GeneratedRegex(@"^org\.freedesktop\.Flatpak=(?!none\b)", RegexOptions.Multiline)]
    private static partial Regex FlatpakTalkRegex();

    [GeneratedRegex(@"^/run/user/\d+/doc(?:/|$)")]
    private static partial Regex PortalDocPathRegex();

    [GeneratedRegex(@"^/run/user/\d+/gvfs(?:/|$)")]
    private static partial Regex GvfsPathRegex();

    public string OptRoot { get; }
    public string BinDir { get; }

    public PrivilegedRunner(string optRoot = "/opt", string binDir = "/usr/local/bin")
    {
        OptRoot = optRoot;
        BinDir = binDir;
    }

    public static bool IsSandboxed() => File.Exists("/.flatpak-info");

    public static bool IsHostSpawnAvailable()
    {
        try
        {
            if (!IsSandboxed())
            {
                return false;
            }

            if (UnixFs.FindExecutable("flatpak-spawn") is null)
            {
                return false;
            }

            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FLATPAK_BUILDER_BUILDDIR")))
            {
                return false;
            }

            var info = File.ReadAllText("/.flatpak-info");
            return FlatpakTalkRegex().IsMatch(info);
        }
        catch
        {
            return false;
        }
    }

    public static string? PkexecPath(bool? sandboxed = null)
    {
        var isSandboxed = sandboxed ?? IsSandboxed();
        string[] paths = ["/usr/bin/pkexec", "/run/wrappers/bin/pkexec"];
        foreach (var path in paths)
        {
            var candidate = isSandboxed ? $"/run/host/root{path}" : path;
            if (UnixFs.SafeFileExists(candidate) && UnixFs.IsExecutable(candidate))
            {
                return path;
            }
        }

        return null;
    }

    public static bool IsPkexecAvailable()
    {
        var isSandboxed = IsSandboxed();
        return (!isSandboxed || UnixFs.FindExecutable("flatpak-spawn") is not null) && PkexecPath(isSandboxed) is not null;
    }

    public static bool IsPortalDocumentPath(string path)
    {
        var expanded = Path.GetFullPath(path);
        if (PortalDocPathRegex().IsMatch(expanded))
        {
            return true;
        }

        var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrEmpty(runtimeDir))
        {
            var rt = runtimeDir.TrimEnd('/');
            if (expanded == $"{rt}/doc" || expanded.StartsWith($"{rt}/doc/", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public const string FlatpakHostRootPrefix = "/run/host/root";

    public static string ResolveReadableFilePath(
        string path,
        bool? sandboxed = null,
        string hostRootPrefix = FlatpakHostRootPrefix)
    {
        if (string.IsNullOrEmpty(path) || UnixFs.SafeFileExists(path))
        {
            return path;
        }

        var isSandboxed = sandboxed ?? IsSandboxed();
        if (!isSandboxed || !path.StartsWith('/'))
        {
            return path;
        }

        var prefix = hostRootPrefix.TrimEnd('/');
        if (path == prefix || path.StartsWith(prefix + "/", StringComparison.Ordinal))
        {
            return path;
        }

        var hostMapped = prefix + path;
        return UnixFs.SafeFileExists(hostMapped) ? hostMapped : path;
    }

    public static string? StripHostRootPrefix(
        string path,
        string hostRootPrefix = FlatpakHostRootPrefix)
    {
        var prefix = hostRootPrefix.TrimEnd('/');
        if (path.StartsWith(prefix + "/", StringComparison.Ordinal))
        {
            return path[prefix.Length..];
        }

        return null;
    }

    public static bool NeedsHostStaging(string path, bool? sandboxed = null)
    {
        var isSandboxed = sandboxed ?? IsSandboxed();
        if (IsPortalDocumentPath(path))
        {
            return true;
        }

        var expanded = Path.GetFullPath(path);
        if (GvfsPathRegex().IsMatch(expanded))
        {
            return true;
        }

        var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrEmpty(runtimeDir))
        {
            var rt = runtimeDir.TrimEnd('/');
            if (expanded == $"{rt}/gvfs" || expanded.StartsWith($"{rt}/gvfs/", StringComparison.Ordinal))
            {
                return true;
            }
        }

        if (isSandboxed)
        {
            if (expanded.StartsWith("/tmp/", StringComparison.Ordinal) ||
                expanded.StartsWith("/var/tmp/", StringComparison.Ordinal) ||
                expanded.StartsWith("/app/", StringComparison.Ordinal) ||
                expanded.StartsWith("/run/", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static string HostStagingBaseDir(bool? sandboxed = null)
    {
        var isSandboxed = sandboxed ?? IsSandboxed();
        if (isSandboxed)
        {
            var cacheDir = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
            if (!string.IsNullOrEmpty(cacheDir))
            {
                return cacheDir;
            }

            return Path.Combine(UnixFs.HomeDir, ".var", "app", VersionInfo.AppId, "cache");
        }

        return UnixFs.TempDir;
    }

    public static string? ParseDocumentInfoOrigin(string output)
    {
        using var reader = new StringReader(output);
        while (reader.ReadLine() is { } line)
        {
            var stripped = line.Trim();
            if (stripped.StartsWith("origin:", StringComparison.Ordinal))
            {
                var origin = stripped["origin:".Length..].Trim();
                if (!string.IsNullOrEmpty(origin))
                {
                    return origin;
                }
            }
        }

        return null;
    }

    public static string? ResolvePortalHostPath(string path)
    {
        try
        {
            if (!IsPortalDocumentPath(path) || !IsHostSpawnAvailable())
            {
                return null;
            }

            var spawn = UnixFs.FindExecutable("flatpak-spawn");
            if (spawn is null)
            {
                return null;
            }

            var res = SubprocessOutput.Run(
                [spawn, "--host", "--env=LC_ALL=C", "--env=LANG=C", "flatpak", "document-info", path],
                CLocaleEnv);
            return res.Success ? ParseDocumentInfoOrigin(res.Stdout) : null;
        }
        catch
        {
            return null;
        }
    }

    public bool IsOptWritable() => IsDirWritable(OptRoot);

    public bool IsBinWritable() => IsDirWritable(BinDir);

    public void RunInstall(
        string archivePath,
        string targetPath,
        string stagingPath,
        string? backupPath,
        string? singleRootDir,
        IReadOnlyList<string> expiredBackups,
        string? acceptedProfile = null)
    {
        ValidateChild(OptRoot, targetPath);
        ValidateChild(OptRoot, stagingPath);
        if (backupPath is not null)
        {
            ValidateChild(OptRoot, backupPath);
        }

        foreach (var expired in expiredBackups)
        {
            ValidateChild(OptRoot, expired);
        }

        if (Normalizer.IsDebianPackage(archivePath))
        {
            var temp = Directory.CreateTempSubdirectory("archive-installer-deb-");
            try
            {
                var payload = Path.Combine(temp.FullName, "payload.tar");
                DebianPackage.ReadPayload(archivePath, payload, acceptedProfile);
                RunInstall(payload, targetPath, stagingPath, backupPath, null, expiredBackups);
            }
            finally
            {
                temp.Delete(recursive: true);
            }
            return;
        }

        if (IsOptWritable())
        {
            DirectInstall(archivePath, targetPath, stagingPath, backupPath, singleRootDir, expiredBackups);
        }
        else
        {
            var (stagedDir, effectiveArchive) = StageArchiveForHost(archivePath);
            try
            {
                var args = new List<string>
                {
                    "install",
                    OptRoot,
                    effectiveArchive,
                    targetPath,
                    stagingPath,
                    backupPath ?? string.Empty,
                    singleRootDir ?? string.Empty,
                };
                args.AddRange(expiredBackups);
                RunPrivileged(args);
            }
            finally
            {
                if (stagedDir is not null && Directory.Exists(stagedDir))
                {
                    UnixFs.DeleteRecursively(stagedDir);
                }
            }
        }
    }

    public (string? CleanupDir, string EffectiveArchivePath) StageArchiveForHost(
        string archivePath,
        bool? sandboxed = null,
        string? baseDir = null,
        string hostRootPrefix = FlatpakHostRootPrefix)
    {
        var isSandboxed = sandboxed ?? IsSandboxed();
        if (isSandboxed &&
            StripHostRootPrefix(archivePath, hostRootPrefix) is { } strippedHostPath &&
            !NeedsHostStaging(strippedHostPath, sandboxed: false) &&
            IsHostRegularFile(strippedHostPath, isSandboxed, hostRootPrefix))
        {
            return (null, strippedHostPath);
        }

        if (!NeedsHostStaging(archivePath, isSandboxed))
        {
            return (null, archivePath);
        }

        var resolved = ResolvePortalHostPath(archivePath);
        if (resolved is not null &&
            !NeedsHostStaging(resolved, isSandboxed) &&
            IsHostRegularFile(resolved, isSandboxed, hostRootPrefix))
        {
            return (null, resolved);
        }

        var root = baseDir ?? HostStagingBaseDir(isSandboxed);
        var stageDir = Path.Combine(root, $"archive-installer-stage-{Environment.ProcessId}-{Random.Shared.Next(100_000)}");
        Directory.CreateDirectory(stageDir);

        var baseName = Path.GetFileName(archivePath);
        if (string.IsNullOrEmpty(baseName) || baseName == "." || baseName == "..")
        {
            baseName = "archive.tar";
        }

        var stagedPath = Path.Combine(stageDir, baseName);
        try
        {
            using (var src = File.OpenRead(archivePath))
            using (var dst = File.Create(stagedPath))
            {
                src.CopyTo(dst);
            }

            try
            {
                UnixFs.SetFileMode(stagedPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }
            catch
            {
            }

            return (stageDir, stagedPath);
        }
        catch (Exception ex)
        {
            if (Directory.Exists(stageDir))
            {
                UnixFs.DeleteRecursively(stageDir);
            }

            throw new PrivilegedError($"Failed to stage archive for installation: {ex.Message}", inner: ex);
        }
    }

    public void RunInstallDirectory(
        string sourceDir,
        string targetPath,
        string stagingPath,
        string? backupPath,
        IReadOnlyList<string> expiredBackups)
    {
        ValidateChild(OptRoot, targetPath);
        ValidateChild(OptRoot, stagingPath);
        if (backupPath is not null)
        {
            ValidateChild(OptRoot, backupPath);
        }

        foreach (var expired in expiredBackups)
        {
            ValidateChild(OptRoot, expired);
        }

        if (!Directory.Exists(sourceDir))
        {
            throw new PrivilegedError($"Source directory does not exist: {sourceDir}");
        }

        if (IsOptWritable())
        {
            DirectInstallDirectory(sourceDir, targetPath, stagingPath, backupPath, expiredBackups);
        }
        else
        {
            var args = new List<string>
            {
                "install-dir",
                OptRoot,
                sourceDir,
                targetPath,
                stagingPath,
                backupPath ?? string.Empty,
            };
            args.AddRange(expiredBackups);
            RunPrivileged(args);
        }
    }

    public void RunRollback(string targetPath, string backupPath, string stashPath)
    {
        ValidateChild(OptRoot, targetPath);
        ValidateChild(OptRoot, backupPath);
        ValidateChild(OptRoot, stashPath);

        if (IsOptWritable())
        {
            if (!Directory.Exists(backupPath))
            {
                throw new PrivilegedError($"Backup does not exist: {backupPath}");
            }

            if (UnixFs.PathExistsOrSymlink(targetPath))
            {
                UnixFs.MovePath(targetPath, stashPath);
            }

            UnixFs.MovePath(backupPath, targetPath);
        }
        else
        {
            RunPrivileged(["rollback", OptRoot, targetPath, backupPath, stashPath]);
        }
    }

    public void RunRemovePaths(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            return;
        }

        foreach (var p in paths)
        {
            ValidateChild(OptRoot, p);
        }

        if (IsOptWritable())
        {
            foreach (var p in paths)
            {
                if (UnixFs.PathExistsOrSymlink(p))
                {
                    UnixFs.DeleteRecursively(p);
                }
            }
        }
        else
        {
            var args = new List<string> { "remove-paths", OptRoot };
            args.AddRange(paths);
            RunPrivileged(args);
        }
    }

    public void RunSyncSymlinks(
        IReadOnlyList<(string LinkPath, string TargetPath)> additions,
        IReadOnlyList<string> removals)
    {
        if (additions.Count == 0 && removals.Count == 0)
        {
            return;
        }

        foreach (var (linkPath, targetPath) in additions)
        {
            ValidateChild(BinDir, linkPath);
            ValidateChild(OptRoot, targetPath);
        }

        foreach (var p in removals)
        {
            ValidateChild(BinDir, p);
        }

        if (IsBinWritable())
        {
            Directory.CreateDirectory(BinDir);
            foreach (var (linkPath, targetPath) in additions)
            {
                if (UnixFs.PathExistsOrSymlink(linkPath) && !UnixFs.IsSymlink(linkPath))
                {
                    throw new PrivilegedError($"Refusing to overwrite existing non-symlink file: {linkPath}");
                }

                if (UnixFs.IsSymlink(linkPath))
                {
                    File.Delete(linkPath);
                }

                File.CreateSymbolicLink(linkPath, targetPath);
            }

            foreach (var remPath in removals)
            {
                if (UnixFs.IsSymlink(remPath))
                {
                    File.Delete(remPath);
                }
            }
        }
        else
        {
            var args = new List<string>
            {
                "sync-symlinks",
                OptRoot,
                BinDir,
                additions.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
            foreach (var (linkPath, targetPath) in additions)
            {
                args.Add(linkPath);
                args.Add(targetPath);
            }

            args.AddRange(removals);
            RunPrivileged(args);
        }
    }

    public void RunReplaceAppImage(string sourceFile, string targetFile, int mode = 0x1ED /* 0o755 */)
    {
        if (!UnixFs.IsRegularNonSymlinkFile(sourceFile))
        {
            throw new PrivilegedError($"Source file does not exist: {sourceFile}");
        }

        if (!UnixFs.IsRegularNonSymlinkFile(targetFile))
        {
            throw new PrivilegedError($"Target AppImage does not exist: {targetFile}");
        }

        var targetDir = Path.GetDirectoryName(targetFile) ?? "/";
        if (IsDirWritable(targetDir))
        {
            var staged = Path.Combine(targetDir, $".{Path.GetFileName(targetFile)}.updating.{Environment.ProcessId}");
            try
            {
                if (Path.GetDirectoryName(sourceFile) == targetDir)
                {
                    File.Move(sourceFile, staged, overwrite: true);
                }
                else
                {
                    File.Copy(sourceFile, staged, overwrite: true);
                    try
                    {
                        File.Delete(sourceFile);
                    }
                    catch
                    {
                    }
                }

                UnixFs.SetFileMode(staged, (UnixFileMode)mode);
                File.Move(staged, targetFile, overwrite: true);
            }
            finally
            {
                if (File.Exists(staged))
                {
                    File.Delete(staged);
                }
            }
        }
        else
        {
            RunPrivileged(["replace-appimage", sourceFile, targetFile, Convert.ToString(mode, 8)]);
        }
    }

    public void RunInstallCliWrapper(RuntimeKind runtime, string? execTarget)
    {
        var targetPath = Path.Combine(BinDir, CliCommandManager.CommandName);
        ValidateChild(BinDir, targetPath);

        if (runtime != RuntimeKind.Flatpak)
        {
            if (string.IsNullOrWhiteSpace(execTarget) || !execTarget.StartsWith('/') || execTarget.Contains('\n') || execTarget.Contains('\r'))
            {
                throw new PrivilegedError("Executable target must be a valid absolute path.");
            }
        }

        if (IsBinWritable())
        {
            CliCommandManager.WriteWrapperFile(targetPath, runtime, execTarget);
        }
        else
        {
            var kindArg = runtime switch
            {
                RuntimeKind.Flatpak => "flatpak",
                RuntimeKind.AppImage => "appimage",
                _ => "native",
            };
            RunPrivileged(["install-cli-wrapper", BinDir, CliCommandManager.CommandName, kindArg, execTarget ?? string.Empty]);
        }
    }

    public void RunRemoveCliWrapper()
    {
        var targetPath = Path.Combine(BinDir, CliCommandManager.CommandName);
        ValidateChild(BinDir, targetPath);

        if (IsBinWritable())
        {
            CliCommandManager.RemoveManagedWrapperFile(targetPath);
        }
        else
        {
            RunPrivileged(["remove-cli-wrapper", BinDir, CliCommandManager.CommandName]);
        }
    }

    private static bool IsHostRegularFile(
        string hostPath,
        bool sandboxed,
        string hostRootPrefix = FlatpakHostRootPrefix) =>
        UnixFs.SafeFileExists(hostPath) || (sandboxed && UnixFs.SafeFileExists($"{hostRootPrefix.TrimEnd('/')}{hostPath}"));

    private static bool IsDirWritable(string path)
    {
        if (Directory.Exists(path))
        {
            return UnixFs.IsWritable(path);
        }

        var parent = Path.GetDirectoryName(path);
        return parent is not null && parent != path && Directory.Exists(parent) && UnixFs.IsWritable(parent);
    }

    private static void ValidateChild(string root, string path)
    {
        var expandedRoot = Path.GetFullPath(root);
        var expandedPath = Path.GetFullPath(path);
        var prefix = expandedRoot.EndsWith('/') ? expandedRoot : expandedRoot + "/";
        if (!expandedPath.StartsWith(prefix, StringComparison.Ordinal) || expandedPath == expandedRoot)
        {
            throw new PrivilegedError($"Refusing operation outside {expandedRoot}: {path}");
        }
    }

    private void DirectInstall(
        string archivePath,
        string targetPath,
        string stagingPath,
        string? backupPath,
        string? singleRootDir,
        IReadOnlyList<string> expiredBackups)
    {
        Directory.CreateDirectory(OptRoot);
        if (UnixFs.PathExistsOrSymlink(stagingPath))
        {
            UnixFs.DeleteRecursively(stagingPath);
        }

        Directory.CreateDirectory(stagingPath);
        try
        {
            ExtractArchiveDirectly(archivePath, stagingPath);

            var extracted = stagingPath;
            if (!string.IsNullOrEmpty(singleRootDir) && !singleRootDir.Contains('/') && singleRootDir != "..")
            {
                var candidate = Path.Combine(stagingPath, singleRootDir);
                if (Directory.Exists(candidate))
                {
                    extracted = candidate;
                }
            }

            var chmod = UnixFs.FindExecutable("chmod") ?? "/usr/bin/chmod";
            SubprocessOutput.Run([chmod, "-R", "a+rX", extracted], CLocaleEnv);

            if (UnixFs.PathExistsOrSymlink(targetPath))
            {
                if (string.IsNullOrEmpty(backupPath))
                {
                    throw new PrivilegedError("Target already exists without backup path.");
                }

                UnixFs.MovePath(targetPath, backupPath);
            }

            UnixFs.MovePath(extracted, targetPath);
        }
        finally
        {
            if (UnixFs.PathExistsOrSymlink(stagingPath))
            {
                UnixFs.DeleteRecursively(stagingPath);
            }
        }

        foreach (var expired in expiredBackups)
        {
            if (Path.GetFileName(expired).Contains(".bak.", StringComparison.Ordinal) && Directory.Exists(expired))
            {
                UnixFs.DeleteRecursively(expired);
            }
        }
    }

    private void DirectInstallDirectory(
        string sourceDir,
        string targetPath,
        string stagingPath,
        string? backupPath,
        IReadOnlyList<string> expiredBackups)
    {
        Directory.CreateDirectory(OptRoot);
        if (UnixFs.PathExistsOrSymlink(stagingPath))
        {
            UnixFs.DeleteRecursively(stagingPath);
        }

        Directory.CreateDirectory(stagingPath);
        try
        {
            var cp = UnixFs.FindExecutable("cp") ?? "/bin/cp";
            var res = SubprocessOutput.Run([cp, "-a", $"{sourceDir}/.", $"{stagingPath}/"], CLocaleEnv);
            if (!res.Success)
            {
                var detail = res.Stderr.Trim();
                throw new PrivilegedError(string.IsNullOrEmpty(detail) ? "Failed to copy built directory." : detail);
            }

            var chmod = UnixFs.FindExecutable("chmod") ?? "/usr/bin/chmod";
            SubprocessOutput.Run([chmod, "-R", "a+rX", stagingPath], CLocaleEnv);

            if (UnixFs.PathExistsOrSymlink(targetPath))
            {
                if (string.IsNullOrEmpty(backupPath))
                {
                    throw new PrivilegedError("Target already exists without backup path.");
                }

                UnixFs.MovePath(targetPath, backupPath);
            }

            UnixFs.MovePath(stagingPath, targetPath);
        }
        finally
        {
            if (UnixFs.PathExistsOrSymlink(stagingPath))
            {
                UnixFs.DeleteRecursively(stagingPath);
            }
        }

        foreach (var expired in expiredBackups)
        {
            if (Path.GetFileName(expired).Contains(".bak.", StringComparison.Ordinal) && Directory.Exists(expired))
            {
                UnixFs.DeleteRecursively(expired);
            }
        }
    }

    private static void ExtractArchiveDirectly(string archivePath, string stagingPath)
    {
        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            // Prefer bsdtar / python3 over unzip: GNOME Flatpak runtimes ship bsdunzip
            // as /usr/bin/unzip, which silently drops valid in-archive relative "../" symlinks.
            if (UnixFs.FindExecutable("bsdtar") is { } bsdtar)
            {
                var res = SubprocessOutput.Run([bsdtar, "--no-same-owner", "-xf", archivePath, "-C", stagingPath], CLocaleEnv);
                if (!res.Success)
                {
                    var detail = res.Stderr.Trim();
                    throw new PrivilegedError(string.IsNullOrEmpty(detail) ? "Zip extraction failed." : detail);
                }

                return;
            }

            if (UnixFs.FindExecutable("python3") is { } python3)
            {
                var res = SubprocessOutput.Run([python3, "-c", ZipExtractPython, archivePath, stagingPath], CLocaleEnv);
                if (!res.Success)
                {
                    var detail = res.Stderr.Trim();
                    throw new PrivilegedError(string.IsNullOrEmpty(detail) ? "Zip extraction failed." : detail);
                }

                return;
            }

            if (UnixFs.FindExecutable("unzip") is { } unzip)
            {
                var res = SubprocessOutput.Run([unzip, "-q", "-o", archivePath, "-d", stagingPath], CLocaleEnv);
                if (!res.Success)
                {
                    var detail = res.Stderr.Trim();
                    throw new PrivilegedError(string.IsNullOrEmpty(detail) ? "Zip extraction failed." : detail);
                }

                return;
            }

            ZipFile.ExtractToDirectory(archivePath, stagingPath, overwriteFiles: true);
            return;
        }

        var tar = UnixFs.FindExecutable("tar") ?? "/usr/bin/tar";
        var result = SubprocessOutput.Run(
            [tar, "--auto-compress", "--no-same-owner", "-xf", archivePath, "-C", stagingPath],
            CLocaleEnv);
        if (!result.Success)
        {
            var detail = result.Stderr.Trim();
            throw new PrivilegedError(string.IsNullOrEmpty(detail) ? "Archive extraction failed." : detail);
        }
    }

    private void RunPrivileged(IReadOnlyList<string> helperArgs)
    {
        var sandboxed = IsSandboxed();
        var pkexec = PkexecPath(sandboxed);
        if (pkexec is null || (sandboxed && UnixFs.FindExecutable("flatpak-spawn") is null))
        {
            throw new PrivilegedError($"Polkit (pkexec) is required to modify {OptRoot}.");
        }

        var command = new List<string>();
        if (sandboxed)
        {
            command.AddRange(["flatpak-spawn", "--host", "--watch-bus", "--env=LC_ALL=C", "--env=LANG=C"]);
        }

        command.AddRange([pkexec, "--disable-internal-agent", "/bin/sh", "-s", "--"]);
        command.AddRange(helperArgs);

        var result = SubprocessOutput.Run(command, CLocaleEnv, stdinData: HelperScript);
        if (result.Success)
        {
            return;
        }

        if (result.ExitStatus is 126 or 127)
        {
            throw new PrivilegedError("Authorization was cancelled.", cancelled: true);
        }

        var detail = result.Stderr.Trim();
        if (string.IsNullOrEmpty(detail))
        {
            detail = result.Stdout.Trim();
        }

        throw new PrivilegedError(string.IsNullOrEmpty(detail) ? $"Privileged operation failed (exit {result.ExitStatus})." : detail);
    }
}
