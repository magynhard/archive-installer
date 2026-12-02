module ArchiveInstaller
  # Resolves user XDG data directories consistently across native, AppImage,
  # CLI, and Flatpak runtimes.
  #
  # Flatpak redirects `XDG_DATA_HOME` to `~/.var/app/<app-id>/data`, while the
  # Flatpak manifest explicitly grants host access to
  # `xdg-data/applications:create`, `xdg-data/icons:create`, and
  # `xdg-data/de.magynhard.ArchiveInstaller:create`. Resolving back to the
  # host's `~/.local/share` inside Flatpak ensures desktop launchers, icons,
  # and `state.json` are shared seamlessly across all launch modes.
  module XdgPaths
    extend self

    APP_DATA_DIR_NAME = "de.magynhard.ArchiveInstaller"

    def sandboxed? : Bool
      File.file?("/.flatpak-info")
    end

    def host_data_home(
      sandboxed : Bool = sandboxed?,
      env_xdg_data_home : String? = ENV["XDG_DATA_HOME"]?,
      home_dir : String = Path.home.to_s,
    ) : String
      if env_xdg_data_home && !env_xdg_data_home.empty?
        if !sandboxed || !flatpak_sandbox_data_dir?(env_xdg_data_home)
          return env_xdg_data_home
        end
      end
      File.join(home_dir, ".local", "share")
    end

    def legacy_flatpak_data_dir(
      sandboxed : Bool = sandboxed?,
      env_xdg_data_home : String? = ENV["XDG_DATA_HOME"]?,
    ) : String?
      return nil unless sandboxed
      return nil unless env_xdg_data_home && !env_xdg_data_home.empty?
      return nil unless flatpak_sandbox_data_dir?(env_xdg_data_home)
      File.join(env_xdg_data_home, APP_DATA_DIR_NAME)
    end

    private def flatpak_sandbox_data_dir?(path : String) : Bool
      expanded = File.expand_path(path)
      expanded.includes?("/.var/app/")
    end
  end
end
