# Archive Installer

Crystal + GTK4/libadwaita installer and manager for standalone Linux tar
releases unpacked into `/opt`, modeled after System View's project structure.
Use English for code, documentation, release notes and commit messages. Use
conventional commits. Default branch: `master`.
Application ID: `de.magynhard.ArchiveInstaller`.

## Development

- `src/normalizer.cr`: supported archive detection (`.tar.gz`, `.tgz`,
  `.tar.xz`, `.txz`, `.tar.zst`, `.tzst`, `.tar.bz2`, `.tbz2`, `.tbz`, `.tar`,
  `.zip`), folder name normalization (always stripping versions and
  OS/arch/build tokens for both single-root and flat archives) and target folder
  validation. Keep version-first regexes ordered before name+dot splits so
  tokens like `v1.0.4` and `go1.23.1.linux` are never mis-split.
- `src/archive_inspector.cr`: read-only archive inspection via `SubprocessOutput`
  (`tar --auto-compress -tvf` for tarballs, `python3` `zipfile` with
  `Compress::Zip::File` fallback for `.zip`), path-traversal and
  escaping-symlink validation, single-root detection and discovery of `.desktop`,
  executable and icon candidates.
- `src/health_and_usage.cr`: installation health checks (missing folder, broken
  CLI symlinks, missing or broken `.desktop` launcher), one-click repair, and
  permission-safe recursive disk/backup usage measurement.
- `src/state_store.cr` & `src/xdg_paths.cr`: atomic JSON persistence
  (`state.json` under host `~/.local/share/de.magynhard.ArchiveInstaller`,
  shared across native, AppImage, CLI, and Flatpak builds with one-time
  migration from legacy Flatpak sandbox state, and shared host
  `applications`/`icons` dirs in Flatpak) storing `normalized -> custom` folder
  name mappings, installed program records and chronological events.
- `src/privileged_runner.cr`: keeps the GUI unprivileged. Runs filesystem
  operations directly in-process when target directories are writable (e.g.
  tests) and via `pkexec` (prefixed with `flatpak-spawn --host` when sandboxed)
  using a fixed, positional-argument POSIX shell helper otherwise. Never
  interpolate user strings into shell code; strictly confine all paths under
  `opt_root` or `bin_dir`.
- `src/installer.cr`: safe staging into `<name>.installing.<pid>`, atomic swap
  with timestamped `.bak.YYYY-MM-DD` backups on overwrite, automatic cleanup of
  backups older than 7 days, rollback and full uninstall. Never rely on
  `tar --strip-components=1` for single-root archives — tarballs packed with
  `tar -czf ... .` carry a leading `./` component, which causes
  `--strip-components=1` to strip `.` instead of the root directory. Always
  extract into staging first and hoist `<staging>/<single_root>` afterward.
- `src/desktop_entry.cr` & `src/asar_reader.cr`: `.desktop` discovery, path
  rewriting, custom entry generation, icon discovery/copying (including
  read-only Electron `resources/*.asar` icon extraction when no loose icons
  exist), `StartupWMClass` detection (included `.desktop` → Electron/VS Code
  `resources/app/product.json` and `package.json`, including inside
  `resources/*.asar` → executable basename → folder name) and
  `update-desktop-database` refresh. Always emit `StartupWMClass=` on both
  created and included `.desktop` entries so GNOME Shell / Wayland / X11 match
  running windows to the chosen icon in the taskbar and dock, not just the
  application launcher.
- `src/symlink_manager.cr`: scans executables directly in the install directory
  and `bin/`, skipping shared libraries and internal Chromium/Electron helper
  binaries (`chrome-sandbox`, `chrome_crashpad_handler`, `crashpad_handler`,
  `nacl_helper*`), and syncs symlinks without overwriting regular files.
- `src/post_install_dialog.cr`: post-install and edit dialog for `.desktop`
  launchers (preserving existing launchers by default on updates), icon picker
  with browse + drag-and-drop, editable `StartupWMClass` field and CLI symlink
  checkboxes with a tri-state parent select-all checkbox.
- `src/window.cr`: responsive 3-tab Adwaita UI (`Install`, `Installed` with
  instant search + `Ctrl+F` + per-app details/backups/rollback/history, and
  searchable/filterable `Log`).
- `src/app.cr`: `Adw::Application` with `Gio::ApplicationFlags::HandlesOpen`
  for file manager "Open With" integration; exercised directly in UI smoke
  tests via `window_factory=`.
- `src/gtk_runtime.cr`: keeps the GTK loop and GC finalizers on the original
  application thread and passes `ARGV` to `LibGio.g_application_run`; use this
  entry point instead of the generated `app.run`.
- `src/gtk_async.cr`: GC-safe wrappers for GTK4 `GAsyncReadyCallback` APIs
  (`Gtk::FileDialog#select_folder`, `#open`, `Gtk::FileLauncher#launch`,
  `Gtk::UriLauncher#launch`) that register boxed callbacks with
  `GICrystal::ClosureDataManager`.
- `src/updater.cr`: runtime detection (`AppImage`, `Flatpak`, `Native`),
  24-hour startup update cooldown, GitHub Releases API check (via host
  `curl`/`wget`/`python3` without OpenSSL linking), SHA-256 verification,
  atomic `$APPIMAGE` replacement (in-process or via `pkexec`), relaunch, and
  host GNOME Software / Discover detection for Flatpak builds.
- `src/source_builder.cr`: pro/contra source-archive detection (`CMake`,
  `Meson`, `Autotools`, `Make`, `Cargo`, `Go`, `Crystal`), host-aware build
  tool checks, unprivileged streaming builds with `DESTDIR` staging and
  in-tree fallback, README/INSTALL extraction, and failure log diagnostics.
- `src/subprocess_output.cr`: GIO child-process I/O (batch and streaming) for
  background workers. Do not use Crystal `Process.run`/`IO::Memory` pipes while
  GTK occupies the main thread; their copy fibers depend on the blocked default
  Crystal scheduler.
- `src/cli.cr`: headless command-line interface (`--version`, `--help`,
  `--list`/`list`, `info`, `inspect`, `discover`, `install`, `add`,
  `integrate`, `open`, `remove`, `uninstall`, `repair`, `backups`, `rollback`,
  `cleanup-backups`, `log`, `check-update`, `self-update`) dispatched before
  GTK initialization while preserving bare archive file arguments and
  GTK/GApplication flags for GUI launch.
- `src/i18n.cr`: gettext integration (`de` and `en` initially).
- `src/version.cr` & `src/metadata.cr`: application identity, version (read
  from `shard.yml` without requiring GResource in headless/spec builds) and
  embedded `GResource`.
- `spec/`: deterministic unit tests using temporary writable roots; never touch
  the developer's real `/opt`, `/usr/local/bin` or `~/.local/share`.
- `tests/ui_smoke.cr`: headless Xvfb end-to-end UI checks saving screenshots
  under `build/`.
- `scripts/`, `packaging/`, `tests/test_packaging.py`: pinned AppImage and
  Flatpak builds and verification tests.

Run `make setup` to install shards and generate GI bindings. Generated
bindings, executables, compiled `.mo` catalogs, `.gresource` bundles and build
outputs are ignored.

### Key engineering rules

- **Background work & GTK main loop:** Never use plain `spawn` for background
  tasks while GTK runs — Crystal's default scheduler is blocked inside
  `g_application_run`, so `spawn` fibers never execute. Use
  `Fiber::ExecutionContext::Isolated` with a `Channel` polled via
  `GLib.timeout` on the GTK main thread. For state shared between isolated
  contexts and the GTK thread, use `AtomicLock` (never fiber `Mutex` or
  `Sync::Mutex`, which call `Fiber.suspend`, and never `Thread::Mutex`, whose
  `PTHREAD_MUTEX_ERRORCHECK` raises `EPERM` if Crystal migrates a fiber across
  OS threads during I/O).
- **CLI parity & non-interactive automation:** Every capability and workflow
  added to the GUI must also be available through `src/cli.cr`. All CLI
  commands must support explicit flags/parameters to run fully non-interactively
  whenever all required options are supplied, so both scripts and AI agents can
  operate the tool without interactive prompts.
- **Pango markup safety:** Pass `use_markup: false` when constructing
  `Adw::ActionRow`, `Adw::EntryRow`, `Adw::ComboRow`, `Adw::ExpanderRow` and
  `Adw::SwitchRow` if titles or subtitles can contain `&`, `<` or `>` (including
  UI labels such as `"Format & Size"` or arbitrary archive/program names).
- **Search inputs:** `Gtk::SearchEntry#search_changed_signal` is debounced by
  GTK (150 ms). Connect `changed_signal` for instant in-memory filtering and
  deterministic UI smoke tests.
- **Bundled icons:** Embed all application icons in
  `data/archive-installer.gresource.xml` with application-specific names under
  `icons/scalable/actions/` and alias the app icon under
  `icons/scalable/apps/de.magynhard.ArchiveInstaller.svg` so window and About
  dialog icons resolve during `make run` without installing system-wide.
- **Localization workflow:** Keep English source strings in `translate(...)`
  calls and translate every language in `po/LINGUAS`. Always run
  `make generate_locales` **first** after adding or changing messages, then
  fill in the generated empty `msgstr ""` entries — never append duplicate
  `msgid` blocks manually before running `msgmerge`. Always verify with
  `make clean && make build` (which runs `msgfmt --check --check-format`)
  before reporting work as complete.
- **Version & metadata sync:** `shard.yml` is the version source; keep the
  newest AppStream release in `data/de.magynhard.ArchiveInstaller.metainfo.xml`
  synchronized. When changing dependencies, synchronize `packaging/sources.json`
  with `shard.lock`.

### Verification checks

Before presenting changes to the user, verify a clean build (`make clean &&
make build`) so `make run` is guaranteed to compile cleanly, and run all
relevant checks:

```sh
make clean && make build
make test
make test-packaging
crystal tool format --check src/ spec/ tests/*.cr
make validate-metadata
python3 scripts/packaging.py verify
make test-ui
git diff --check
```

Run `make test-ui` after UI changes; it generates screenshots under `build/`
that can be visually inspected.

## GTK4 Crystal binding conventions

### Golden rule for API lookups: do not guess

Crystal GTK4 bindings adapt method names and enforce strict types. Never infer
GTK method names from Python, C or Ruby. Inspect the generated Crystal classes
locally under `lib/gi-crystal/src/auto/gtk-4.0/`, `lib/gi-crystal/src/auto/adw-1/`
and `lib/gi-crystal/src/auto/gio-2.0/` before making a fix, for example:

```sh
rg 'def set_child|def child=' lib/gi-crystal/src/auto/gtk-4.0/
rg 'activated_signal' lib/gi-crystal/src/auto/adw-1/
```

### Required conventions

1. Use GTK4/libadwaita APIs only (`box.append`, `container.child =`,
   `Adw::Dialog`, `Adw::AlertDialog`, `Gtk::FileDialog`, `Gtk::FileLauncher`).
   Do not use deprecated GTK3 APIs (`pack_start`, `show_all`, synchronous
   `dialog.run`, `Gio::AppInfo.launch_default_for_uri`).
2. Connect generated signals with `_signal`, not string names:
   ```crystal
   button.clicked_signal.connect do
     # Handler
   end
   ```
3. `Gio::File#path` returns `Path?`, not `String?`; convert with `.try(&.to_s)`.
4. `GObject::Value#raw` does not unwrap boxed `Gdk::FileList` values from
   `Gtk::DropTarget#drop_signal`. Unwrap with `LibGObject.g_value_get_boxed` /
   `LibGObject.g_value_get_object` using explicit `:none` transfer wrappers.
5. `Gtk::Image` uses `img.from_file = path` (not `set_from_file`).
6. Never call `Adw::Breakpoint.new(condition)` (positional or `condition:`
   keyword — both dispatch to `self.new(condition)` which passes the boxed
   `Adw::BreakpointCondition` to transfer-full `adw_breakpoint_new` without
   copying it, causing a double-free when `BreakpointCondition#finalize` runs
   on GC). Always construct `bp = Adw::Breakpoint.new` and assign
   `bp.condition = ...` instead.
7. GTK4 is not thread-safe. Never touch widgets from background contexts. Pass
   results back to the GTK main loop via `Channel` + `GLib.timeout` or
   `GLib.idle_add` (returning `false` for one-shot callbacks).

After code changes run `crystal build src/archive-installer.cr --no-codegen`
(or `make build`). `src/main.cr` is not this project's entry point.

## Releases

When the user requests a release:

1. Inspect Git status/diff, remote state and existing tags/releases. Choose an
   unused numeric version (no `v` prefix).
2. Update `shard.yml`, add release notes to `CHANGELOG.md`, and add matching
   AppStream release notes in `data/de.magynhard.ArchiveInstaller.metainfo.xml`.
3. Run all verification checks above and test AppImage/Flatpak builds locally
   (`make appimage`, `make flatpak`).
4. Commit, create an annotated tag (`git tag -a <version> -m "Release <version>"`),
   and push (`git push origin master <version>`) only when explicitly requested
   by the user.
5. Publishing packages via CI (`.github/workflows/linux-packages.yml`) is
   triggered by a **published GitHub Release** (`release: types: [published]`),
   not by pushing `master` or the tag alone — pushing only runs the read-only
   build/test jobs. When the user wants to publish the release, remind them or
   create a non-prerelease GitHub Release on the pushed tag (`gh release create
   <version> --title <version> --notes-file ...`) so `release-assets` (AppImage
   + x86_64/aarch64 Flatpak bundles) and `flatpak-publish` (signed Flatpak
   repository when `FLATPAK_PUBLISH_ENABLED == 'true'`) run automatically.
