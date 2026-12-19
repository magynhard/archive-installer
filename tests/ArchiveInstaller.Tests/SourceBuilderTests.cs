using System.Text;
using ArchiveInstaller.Core;
using Xunit;

namespace ArchiveInstaller.Tests;

public sealed class SourceBuilderTests
{
    private static ArchiveEntry MakeEntry(string path, bool isDir = false, bool isExecutable = false, ulong size = 100) =>
        new(path, isDir ? 0UL : size, isDir, isExecutable, false, null);

    [Fact]
    public void DetectsCMakeSourceArchiveWithHighConfidence()
    {
        List<ArchiveEntry> entries =
        [
            MakeEntry("blobby-1.1.1", isDir: true),
            MakeEntry("blobby-1.1.1/CMakeLists.txt"),
            MakeEntry("blobby-1.1.1/README.md"),
            MakeEntry("blobby-1.1.1/INSTALL"),
            MakeEntry("blobby-1.1.1/src", isDir: true),
            MakeEntry("blobby-1.1.1/src/main.cpp"),
            MakeEntry("blobby-1.1.1/src/BlobbyApp.cpp"),
            MakeEntry("blobby-1.1.1/src/BlobbyApp.h"),
            MakeEntry("blobby-1.1.1/deps/tinyxml/tinyxml2.cpp", isExecutable: true),
            MakeEntry("blobby-1.1.1/deps/tinyxml/tinyxml2.h", isExecutable: true),
            MakeEntry("blobby-1.1.1/linux/blobby.desktop"),
        ];

        var src = SourceBuilder.Detect(entries, "blobby-1.1.1", []);
        Assert.NotNull(src);
        Assert.Equal(SourceConfidence.High, src.Confidence);
        Assert.True(src.IsLikelySource);
        Assert.Equal(BuildSystem.CMake, src.BuildSystem);
        Assert.Equal("CMakeLists.txt", src.BuildFile);
        Assert.Empty(src.ContraReasons);
        Assert.Equal(["INSTALL", "README.md"], src.ReadmeFiles);
        Assert.Contains("CMAKE_INSTALL_PREFIX=\"$PREFIX\"", src.DefaultCommands, StringComparison.Ordinal);
        Assert.Contains("DESTDIR=\"$STAGE\" cmake --install _build", src.DefaultCommands, StringComparison.Ordinal);
    }

    [Fact]
    public void DoesNotTreatConfigureHelperAsPrebuiltBinary()
    {
        List<ArchiveEntry> entries =
        [
            MakeEntry("tool-1.0", isDir: true),
            MakeEntry("tool-1.0/configure", isExecutable: true),
            MakeEntry("tool-1.0/Makefile.in"),
            MakeEntry("tool-1.0/src", isDir: true),
            MakeEntry("tool-1.0/src/tool.c"),
            MakeEntry("tool-1.0/src/util.c"),
            MakeEntry("tool-1.0/src/tool.h"),
        ];

        var src = SourceBuilder.Detect(entries, "tool-1.0", ["configure"]);
        Assert.NotNull(src);
        Assert.Equal(SourceConfidence.High, src.Confidence);
        Assert.Equal(BuildSystem.Autotools, src.BuildSystem);
        Assert.Empty(src.ContraReasons);
    }

    [Fact]
    public void ClassifiesHybridArchiveAsAmbiguous()
    {
        List<ArchiveEntry> entries =
        [
            MakeEntry("hybrid-1.0", isDir: true),
            MakeEntry("hybrid-1.0/Makefile"),
            MakeEntry("hybrid-1.0/src", isDir: true),
            MakeEntry("hybrid-1.0/src/app.c"),
            MakeEntry("hybrid-1.0/bin", isDir: true),
            MakeEntry("hybrid-1.0/bin/hybrid", isExecutable: true),
            MakeEntry("hybrid-1.0/lib/libhybrid.so.1"),
        ];

        var src = SourceBuilder.Detect(entries, "hybrid-1.0", ["bin/hybrid"]);
        Assert.NotNull(src);
        Assert.Equal(SourceConfidence.Ambiguous, src.Confidence);
        Assert.False(src.IsLikelySource);
        Assert.True(src.IsBuildable);
        Assert.NotEmpty(src.ContraReasons);
    }

    [Fact]
    public void ReturnsNullForStandardPrebuiltArchives()
    {
        List<ArchiveEntry> entries =
        [
            MakeEntry("app-1.0", isDir: true),
            MakeEntry("app-1.0/bin", isDir: true),
            MakeEntry("app-1.0/bin/app", isExecutable: true),
            MakeEntry("app-1.0/README.md"),
        ];

        Assert.Null(SourceBuilder.Detect(entries, "app-1.0", ["bin/app"]));
    }

    [Fact]
    public void DiagnosesCommonBuildFailures()
    {
        const string log = """
            CMake Error at CMakeLists.txt:12 (find_package):
              Could NOT find Boost (missing: Boost_INCLUDE_DIR)
            No package 'physfs' found
            src/main.cpp:4:10: fatal error: SDL2/SDL.h: No such file or directory
            /usr/bin/ld: cannot find -lSDL2
            /bin/sh: 1: ninja: not found
            """;

        var hints = SourceBuilder.DiagnoseFailure(log);
        Assert.Contains("Missing CMake dependency: Boost", hints);
        Assert.Contains("Missing pkg-config library: physfs", hints);
        Assert.Contains("Missing development header: SDL2/SDL.h", hints);
        Assert.Contains("Missing linker library: libSDL2", hints);
        Assert.Contains("Missing command: ninja", hints);
    }

    [Fact]
    public void BuildsUnprivilegedStagesViaDestdirAndInstallsIntoOptRoot()
    {
        TestHelpers.WithTempDir(tmp =>
        {
            var srcPkg = Path.Combine(tmp, "pkg", "hello-src-1.2.0");
            Directory.CreateDirectory(Path.Combine(srcPkg, "src"));
            File.WriteAllText(Path.Combine(srcPkg, "src", "main.c"), "int main(void) { return 0; }\n");
            File.WriteAllText(Path.Combine(srcPkg, "src", "util.c"), "void util(void) {}\n");
            File.WriteAllText(Path.Combine(srcPkg, "src", "util.h"), "void util(void);\n");
            File.WriteAllText(Path.Combine(srcPkg, "README.md"), "Run make && make install\n");
            File.WriteAllText(Path.Combine(srcPkg, "Makefile"), string.Join('\n',
            [
                "PREFIX ?= /usr/local",
                "all:",
                "\t@echo \"Building hello-src for $(PREFIX)\"",
                "\tprintf '#!/bin/sh\\necho \"hello from $(PREFIX)\"\\n' > hello-src",
                "\tchmod +x hello-src",
                "install: all",
                "\tmkdir -p \"$(DESTDIR)$(PREFIX)/bin\"",
                "\tcp hello-src \"$(DESTDIR)$(PREFIX)/bin/hello-src\"",
                "\tchmod +x \"$(DESTDIR)$(PREFIX)/bin/hello-src\"",
            ]) + "\n");

            var archive = TestHelpers.CreateTarArchive(Path.Combine(tmp, "hello-src-1.2.0.tar.gz"), Path.Combine(tmp, "pkg"), "gz", "hello-src-1.2.0");
            var info = ArchiveInspector.Inspect(archive);
            Assert.NotNull(info.SourceProject);
            Assert.True(info.SourceProject.IsLikelySource);
            Assert.Equal(BuildSystem.Make, info.SourceProject.BuildSystem);

            var optRoot = Path.Combine(tmp, "opt");
            var binDir = Path.Combine(tmp, "bin");
            var dataDir = Path.Combine(tmp, "data");
            Directory.CreateDirectory(optRoot);
            Directory.CreateDirectory(binDir);

            var store = new StateStore(dataDir, migrateLegacy: false);
            var installer = new Installer(store, optRoot, binDir);
            var targetPath = installer.TargetPathFor("hello-src");

            var streamed = new StringBuilder();
            var outcome = SourceBuilder.Build(info.ArchivePath, info.SingleRootDir, "hello-src", targetPath, info.SourceProject.DefaultCommands, chunk => streamed.Append(chunk));
            try
            {
                Assert.True(outcome.Succeeded);
                Assert.True(outcome.UsedPrefixInstall);
                Assert.Contains($"Building hello-src for {targetPath}", streamed.ToString(), StringComparison.Ordinal);

                var res = installer.InstallBuiltDirectory(info, "hello-src", outcome.InstallSourceDir!);
                Assert.True(File.Exists(Path.Combine(res.TargetPath, "bin", "hello-src")));
                Assert.False(File.Exists(Path.Combine(res.TargetPath, "Makefile")));

                var symlinkMgr = new SymlinkManager(installer.Runner, binDir);
                Assert.Equal(["hello-src"], symlinkMgr.DiscoverExecutables(res.TargetPath).Select(e => e.Name).ToList());
            }
            finally
            {
                SourceBuilder.CleanupWorkspace(outcome.WorkspaceDir);
            }

            Assert.False(Directory.Exists(outcome.WorkspaceDir));
        });
    }

    [Fact]
    public void PreservesWorkspaceOnBuildFailureAndAllowsKeepingInOptRoot()
    {
        TestHelpers.WithTempDir(tmp =>
        {
            var srcPkg = Path.Combine(tmp, "pkg", "broken-app-1.0");
            Directory.CreateDirectory(Path.Combine(srcPkg, "src"));
            File.WriteAllText(Path.Combine(srcPkg, "src", "main.cpp"), "#include <SDL2/SDL.h>\n");
            File.WriteAllText(Path.Combine(srcPkg, "Makefile"),
                "all:\n\t@echo \"src/main.cpp:1:10: fatal error: SDL2/SDL.h: No such file or directory\" >&2\n\t@exit 2\n");

            var archive = TestHelpers.CreateTarArchive(Path.Combine(tmp, "broken-app-1.0.tar.gz"), Path.Combine(tmp, "pkg"), "gz", "broken-app-1.0");
            var info = ArchiveInspector.Inspect(archive);

            var optRoot = Path.Combine(tmp, "opt");
            var binDir = Path.Combine(tmp, "bin");
            var dataDir = Path.Combine(tmp, "data");
            Directory.CreateDirectory(optRoot);

            var store = new StateStore(dataDir, migrateLegacy: false);
            var installer = new Installer(store, optRoot, binDir);
            var targetPath = installer.TargetPathFor("broken-app");

            var outcome = SourceBuilder.Build(info.ArchivePath, info.SingleRootDir, "broken-app", targetPath, info.SourceProject!.DefaultCommands, _ => { });
            try
            {
                Assert.False(outcome.Succeeded);
                Assert.False(outcome.Cancelled);
                Assert.Contains("Missing development header: SDL2/SDL.h", outcome.Hints);
                Assert.True(Directory.Exists(outcome.SrcDir));

                var kept = installer.InstallBuiltDirectory(info, "broken-app", outcome.SrcDir);
                Assert.True(File.Exists(Path.Combine(kept.TargetPath, "Makefile")));
                Assert.True(File.Exists(Path.Combine(kept.TargetPath, "src", "main.cpp")));
                Assert.NotNull(store.App("broken-app"));
            }
            finally
            {
                SourceBuilder.CleanupWorkspace(outcome.WorkspaceDir);
            }

            Assert.False(Directory.Exists(outcome.WorkspaceDir));
        });
    }

    [Fact]
    public void FormatsBuildToolsWithHumanReadableLabels()
    {
        var allPresent = SourceBuilder.CheckTools(BuildSystem.CMake, "CMakeLists.txt", cmd => cmd is "cmake" or "make" or "g++");
        Assert.True(allPresent.AllAvailable);
        Assert.Equal(["CMake (cmake)", "GNU Make (make)", "C/C++ Compiler (g++)"], allPresent.Available);
        Assert.Empty(allPresent.Missing);

        var missingCMake = SourceBuilder.CheckTools(BuildSystem.CMake, "CMakeLists.txt", cmd => cmd == "make");
        Assert.False(missingCMake.AllAvailable);
        Assert.Equal(["GNU Make (make)"], missingCMake.Available);
        Assert.Equal(["CMake (cmake)", "C/C++ Compiler (g++ / clang++)"], missingCMake.Missing);
    }

    [Fact]
    public void DetectsMesonCargoGoCrystalNodeJsAndUnknownSourceRepos()
    {
        var meson = SourceBuilder.Detect([MakeEntry("m-1.0/meson.build"), MakeEntry("m-1.0/src/main.c"), MakeEntry("m-1.0/src/a.c"), MakeEntry("m-1.0/src/b.h")], "m-1.0", [])!;
        Assert.Equal(BuildSystem.Meson, meson.BuildSystem);
        Assert.True(meson.IsLikelySource);

        var cargo = SourceBuilder.Detect([MakeEntry("r-1.0/Cargo.toml"), MakeEntry("r-1.0/src/main.rs"), MakeEntry("r-1.0/src/lib.rs"), MakeEntry("r-1.0/src/util.rs")], "r-1.0", [])!;
        Assert.Equal(BuildSystem.Cargo, cargo.BuildSystem);
        Assert.True(cargo.IsLikelySource);

        var go = SourceBuilder.Detect([MakeEntry("g-1.0/go.mod"), MakeEntry("g-1.0/main.go"), MakeEntry("g-1.0/pkg/a.go"), MakeEntry("g-1.0/pkg/b.go")], "g-1.0", [])!;
        Assert.Equal(BuildSystem.Go, go.BuildSystem);
        Assert.True(go.IsLikelySource);

        var cr = SourceBuilder.Detect([MakeEntry("c-1.0/shard.yml"), MakeEntry("c-1.0/src/app.cr"), MakeEntry("c-1.0/src/a.cr"), MakeEntry("c-1.0/src/b.cr")], "c-1.0", [])!;
        Assert.Equal(BuildSystem.Crystal, cr.BuildSystem);
        Assert.Contains("if [ -x bin/gi-crystal ]; then ./bin/gi-crystal; fi", cr.DefaultCommands, StringComparison.Ordinal);
        Assert.Contains("! -name 'gi-crystal'", cr.DefaultCommands, StringComparison.Ordinal);

        var node = SourceBuilder.Detect([
            MakeEntry("insomnia-core-13.5.0", isDir: true),
            MakeEntry("insomnia-core-13.5.0/.github", isDir: true),
            MakeEntry("insomnia-core-13.5.0/.gitignore"),
            MakeEntry("insomnia-core-13.5.0/package.json"),
            MakeEntry("insomnia-core-13.5.0/DEVELOPMENT.md"),
            MakeEntry("insomnia-core-13.5.0/README.md"),
            MakeEntry("insomnia-core-13.5.0/packages", isDir: true),
            MakeEntry("insomnia-core-13.5.0/packages/insomnia/src/main.ts"),
            MakeEntry("insomnia-core-13.5.0/packages/insomnia/src/app.tsx"),
            MakeEntry("insomnia-core-13.5.0/packages/insomnia/src/util.ts"),
        ], "insomnia-core-13.5.0", [])!;
        Assert.Equal(BuildSystem.NodeJS, node.BuildSystem);
        Assert.False(node.IsAutoBuildSupported);
        Assert.Equal(["DEVELOPMENT.md", "README.md"], node.ReadmeFiles);

        var unknown = SourceBuilder.Detect([
            MakeEntry("repo-1.0", isDir: true),
            MakeEntry("repo-1.0/.gitignore"),
            MakeEntry("repo-1.0/src", isDir: true),
            MakeEntry("repo-1.0/src/a.ts"),
            MakeEntry("repo-1.0/src/b.ts"),
            MakeEntry("repo-1.0/src/c.ts"),
            MakeEntry("repo-1.0/src/d.ts"),
            MakeEntry("repo-1.0/src/e.ts"),
        ], "repo-1.0", [])!;
        Assert.Equal(BuildSystem.UnknownSource, unknown.BuildSystem);
        Assert.False(unknown.IsAutoBuildSupported);
    }

    [Fact]
    public void FallsBackToInTreeDirectoryWhenMakefileHasNoInstallTarget()
    {
        TestHelpers.WithTempDir(tmp =>
        {
            var srcPkg = Path.Combine(tmp, "pkg", "in-tree-1.0");
            Directory.CreateDirectory(Path.Combine(srcPkg, "src"));
            File.WriteAllText(Path.Combine(srcPkg, "src", "main.c"), "int main(void) { return 0; }\n");
            File.WriteAllText(Path.Combine(srcPkg, "src", "a.c"), "int a = 1;\n");
            File.WriteAllText(Path.Combine(srcPkg, "src", "a.h"), "extern int a;\n");
            File.WriteAllText(Path.Combine(srcPkg, "Makefile"),
                "all:\n\tprintf '#!/bin/sh\\necho in-tree\\n' > in-tree\n\tchmod +x in-tree\n");

            var archive = TestHelpers.CreateTarArchive(Path.Combine(tmp, "in-tree-1.0.tar.gz"), Path.Combine(tmp, "pkg"), "gz", "in-tree-1.0");
            var info = ArchiveInspector.Inspect(archive);
            var outcome = SourceBuilder.Build(info.ArchivePath, info.SingleRootDir, "in-tree", Path.Combine(tmp, "opt", "in-tree"), info.SourceProject!.DefaultCommands, _ => { });
            try
            {
                Assert.True(outcome.Succeeded);
                Assert.False(outcome.UsedPrefixInstall);
                Assert.Equal(outcome.SrcDir, outcome.InstallSourceDir);
                Assert.True(File.Exists(Path.Combine(outcome.SrcDir, "in-tree")));
            }
            finally
            {
                SourceBuilder.CleanupWorkspace(outcome.WorkspaceDir);
            }
        });
    }

    [Fact]
    public void UsesCompanionMakefileForCrystalProjectsAndDiagnosesGiAndGitLfs()
    {
        List<ArchiveEntry> entries =
        [
            MakeEntry("disk-view-0.1.4/shard.yml"),
            MakeEntry("disk-view-0.1.4/Makefile"),
            MakeEntry("disk-view-0.1.4/src/disk-view.cr"),
            MakeEntry("disk-view-0.1.4/src/window.cr"),
            MakeEntry("disk-view-0.1.4/src/i18n.cr"),
        ];

        const string makefile = """
            .PHONY: setup build install locales
            PREFIX ?= /usr/local
            DESTDIR ?=
            CRYSTAL_FLAGS ?=

            setup:
            	shards install
            	./bin/gi-crystal

            data/app.gresource: data/app.gresource.xml
            	glib-compile-resources --sourcedir=data --target=$@ $<

            locales:
            	msgfmt --check po/de.po -o po/de.mo

            build: locales data/app.gresource
            	crystal build $(CRYSTAL_FLAGS) src/disk-view.cr -o bin/disk-view

            install: build
            	install -Dm755 bin/disk-view "$(DESTDIR)$(PREFIX)/bin/disk-view"
            """;

        var src = SourceBuilder.Detect(entries, "disk-view-0.1.4", [], makefileContent: makefile)!;
        Assert.Equal(BuildSystem.Crystal, src.BuildSystem);
        Assert.Equal("make setup\nmake DESTDIR=\"$STAGE\" PREFIX=\"$PREFIX\" CRYSTAL_FLAGS=\"--release\" install", src.DefaultCommands);
        Assert.Contains("Makefile", src.ProReasons);

        var tools = SourceBuilder.CheckTools(src, cmd => cmd is "shards" or "crystal" or "make");
        Assert.False(tools.AllAvailable);
        Assert.Contains("GNU Make (make)", tools.Available);
        Assert.Contains("GLib Resource Compiler (glib-compile-resources)", tools.Missing);
        Assert.Contains("GNU Gettext (msgfmt)", tools.Missing);

        const string giLog = "GICrystal.require(\"Adw\", \"1\")\nNamespace 'Adw' version '1' not found\n";
        var giHints = SourceBuilder.DiagnoseFailure(giLog);
        Assert.Contains(giHints, h => h.Contains("GI-Crystal bindings for Adw 1", StringComparison.Ordinal));
        Assert.Contains(giHints, h => h.Contains("Missing GObject Introspection typelib/GIR: Adw 1", StringComparison.Ordinal));

        const string colored = "\x1b[31mCMake Error at CMakeLists.txt:96 (message):\n  Running \"git lfs pull\" may resolve the issue.\n\x1b[0m";
        var cleaned = SourceBuilder.StripAnsi(colored);
        Assert.DoesNotContain("\x1b[", cleaned, StringComparison.Ordinal);
        Assert.Contains(SourceBuilder.DiagnoseFailure(colored), h => h.Contains("Missing Git LFS files", StringComparison.Ordinal));

        var lfsSrc = SourceBuilder.Detect(
            [MakeEntry("blender-5.2.5/CMakeLists.txt"), MakeEntry("blender-5.2.5/.gitattributes"), MakeEntry("blender-5.2.5/source/main.cc"), MakeEntry("blender-5.2.5/source/a.cc"), MakeEntry("blender-5.2.5/source/b.h")],
            "blender-5.2.5",
            [],
            gitattributesContent: "*.blend filter=lfs diff=lfs merge=lfs -text\n")!;
        Assert.True(lfsSrc.HasGitLfs);
    }

    [Fact]
    public void DetectsDotNetOverNonInstallMakefileAndPublishesExecutableProject()
    {
        List<ArchiveEntry> entries =
        [
            MakeEntry("lan-party-center-0.1.2/LanDeck.sln"),
            MakeEntry("lan-party-center-0.1.2/Makefile"),
            MakeEntry("lan-party-center-0.1.2/src/LanDeck.Core/LanDeck.Core.csproj"),
            MakeEntry("lan-party-center-0.1.2/src/LanDeck.Core/Node.cs"),
            MakeEntry("lan-party-center-0.1.2/src/LanDeck.Desktop/LanDeck.Desktop.csproj"),
            MakeEntry("lan-party-center-0.1.2/src/LanDeck.Desktop/Program.cs"),
            MakeEntry("lan-party-center-0.1.2/tests/LanDeck.Core.Tests/LanDeck.Core.Tests.csproj"),
            MakeEntry("lan-party-center-0.1.2/tests/LanDeck.Core.Tests/Tests.cs"),
        ];

        var makefile = string.Join('\n',
        [
            ".PHONY: help build publish-linux",
            "",
            "help:",
            "\t@echo \"help\"",
            "",
            "build:",
            "\tdotnet build LanDeck.sln",
            "",
            "publish-linux:",
            "\tdotnet publish src/LanDeck.Desktop/LanDeck.Desktop.csproj -c Release -o dist/linux-x64",
        ]);

        var projectFiles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["src/LanDeck.Core/LanDeck.Core.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
            ["src/LanDeck.Desktop/LanDeck.Desktop.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>WinExe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
            ["tests/LanDeck.Core.Tests/LanDeck.Core.Tests.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><IsTestProject>true</IsTestProject><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
        };

        var src = SourceBuilder.Detect(
            entries,
            "lan-party-center-0.1.2",
            [],
            makefileContent: makefile,
            projectFileContents: projectFiles)!;

        Assert.Equal(BuildSystem.DotNet, src.BuildSystem);
        Assert.True(src.IsLikelySource);
        Assert.True(src.IsAutoBuildSupported);
        Assert.Equal(
            "mkdir -p \"$STAGE$PREFIX\"\ndotnet publish \"src/LanDeck.Desktop/LanDeck.Desktop.csproj\" -c Release -p:AllowMissingPrunePackageData=true -o \"$STAGE$PREFIX\"",
            src.DefaultCommands);

        var tools = SourceBuilder.CheckTools(src, cmd => cmd == "dotnet");
        Assert.True(tools.AllAvailable);
        Assert.Equal([".NET SDK (dotnet)"], tools.Available);
    }

    [Fact]
    public void UsesCompanionDestdirMakefileForDotNetProjects()
    {
        List<ArchiveEntry> entries =
        [
            MakeEntry("archive-installer-1.0.0/ArchiveInstaller.sln"),
            MakeEntry("archive-installer-1.0.0/Makefile"),
            MakeEntry("archive-installer-1.0.0/src/ArchiveInstaller/ArchiveInstaller.csproj"),
            MakeEntry("archive-installer-1.0.0/src/ArchiveInstaller/Program.cs"),
            MakeEntry("archive-installer-1.0.0/src/ArchiveInstaller.Core/Core.cs"),
            MakeEntry("archive-installer-1.0.0/src/ArchiveInstaller.Core/Cli.cs"),
        ];

        var makefile = string.Join('\n',
        [
            "PREFIX ?= /usr/local",
            "DESTDIR ?=",
            "",
            "data/app.gresource: data/app.gresource.xml",
            "\tglib-compile-resources --sourcedir=data --target=$@ $<",
            "",
            "locales:",
            "\tmsgfmt --check po/de.po -o po/de.mo",
            "",
            "publish: locales data/app.gresource",
            "\tdotnet publish src/ArchiveInstaller/ArchiveInstaller.csproj -c Release -o build/publish",
            "",
            "install: publish",
            "\tinstall -Dm755 build/publish/app \"$(DESTDIR)$(PREFIX)/bin/app\"",
        ]);

        var src = SourceBuilder.Detect(entries, "archive-installer-1.0.0", [], makefileContent: makefile)!;
        Assert.Equal(BuildSystem.DotNet, src.BuildSystem);
        Assert.True(src.IsAutoBuildSupported);
        Assert.Equal("make DESTDIR=\"$STAGE\" PREFIX=\"$PREFIX\" install", src.DefaultCommands);
        Assert.Contains("Makefile", src.ProReasons);

        var tools = SourceBuilder.CheckTools(src, cmd => cmd is "dotnet" or "make");
        Assert.False(tools.AllAvailable);
        Assert.Contains(".NET SDK (dotnet)", tools.Available);
        Assert.Contains("GNU Make (make)", tools.Available);
        Assert.Contains("GLib Resource Compiler (glib-compile-resources)", tools.Missing);
        Assert.Contains("GNU Gettext (msgfmt)", tools.Missing);
    }

    [Fact]
    public void KeepsMakeWhenOnlyVisualStudioSlnWithoutDotNetProjectsExists()
    {
        List<ArchiveEntry> entries =
        [
            MakeEntry("native-1.0/Makefile"),
            MakeEntry("native-1.0/Native.sln"),
            MakeEntry("native-1.0/src/main.cpp"),
            MakeEntry("native-1.0/src/util.cpp"),
            MakeEntry("native-1.0/src/util.h"),
        ];

        var src = SourceBuilder.Detect(entries, "native-1.0", [])!;
        Assert.Equal(BuildSystem.Make, src.BuildSystem);
    }

    [Fact]
    public void SelectsBuildTargetWhenMakefileDefaultTargetIsHelp()
    {
        List<ArchiveEntry> entries =
        [
            MakeEntry("tool-1.0/Makefile"),
            MakeEntry("tool-1.0/src/main.c"),
            MakeEntry("tool-1.0/src/a.c"),
            MakeEntry("tool-1.0/src/a.h"),
        ];

        var makefile = string.Join('\n',
        [
            ".PHONY: help build clean",
            "",
            "help:",
            "\t@echo \"Usage: make build\"",
            "",
            "build:",
            "\tcc src/main.c -o tool",
        ]);

        var src = SourceBuilder.Detect(entries, "tool-1.0", [], makefileContent: makefile)!;
        Assert.Equal(BuildSystem.Make, src.BuildSystem);
        Assert.Equal("make -j\"$(nproc)\" PREFIX=\"$PREFIX\" build", src.DefaultCommands);
    }

    [Fact]
    public void DiagnosesDotNetBuildFailures()
    {
        const string log = """
            /usr/share/dotnet/sdk/8.0.100/Sdks/Microsoft.NET.Sdk/targets/Microsoft.NET.TargetFrameworkInference.targets(166,5): error NETSDK1045: The current .NET SDK does not support targeting .NET 10.0.
            error NU1301: Unable to load the service index for source https://api.nuget.org/v3/index.json.
            """;

        var hints = SourceBuilder.DiagnoseFailure(log);
        Assert.Contains("Installed .NET SDK is too old for target framework .NET 10.0", hints);
        Assert.Contains("NuGet package restore failed (check network access or configured NuGet sources)", hints);
    }
}
