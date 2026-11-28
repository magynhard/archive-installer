<div align="center">
  <img src="data/icons/de.magynhard.ArchiveInstaller.svg" width="96" height="96" alt="Archive Installer icon">
</div>

# Archive Installer

[![GitHub Release](https://img.shields.io/github/v/release/magynhard/archive-installer.cr?style=plastic&color=blue&label=GitHub&logo=github)](https://github.com/magynhard/archive-installer.cr/releases)
[![Crystal](https://img.shields.io/badge/_-Crystal-Sub?style=plastic&color=gray&logo=crystal&logoColor=white)](https://crystal-lang.org/)
[![GTK](https://img.shields.io/badge/_-GTK4-Sub?style=plastic&color=gray&logo=gtk&logoColor=green)](https://www.gtk.org/)
[![libadwaita](https://img.shields.io/badge/_-libadwaita-Sub?style=plastic&color=gray&logo=gnome&logoColor=white)](https://gnome.pages.gitlab.gnome.org/libadwaita/)
[![License: MIT](https://img.shields.io/badge/License-MIT-gold.svg?style=plastic&logo=mit)](LICENSE)

A native GTK4 and libadwaita application for cleanly installing, updating, and managing standalone Linux tar releases in `/opt`.

![Archive Installer showing the archive drag-and-drop install view](doc/screenshot.png)

## Download and install

### Install Flatpak from the signed repository

Available for x86_64 and ARM64. Both methods below let you receive updates
through a compatible software manager (such as GNOME Software) or `flatpak update`,
without downloading each release manually.

The Flatpak requires Flatpak 1.17 or newer and the GNOME 51 runtime from Flathub.
After installation, open **Archive Installer** from your applications menu or via
**Open With** on any supported tar archive.

#### Using a software manager

1. Right-click the [Archive Installer `.flatpakref` link](https://flatpak.magynhard.de/archive-installer/de.magynhard.ArchiveInstaller.flatpakref)
   and choose **Save Link As…**.
2. Double-click the saved file in your file manager and select **Install**.

#### Using the terminal

```sh
flatpak install --user --from https://flatpak.magynhard.de/archive-installer/de.magynhard.ArchiveInstaller.flatpakref
```

### Install standalone packages

**[Download the latest release](https://github.com/magynhard/archive-installer.cr/releases/latest)** to install a standalone package. These packages do not receive automatic updates from the signed repository:

- **AppImage (`x86_64`):** Download the `.AppImage` file, make it executable (`chmod +x Archive_Installer-*.AppImage`), and launch it. Requires glibc 2.39 or newer.
- **Standalone Flatpak (`x86_64` and `aarch64`):** Download the `.flatpak` file and install it via your software manager or `flatpak install --user Archive_Installer-*.flatpak`. Requires Flatpak 1.17+ and the GNOME 51 runtime from Flathub.

Each standalone package ships with a separate `.sha256` checksum file.

## Features

- **Supported archive formats:** `.tar.gz`, `.tgz`, `.tar.xz`, `.txz`, `.tar.zst`, `.tzst`, `.tar.bz2`, `.tbz2`, `.tbz`, and `.tar`.
- **Three effortless entry points:** Drag and drop an archive into the window, click the drop zone to browse, or right-click an archive in your file manager and select **Open With Archive Installer**.
- **Smart normalization & remembered custom paths:** Automatically strips version numbers, architecture tags, and OS suffixes (for both single-root and flat archives) to derive a clean `/opt/<name>` folder name. If you customize the target folder name, the mapping is saved and pre-filled automatically on future updates.
- **Safe atomic installation & backups:** Validates archives against path traversal, extracts into a staging directory (`<name>.installing.<pid>`) first, and moves existing installations to a timestamped backup (`<name>.bak.YYYY-MM-DD`) before swapping in the new version. Backups older than 7 days are automatically cleaned up.
- **Post-install Desktop & CLI integration:**
  - Install an included `.desktop` launcher (with rewritten `/opt/<name>` paths) or create a custom one with pre-filled name, executable, categories, and automatic icon discovery (plus custom icon browsing or drag & drop). Existing launchers are preserved on updates by default.
  - Link executables found in the main folder or `bin/` into `/usr/local/bin` with a select-all checkbox.
- **Installed list & Activity Log:** Inspect every installed program, view its per-app history, restore backups (rollback), clean up backups, uninstall cleanly, and browse a searchable chronological log.
- **Localized:** Ships with 44 languages via `gettext` (see `po/LINGUAS`).

## Build & Run

See [CONTRIBUTING.md](CONTRIBUTING.md) for development prerequisites and checks.

```sh
make setup
make run
```

To force English or German regardless of system locale:

```sh
ARCHIVE_INSTALLER_LANGUAGE=en ./bin/archive-installer
ARCHIVE_INSTALLER_LANGUAGE=de ./bin/archive-installer
```

## Author and License

Created by [Matthäus J. N. Beyrle](https://github.com/magynhard).
Released under the [MIT License](LICENSE).
