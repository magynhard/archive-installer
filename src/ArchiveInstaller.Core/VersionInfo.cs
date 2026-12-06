using System.Reflection;

namespace ArchiveInstaller.Core;

public static class VersionInfo
{
    public const string AppId = "de.magynhard.ArchiveInstaller";
    public const string AppName = "Archive Installer";
    public const string Author = "Matthäus J. N. Beyrle";
    public const string AuthorEmail = "archive-installer.github.com@mail.magynhard.de";
    public const string Website = "https://github.com/magynhard/archive-installer";
    public const string IssueUrl = "https://github.com/magynhard/archive-installer/issues";

    public static string Version { get; } = ResolveVersion();

    private static string ResolveVersion()
    {
        var attr = typeof(VersionInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(attr))
        {
            var plusIndex = attr.IndexOf('+');
            return plusIndex >= 0 ? attr[..plusIndex] : attr;
        }

        var v = typeof(VersionInfo).Assembly.GetName().Version;
        return v is null ? "0.5.0" : $"{v.Major}.{v.Minor}.{v.Build}";
    }
}
