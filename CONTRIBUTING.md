# Contributing

## Development setup

Building from source requires the **.NET 10 SDK**, GTK **4.12+**, libadwaita **1.5+**, `glib-compile-resources`, `gettext`, `tar`, `python3`, and Polkit (`pkexec`).

```sh
make setup
make run
```

`make setup` restores NuGet dependencies. `make build` compiles the solution and locale catalogs; `make publish` produces a trimmed self-contained binary at `bin/archive-installer`; `make install PREFIX="$HOME/.local"` installs it for your user.

## Checks

```sh
make test
make test-packaging
dotnet format ArchiveInstaller.sln --verify-no-changes
make validate-metadata
python3 scripts/packaging.py verify
make clean && make build
make test-ui
git diff --check
```

UI smoke tests require Xvfb (`xvfb-run`) and `dbus-run-session`, and save screenshots under `build/`.
After editing translatable strings, run `make generate_locales` and update the `.po` files under `po/`.
