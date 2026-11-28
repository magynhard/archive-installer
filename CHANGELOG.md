# Changelog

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
