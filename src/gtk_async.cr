require "gtk4"

module ArchiveInstaller
  # GC-safe wrappers for GTK4 GAsyncReadyCallback APIs.
  #
  # Upstream `gi-crystal`'s `AsyncPatternArgPlan` boxes the Crystal callback
  # without registering it in `GICrystal::ClosureDataManager`, allowing the GC
  # to collect the closure while an async native file dialog or launcher is
  # open. Registering the box before the C call and deregistering it inside the
  # completion callback keeps both the dialog/launcher and the closure rooted.
  module GtkAsync
    extend self

    def select_folder(
      dialog : Gtk::FileDialog,
      parent : Gtk::Window?,
      cancellable : Gio::Cancellable? = nil,
      &callback : Gtk::FileDialog, Gio::AsyncResult ->
    ) : Nil
      handler = ->(result : Gio::AsyncResult) {
        callback.call(dialog, result)
      }
      box = ::Box.box(handler)
      GICrystal::ClosureDataManager.register(box)
      cb = ->(_gobject : Void*, result : Void*, user_data : Void*) {
        unboxed = ::Box(Proc(Gio::AsyncResult, Nil)).unbox(user_data)
        GICrystal::ClosureDataManager.deregister(user_data)
        unboxed.call(Gio::AbstractAsyncResult.new(result, :none))
      }.pointer

      LibGtk.gtk_file_dialog_select_folder(
        dialog.to_unsafe,
        parent ? parent.to_unsafe : Pointer(Void).null,
        cancellable ? cancellable.to_unsafe : Pointer(Void).null,
        cb,
        box
      )
    end

    def open_file(
      dialog : Gtk::FileDialog,
      parent : Gtk::Window?,
      cancellable : Gio::Cancellable? = nil,
      &callback : Gtk::FileDialog, Gio::AsyncResult ->
    ) : Nil
      handler = ->(result : Gio::AsyncResult) {
        callback.call(dialog, result)
      }
      box = ::Box.box(handler)
      GICrystal::ClosureDataManager.register(box)
      cb = ->(_gobject : Void*, result : Void*, user_data : Void*) {
        unboxed = ::Box(Proc(Gio::AsyncResult, Nil)).unbox(user_data)
        GICrystal::ClosureDataManager.deregister(user_data)
        unboxed.call(Gio::AbstractAsyncResult.new(result, :none))
      }.pointer

      LibGtk.gtk_file_dialog_open(
        dialog.to_unsafe,
        parent ? parent.to_unsafe : Pointer(Void).null,
        cancellable ? cancellable.to_unsafe : Pointer(Void).null,
        cb,
        box
      )
    end

    def launch_file(
      launcher : Gtk::FileLauncher,
      parent : Gtk::Window?,
      cancellable : Gio::Cancellable? = nil,
      &callback : Gtk::FileLauncher, Gio::AsyncResult ->
    ) : Nil
      handler = ->(result : Gio::AsyncResult) {
        callback.call(launcher, result)
      }
      box = ::Box.box(handler)
      GICrystal::ClosureDataManager.register(box)
      cb = ->(_gobject : Void*, result : Void*, user_data : Void*) {
        unboxed = ::Box(Proc(Gio::AsyncResult, Nil)).unbox(user_data)
        GICrystal::ClosureDataManager.deregister(user_data)
        unboxed.call(Gio::AbstractAsyncResult.new(result, :none))
      }.pointer

      LibGtk.gtk_file_launcher_launch(
        launcher.to_unsafe,
        parent ? parent.to_unsafe : Pointer(Void).null,
        cancellable ? cancellable.to_unsafe : Pointer(Void).null,
        cb,
        box
      )
    end

    def launch_uri(
      launcher : Gtk::UriLauncher,
      parent : Gtk::Window?,
      cancellable : Gio::Cancellable? = nil,
      &callback : Gtk::UriLauncher, Gio::AsyncResult ->
    ) : Nil
      handler = ->(result : Gio::AsyncResult) {
        callback.call(launcher, result)
      }
      box = ::Box.box(handler)
      GICrystal::ClosureDataManager.register(box)
      cb = ->(_gobject : Void*, result : Void*, user_data : Void*) {
        unboxed = ::Box(Proc(Gio::AsyncResult, Nil)).unbox(user_data)
        GICrystal::ClosureDataManager.deregister(user_data)
        unboxed.call(Gio::AbstractAsyncResult.new(result, :none))
      }.pointer

      LibGtk.gtk_uri_launcher_launch(
        launcher.to_unsafe,
        parent ? parent.to_unsafe : Pointer(Void).null,
        cancellable ? cancellable.to_unsafe : Pointer(Void).null,
        cb,
        box
      )
    end
  end
end
