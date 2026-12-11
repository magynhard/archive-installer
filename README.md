<div align="center">
  <img src="data/icons/de.magynhard.ArchiveInstaller.svg" width="96" height="96" alt="Archive Installer icon">
</div>

# Archive Installer

[![GitHub Release](https://img.shields.io/github/v/release/magynhard/archive-installer?style=plastic&color=blue&label=GitHub&logo=github)](https://github.com/magynhard/archive-installer/releases)
[![.NET](https://img.shields.io/badge/_-.NET%2010-512BD4?style=plastic&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![GTK](https://img.shields.io/badge/_-GTK4-Sub?style=plastic&color=gray&logo=gtk&logoColor=green)](https://www.gtk.org/)
[![libadwaita](https://img.shields.io/badge/_-libadwaita-Sub?style=plastic&color=gray&logo=gnome&logoColor=white)](https://gnome.pages.gitlab.gnome.org/libadwaita/)
[![License: MIT](https://img.shields.io/badge/License-MIT-gold.svg?style=plastic&logo=mit)](LICENSE)

A native GTK4 and libadwaita application — with a built-in headless CLI — for cleanly installing, updating, and managing standalone Linux tar and zip releases in `/opt`.

> Tired of unpacking `.tar.gz` and `.zip` releases by hand? Drop an archive in, and Archive Installer takes care of installing, updating, desktop launchers, backups, and clean removal.

![Archive Installer showing the archive drag-and-drop install view](doc/screenshot.png)

## Download and install

### Install Flatpak from the signed repository

Available for x86_64 and ARM64. Both methods below let you receive updates
through a compatible software manager (such as GNOME Software) or `flatpak update`,
without downloading each release manually.

The Flatpak requires Flatpak 1.17 or newer and the GNOME 51 runtime from Flathub.
After installation, open **Archive Installer** from your applications menu or via
**Open With** on any supported tar or zip archive.

#### Using a software manager

1. Right-click the [Archive Installer `.flatpakref` link](https://flatpak.magynhard.de/archive-installer/de.magynhard.ArchiveInstaller.flatpakref)
   and choose **Save Link As…**.
2. Double-click the saved file in your file manager and select **Install**.

#### Using the terminal

```sh
flatpak install --user --from https://flatpak.magynhard.de/archive-installer/de.magynhard.ArchiveInstaller.flatpakref
```

### Install standalone packages

**[Download the latest release](https://github.com/magynhard/archive-installer/releases/latest)** to install a standalone package. These packages do not receive automatic updates from the signed repository:

- **AppImage (`x86_64`):** Download the `.AppImage` file, make it executable (`chmod +x Archive_Installer-*.AppImage`), and launch it. Requires glibc 2.39 or newer.
- **Standalone Flatpak (`x86_64` and `aarch64`):** Download the `.flatpak` file and install it via your software manager or `flatpak install --user Archive_Installer-*.flatpak`. Requires Flatpak 1.17+ and the GNOME 51 runtime from Flathub.

Each standalone package ships with a separate `.sha256` checksum file.

## Command-Line Interface (CLI)

Archive Installer includes a full **headless CLI** for terminal workflows, scripts, and SSH sessions — no display server required. Passing a bare archive path (`archive-installer tool.tar.gz`) continues to open the graphical interface for file-manager **Open With** integration, while CLI flags and subcommands run directly in the terminal.

When you launch the **Flatpak** or **AppImage**, Archive Installer automatically sets up `~/.local/bin/archive-installer` (without overwriting existing unmanaged files), so you can invoke `archive-installer` directly in your terminal. You can also manage or install it system-wide in `/usr/local/bin/archive-installer` from the main menu (**CLI Command…**) or via `cli-command`.

Depending on how you installed Archive Installer, invoke it as:

- **Direct (Native / auto-configured Flatpak & AppImage):** `archive-installer <command> [options]`
- **Flatpak (explicit):** `flatpak run de.magynhard.ArchiveInstaller <command> [options]`
- **AppImage (explicit):** `./Archive_Installer-*.AppImage <command> [options]`

### Available commands

| Command | Description |
| --- | --- |
| `--version`, `-v`, `version` | Print the installed version |
| `--help`, `-h`, `help [command]` | Show general help or detailed options for a single command |
| `--list`, `-l`, `list [--json]` | List all tracked programs with version, disk usage, health status, launcher, symlinks, and path |
| `info <name> [--json]` | Show detailed metadata, disk usage, health check, launcher, symlinks, backups, and recent history |
| `inspect <archive> [--json]` | Inspect an archive, detected source build system, and required build tool availability |
| `discover [--json]` | Scan `/opt` (including vendor folders) for existing unmanaged programs |
| `install <archive> [options]` | Inspect, build (for source archives), or install/update a tar or zip archive in `/opt` (`--name`, `--build`, `--no-build`, `--build-cmd`, `--build-cmd-file`, `--keep-on-fail`, `--desktop`, `--replace-desktop`, `--link-all`, `--link <exe>`, `--dry-run`) |
| `add <directory> [options]` | Add a previously manually installed folder to Archive Installer (`--desktop`, `--replace-desktop`, `--link-all`, `--link <exe>`) |
| `integrate <name> [options]` | Configure desktop launcher and CLI symlinks for a tracked program (`--desktop`, `--replace-desktop`, `--link-all`, `--link <exe>`, `--unlink-all`) |
| `open <name>` | Launch an installed program via its desktop launcher or primary executable |
| `remove <name>` | Remove a program from the Installed list without deleting its files, launcher, or symlinks |
| `uninstall <name> [options]` | Uninstall a program and remove its files, launcher, symlinks, and backups (`--allow-manual`, `--keep-backups`, `-y`/`--yes`) |
| `repair <name>` | Detect and repair broken CLI symlinks and stale missing desktop launcher entries |
| `backups [name] [--json]` | List stored timestamped backups and their disk usage in `/opt` |
| `rollback <name> [backup]` | Restore the latest or a specific backup for a program |
| `cleanup-backups` | Delete all backups older than 7 days |
| `log [options]` | Show the chronological activity log (`--limit <n>`, `--action <type>`, `--json`) |
| `check-update [--json]` | Check GitHub Releases for a newer version of Archive Installer |
| `self-update [--yes] [--json]` | Download, SHA-256 verify, and atomically update the running AppImage in place |
| `cli-command [options]` | Inspect, install/update (`--install [--system]`), or remove (`--remove`) the `archive-installer` shell command |

### Examples

```sh
# Print version or full command reference
archive-installer --version
archive-installer --help

# List all managed programs (table or machine-readable JSON)
archive-installer --list
archive-installer list --json

# Inspect an archive (including source build system & tool check)
archive-installer inspect ~/Downloads/blobby2-linux-1.1.1.tar.gz --json

# Install a prebuilt release or build a source archive non-interactively
archive-installer install ~/Downloads/tool-1.2.0-linux-x86_64.tar.gz --desktop --link-all
archive-installer install ~/Downloads/blobby2-linux-1.1.1.tar.gz --build --desktop --link-all

# Discover and adopt an existing program folder, then configure integration or launch it
archive-installer discover --json
archive-installer add /opt/my-tool --desktop --link my-tool
archive-installer integrate my-tool --link-all
archive-installer open my-tool

# Stop tracking in Archive Installer without deleting any files
archive-installer remove my-tool

# Completely uninstall an /opt or manually added program (non-interactive / scripted)
archive-installer uninstall tool --yes
archive-installer uninstall my-tool --allow-manual --yes
```

## Features

- **GUI & full headless CLI parity:** Use the native GTK4/libadwaita desktop app or automate every workflow non-interactively from scripts or AI agents (`inspect`, `discover`, `install`, `add`, `integrate`, `open`, `remove`, `uninstall`, `repair`, `rollback`, `log`, `check-update`, `self-update`, `--json`).
- **Built-in AppImage updater & software-center integration:** AppImage builds silently check GitHub Releases once per day on startup, show an unobtrusive update banner with release notes, verify SHA-256 checksums, replace the running AppImage atomically (using `pkexec` if placed in a root-owned folder), and restart cleanly. A **Check for Updates** menu item is also available anytime (opening GNOME Software or Discover directly on the app's page for Flatpak builds).
- **Source-code archive detection & unprivileged building:** Automatically identifies source archives (`CMake`, `Meson`, `Autotools`, `Make`, `Cargo`, `Go`, `Crystal`) using pro/contra heuristics, verifies required build tools up front with readable names, shows `README`/`INSTALL` instructions, streams live build output unprivileged with clean `DESTDIR` staging and in-tree fallback, diagnoses missing libraries/headers, and offers **Clean Up**, **Retry**, or **Keep in `/opt`** recovery on failure.
- **Supported archive formats:** `.tar.gz`, `.tgz`, `.tar.xz`, `.txz`, `.tar.zst`, `.tzst`, `.tar.bz2`, `.tbz2`, `.tbz`, `.tar`, `.zip`, and standalone `.deb` packages.
- **Debian import:** Drop a `.deb` into the installer or use `inspect` and `install`. The importer relocates one application from `opt/<app>/` or `usr/lib/<app>/` into the selected `/opt` directory, along with desktop entries and icons. For `usr/lib` layouts, each included desktop launch command must resolve to an executable inside the application, directly or through a packaged `/usr/bin` symlink.
- Desktop entries, icons and command symlinks may also come from `/usr/local`. Packages that install actual programs into the shared `/usr/bin` or `/usr/local/bin` trees are unsupported: moving those files does not relocate compiled-in library, plugin, or data paths or satisfy the package's dependencies.
- **Host integration:** Package scripts are never executed; repositories and dependencies are not installed. An application-specific AppArmor profile is shown in the preview and omitted only with explicit consent (`install --skip-apparmor-profile` on the CLI). On hosts that require the profile, the application may not start. Other unsupported system files block import. Requires Python 3.8+ (3.14+ with zstd support for `data.tar.zst`); `dpkg` is not required.
- Desktop launchers keep their `MimeType` declarations, but Debian import does not register new file types from `usr/share/mime/packages/*.xml`. Bundled `resources/apparmor-profile` files require the same consent as profiles shipped under `/etc/apparmor.d`.
- **Three effortless entry points:** Drag and drop an archive into the window, click the drop zone to browse, or right-click an archive in your file manager and select **Open With Archive Installer**.
- **Smart normalization & remembered custom paths:** Automatically strips version numbers, architecture tags, and OS suffixes (for both single-root and flat archives) to derive a clean `/opt/<name>` folder name. If you customize the target folder name, the mapping is saved and pre-filled automatically on future updates.
- **Safe atomic installation & backups:** Validates archives against path traversal and escaping symlinks, extracts into a staging directory (`<name>.installing.<pid>`) first, and moves existing installations to a timestamped backup (`<name>.bak.YYYY-MM-DD`) before swapping in the new version. Backups older than 7 days are automatically cleaned up.
- **Post-install Desktop & CLI integration:**
  - Install an included `.desktop` launcher (with rewritten `/opt/<name>` paths) or create a custom one with pre-filled name, executable, categories, and automatic icon discovery (including read-only Electron ASAR extraction, plus custom icon browsing or drag & drop). Existing launchers are preserved on updates by default.
  - Link executables found in the main folder or `bin/` into `/usr/local/bin` with a select-all checkbox.
- **Installed list, Health Check, Disk Usage & Activity Log:** Inspect every installed program with per-app and total backup disk usage, automatically detect missing directories, broken CLI symlinks, or broken desktop launchers with one-click repair, add already manually installed folders, untrack entries without deleting files, restore backups (rollback), clean up backups, uninstall cleanly, and browse a searchable chronological log.
- **Localized:** Ships with 44 languages via `gettext` (see `po/LINGUAS`).

## Build & Run

See [CONTRIBUTING.md](CONTRIBUTING.md) for development prerequisites and checks.

```sh
make setup
make run
```

To force English or German regardless of system locale:

```sh
ARCHIVE_INSTALLER_LANGUAGE=en make run
ARCHIVE_INSTALLER_LANGUAGE=de make run
```

## Author and License

Created by [Matthäus J. N. Beyrle](https://github.com/magynhard).
Released under the [MIT License](LICENSE).
