using System.Diagnostics;
using System.Text;
using ArchiveInstaller.Core.Platform;

namespace ArchiveInstaller.Core;

public sealed record LaunchCommand(
    IReadOnlyList<string> Argv,
    string WorkingDir,
    bool Terminal = false);

public static class AppLauncher
{
    public static readonly HashSet<string> FieldCodes = new(StringComparer.Ordinal)
    {
        "%f", "%F", "%u", "%U", "%d", "%D", "%n", "%N", "%i", "%c", "%k", "%v", "%m",
    };

    private static readonly (string Bin, string Flag)[] TerminalEmulators =
    [
        ("x-terminal-emulator", "-e"),
        ("kgx", "--"),
        ("ptyxis", "--"),
        ("gnome-terminal", "--"),
        ("konsole", "-e"),
        ("xfce4-terminal", "-e"),
        ("alacritty", "-e"),
        ("kitty", "--"),
        ("xterm", "-e"),
    ];

    public static LaunchCommand? ResolveLaunchCommand(
        InstalledAppRecord rec,
        DesktopEntryManager desktopManager,
        SymlinkManager symlinkManager)
    {
        var existingDesktop = desktopManager.ExistingDesktopFile(rec.FolderName, rec.DesktopFilePath);
        if (existingDesktop is not null && desktopManager.ParseDesktopFile(existingDesktop) is { } parsed)
        {
            var argv = ParseExecArgv(parsed.ExecLine);
            if (argv.Count > 0)
            {
                var workDir = !string.IsNullOrWhiteSpace(parsed.WorkDir) && UnixFs.SafeDirectoryExists(parsed.WorkDir.Trim())
                    ? parsed.WorkDir.Trim()
                    : rec.TargetPath;

                var first = argv[0];
                if (first.StartsWith("./", StringComparison.Ordinal) || (!first.StartsWith('/') && first.Contains('/')))
                {
                    var candidate = Path.GetFullPath(first, workDir);
                    if (UnixFs.SafeFileExists(candidate))
                    {
                        argv[0] = candidate;
                    }
                }

                return new LaunchCommand(argv, workDir, parsed.Terminal);
            }
        }

        var execs = symlinkManager.DiscoverExecutables(rec.TargetPath);
        if (execs.Count == 0)
        {
            return null;
        }

        var folderLower = rec.FolderName.ToLowerInvariant();
        var normLower = rec.NormalizedName.ToLowerInvariant();

        var preferred = execs.FirstOrDefault(e =>
        {
            var lower = e.Name.ToLowerInvariant();
            var baseNoExt = Path.GetFileNameWithoutExtension(lower);
            return lower == folderLower || baseNoExt == folderLower || lower == normLower || baseNoExt == normLower;
        }) ?? execs.FirstOrDefault(e =>
        {
            var lower = e.Name.ToLowerInvariant();
            return lower.StartsWith(folderLower, StringComparison.Ordinal) || lower.StartsWith(normLower, StringComparison.Ordinal);
        }) ?? execs[0];

        return new LaunchCommand([preferred.FullPath], rec.TargetPath, Terminal: false);
    }

    public static List<string> ParseExecArgv(string execLine)
    {
        var tokens = new List<string>();
        var buf = new StringBuilder();
        var inToken = false;
        char? quote = null;
        var i = 0;

        while (i < execLine.Length)
        {
            var ch = execLine[i];
            if (quote is { } q)
            {
                if (ch == '\\' && q == '"' && i + 1 < execLine.Length)
                {
                    buf.Append(execLine[i + 1]);
                    i += 2;
                    continue;
                }

                if (ch == q)
                {
                    quote = null;
                }
                else
                {
                    buf.Append(ch);
                }
            }
            else
            {
                if (ch is '"' or '\'')
                {
                    quote = ch;
                    inToken = true;
                }
                else if (ch == '\\' && i + 1 < execLine.Length)
                {
                    buf.Append(execLine[i + 1]);
                    inToken = true;
                    i += 2;
                    continue;
                }
                else if (char.IsWhiteSpace(ch))
                {
                    if (inToken)
                    {
                        tokens.Add(buf.ToString());
                        buf.Clear();
                        inToken = false;
                    }
                }
                else
                {
                    buf.Append(ch);
                    inToken = true;
                }
            }

            i++;
        }

        if (inToken)
        {
            tokens.Add(buf.ToString());
        }

        var cleaned = new List<string>();
        foreach (var tok in tokens)
        {
            if (FieldCodes.Contains(tok))
            {
                continue;
            }

            cleaned.Add(tok.Replace("%%", "%", StringComparison.Ordinal));
        }

        return cleaned;
    }

    public static void Launch(
        InstalledAppRecord rec,
        DesktopEntryManager desktopManager,
        SymlinkManager symlinkManager)
    {
        var cmd = ResolveLaunchCommand(rec, desktopManager, symlinkManager)
            ?? throw new ArchiveError($"No executable or launcher found for {rec.DisplayName}.");

        var argv = cmd.Argv.ToList();
        if (cmd.Terminal && FindTerminalCommand(argv) is { } term)
        {
            argv = term;
        }

        var hostSpawn = PrivilegedRunner.IsHostSpawnAvailable();
        var finalArgv = new List<string>();
        if (hostSpawn)
        {
            finalArgv.Add("flatpak-spawn");
            finalArgv.Add("--host");
            if (!string.IsNullOrEmpty(cmd.WorkingDir))
            {
                finalArgv.Add($"--directory={cmd.WorkingDir}");
            }

            finalArgv.AddRange(argv);
        }
        else
        {
            finalArgv.AddRange(argv);
        }

        var psi = new ProcessStartInfo
        {
            FileName = finalArgv[0],
            UseShellExecute = false,
            CreateNoWindow = false,
        };

        for (var i = 1; i < finalArgv.Count; i++)
        {
            psi.ArgumentList.Add(finalArgv[i]);
        }

        if (!hostSpawn && UnixFs.SafeDirectoryExists(cmd.WorkingDir))
        {
            psi.WorkingDirectory = cmd.WorkingDir;
        }

        // Clear AppImage-private environment overrides so launched host apps use system libraries.
        var appdir = Environment.GetEnvironmentVariable("APPDIR");
        if (!string.IsNullOrEmpty(appdir))
        {
            foreach (var varName in new[] { "APPDIR", "APPIMAGE", "GTK_PATH", "GSETTINGS_SCHEMA_DIR", "GDK_PIXBUF_MODULE_FILE", "QT_PLUGIN_PATH" })
            {
                psi.Environment.Remove(varName);
            }

            if (psi.Environment.TryGetValue("LD_LIBRARY_PATH", out var ld) &&
                ld is not null &&
                ld.Contains(appdir, StringComparison.Ordinal))
            {
                psi.Environment.Remove("LD_LIBRARY_PATH");
            }
        }

        Process.Start(psi);
    }

    private static List<string>? FindTerminalCommand(IReadOnlyList<string> argv)
    {
        foreach (var (bin, flag) in TerminalEmulators)
        {
            if (UnixFs.FindExecutable(bin) is { } path)
            {
                var list = new List<string> { path, flag };
                list.AddRange(argv);
                return list;
            }
        }

        return null;
    }
}
