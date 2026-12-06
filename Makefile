.PHONY: setup build publish run test test-ui format clean install install-bundle install-data uninstall locales generate_locales validate-metadata appimage flatpak test-packaging

PREFIX ?= /usr/local
DESTDIR ?=
CONFIGURATION ?= Debug
RID ?= linux-$(shell uname -m | sed 's/x86_64/x64/; s/aarch64/arm64/')
SELF_CONTAINED ?= true
PUBLISH_TRIMMED ?= true
NUGET_SOURCE ?=
APP_ID = de.magynhard.ArchiveInstaller
LANGUAGES = $(strip $(file <po/LINGUAS))
MO_FILES = $(foreach lang,$(LANGUAGES),po/$(lang)/LC_MESSAGES/$(APP_ID).mo)

ifeq ($(SELF_CONTAINED),true)
ifeq ($(PUBLISH_TRIMMED),true)
TRIM_FLAGS = -p:PublishTrimmed=true -p:TrimMode=partial \
	-p:DebuggerSupport=false -p:EnableUnsafeBinaryFormatterSerialization=false \
	-p:EventSourceSupport=false -p:HttpActivityPropagationSupport=false \
	-p:MetadataUpdaterSupport=false -p:MetricsSupport=false
endif
endif

PUBLISH_EXTRA_FLAGS = $(if $(NUGET_SOURCE),--source "$(NUGET_SOURCE)")

setup:
	dotnet restore ArchiveInstaller.sln $(PUBLISH_EXTRA_FLAGS)

data/archive-installer.gresource: data/archive-installer.gresource.xml $(wildcard data/icons/*.svg)
	glib-compile-resources --sourcedir=data --target=$@ $<

build: locales data/archive-installer.gresource
	dotnet build ArchiveInstaller.sln -c $(CONFIGURATION)

publish: locales data/archive-installer.gresource
	mkdir -p bin
	dotnet publish src/ArchiveInstaller/ArchiveInstaller.csproj -c Release -r $(RID) --self-contained $(SELF_CONTAINED) \
		$(PUBLISH_EXTRA_FLAGS) \
		-p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true \
		-p:DebugType=none -p:DebugSymbols=false $(TRIM_FLAGS) -o build/publish
	install -Dm755 build/publish/archive-installer bin/archive-installer

run: build
	dotnet run --no-build -c $(CONFIGURATION) --project src/ArchiveInstaller/ArchiveInstaller.csproj

test: locales
	dotnet test tests/ArchiveInstaller.Tests/ArchiveInstaller.Tests.csproj -c $(CONFIGURATION)

test-ui: locales data/archive-installer.gresource
	mkdir -p build
	dotnet build tests/ArchiveInstaller.SmokeTests/ArchiveInstaller.SmokeTests.csproj -c $(CONFIGURATION)
	dbus-run-session -- xvfb-run -a -s "-screen 0 1920x1200x24" env GDK_BACKEND=x11 GDK_SCALE=1 GDK_DPI_SCALE=1 GSK_RENDERER=cairo GTK_A11Y=none LANGUAGE=en dotnet run --no-build -c $(CONFIGURATION) --project tests/ArchiveInstaller.SmokeTests/ArchiveInstaller.SmokeTests.csproj

format:
	dotnet format ArchiveInstaller.sln

clean:
	dotnet clean ArchiveInstaller.sln
	rm -rf bin/archive-installer build/publish build/bundle
	rm -f data/archive-installer.gresource $(MO_FILES)

locales: $(MO_FILES)

po/%/LC_MESSAGES/$(APP_ID).mo: po/%/LC_MESSAGES/$(APP_ID).po
	msgfmt --check --check-format $< -o $@

generate_locales:
	xgettext --from-code=UTF-8 --language=C# --keyword=T --keyword=Translate --package-name="Archive Installer" --msgid-bugs-address="https://github.com/magynhard/archive-installer/issues" --copyright-holder="Matthäus J. N. Beyrle" --files-from=po/POTFILES -o po/$(APP_ID).pot
	@for lang in $(LANGUAGES); do \
		msgmerge --update --backup=none --no-fuzzy-matching "po/$$lang/LC_MESSAGES/$(APP_ID).po" "po/$(APP_ID).pot" || exit $$?; \
	done

install-data: locales
	install -Dm644 data/$(APP_ID).desktop "$(DESTDIR)$(PREFIX)/share/applications/$(APP_ID).desktop"
	install -Dm644 data/$(APP_ID).metainfo.xml "$(DESTDIR)$(PREFIX)/share/metainfo/$(APP_ID).metainfo.xml"
	install -Dm644 data/$(APP_ID).policy "$(DESTDIR)$(PREFIX)/share/polkit-1/actions/$(APP_ID).policy"
	install -Dm644 data/icons/$(APP_ID).svg "$(DESTDIR)$(PREFIX)/share/icons/hicolor/scalable/apps/$(APP_ID).svg"
	install -Dm644 LICENSE "$(DESTDIR)$(PREFIX)/share/licenses/$(APP_ID)/LICENSE"
	@for lang in $(LANGUAGES); do \
		install -Dm644 "po/$$lang/LC_MESSAGES/$(APP_ID).mo" "$(DESTDIR)$(PREFIX)/share/locale/$$lang/LC_MESSAGES/$(APP_ID).mo" || exit $$?; \
	done

install: publish install-data
	install -Dm755 bin/archive-installer "$(DESTDIR)$(PREFIX)/bin/archive-installer"

install-bundle: locales data/archive-installer.gresource install-data
	rm -rf build/bundle
	dotnet publish src/ArchiveInstaller/ArchiveInstaller.csproj -c Release -r $(RID) --self-contained $(SELF_CONTAINED) \
		$(PUBLISH_EXTRA_FLAGS) \
		-p:PublishSingleFile=false -p:DebugType=none -p:DebugSymbols=false $(TRIM_FLAGS) -o build/bundle
	rm -f build/bundle/libcoreclrtraceptprovider.so
	rm -rf "$(DESTDIR)$(PREFIX)/lib/archive-installer"
	mkdir -p "$(DESTDIR)$(PREFIX)/lib/archive-installer" "$(DESTDIR)$(PREFIX)/bin"
	cp -a build/bundle/. "$(DESTDIR)$(PREFIX)/lib/archive-installer/"
	chmod 755 "$(DESTDIR)$(PREFIX)/lib/archive-installer/archive-installer"
	ln -sfn ../lib/archive-installer/archive-installer "$(DESTDIR)$(PREFIX)/bin/archive-installer"

uninstall:
	rm -rf "$(DESTDIR)$(PREFIX)/lib/archive-installer"
	rm -f "$(DESTDIR)$(PREFIX)/bin/archive-installer" "$(DESTDIR)$(PREFIX)/share/applications/$(APP_ID).desktop" "$(DESTDIR)$(PREFIX)/share/metainfo/$(APP_ID).metainfo.xml" "$(DESTDIR)$(PREFIX)/share/polkit-1/actions/$(APP_ID).policy" "$(DESTDIR)$(PREFIX)/share/icons/hicolor/scalable/apps/$(APP_ID).svg" "$(DESTDIR)$(PREFIX)/share/licenses/$(APP_ID)/LICENSE"
	@for lang in $(LANGUAGES); do \
		rm -f "$(DESTDIR)$(PREFIX)/share/locale/$$lang/LC_MESSAGES/$(APP_ID).mo" || exit $$?; \
	done

validate-metadata:
	desktop-file-validate data/$(APP_ID).desktop
	appstreamcli validate --no-net --pedantic data/$(APP_ID).metainfo.xml

appimage:
	bash scripts/build-appimage.sh

flatpak:
	bash scripts/build-flatpak.sh

test-packaging:
	python3 -m unittest discover -s tests -v
