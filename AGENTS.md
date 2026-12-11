# Archive Installer

C# (.NET 10) + GTK4/libadwaita installer and manager for standalone Linux tar
and zip releases unpacked into `/opt` (ported from the legacy Crystal codebase
preserved on `legacy-cr`). Use English for code, documentation, release notes
and commit messages. Use conventional commits. Default branch: `master`.
Application ID: `de.magynhard.ArchiveInstaller`.

## Architecture & Development

- `src/ArchiveInstaller.Core/`: pure `.NET 10`, GTK-free domain library and
  headless CLI so headless CLI commands and xUnit tests run without a display
  server or GTK runtime.
  - `VersionInfo.cs`: application identity and version (read from assembly
    informational version / `Directory.Build.props`).
  - `I18n/I18n.cs`: gettext integration via `[LibraryImport]` against
    `libc`/`libintl` (`setlocale`, `bindtextdomain`, `bind_textdomain_codeset`,
    `dgettext`, `setenv`, `unsetenv`) with `ARCHIVE_INSTALLER_LANGUAGE` support
    and `%{name}` placeholder formatting compatible with all `.po` files in
    `po/LINGUAS`.
  - `Platform/UnixFs.cs`: POSIX filesystem helpers (`realpath(3)`, `access(2)`,
    symlink-following `SafeFileExists`, executable search, recursive delete,
    RFC3339 formatting).
  - `Platform/XdgPaths.cs`: resolves host `~/.local/share`, `applications`,
    `icons`, and `de.magynhard.ArchiveInstaller` across native, AppImage, CLI,
    and Flatpak builds, plus legacy Flatpak sandbox path detection.
  - `Subprocess/SubprocessOutput.cs`: bounded batch and streaming child-process
    execution with `CancellationToken` support.
  - `Json/ArchiveInstallerJsonContext.cs`: `System.Text.Json` source-generator
    context (`[JsonSerializable]`) for state, events, and inspection DTOs.
  - `Normalizer.cs`: supported archive detection (`.tar.gz`, `.tgz`, `.tar.xz`,
    `.txz`, `.tar.zst`, `.tzst`, `.tar.bz2`, `.tbz2`, `.tbz`, `.tar`, `.zip`),
    folder name normalization (always stripping versions and OS/arch/build
    tokens for both single-root and flat archives) and target folder
    validation. Keep version-first regexes ordered before name+dot splits so
    tokens like `v1.0.4` and `go1.23.1.linux` are never mis-split.
  - `ArchiveInspector.cs`: read-only archive inspection (`tar --auto-compress
    -tvf` for tarballs, `python3` `zipfile` with `System.IO.Compression.ZipFile`
    fallback for `.zip`), path-traversal and escaping-symlink validation,
    single-root detection and discovery of `.desktop`, executable and icon
    candidates.
  - `AsarReader.cs`: read-only Electron `resources/*.asar` parser for ranked
    icon extraction and `product.json` / `package.json` metadata lookup.
  - `StateStore.cs`: atomic JSON persistence (`state.json` under host
    `~/.local/share/de.magynhard.ArchiveInstaller`, with one-time migration
    from legacy Flatpak sandbox state) storing `normalized -> custom` folder
    name mappings, installed program records, and chronological events.
  - `PrivilegedRunner.cs`: keeps the GUI unprivileged. Runs filesystem
    operations directly in-process when target directories are writable (e.g.
    tests) and via `pkexec` (prefixed with `flatpak-spawn --host` when
    sandboxed) using a fixed, positional-argument POSIX shell helper otherwise,
    with Flatpak Document Portal / GVFS host staging. Never interpolate user
    strings into shell code; strictly confine all paths under `optRoot` or
    `binDir`.
  - `Installer.cs`: safe staging into `<name>.installing.<pid>`, atomic swap
    with timestamped `.bak.YYYY-MM-DD` backups on overwrite, automatic cleanup
    of backups older than 7 days, vendor container expansion, adopt-existing,
    rollback, remove-from-list, and full uninstall. Never rely on
    `tar --strip-components=1` for single-root archives — always extract into
    staging first and hoist `<staging>/<single_root>` afterward.
  - `DesktopEntryManager.cs`: `.desktop` discovery, path rewriting, custom
    entry generation, icon discovery/copying (including ASAR fallback),
    `StartupWMClass` detection, PWA filtering, and `update-desktop-database`
    refresh. Always emit `StartupWMClass=` on both created and included
    `.desktop` entries.
  - `SymlinkManager.cs`: scans ELF/`#!` executables directly in the install
    directory and `bin/`, skipping shared libraries and Chromium/Electron
    helper binaries, and syncs symlinks without overwriting regular files.
  - `HealthAndUsage.cs`: installation health checks, one-click repair, and
    permission-safe recursive disk/backup usage measurement.
  - `SourceBuilder.cs`: pro/contra source-archive detection (`CMake`, `Meson`,
    `Autotools`, `Make`, `Cargo`, `Go`, `Crystal`), host-aware build tool
    checks, unprivileged streaming builds with `DESTDIR` staging and in-tree
    fallback, README/INSTALL extraction, Git LFS detection, ANSI stripping, and
    failure log diagnostics.
  - `AppLauncher.cs`: `.desktop` `Exec=` parser, field-code stripping, terminal
    wrapping, and AppImage environment scrubbing.
  - `Updater.cs`: runtime detection (`AppImage`, `Flatpak`, `Native`), 24-hour
    startup update cooldown, GitHub Releases API check and streaming downloads
    via `.NET HttpClient`, mandatory `SHA256` verification, atomic `$APPIMAGE`
    replacement (in-process or via `pkexec`), relaunch, and host GNOME Software
    / Discover detection for Flatpak builds.
  - `Cli.cs`: headless command-line interface (`--version`, `--help`,
    `--list`/`list`, `info`, `inspect`, `discover`, `install`, `add`,
    `integrate`, `open`, `remove`, `uninstall`, `repair`, `backups`, `rollback`,
    `cleanup-backups`, `log`, `check-update`, `self-update`) dispatched before
    GTK initialization while preserving bare archive file arguments and
    GTK/GApplication flags for GUI launch.
- `src/ArchiveInstaller/`: native GTK4/libadwaita GUI (`GirCore.Adw-1` `0.8.1`).
  - `Program.cs`: entry dispatcher (CLI before GTK init; GUI otherwise).
  - `Metadata.cs`: application identity, version, and embedded `GResource`
    loader (initializes `Adw.Module` before registering resources).
  - `GtkHelpers.cs`: thread-safe main-loop marshaling (`GLib.Functions.IdleAdd`)
    and native GTK4 drop-target / `Gdk.FileList` interop.
  - `App.cs`: `Adw.Application` with `Gio.ApplicationFlags.HandlesOpen` for
    file-manager "Open With" integration; exercised directly in UI smoke tests.
  - `MainWindow.cs`, `MainWindow.InstallTab.cs`, `MainWindow.InstalledTab.cs`,
    `MainWindow.UpdatesAndDialogs.cs`: responsive 3-tab Adwaita UI (`Install`,
    `Installed` with instant search + `Ctrl+F` + details/backups/rollback, and
    searchable/filterable `Log`).
  - `PostInstallDialog.cs`: post-install and edit dialog for `.desktop`
    launchers, icon picker with browse + drag-and-drop, editable
    `StartupWMClass`, and CLI symlink checkboxes with tri-state select-all.
- `tests/ArchiveInstaller.Tests/`: deterministic xUnit tests using temporary
  writable roots; never touch the developer's real `/opt`, `/usr/local/bin`, or
  `~/.local/share`.
- `tests/ArchiveInstaller.SmokeTests/`: headless Xvfb 25-phase end-to-end UI
  checks saving screenshots under `build/`.
- `scripts/`, `packaging/`, `tests/test_packaging.py`: SHA-256-pinned `.NET 10`
  SDK and NuGet offline AppImage and Flatpak builds and verification tests.

### Key engineering rules

- **CLI parity & non-interactive automation:** Every capability and workflow
  added to the GUI must also be available through `src/ArchiveInstaller.Core/Cli.cs`.
  All CLI commands must support explicit flags/parameters to run fully
  non-interactively whenever all required options are supplied.
- **DEB relocation:** Treat `/usr/bin` and `/usr/local/bin` as package source
  paths, not installation destinations. Install app payloads under `/opt`
  and use the existing optional symlink integration for commands on `PATH`.
  The importer currently accepts private app directories under `opt/<app>/`
  or `usr/lib/<app>/` and can use package-provided command symlinks to resolve
  desktop launchers. It does not import regular files from shared `bin/`
  directories.
  - If extending support, start with standalone executables and a desktop
    launcher that can be resolved unambiguously to the packaged executable.
    Place the executable in the managed app's `bin/` and rewrite the launcher.
  - For packages split across `bin/`, `lib/`, and `share/`, preserve the
    relative layout only when the program can actually find its libraries,
    plugins, and data after relocation. The directory layout and a generic
    `LD_LIBRARY_PATH` wrapper do not establish that. Do not run maintainer
    scripts or attempt to resolve system dependencies as part of import.
  - Explain unsupported layouts with the blocking path. For example, the
    Ubuntu OBS Studio DEB distributes files under `/usr/local`, embeds
    absolute plugin and data paths, and requires a specific FFmpeg ABI.
    Rewriting its desktop launcher alone does not make it portable.
- **Pango markup safety:** Set `UseMarkup = false` on `Adw.ActionRow`,
  `Adw.EntryRow`, `Adw.ComboRow`, `Adw.ExpanderRow`, and `Adw.SwitchRow` when
  titles or subtitles can contain `&`, `<`, or `>`.
- **Search inputs:** `Gtk.SearchEntry` `OnSearchChanged` is debounced by GTK
  (150 ms). Connect `OnChanged` for instant in-memory filtering and
  deterministic UI smoke tests.
- **Bundled icons:** Embed all application icons in
  `data/archive-installer.gresource.xml` with application-specific names under
  `icons/scalable/actions/` and alias the app icon under
  `icons/scalable/apps/de.magynhard.ArchiveInstaller.svg`. Do not reference
  external host icon theme names for app icons.
- **Localization workflow:** Keep English source strings in `T(...)` /
  `Translate(...)` calls and translate every language in `po/LINGUAS`. Run
  `make generate_locales` after changing messages and verify with
  `make clean && make build`.
- **Version & metadata sync:** `Directory.Build.props` (`<Version>`) is the
  version source; keep the newest AppStream release in
  `data/de.magynhard.ArchiveInstaller.metainfo.xml` synchronized. Keep NuGet
  pins in `packaging/sources.json` synchronized with `*.csproj`.

### Verification checks

```sh
make clean && make build
make test
make test-packaging
dotnet format ArchiveInstaller.sln --verify-no-changes
make validate-metadata
python3 scripts/packaging.py verify
make test-ui
git diff --check
```

Run `make test-ui` after UI changes; it generates screenshots under `build/`.

## GTK4 & Gir.Core Binding Conventions (Mandatory)

- **Strictly GTK4 + latest `GirCore.Adw-1` (`0.8.1`):** Target classic
  `.NET 10` (`net10.0`) without NativeAOT. NEVER reference legacy GTK3 or
  `GtkSharp` packages or GTK3 APIs.
- **Inspect before coding:** Never guess Gir.Core method names; inspect the
  actual exported types in `~/.nuget/packages/gircore.*/0.8.1/lib/net10.0/*.dll`.
- **Thread safety:** GTK4 is not thread-safe. Keep discovery, inspection,
  installation, builds, and updates asynchronous on background threads
  (`Task.Run`) and marshal all UI updates back to the GTK main loop via
  `GLib.Functions.IdleAdd`.
- **Native env vars:** When `libintl`/`libgio` must observe an updated
  environment variable in-process, call libc `setenv(3)` / `unsetenv(3)` in
  addition to `Environment.SetEnvironmentVariable`.

## Releases

Never create tags, GitHub releases, or Flatpak repository publications unless
explicitly requested. When requested:

1. Inspect Git status/diff, remote state, and existing tags/releases.
2. Update `Directory.Build.props`, add release notes to `CHANGELOG.md`, and add
   matching AppStream release notes in
   `data/de.magynhard.ArchiveInstaller.metainfo.xml`.
3. Run all verification checks and test local builds (`make flatpak` /
   `make appimage`).
4. Commit, create an annotated tag (`git tag -a <version> -m "Release <version>"`),
   push to `master`, wait for CI, and publish a non-prerelease GitHub Release
   (`gh release create <version> ...`) to trigger `release-assets` and
   `flatpak-publish`.
