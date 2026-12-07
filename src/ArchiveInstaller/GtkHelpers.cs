using System.Runtime.InteropServices;

namespace ArchiveInstaller;

internal static partial class GtkHelpers
{
    private const string GtkLib = "libgtk-4.so.1";
    private const string GLibLib = "libglib-2.0.so.0";
    private const string GioLib = "libgio-2.0.so.0";

    public const string AppCss = """
        .drop-zone {
          border: 2px dashed alpha(@borders, 0.9);
          border-radius: 16px;
          background-color: alpha(@card_bg_color, 0.55);
          padding: 32px 28px;
          transition: background-color 150ms ease, border-color 150ms ease;
        }
        .drop-zone:hover,
        .drop-zone.drop-active {
          border-color: @accent_bg_color;
          background-color: alpha(@accent_bg_color, 0.12);
        }
        .icon-drop-zone {
          border: 2px dashed alpha(@borders, 0.8);
          border-radius: 12px;
          padding: 8px;
          background-color: alpha(@card_bg_color, 0.45);
        }
        .icon-drop-zone.drop-active {
          border-color: @accent_bg_color;
          background-color: alpha(@accent_bg_color, 0.16);
        }
        .icon-tile {
          padding: 6px;
          border-radius: 10px;
          border: 2px solid transparent;
        }
        .icon-tile:checked {
          border-color: @accent_bg_color;
          background-color: alpha(@accent_bg_color, 0.14);
        }
        .status-pill {
          padding: 2px 10px;
          border-radius: 999px;
          font-size: 0.85em;
          font-weight: 600;
        }
        .status-pill.ok {
          background-color: alpha(@success_bg_color, 0.18);
          color: @success_color;
        }
        .status-pill.manual {
          background-color: alpha(@accent_bg_color, 0.16);
          color: @accent_color;
        }
        .status-pill.warn {
          background-color: alpha(@warning_bg_color, 0.22);
          color: @warning_color;
        }
        .status-pill.missing {
          background-color: alpha(@error_bg_color, 0.18);
          color: @error_color;
        }
        .build-log-view {
          padding: 12px;
          border-radius: 10px;
          background-color: alpha(@card_bg_color, 0.75);
          border: 1px solid alpha(@borders, 0.7);
          font-size: 0.9em;
        }
        .build-hints-card {
          padding: 12px 14px;
          border-radius: 10px;
          background-color: alpha(@warning_bg_color, 0.16);
          border: 1px solid alpha(@warning_color, 0.35);
        }
        .build-error-card {
          padding: 12px 14px;
          border-radius: 10px;
          background-color: alpha(@error_bg_color, 0.16);
          border: 1px solid alpha(@error_color, 0.4);
        }
        """;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeGSList
    {
        public nint Data;
        public nint Next;
    }

    [LibraryImport(GtkLib, EntryPoint = "gtk_drop_target_set_gtypes")]
    private static unsafe partial void NativeDropTargetSetGTypes(nint target, nuint* types, nuint nTypes);

    [LibraryImport(GtkLib, EntryPoint = "gdk_file_list_get_files")]
    private static partial nint NativeFileListGetFiles(nint fileList);

    [LibraryImport(GLibLib, EntryPoint = "g_slist_free")]
    private static partial void NativeGSListFree(nint list);

    [LibraryImport(GLibLib, EntryPoint = "g_free")]
    private static partial void NativeGFree(nint ptr);

    [LibraryImport(GioLib, EntryPoint = "g_file_get_type")]
    private static partial nuint NativeGFileGetType();

    [LibraryImport(GioLib, EntryPoint = "g_file_get_path")]
    private static partial nint NativeGFileGetPath(nint gfile);

    public static void RunOnMainThread(Action action)
    {
        GLib.Functions.IdleAdd(GLib.Constants.PRIORITY_DEFAULT_IDLE, () =>
        {
            action();
            return false;
        });
    }

    public static void InstallAppCss()
    {
        var display = Gdk.Display.GetDefault();
        if (display is null)
        {
            return;
        }

        var provider = Gtk.CssProvider.New();
        provider.LoadFromString(AppCss);
        Gtk.StyleContext.AddProviderForDisplay(display, provider, Gtk.Constants.STYLE_PROVIDER_PRIORITY_APPLICATION);
    }

    public static void ClearBox(Gtk.Box box)
    {
        while (box.GetFirstChild() is { } child)
        {
            box.Remove(child);
        }
    }

    public static unsafe Gtk.DropTarget CreateFileDropTarget(
        Gtk.Widget highlightWidget,
        Action<string> onFileDropped)
    {
        var fileListType = Gdk.FileList.GetGType();
        var gFileType = new GObject.Type(NativeGFileGetType());

        var dropTarget = Gtk.DropTarget.New(fileListType, Gdk.DragAction.Copy);
        var types = stackalloc nuint[2];
        types[0] = fileListType.Value;
        types[1] = gFileType.Value;
        NativeDropTargetSetGTypes(dropTarget.Handle.DangerousGetHandle(), types, 2);

        dropTarget.OnEnter += (_, _) =>
        {
            highlightWidget.AddCssClass("drop-active");
            return Gdk.DragAction.Copy;
        };
        dropTarget.OnLeave += (_, _) => highlightWidget.RemoveCssClass("drop-active");
        dropTarget.OnDrop += (_, args) =>
        {
            highlightWidget.RemoveCssClass("drop-active");
            var path = ExtractDroppedFilePath(args.Value);
            if (path is not null)
            {
                onFileDropped(path);
                return true;
            }

            return false;
        };

        return dropTarget;
    }

    public static unsafe string? ExtractDroppedFilePath(GObject.Value value)
    {
        try
        {
            var boxed = value.GetBoxed();
            if (boxed != 0)
            {
                var slist = NativeFileListGetFiles(boxed);
                if (slist != 0)
                {
                    try
                    {
                        var curr = slist;
                        while (curr != 0)
                        {
                            var node = *(NativeGSList*)curr;
                            if (node.Data != 0)
                            {
                                var path = ReadGFilePath(node.Data);
                                if (path is not null)
                                {
                                    return path;
                                }
                            }

                            curr = node.Next;
                        }
                    }
                    finally
                    {
                        NativeGSListFree(slist);
                    }
                }
            }
        }
        catch
        {
        }

        try
        {
            var obj = value.GetObject();
            if (obj is Gio.File file)
            {
                return file.GetPath();
            }

            if (obj is not null)
            {
                return ReadGFilePath(obj.Handle.DangerousGetHandle());
            }
        }
        catch
        {
        }

        return null;
    }

    private static string? ReadGFilePath(nint gfilePtr)
    {
        var pathPtr = NativeGFileGetPath(gfilePtr);
        if (pathPtr == 0)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUTF8(pathPtr);
        }
        finally
        {
            NativeGFree(pathPtr);
        }
    }
}
