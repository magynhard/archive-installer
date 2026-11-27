require "libadwaita"
require "./i18n"
require "./metadata"
require "./gtk_runtime"
require "./window"

module ArchiveInstaller
  class App < Adw::Application
    def initialize(@window_factory : Proc(Window)? = nil)
      I18n.setup
      super(application_id: APP_ID, flags: Gio::ApplicationFlags::HandlesOpen | Gio::ApplicationFlags::NonUnique)
      RESOURCE._register
      activate_signal.connect { ensure_window.present }
      open_signal.connect do |files, _hint|
        win = ensure_window
        win.present
        if first = files.first?
          if path = first.path.try(&.to_s)
            win.open_archive(path)
          end
        end
      end
    end

    # Allows deterministic startup smoke tests without substituting a generic GTK app.
    def window_factory=(factory : Proc(Window))
      @window_factory = factory
    end

    private def ensure_window : Window
      I18n.bind_toolkit_domains
      Gtk::IconTheme.for_display(Gdk::Display.default.not_nil!).add_resource_path("/de/magynhard/ArchiveInstaller/icons")
      Gtk::Window.default_icon_name = APP_ID
      if existing = active_window.as?(Window)
        existing
      else
        @window_factory.try(&.call) || Window.new(self)
      end
    end
  end
end
