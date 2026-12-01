require "./spec_helper"
require "../src/archive_inspector"
require "../src/installer"
require "../src/source_builder"
require "../src/symlink_manager"

private def make_entry(path : String, is_dir : Bool = false, is_executable : Bool = false, size : UInt64 = 100_u64) : ArchiveInstaller::ArchiveEntry
  ArchiveInstaller::ArchiveEntry.new(
    path: path,
    size: is_dir ? 0_u64 : size,
    is_dir: is_dir,
    is_executable: is_executable,
    is_symlink: false,
    link_target: nil
  )
end

describe ArchiveInstaller::SourceBuilder do
  it "detects CMake source archives like blobby2 with High confidence even when .cpp/.h files have +x" do
    entries = [
      make_entry("blobby-1.1.1", is_dir: true),
      make_entry("blobby-1.1.1/CMakeLists.txt"),
      make_entry("blobby-1.1.1/README.md"),
      make_entry("blobby-1.1.1/INSTALL"),
      make_entry("blobby-1.1.1/src", is_dir: true),
      make_entry("blobby-1.1.1/src/main.cpp"),
      make_entry("blobby-1.1.1/src/BlobbyApp.cpp"),
      make_entry("blobby-1.1.1/src/BlobbyApp.h"),
      make_entry("blobby-1.1.1/deps/tinyxml/tinyxml2.cpp", is_executable: true),
      make_entry("blobby-1.1.1/deps/tinyxml/tinyxml2.h", is_executable: true),
      make_entry("blobby-1.1.1/linux/blobby.desktop"),
    ]

    info = ArchiveInstaller::SourceBuilder.detect(entries, "blobby-1.1.1", [] of String)
    info.should_not be_nil
    src = info.not_nil!
    src.confidence.should eq(ArchiveInstaller::SourceConfidence::High)
    src.likely_source?.should be_true
    src.build_system.should eq(ArchiveInstaller::BuildSystem::CMake)
    src.build_file.should eq("CMakeLists.txt")
    src.contra_reasons.should be_empty
    src.readme_files.should eq(["INSTALL", "README.md"])
    src.default_commands.should contain("CMAKE_INSTALL_PREFIX=\"$PREFIX\"")
    src.default_commands.should contain("DESTDIR=\"$STAGE\" cmake --install _build")
  end

  it "does not treat autotools ./configure helper script as a prebuilt binary" do
    entries = [
      make_entry("tool-1.0", is_dir: true),
      make_entry("tool-1.0/configure", is_executable: true),
      make_entry("tool-1.0/Makefile.in"),
      make_entry("tool-1.0/src", is_dir: true),
      make_entry("tool-1.0/src/tool.c"),
      make_entry("tool-1.0/src/util.c"),
      make_entry("tool-1.0/src/tool.h"),
    ]

    info = ArchiveInstaller::SourceBuilder.detect(entries, "tool-1.0", ["configure"])
    info.should_not be_nil
    src = info.not_nil!
    src.confidence.should eq(ArchiveInstaller::SourceConfidence::High)
    src.build_system.should eq(ArchiveInstaller::BuildSystem::Autotools)
    src.contra_reasons.should be_empty
  end

  it "classifies archives with both Makefile and prebuilt binaries/shared libs as Ambiguous" do
    entries = [
      make_entry("hybrid-1.0", is_dir: true),
      make_entry("hybrid-1.0/Makefile"),
      make_entry("hybrid-1.0/src", is_dir: true),
      make_entry("hybrid-1.0/src/app.c"),
      make_entry("hybrid-1.0/bin", is_dir: true),
      make_entry("hybrid-1.0/bin/hybrid", is_executable: true),
      make_entry("hybrid-1.0/lib/libhybrid.so.1"),
    ]

    info = ArchiveInstaller::SourceBuilder.detect(entries, "hybrid-1.0", ["bin/hybrid"])
    info.should_not be_nil
    src = info.not_nil!
    src.confidence.should eq(ArchiveInstaller::SourceConfidence::Ambiguous)
    src.likely_source?.should be_false
    src.buildable?.should be_true
    src.contra_reasons.should_not be_empty
  end

  it "returns nil for standard prebuilt archives without build descriptors" do
    entries = [
      make_entry("app-1.0", is_dir: true),
      make_entry("app-1.0/bin", is_dir: true),
      make_entry("app-1.0/bin/app", is_executable: true),
      make_entry("app-1.0/README.md"),
    ]

    ArchiveInstaller::SourceBuilder.detect(entries, "app-1.0", ["bin/app"]).should be_nil
  end

  it "diagnoses common missing build tools, CMake packages, pkg-config libs, and headers" do
    log = <<-LOG
      CMake Error at CMakeLists.txt:12 (find_package):
        Could NOT find Boost (missing: Boost_INCLUDE_DIR)
      No package 'physfs' found
      src/main.cpp:4:10: fatal error: SDL2/SDL.h: No such file or directory
      /usr/bin/ld: cannot find -lSDL2
      /bin/sh: 1: ninja: not found
    LOG

    hints = ArchiveInstaller::SourceBuilder.diagnose_failure(log)
    hints.should contain("Missing CMake dependency: Boost")
    hints.should contain("Missing pkg-config library: physfs")
    hints.should contain("Missing development header: SDL2/SDL.h")
    hints.should contain("Missing linker library: libSDL2")
    hints.should contain("Missing command: ninja")
  end

  it "builds a source archive unprivileged, stages via DESTDIR, and installs into opt_root" do
    SpecHelpers.with_temp_dir do |tmp|
      src_pkg = File.join(tmp, "pkg", "hello-src-1.2.0")
      Dir.mkdir_p(File.join(src_pkg, "src"))
      File.write(File.join(src_pkg, "src", "main.c"), "int main(void) { return 0; }\n")
      File.write(File.join(src_pkg, "src", "util.c"), "void util(void) {}\n")
      File.write(File.join(src_pkg, "src", "util.h"), "void util(void);\n")
      File.write(File.join(src_pkg, "README.md"), "Run make && make install\n")
      makefile = [
        "PREFIX ?= /usr/local",
        "all:",
        "\t@echo \"Building hello-src for $(PREFIX)\"",
        "\tprintf '#!/bin/sh\\necho \"hello from $(PREFIX)\"\\n' > hello-src",
        "\tchmod +x hello-src",
        "install: all",
        "\tmkdir -p \"$(DESTDIR)$(PREFIX)/bin\"",
        "\tcp hello-src \"$(DESTDIR)$(PREFIX)/bin/hello-src\"",
        "\tchmod +x \"$(DESTDIR)$(PREFIX)/bin/hello-src\"",
      ].join("\n") + "\n"
      File.write(File.join(src_pkg, "Makefile"), makefile)

      archive = File.join(tmp, "hello-src-1.2.0.tar.gz")
      Process.run("tar", ["-czf", archive, "-C", File.join(tmp, "pkg"), "hello-src-1.2.0"]).success?.should be_true

      info = ArchiveInstaller::ArchiveInspector.inspect(archive)
      info.source_project.should_not be_nil
      src = info.source_project.not_nil!
      src.likely_source?.should be_true
      src.build_system.should eq(ArchiveInstaller::BuildSystem::Make)

      opt_root = File.join(tmp, "opt")
      bin_dir = File.join(tmp, "bin")
      data_dir = File.join(tmp, "data")
      Dir.mkdir_p(opt_root)
      Dir.mkdir_p(bin_dir)

      store = ArchiveInstaller::StateStore.new(data_dir)
      installer = ArchiveInstaller::Installer.new(store, opt_root, bin_dir)
      target_path = installer.target_path_for("hello-src")

      streamed = String::Builder.new
      outcome = ArchiveInstaller::SourceBuilder.build(
        archive_path: info.archive_path,
        single_root: info.single_root_dir,
        folder_name: "hello-src",
        target_path: target_path,
        commands: src.default_commands
      ) do |chunk|
        streamed << chunk
      end

      begin
        outcome.succeeded.should be_true
        outcome.used_prefix_install.should be_true
        streamed.to_s.should contain("Building hello-src for #{target_path}")
        install_src = outcome.install_source_dir.not_nil!

        res = installer.install_built_directory(info, "hello-src", install_src)
        File.file?(File.join(res.target_path, "bin", "hello-src")).should be_true
        File.exists?(File.join(res.target_path, "Makefile")).should be_false

        symlink_mgr = ArchiveInstaller::SymlinkManager.new(installer.runner, bin_dir)
        execs = symlink_mgr.discover_executables(res.target_path)
        execs.map(&.name).should eq(["hello-src"])
      ensure
        ArchiveInstaller::SourceBuilder.cleanup_workspace(outcome.workspace_dir)
      end

      Dir.exists?(outcome.workspace_dir).should be_false
    end
  end

  it "preserves workspace on build failure so the user can inspect diagnostics and keep files in opt_root" do
    SpecHelpers.with_temp_dir do |tmp|
      src_pkg = File.join(tmp, "pkg", "broken-app-1.0")
      Dir.mkdir_p(File.join(src_pkg, "src"))
      File.write(File.join(src_pkg, "src", "main.cpp"), "#include <SDL2/SDL.h>\n")
      broken_mk = [
        "all:",
        "\t@echo \"src/main.cpp:1:10: fatal error: SDL2/SDL.h: No such file or directory\" >&2",
        "\t@exit 2",
      ].join("\n") + "\n"
      File.write(File.join(src_pkg, "Makefile"), broken_mk)

      archive = File.join(tmp, "broken-app-1.0.tar.gz")
      Process.run("tar", ["-czf", archive, "-C", File.join(tmp, "pkg"), "broken-app-1.0"]).success?.should be_true

      info = ArchiveInstaller::ArchiveInspector.inspect(archive)
      opt_root = File.join(tmp, "opt")
      bin_dir = File.join(tmp, "bin")
      data_dir = File.join(tmp, "data")
      Dir.mkdir_p(opt_root)

      store = ArchiveInstaller::StateStore.new(data_dir)
      installer = ArchiveInstaller::Installer.new(store, opt_root, bin_dir)
      target_path = installer.target_path_for("broken-app")

      outcome = ArchiveInstaller::SourceBuilder.build(
        archive_path: info.archive_path,
        single_root: info.single_root_dir,
        folder_name: "broken-app",
        target_path: target_path,
        commands: info.source_project.not_nil!.default_commands
      ) { |_| }

      begin
        outcome.succeeded.should be_false
        outcome.cancelled.should be_false
        outcome.hints.should contain("Missing development header: SDL2/SDL.h")
        Dir.exists?(outcome.src_dir).should be_true

        kept = installer.install_built_directory(info, "broken-app", outcome.src_dir)
        File.file?(File.join(kept.target_path, "Makefile")).should be_true
        File.file?(File.join(kept.target_path, "src", "main.cpp")).should be_true
        store.app("broken-app").should_not be_nil
      ensure
        ArchiveInstaller::SourceBuilder.cleanup_workspace(outcome.workspace_dir)
      end

      Dir.exists?(outcome.workspace_dir).should be_false
    end
  end

  it "formats required and missing build tools with human-readable labels" do
    all_present = ArchiveInstaller::SourceBuilder.check_tools(
      ArchiveInstaller::BuildSystem::CMake,
      "CMakeLists.txt",
      ->(cmd : String) { {"cmake", "make", "g++"}.includes?(cmd) }
    )
    all_present.all_available?.should be_true
    all_present.available.should eq(["CMake (cmake)", "GNU Make (make)", "C/C++ Compiler (g++)"])
    all_present.missing.should be_empty

    missing_cmake = ArchiveInstaller::SourceBuilder.check_tools(
      ArchiveInstaller::BuildSystem::CMake,
      "CMakeLists.txt",
      ->(cmd : String) { cmd == "make" }
    )
    missing_cmake.all_available?.should be_false
    missing_cmake.available.should eq(["GNU Make (make)"])
    missing_cmake.missing.should eq(["CMake (cmake)", "C/C++ Compiler (g++ / clang++)"])
  end

  it "detects Meson, Cargo, Go, and Crystal source archives" do
    meson_info = ArchiveInstaller::SourceBuilder.detect(
      [make_entry("m-1.0/meson.build"), make_entry("m-1.0/src/main.c"), make_entry("m-1.0/src/a.c"), make_entry("m-1.0/src/b.h")],
      "m-1.0",
      [] of String
    ).not_nil!
    meson_info.build_system.should eq(ArchiveInstaller::BuildSystem::Meson)
    meson_info.likely_source?.should be_true

    cargo_info = ArchiveInstaller::SourceBuilder.detect(
      [make_entry("r-1.0/Cargo.toml"), make_entry("r-1.0/src/main.rs"), make_entry("r-1.0/src/lib.rs"), make_entry("r-1.0/src/util.rs")],
      "r-1.0",
      [] of String
    ).not_nil!
    cargo_info.build_system.should eq(ArchiveInstaller::BuildSystem::Cargo)
    cargo_info.likely_source?.should be_true

    go_info = ArchiveInstaller::SourceBuilder.detect(
      [make_entry("g-1.0/go.mod"), make_entry("g-1.0/main.go"), make_entry("g-1.0/pkg/a.go"), make_entry("g-1.0/pkg/b.go")],
      "g-1.0",
      [] of String
    ).not_nil!
    go_info.build_system.should eq(ArchiveInstaller::BuildSystem::Go)
    go_info.likely_source?.should be_true

    cr_info = ArchiveInstaller::SourceBuilder.detect(
      [make_entry("c-1.0/shard.yml"), make_entry("c-1.0/src/app.cr"), make_entry("c-1.0/src/a.cr"), make_entry("c-1.0/src/b.cr")],
      "c-1.0",
      [] of String
    ).not_nil!
    cr_info.build_system.should eq(ArchiveInstaller::BuildSystem::Crystal)
    cr_info.likely_source?.should be_true
  end

  it "falls back to installing the built project directory when Makefile has no install target" do
    SpecHelpers.with_temp_dir do |tmp|
      src_pkg = File.join(tmp, "pkg", "in-tree-1.0")
      Dir.mkdir_p(File.join(src_pkg, "src"))
      File.write(File.join(src_pkg, "src", "main.c"), "int main(void) { return 0; }\n")
      File.write(File.join(src_pkg, "src", "a.c"), "int a = 1;\n")
      File.write(File.join(src_pkg, "src", "a.h"), "extern int a;\n")
      File.write(
        File.join(src_pkg, "Makefile"),
        [
          "all:",
          "\tprintf '#!/bin/sh\\necho in-tree\\n' > in-tree",
          "\tchmod +x in-tree",
        ].join("\n") + "\n"
      )

      archive = File.join(tmp, "in-tree-1.0.tar.gz")
      Process.run("tar", ["-czf", archive, "-C", File.join(tmp, "pkg"), "in-tree-1.0"]).success?.should be_true

      info = ArchiveInstaller::ArchiveInspector.inspect(archive)
      outcome = ArchiveInstaller::SourceBuilder.build(
        archive_path: info.archive_path,
        single_root: info.single_root_dir,
        folder_name: "in-tree",
        target_path: File.join(tmp, "opt", "in-tree"),
        commands: info.source_project.not_nil!.default_commands
      ) { |_| }

      begin
        outcome.succeeded.should be_true
        outcome.used_prefix_install.should be_false
        outcome.install_source_dir.should eq(outcome.src_dir)
        File.file?(File.join(outcome.src_dir, "in-tree")).should be_true
      ensure
        ArchiveInstaller::SourceBuilder.cleanup_workspace(outcome.workspace_dir)
      end
    end
  end

  it "detects Node.js/Electron monorepo source archives (like Insomnia) without claiming auto-build support" do
    entries = [
      make_entry("insomnia-core-13.5.0", is_dir: true),
      make_entry("insomnia-core-13.5.0/.github", is_dir: true),
      make_entry("insomnia-core-13.5.0/.gitignore"),
      make_entry("insomnia-core-13.5.0/package.json"),
      make_entry("insomnia-core-13.5.0/package-lock.json"),
      make_entry("insomnia-core-13.5.0/DEVELOPMENT.md"),
      make_entry("insomnia-core-13.5.0/README.md"),
      make_entry("insomnia-core-13.5.0/packages", is_dir: true),
      make_entry("insomnia-core-13.5.0/packages/insomnia/src/main.ts"),
      make_entry("insomnia-core-13.5.0/packages/insomnia/src/app.tsx"),
      make_entry("insomnia-core-13.5.0/packages/insomnia/src/util.ts"),
    ]

    src = ArchiveInstaller::SourceBuilder.detect(entries, "insomnia-core-13.5.0", [] of String).not_nil!
    src.confidence.should eq(ArchiveInstaller::SourceConfidence::High)
    src.likely_source?.should be_true
    src.build_system.should eq(ArchiveInstaller::BuildSystem::NodeJS)
    src.auto_build_supported?.should be_false
    src.readme_files.should eq(["DEVELOPMENT.md", "README.md"])
  end

  it "detects generic source repositories without a known build descriptor when zero executables exist" do
    entries = [
      make_entry("repo-1.0", is_dir: true),
      make_entry("repo-1.0/.gitignore"),
      make_entry("repo-1.0/src", is_dir: true),
      make_entry("repo-1.0/src/a.ts"),
      make_entry("repo-1.0/src/b.ts"),
      make_entry("repo-1.0/src/c.ts"),
      make_entry("repo-1.0/src/d.ts"),
      make_entry("repo-1.0/src/e.ts"),
    ]

    src = ArchiveInstaller::SourceBuilder.detect(entries, "repo-1.0", [] of String).not_nil!
    src.confidence.should eq(ArchiveInstaller::SourceConfidence::High)
    src.build_system.should eq(ArchiveInstaller::BuildSystem::UnknownSource)
    src.auto_build_supported?.should be_false
  end

  it "runs gi-crystal and excludes bin/gi-crystal in default Crystal build commands" do
    entries = [
      make_entry("app-1.0/shard.yml"),
      make_entry("app-1.0/src/app.cr"),
      make_entry("app-1.0/src/a.cr"),
      make_entry("app-1.0/src/b.cr"),
    ]

    src = ArchiveInstaller::SourceBuilder.detect(entries, "app-1.0", [] of String).not_nil!
    src.build_system.should eq(ArchiveInstaller::BuildSystem::Crystal)
    src.default_commands.should contain("shards install")
    src.default_commands.should contain("if [ -x bin/gi-crystal ]; then ./bin/gi-crystal; fi")
    src.default_commands.should contain("shards build --release")
    src.default_commands.should contain("! -name 'gi-crystal'")
  end

  it "uses a companion Makefile for Crystal projects with setup/build/install targets and checks Makefile tools" do
    entries = [
      make_entry("disk-view-0.1.4/shard.yml"),
      make_entry("disk-view-0.1.4/Makefile"),
      make_entry("disk-view-0.1.4/src/disk-view.cr"),
      make_entry("disk-view-0.1.4/src/window.cr"),
      make_entry("disk-view-0.1.4/src/i18n.cr"),
    ]

    makefile = <<-MK
    .PHONY: setup build install locales
    PREFIX ?= /usr/local
    DESTDIR ?=
    CRYSTAL_FLAGS ?=

    setup:
    \tshards install
    \t./bin/gi-crystal

    data/app.gresource: data/app.gresource.xml
    \tglib-compile-resources --sourcedir=data --target=$@ $<

    locales:
    \tmsgfmt --check po/de.po -o po/de.mo

    build: locales data/app.gresource
    \tcrystal build $(CRYSTAL_FLAGS) src/disk-view.cr -o bin/disk-view

    install: build
    \tinstall -Dm755 bin/disk-view "$(DESTDIR)$(PREFIX)/bin/disk-view"
    MK

    src = ArchiveInstaller::SourceBuilder.detect(
      entries,
      "disk-view-0.1.4",
      [] of String,
      makefile_content: makefile
    ).not_nil!

    src.build_system.should eq(ArchiveInstaller::BuildSystem::Crystal)
    src.default_commands.should eq(
      "make setup\nmake DESTDIR=\"$STAGE\" PREFIX=\"$PREFIX\" CRYSTAL_FLAGS=\"--release\" install"
    )
    src.pro_reasons.should contain("Makefile")

    tools = ArchiveInstaller::SourceBuilder.check_tools(
      src,
      ->(cmd : String) { cmd == "shards" || cmd == "crystal" || cmd == "make" }
    )
    tools.all_available?.should be_false
    tools.available.should contain("GNU Make (make)")
    tools.missing.should contain("GLib Resource Compiler (glib-compile-resources)")
    tools.missing.should contain("GNU Gettext (msgfmt)")
  end

  it "keeps the default shards recipe when a Crystal project's Makefile only defines non-build targets" do
    entries = [
      make_entry("lib-1.0/shard.yml"),
      make_entry("lib-1.0/Makefile"),
      make_entry("lib-1.0/src/main.cr"),
      make_entry("lib-1.0/src/a.cr"),
      make_entry("lib-1.0/src/b.cr"),
    ]

    makefile = <<-MK
    .PHONY: test format
    test:
    \tcrystal spec
    format:
    \tcrystal tool format
    MK

    src = ArchiveInstaller::SourceBuilder.detect(
      entries,
      "lib-1.0",
      [] of String,
      makefile_content: makefile
    ).not_nil!

    src.default_commands.should contain("shards install")
    src.default_commands.should contain("if [ -x bin/gi-crystal ]; then ./bin/gi-crystal; fi")
    src.extra_tool_requirements.should be_empty
  end

  it "diagnoses GI-Crystal binding and GIR typelib failures" do
    log = <<-LOG
    In lib/libadwaita/src/libadwaita.cr:2:11

     2 | GICrystal.require("Adw", "1")
                   ^------
    Namespace 'Adw' version '1' not found
    LOG

    hints = ArchiveInstaller::SourceBuilder.diagnose_failure(log)
    hints.any?(&.includes?("GI-Crystal bindings for Adw 1")).should be_true
    hints.any?(&.includes?("Missing GObject Introspection typelib/GIR: Adw 1")).should be_true
  end

  it "strips ANSI escape sequences and diagnoses Git LFS snapshot failures" do
    colored = "\e[31mCMake Error at CMakeLists.txt:96 (message):\n  Detected incomplete startup blend, likely due to missing Git LFS checkout.\n  Running \"make update\" or \"git lfs pull\" may resolve the issue.\n\e[0m"
    cleaned = ArchiveInstaller::SourceBuilder.strip_ansi(colored)
    cleaned.should_not contain("\e[")
    cleaned.should contain("CMake Error at CMakeLists.txt:96")

    hints = ArchiveInstaller::SourceBuilder.diagnose_failure(colored)
    hints.any?(&.includes?("Missing Git LFS files")).should be_true
  end

  it "flags source archives whose .gitattributes references Git LFS" do
    entries = [
      make_entry("blender-5.2.5/CMakeLists.txt"),
      make_entry("blender-5.2.5/.gitattributes"),
      make_entry("blender-5.2.5/source/main.cc"),
      make_entry("blender-5.2.5/source/a.cc"),
      make_entry("blender-5.2.5/source/b.h"),
    ]

    src = ArchiveInstaller::SourceBuilder.detect(
      entries,
      "blender-5.2.5",
      [] of String,
      gitattributes_content: "*.blend filter=lfs diff=lfs merge=lfs -text\n"
    ).not_nil!

    src.has_git_lfs?.should be_true
  end
end
