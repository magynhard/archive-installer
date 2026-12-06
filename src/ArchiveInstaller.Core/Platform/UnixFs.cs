using System.Runtime.InteropServices;

namespace ArchiveInstaller.Core.Platform;

public static partial class UnixFs
{
    private const int FOk = 0;
    private const int ROk = 4;
    private const int WOk = 2;
    private const int XOk = 1;

    [LibraryImport("libc", EntryPoint = "realpath", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint NativeRealPath(string path, nint resolvedPath);

    [LibraryImport("libc", EntryPoint = "free")]
    private static partial void NativeFree(nint ptr);

    [LibraryImport("libc", EntryPoint = "access", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int NativeAccess(string path, int mode);

    public static string HomeDir =>
        Environment.GetEnvironmentVariable("HOME") is { Length: > 0 } envHome
            ? envHome
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static string TempDir => Path.GetTempPath().TrimEnd('/');

    public static string? ResolveRealPath(string path)
    {
        var ptr = NativeRealPath(path, 0);
        if (ptr == 0)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUTF8(ptr);
        }
        finally
        {
            NativeFree(ptr);
        }
    }

    public static string CanonicalDir(string path)
    {
        var real = ResolveRealPath(path);
        var resolved = real ?? Path.GetFullPath(path);
        return resolved.Length > 1 ? resolved.TrimEnd('/') : resolved;
    }

    public static bool IsReadable(string path) => NativeAccess(path, ROk) == 0;

    public static bool IsWritable(string path) => NativeAccess(path, WOk) == 0;

    public static bool IsExecutable(string path) => NativeAccess(path, XOk) == 0;

    public static bool IsSymlink(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            try
            {
                var info = new FileInfo(path);
                return info.LinkTarget is not null;
            }
            catch
            {
                return false;
            }
        }
    }

    public static bool PathExistsOrSymlink(string path) =>
        File.Exists(path) || Directory.Exists(path) || IsSymlink(path);

    public static bool SafeFileExists(string path)
    {
        try
        {
            return NativeAccess(path, FOk) == 0 && File.Exists(path) && !Directory.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    public static bool SafeDirectoryExists(string path)
    {
        try
        {
            return Directory.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsRegularNonSymlinkFile(string path)
    {
        try
        {
            return File.Exists(path) && !IsSymlink(path);
        }
        catch
        {
            return false;
        }
    }

    public static string? FindExecutable(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        if (name.Contains('/'))
        {
            return SafeFileExists(name) && IsExecutable(name) ? name : null;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
        {
            return null;
        }

        foreach (var dir in pathEnv.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, name);
            if (SafeFileExists(candidate) && IsExecutable(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    public static void DeleteRecursively(string path)
    {
        if (!PathExistsOrSymlink(path))
        {
            return;
        }

        if (IsSymlink(path))
        {
            File.Delete(path);
            return;
        }

        if (File.Exists(path))
        {
            File.Delete(path);
            return;
        }

        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    public static void MovePath(string source, string destination)
    {
        if (IsSymlink(source) || File.Exists(source))
        {
            File.Move(source, destination, overwrite: true);
        }
        else if (Directory.Exists(source))
        {
            Directory.Move(source, destination);
        }
        else
        {
            throw new IOException($"Source path does not exist: {source}");
        }
    }

    public static string FormatRfc3339(DateTimeOffset timestamp) =>
        timestamp.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    public static bool TryParseRfc3339(string? text, out DateTimeOffset result) =>
        DateTimeOffset.TryParse(
            text,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
            out result);

    public static void SetFileMode(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
        {
            File.SetUnixFileMode(path, mode);
        }
    }

    public static UnixFileMode? TryGetFileMode(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
        {
            try
            {
                return File.GetUnixFileMode(path);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }
}
