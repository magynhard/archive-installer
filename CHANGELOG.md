# Changelog

## 0.5.4 - 2026-12-29

- **Fix "Open With" and direct archive launch:** Prepend `argv[0]` before calling `Gio.Application.RunWithSynchronizationContext` so GLib no longer treats the first archive argument as the program name and properly invokes `OnOpen` across Flatpak, AppImage, and native builds.

## 0.5.3 - 2026-12-19

- **Automatic `.NET` source builds:** Prioritize `.NET` projects (`.sln`/`.slnx`/`.csproj`/`.fsproj`/`.vbproj`) over non-installing companion `Makefile`s, automatically discover executable projects (`Exe`, `WinExe`, `Microsoft.NET.Sdk.Web`/`Worker`, excluding test projects), and publish them cleanly into the staged target prefix via `dotnet publish -c Release` (while still honoring `DESTDIR`-aware companion `Makefile` `install` targets).
- **Smarter `Make` target selection & diagnostics:** When a `Makefile`'s default first target is `help` or `usage`, automatically invoke `all` or `build` instead; detect `dotnet` as a `Makefile` tool requirement; and diagnose `.NET` SDK version (`NETSDK1045`) and NuGet restore (`NU1301`) build failures.

## 0.5.2 - 2026-12-11

- **Import standalone Debian packages:** Install applications bundled under `opt/<app>/` or `usr/lib/<app>/` into `/opt` from the GUI or CLI. Import desktop launchers and icons, resolve packaged command symlinks, and leave maintainer scripts and system dependencies to the distribution package manager.
- **Confirm AppArmor omissions:** Show the profile path and require explicit consent before importing without a bundled profile.
- **Read complete archive errors:** A scrollable, selectable dialog shows why an archive was rejected, including packages that install programs into shared system paths.

## 0.5.1 - 2026-12-08

- **Automatic `archive-installer` CLI command for Flatpak & AppImage:** Automatically sets up and keeps `~/.local/bin/archive-installer` up to date on launch (without overwriting unmanaged files), adds a **CLI Command…** dialog in the main menu to manage user-level or system-wide (`/usr/local/bin/archive-installer` via `pkexec`) installation and opt-out removal, adds `archive-installer cli-command [--install [--system] | --remove] [--json]`, grants `--filesystem=~/.local/bin:create` in the Flatpak manifest, and translates all new strings across all 44 languages.
- **Flatpak access to external host partitions:** Add `--filesystem=host:ro` to the Flatpak manifest and a `/run/host/root` read fallback with transparent host path stripping so dragging, inspecting, building, or installing archives from external mountpoints (such as `/extendo`, `/mnt`, `/media`, `/run/media`, or host `/tmp`) works cleanly in Flatpak.
- **Fix `.zip` source builds with relative `../` symlinks in Flatpak:** Prefer `bsdtar` and streaming `python3` extraction over `unzip` (since GNOME Flatpak runtimes ship `bsdunzip` as `/usr/bin/unzip`, which silently skips valid in-archive relative `../` symlinks such as Alacritty's `alacritty/extra -> ../extra`).

## 0.5.0 - 2026-12-06

- Port Archive Installer from Crystal to C# (.NET 10) with `GirCore.Adw-1` (`0.8.1`) GTK4 and libadwaita bindings, split into a pure `.NET 10` headless core library (`ArchiveInstaller.Core`) and a native GTK4/libadwaita GUI (`ArchiveInstaller`). The legacy Crystal codebase is preserved on the `legacy-cr` branch.
- Preserve full feature parity across atomic `/opt` staging/swap installations, timestamped `.bak.YYYY-MM-DD` backups with 7-day cleanup and rollback, custom folder name mappings, post-install `.desktop` launcher and `/usr/local/bin` symlink integration, read-only Electron ASAR icon and `StartupWMClass` discovery, unprivileged source-code archive detection and live builds, health checks and repair, disk usage reporting, all 19 headless CLI subcommands, built-in AppImage updater and Flatpak software-center integration, and all 44 `gettext` translations.
- Switch AppImage and Flatpak packaging to SHA-256-pinned offline `.NET 10` SDK and NuGet builds with partial trimming (`PublishTrimmed=true`, `TrimMode=partial`) and full xUnit + 25-phase Xvfb GUI smoke tests.
- Rename the GitHub repository from `magynhard/archive-installer.cr` to `magynhard/archive-installer` and update AppStream metadata, Polkit vendor URL, updater endpoint, and documentation accordingly.

## 0.1.9 - 2026-12-03

- Fix AppImage builds overriding host GSettings schema defaults (such as distro window `button-layout` overrides for minimize/maximize/close buttons) by removing `GSETTINGS_SCHEMA_DIR` and keeping `$APPDIR/usr/share` as a fallback at the end of `XDG_DATA_DIRS`.
- Fetch `gettext.cr` from its GitHub mirror to avoid Codeberg rate limits during CI builds.

## 0.1.8 - 2026-12-02

- Dramatically speed up Flatpak repository publication (`scripts/stage-flatpak-ftps.py`) without relaxing any integrity guarantees by using parallel HTTP/1.1 Keep-Alive SHA-256 verification to skip already-published immutable OSTree objects and caching FTPS directory creation/listings for newly staged files.

## 0.1.7 - 2026-12-02

- Fix Flatpak builds writing `.desktop` launchers and copied icons into `~/.var/app/de.magynhard.ArchiveInstaller/data/` instead of the host's `~/.local/share/applications` and `~/.local/share/icons/archive-installer`, ensuring launchers created from the Flatpak appear in GNOME/KDE application menus.
- Share `state.json` under `~/.local/share/de.magynhard.ArchiveInstaller/state.json` across Flatpak (`--filesystem=xdg-data/de.magynhard.ArchiveInstaller:create`), AppImage, native builds, and the CLI, with automatic one-time migration from legacy Flatpak sandbox state when no host state file exists yet.

## 0.1.6 - 2026-12-01

- Fix Flatpak archive installations failing with `Permission denied` when files are selected via the XDG Document Portal (`/run/user/<uid>/doc/...`) or GVFS/FUSE mounts by resolving portal paths back to their original host path via `flatpak document-info` or staging a temporary host-readable copy in `$XDG_CACHE_HOME` for `pkexec`. Also resolve portal folder paths when adopting existing installations in Flatpak.
- Add read-only Electron ASAR archive support (`resources/*.asar`, including companion bundles such as `obsidian.asar`) to discover and extract ranked application icons when no loose icons are present, and to read `product.json` / `package.json` for `StartupWMClass` detection.
- Strip ANSI escape codes from live source-build logs and diagnostic hints, detect Git LFS pointer snapshots in source archives, and warn clearly when an archive is missing Git LFS assets instead of offering an unusable build.
- Make warning and error card messages selectable so users can copy dependency names or diagnostic details directly from the UI.

## 0.1.5 - 2026-12-01

- Add an in-app AppImage updater with silent daily startup checks (24-hour cooldown persisted in `state.json`), an unobtrusive `Adw::Banner` update notification, release notes dialog, live download progress, mandatory SHA-256 verification, atomic in-place `$APPIMAGE` replacement (with `pkexec` fallback for root-owned folders), and one-click relaunch.
- Add **Check for Updates** to the header menu for AppImage, native builds (opening the GitHub release page), and Flatpak builds (opening GNOME Software or KDE Discover directly on the Archive Installer page when installed on the host).
- Add headless CLI parity commands `check-update [--json]` and `self-update [--yes] [--json]`.
- Move the **Refresh View** action out of the burger menu to a dedicated refresh icon button next to the menu in the header bar to avoid confusion with application updates, and organize the menu into clean sections.
- Translate all new UI strings across all 44 supported languages.

## 0.1.4 - 2026-11-30

- Add `.zip` archive support across inspection, installation, and source builds.
- Add a headless command-line interface (`list`, `info`, `inspect`, `discover`, `install`, `add`, `integrate`, `open`, `remove`, `uninstall`, `repair`, `backups`, `rollback`, `cleanup-backups`, `log`) with full non-interactive flag parity.
- Add source-code archive detection and unprivileged live building (`CMake`, `Meson`, `Autotools`, `Make`, `Cargo`, `Go`, and `Crystal` with automatic `./bin/gi-crystal` execution and companion `Makefile` support), readable build-tool availability checks, live streaming build output, diagnostic failure hints, and recovery options (Clean Up or Keep in `/opt`).
- Detect non-auto-buildable source repositories (Node.js, Python, Maven, Gradle, .NET, Nix, and generic repos) and zero-executable archives with clear warnings in both GUI and CLI.
- Add "Add Existing" with async `/opt` discovery (expanding vendor containers and ignoring PWAs), "Remove from List" without deleting files, manual app deletion, a primary "Open" button, health checks with one-click repair, and disk/backup usage breakdowns.
- Move archive inspection and background work off the GTK main thread with a drop-zone loader, add GC-safe GTK4 async wrappers, replace `StateStore` fiber locking with `AtomicLock`, filter executable candidates by ELF/shebang headers, and emit `Path=` in generated `.desktop` launchers.

## 0.1.3 - 2026-11-28

- Fix a crash (`SIGABRT` in `g_hash_table_remove_node`) when opening or dragging archives in the Flatpak build caused by a boxed `Adw::BreakpointCondition` double-free in `Adw::Breakpoint.new(condition)`.
- Add cropped application screenshots for the Install, Installed, and Activity Log views to the README and AppStream metadata for GNOME Software.

## 0.1.2 - 2026-11-28

- Show the application logo vertically centered above the drag-and-drop area on the Install screen for immediate visual identity.
- Replace the drop-zone icon with a dedicated monochrome drag-and-drop symbolic icon.
- Render the hint text below the drag-and-drop area at the native body font size for sharper legibility.

## 0.1.1 - 2026-11-28

- Add signed Flatpak update repository (`.flatpakref`) publishing under `/archive-installer/` for automatic updates via GNOME Software and `flatpak update`.
- Keep AppImage and standalone Flatpak bundles available as direct GitHub release downloads.

## 0.1.0 - 2026-11-27

- Add drag-and-drop, file chooser, and file manager "Open With" installation for `.tar.gz`, `.tgz`, `.tar.xz`, `.txz`, `.tar.zst`, `.tzst`, `.tar.bz2`, `.tbz2`, `.tbz`, and `.tar` archives into `/opt`.
- Automatically normalize target folder names (stripping versions and OS/architecture tags for both single-root and flat archives) and remember customized folder name mappings for future updates.
- Extract safely into a staging directory (`<name>.installing.<pid>`) with path-traversal protection and swap existing installations atomically to timestamped backups (`<name>.bak.YYYY-MM-DD`) with automatic 7-day cleanup and rollback support.
- Add post-install desktop launcher integration (install included `.desktop` files or create custom launchers with icon discovery, drag-and-drop custom icons, and automatic `StartupWMClass` matching for taskbar/dock icons) and CLI symlink management in `/usr/local/bin` with a select-all checkbox.
- Add searchable Installed programs view with per-app history, backup management, rollback, and uninstall, plus a searchable/filterable chronological Activity Log.
- Localize the interface and AppStream metadata into 44 languages and add pinned AppImage and Flatpak release packaging.
