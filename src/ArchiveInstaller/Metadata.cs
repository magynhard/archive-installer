using System.Reflection;
using ArchiveInstaller.Core;

namespace ArchiveInstaller;

public static class Metadata
{
    public const string AppId = VersionInfo.AppId;
    public const string AppName = VersionInfo.AppName;
    public const string Author = VersionInfo.Author;
    public const string AuthorEmail = VersionInfo.AuthorEmail;
    public const string Website = VersionInfo.Website;
    public const string IssueUrl = VersionInfo.IssueUrl;
    public static string Version => VersionInfo.Version;

    private static Gio.Resource? _resource;
    private static bool _registered;

    public static void RegisterResources()
    {
        if (_registered)
        {
            return;
        }

        Adw.Module.Initialize();

        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("archive-installer.gresource")
            ?? throw new InvalidOperationException("Embedded resource 'archive-installer.gresource' not found.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        var bytes = GLib.Bytes.New(ms.ToArray());
        _resource = Gio.Resource.NewFromData(bytes);
        _resource.Register();
        _registered = true;
    }
}
