using ArchiveInstaller.Core.Platform;
using ArchiveInstaller.Core.Subprocess;

namespace ArchiveInstaller.Core;

internal static class DebianPackage
{
    public static string ReadPayload(string package, string? outputTar = null, string? acceptedProfile = null, CancellationToken token = default)
    {
        var python = UnixFs.FindExecutable("python3")
            ?? throw new ArchiveError("Debian package import requires Python 3.");
        using var script = typeof(DebianPackage).Assembly.GetManifestResourceStream("DebianPayload.py")!;
        using var reader = new StreamReader(script);
        var args = new List<string> { python, "-I", "-c", reader.ReadToEnd(), package };
        if (outputTar is not null)
        {
            args.Add(outputTar);
            args.Add(acceptedProfile ?? string.Empty);
        }

        var result = SubprocessOutput.Run(args, cancellationToken: token);
        return result.Success ? result.Stdout : throw new ArchiveError(result.Stderr.Trim());
    }
}
