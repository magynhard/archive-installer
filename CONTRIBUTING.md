# Contributing

## Development setup

Building from source requires Crystal **1.21+**, Shards, GTK **4.12+**, libadwaita **1.5+**, GObject Introspection, gettext, pkg-config, `tar`, Polkit (`pkexec`), and C build tools.

```sh
make setup
make run
```

`make setup` installs shard dependencies and generates the GTK4/libadwaita bindings. `make build` builds `bin/archive-installer`; `make install PREFIX="$HOME/.local"` installs it for your user.

## Checks

```sh
make test
make test-packaging
crystal tool format --check src/ spec/ tests/*.cr
make validate-metadata
python3 scripts/packaging.py verify
make build
make test-ui
git diff --check
```

UI smoke tests require Xvfb (`xvfb-run`) and `dbus-run-session`, and save screenshots under `build/`.
After editing translatable strings, run `make generate_locales` and update the `.po` files under `po/`.
