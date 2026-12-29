using ArchiveInstaller.Core.I18n;

namespace ArchiveInstaller;

public sealed class ArchiveInstallerApp
{
    public Adw.Application Application { get; }
    public MainWindow? ActiveMainWindow { get; private set; }
    public Func<Adw.Application, MainWindow>? WindowFactory { get; set; }

    public ArchiveInstallerApp(Func<Adw.Application, MainWindow>? windowFactory = null)
    {
        WindowFactory = windowFactory;
        I18n.Setup();
        Metadata.RegisterResources();

        Application = Adw.Application.New(
            Metadata.AppId,
            Gio.ApplicationFlags.HandlesOpen | Gio.ApplicationFlags.NonUnique);

        Application.OnActivate += (_, _) => EnsureWindow().Present();
        Application.OnOpen += (_, args) =>
        {
            var win = EnsureWindow();
            win.Present();
            var first = args.Files.FirstOrDefault();
            var path = first?.GetPath();
            if (!string.IsNullOrEmpty(path))
            {
                win.OpenArchive(path);
            }
        };
    }

    public int Run(string[] args)
    {
        var programName = Environment.GetCommandLineArgs().FirstOrDefault();
        if (string.IsNullOrEmpty(programName))
        {
            programName = "archive-installer";
        }

        var argv = new string[args.Length + 1];
        argv[0] = programName;
        Array.Copy(args, 0, argv, 1, args.Length);
        return Application.RunWithSynchronizationContext(argv);
    }

    private MainWindow EnsureWindow()
    {
        I18n.BindToolkitDomains();
        var display = Gdk.Display.GetDefault();
        if (display is not null)
        {
            Gtk.IconTheme.GetForDisplay(display).AddResourcePath("/de/magynhard/ArchiveInstaller/icons");
        }

        Gtk.Window.SetDefaultIconName(Metadata.AppId);

        if (ActiveMainWindow is not null && !ActiveMainWindow.IsClosed)
        {
            return ActiveMainWindow;
        }

        ActiveMainWindow = WindowFactory is not null
            ? WindowFactory(Application)
            : new MainWindow(Application);
        return ActiveMainWindow;
    }
}
