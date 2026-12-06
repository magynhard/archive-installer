using ArchiveInstaller.Core.Platform;
using ArchiveInstaller.Core.Subprocess;

namespace ArchiveInstaller.Tests;

internal static class TestHelpers
{
    public static void WithTempDir(Action<string> action)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"archive-installer-test-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            action(dir);
        }
        finally
        {
            UnixFs.DeleteRecursively(dir);
        }
    }

    public static void Chmod(string path, int mode) => UnixFs.SetFileMode(path, (UnixFileMode)mode);

    public static string CreateTarArchive(string archivePath, string stagingRoot, string compression = "gz", string entryArg = ".")
    {
        var tar = UnixFs.FindExecutable("tar") ?? "/usr/bin/tar";
        string[] args = compression switch
        {
            "gz" => ["-czf", archivePath, "-C", stagingRoot, entryArg],
            "xz" => ["-cJf", archivePath, "-C", stagingRoot, entryArg],
            "bz2" => ["-cjf", archivePath, "-C", stagingRoot, entryArg],
            "zst" => ["--zstd", "-cf", archivePath, "-C", stagingRoot, entryArg],
            "tar" => ["-cf", archivePath, "-C", stagingRoot, entryArg],
            _ => ["-czf", archivePath, "-C", stagingRoot, entryArg],
        };

        var res = SubprocessOutput.Run([tar, .. args]);
        if (!res.Success)
        {
            throw new InvalidOperationException($"tar creation failed: {res.Stderr}");
        }

        return archivePath;
    }

    public static string CreateZipArchive(string archivePath, string stagingRoot)
    {
        var python3 = UnixFs.FindExecutable("python3") ?? "/usr/bin/python3";
        const string script = """
            import os, stat, sys, zipfile
            out_zip, root = sys.argv[1], sys.argv[2]
            with zipfile.ZipFile(out_zip, "w", compression=zipfile.ZIP_DEFLATED) as zf:
              for dirpath, dirnames, filenames in os.walk(root):
                rel_dir = os.path.relpath(dirpath, root)
                if rel_dir != ".":
                  zi = zipfile.ZipInfo(rel_dir.rstrip("/") + "/")
                  zi.external_attr = (os.lstat(dirpath).st_mode & 0xFFFF) << 16
                  zf.writestr(zi, b"")
                for name in sorted(filenames):
                  full = os.path.join(dirpath, name)
                  rel = os.path.relpath(full, root)
                  st = os.lstat(full)
                  zi = zipfile.ZipInfo(rel)
                  zi.external_attr = (st.st_mode & 0xFFFF) << 16
                  if stat.S_ISLNK(st.st_mode):
                    zf.writestr(zi, os.readlink(full).encode("utf-8"))
                  else:
                    with open(full, "rb") as f:
                      zf.writestr(zi, f.read())
            """;

        var res = SubprocessOutput.Run([python3, "-c", script, archivePath, stagingRoot]);
        if (!res.Success)
        {
            throw new InvalidOperationException($"zip creation failed: {res.Stderr}");
        }

        return archivePath;
    }
}
