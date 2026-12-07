#!/usr/bin/env bash
set -euo pipefail
cd /src
version="$(python3 scripts/packaging.py version)"
export DESTDIR=/work/AppDir
bash scripts/offline-build.sh /usr
desktop="$DESTDIR/usr/share/applications/de.magynhard.ArchiveInstaller.desktop"
icon="$DESTDIR/usr/share/icons/hicolor/scalable/apps/de.magynhard.ArchiveInstaller.svg"
desktop-file-validate "$desktop"
appstreamcli validate --no-net "$DESTDIR/usr/share/metainfo/de.magynhard.ArchiveInstaller.metainfo.xml"
export APPIMAGE_EXTRACT_AND_RUN=1 DEPLOY_GTK_VERSION=4 NO_STRIP=1
linuxdeploy.AppImage --appdir "$DESTDIR" --desktop-file "$desktop" --icon-file "$icon" \
    --library /usr/lib/x86_64-linux-gnu/libadwaita-1.so.0 \
    --library /usr/lib/x86_64-linux-gnu/libgtk-4.so.1 \
    --plugin gtk
install -m755 packaging/appimage/gtk-runtime.sh "$DESTDIR/apprun-hooks/linuxdeploy-plugin-gtk.sh"
mkdir -p "$DESTDIR/usr/lib/gio/modules" "$DESTDIR/usr/share/icons" /output
install -m755 /usr/lib/x86_64-linux-gnu/gio/modules/libdconfsettings.so "$DESTDIR/usr/lib/gio/modules/"
gio-querymodules "$DESTDIR/usr/lib/gio/modules"
cp -a /usr/share/icons/Adwaita "$DESTDIR/usr/share/icons/"
for language in $(<po/LINGUAS); do
    for domain in gtk40 libadwaita glib20; do
        catalog="/usr/share/locale/$language/LC_MESSAGES/$domain.mo"
        if [[ -f "$catalog" ]]; then
            install -Dm644 "$catalog" "$DESTDIR/usr/share/locale/$language/LC_MESSAGES/$domain.mo"
        fi
    done
done
for directory in /usr/share/doc/*; do
    if [[ -f "$directory/copyright" ]]; then
        install -Dm644 "$directory/copyright" "$DESTDIR/usr/share/licenses/de.magynhard.ArchiveInstaller/system/$(basename "$directory").copyright"
    fi
done
dpkg-query -W > "$DESTDIR/usr/share/licenses/de.magynhard.ArchiveInstaller/build-packages.txt"
cp packaging/sources.json "$DESTDIR/usr/share/licenses/de.magynhard.ArchiveInstaller/sources.json"
export LDAI_OUTPUT="/output/Archive_Installer-${version}-x86_64.AppImage"
export LDAI_RUNTIME_FILE=/opt/tools/runtime-x86_64
linuxdeploy.AppImage --appdir "$DESTDIR" --library "$DESTDIR/usr/lib/gio/modules/libdconfsettings.so"
# Let the bundled .NET host and runtime resolve AppImage GTK4/libadwaita libs in ../lib.
patchelf --set-rpath '$ORIGIN:$ORIGIN/..' \
    "$DESTDIR/usr/lib/archive-installer/archive-installer" \
    "$DESTDIR/usr/lib/archive-installer/libcoreclr.so"
linuxdeploy.AppImage --appdir "$DESTDIR" --output appimage
# Smoke-test the produced AppImage CLI before publishing it.
test "$("$LDAI_OUTPUT" --version)" = "Archive Installer ${version}"
cd /output
sha256sum "Archive_Installer-${version}-x86_64.AppImage" > "Archive_Installer-${version}-x86_64.AppImage.sha256"
chown -R "${OUTPUT_UID:-0}:${OUTPUT_GID:-0}" /output
