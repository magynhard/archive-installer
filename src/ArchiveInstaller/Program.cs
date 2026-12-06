using ArchiveInstaller.Core;

namespace ArchiveInstaller;

public static class Program
{
    public static int Main(string[] args)
    {
        if (Cli.RunIfCli(args) is { } exitCode)
        {
            return exitCode;
        }

        var app = new ArchiveInstallerApp();
        return app.Run(args);
    }
}
