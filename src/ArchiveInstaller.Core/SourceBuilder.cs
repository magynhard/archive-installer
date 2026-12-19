using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using ArchiveInstaller.Core.Platform;
using ArchiveInstaller.Core.Subprocess;

namespace ArchiveInstaller.Core;

public sealed record ToolRequirement(string Label, IReadOnlyList<string> Commands)
{
    public string MissingLabel => $"{Label} ({string.Join(" / ", Commands.Take(2))})";
    public string AvailableLabel(string foundCommand) => $"{Label} ({foundCommand})";
}

public enum BuildSystem
{
    CMake,
    Meson,
    Autotools,
    Make,
    Cargo,
    Go,
    Crystal,
    NodeJS,
    Python,
    Maven,
    Gradle,
    DotNet,
    Nix,
    UnknownSource,
    Custom,
}

public static class BuildSystemExtensions
{
    public static string DisplayName(this BuildSystem system) => system switch
    {
        BuildSystem.CMake => "CMake",
        BuildSystem.Meson => "Meson",
        BuildSystem.Autotools => "Autotools",
        BuildSystem.Make => "Make",
        BuildSystem.Cargo => "Cargo (Rust)",
        BuildSystem.Go => "Go",
        BuildSystem.Crystal => "Crystal (Shards)",
        BuildSystem.NodeJS => "Node.js / npm",
        BuildSystem.Python => "Python",
        BuildSystem.Maven => "Maven (Java)",
        BuildSystem.Gradle => "Gradle (Java)",
        BuildSystem.DotNet => ".NET",
        BuildSystem.Nix => "Nix",
        BuildSystem.UnknownSource => "Source Code",
        _ => "Custom",
    };

    public static bool IsAutoBuildSupported(this BuildSystem system) => system is
        BuildSystem.CMake or BuildSystem.Meson or BuildSystem.Autotools or
        BuildSystem.Make or BuildSystem.Cargo or BuildSystem.Go or BuildSystem.Crystal or
        BuildSystem.DotNet;

    public static bool NeedsCCompiler(this BuildSystem system) => system is
        BuildSystem.CMake or BuildSystem.Meson or BuildSystem.Autotools or BuildSystem.Make;

    public static List<ToolRequirement> ToolRequirements(this BuildSystem system, string buildFile = "")
    {
        var baseName = Path.GetFileName(buildFile).ToLowerInvariant();
        var reqs = system switch
        {
            BuildSystem.CMake => new List<ToolRequirement>
            {
                new("CMake", ["cmake"]),
                new("GNU Make", ["make"]),
            },
            BuildSystem.Meson =>
            [
                new("Meson", ["meson"]),
                new("Ninja", ["ninja"]),
            ],
            BuildSystem.Autotools => BuildAutotoolsReqs(baseName),
            BuildSystem.Make => [new("GNU Make", ["make"])],
            BuildSystem.Cargo => [new("Rust Cargo", ["cargo"])],
            BuildSystem.Go => [new("Go Compiler", ["go"])],
            BuildSystem.Crystal =>
            [
                new("Shards", ["shards"]),
                new("Crystal", ["crystal"]),
            ],
            BuildSystem.NodeJS =>
            [
                new("Node.js", ["node"]),
                new("npm", ["npm", "pnpm", "yarn"]),
            ],
            BuildSystem.Python => [new("Python 3", ["python3", "python"])],
            BuildSystem.Maven =>
            [
                new("Apache Maven", ["mvn"]),
                new("Java JDK", ["javac"]),
            ],
            BuildSystem.Gradle =>
            [
                new("Gradle", ["gradle"]),
                new("Java JDK", ["javac"]),
            ],
            BuildSystem.DotNet => [new(".NET SDK", ["dotnet"])],
            BuildSystem.Nix => [new("Nix", ["nix"])],
            _ => [new("POSIX Shell", ["sh"])],
        };

        if (system.NeedsCCompiler())
        {
            reqs.Add(new("C/C++ Compiler", ["g++", "clang++", "c++", "gcc", "clang", "cc"]));
        }

        return reqs;
    }

    private static List<ToolRequirement> BuildAutotoolsReqs(string baseName)
    {
        var list = new List<ToolRequirement>();
        if (baseName.StartsWith("configure.", StringComparison.Ordinal))
        {
            list.Add(new("GNU Autoconf", ["autoreconf"]));
        }

        list.Add(new("GNU Make", ["make"]));
        return list;
    }

    public static List<string> RequiredTools(this BuildSystem system, string buildFile = "") =>
        system.ToolRequirements(buildFile).Select(r => r.Commands[0]).ToList();

    public static string DefaultCommands(this BuildSystem system, string buildFile = "")
    {
        var dir = Path.GetDirectoryName(buildFile) ?? string.Empty;
        var subdirPrefix = string.IsNullOrEmpty(dir) || dir == "."
            ? string.Empty
            : $"cd \"{dir.Replace("\"", "\\\"", StringComparison.Ordinal)}\"\n";
        var baseName = Path.GetFileName(buildFile).ToLowerInvariant();

        var body = system switch
        {
            BuildSystem.CMake =>
                """
                cmake -S . -B _build -DCMAKE_BUILD_TYPE=Release -DCMAKE_INSTALL_PREFIX="$PREFIX"
                cmake --build _build -j"$(nproc)"
                DESTDIR="$STAGE" cmake --install _build || true
                """,
            BuildSystem.Meson =>
                """
                meson setup _build --prefix="$PREFIX" --buildtype=release
                meson compile -C _build
                DESTDIR="$STAGE" meson install -C _build || true
                """,
            BuildSystem.Autotools =>
                (baseName.StartsWith("configure.", StringComparison.Ordinal) ? "autoreconf -fi\n" : string.Empty) +
                """
                ./configure --prefix="$PREFIX"
                make -j"$(nproc)"
                make DESTDIR="$STAGE" install || true
                """,
            BuildSystem.Make =>
                """
                make -j"$(nproc)" PREFIX="$PREFIX"
                make DESTDIR="$STAGE" PREFIX="$PREFIX" install || true
                """,
            BuildSystem.Cargo =>
                """
                cargo build --release
                mkdir -p "$STAGE$PREFIX/bin"
                find target/release -maxdepth 1 -type f -executable ! -name '*.so' ! -name '*.d' -exec cp -a {} "$STAGE$PREFIX/bin/" \;
                """,
            BuildSystem.Go =>
                """
                mkdir -p "$STAGE$PREFIX/bin"
                go build -o "$STAGE$PREFIX/bin/" ./...
                """,
            BuildSystem.Crystal =>
                """
                shards install
                if [ -x bin/gi-crystal ]; then ./bin/gi-crystal; fi
                shards build --release
                mkdir -p "$STAGE$PREFIX/bin"
                find bin -maxdepth 1 -type f -executable ! -name 'gi-crystal' -exec cp -a {} "$STAGE$PREFIX/bin/" \;
                """,
            BuildSystem.DotNet =>
                string.IsNullOrEmpty(buildFile)
                    ? """
                      mkdir -p "$STAGE$PREFIX"
                      dotnet publish -c Release -p:AllowMissingPrunePackageData=true -o "$STAGE$PREFIX"
                      """
                    : $"""
                      mkdir -p "$STAGE$PREFIX"
                      dotnet publish "{Path.GetFileName(buildFile).Replace("\"", "\\\"", StringComparison.Ordinal)}" -c Release -p:AllowMissingPrunePackageData=true -o "$STAGE$PREFIX"
                      """,
            BuildSystem.NodeJS =>
                """
                npm ci
                npm run build
                """,
            BuildSystem.Python =>
                """
                python3 -m pip install --prefix="$PREFIX" --root="$STAGE" .
                """,
            _ =>
                """
                # Enter custom build commands here (PREFIX=$PREFIX, STAGE=$STAGE)
                """,
        };

        return subdirPrefix + body;
    }
}

public enum SourceConfidence
{
    None,
    Ambiguous,
    High,
}

public sealed record SourceProjectInfo(
    SourceConfidence Confidence,
    BuildSystem BuildSystem,
    string BuildFile,
    int Score,
    IReadOnlyList<string> ProReasons,
    IReadOnlyList<string> ContraReasons,
    IReadOnlyList<string> ReadmeFiles,
    string DefaultCommands,
    IReadOnlyList<ToolRequirement> ExtraToolRequirements,
    bool HasGitLfs = false)
{
    public bool IsLikelySource => Confidence == SourceConfidence.High;
    public bool IsBuildable => Confidence != SourceConfidence.None;
    public bool IsAutoBuildSupported => BuildSystem.IsAutoBuildSupported();
}

public sealed record ToolCheckResult(
    IReadOnlyList<string> Available,
    IReadOnlyList<string> Missing,
    IReadOnlyList<string> AvailableCommands,
    IReadOnlyList<string> MissingCommands)
{
    public bool AllAvailable => Missing.Count == 0;
}

public sealed record SourceBuildOutcome(
    bool Succeeded,
    bool Cancelled,
    int ExitStatus,
    string WorkspaceDir,
    string SrcDir,
    string? InstallSourceDir,
    bool UsedPrefixInstall,
    string Log,
    IReadOnlyList<string> Hints);

public static partial class SourceBuilder
{
    public static readonly HashSet<string> SourceExtensions = new(StringComparer.Ordinal)
    {
        ".c", ".cc", ".cpp", ".cxx", ".h", ".hh", ".hpp", ".hxx",
        ".rs", ".go", ".cr", ".zig", ".vala", ".f90", ".f95", ".s",
        ".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs",
        ".py", ".java", ".kt", ".kts", ".rb", ".php", ".cs", ".swift", ".dart", ".scala",
    };

    public static readonly HashSet<string> SourceDirs = new(StringComparer.Ordinal)
    {
        "src", "source", "sources", "include", "deps", "third_party",
        "thirdparty", "test", "tests", "cmake", "libsrc", "packages", "crates", "cmd", "pkg",
    };

    public static readonly HashSet<string> RepoMetadataMarkers = new(StringComparer.Ordinal)
    {
        ".gitignore", ".gitattributes", ".github", "contributing.md", "development.md",
    };

    public static readonly HashSet<string> BuildHelperScripts = new(StringComparer.Ordinal)
    {
        "configure", "autogen.sh", "bootstrap", "bootstrap.sh", "build.sh",
        "compile", "depcomp", "install-sh", "missing", "mkinstalldirs",
        "config.guess", "config.sub", "ltmain.sh", "test-driver", "ylwrap",
        "gradlew", "mvnw", "waf", "build-secure-wrapper.sh",
    };

    public static readonly HashSet<string> PrebuiltBundleMarkers = new(StringComparer.Ordinal)
    {
        "apprun", "resources/app.asar",
    };

    public static readonly HashSet<string> PrebuiltRuntimeDirs = new(StringComparer.Ordinal)
    {
        "jre", "jbr", "jdk",
    };

    private static readonly (string Needle, BuildSystem System)[] PrimaryBuildDescriptors =
    [
        ("cmakelists.txt", BuildSystem.CMake),
        ("meson.build", BuildSystem.Meson),
        ("configure", BuildSystem.Autotools),
        ("configure.ac", BuildSystem.Autotools),
        ("configure.in", BuildSystem.Autotools),
        ("cargo.toml", BuildSystem.Cargo),
        ("go.mod", BuildSystem.Go),
        ("shard.yml", BuildSystem.Crystal),
    ];

    private static readonly (string Needle, BuildSystem System)[] SecondaryBuildDescriptors =
    [
        ("gnumakefile", BuildSystem.Make),
        ("makefile", BuildSystem.Make),
        ("package.json", BuildSystem.NodeJS),
        ("pyproject.toml", BuildSystem.Python),
        ("setup.py", BuildSystem.Python),
        ("pom.xml", BuildSystem.Maven),
        ("build.gradle", BuildSystem.Gradle),
        ("build.gradle.kts", BuildSystem.Gradle),
        ("flake.nix", BuildSystem.Nix),
    ];

    private static readonly (string Needle, BuildSystem System)[] BuildDescriptors =
    [
        .. PrimaryBuildDescriptors,
        .. SecondaryBuildDescriptors,
    ];

    private static readonly Dictionary<string, string> CLocaleEnv = new()
    {
        ["LC_ALL"] = "C",
        ["LANG"] = "C",
    };

    [GeneratedRegex(@"\x1B(?:\[[0-9;?]*[ -/]*[@-~]|\][^\a\x1B]*(?:\a|\x1B\\))")]
    private static partial Regex AnsiEscapeRegex();

    [GeneratedRegex(@"git[\s-]*lfs", RegexOptions.IgnoreCase)]
    private static partial Regex GitLfsRegex();

    [GeneratedRegex(@"Could NOT find ([A-Za-z0-9_+.-]+)")]
    private static partial Regex CMakeFindRegex();

    [GeneratedRegex(@"Could not find a package configuration file provided by ""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex CMakePackageRegex();

    [GeneratedRegex(@"No package '([^']+)' found", RegexOptions.IgnoreCase)]
    private static partial Regex PkgConfigRegex();

    [GeneratedRegex(@"Dependency ""([^""]+)"" not found", RegexOptions.IgnoreCase)]
    private static partial Regex MesonDepRegex();

    [GeneratedRegex(@"fatal error:\s*([^:\s]+):\s*No such file or directory", RegexOptions.IgnoreCase)]
    private static partial Regex HeaderMissingRegex();

    [GeneratedRegex(@"cannot find -l([A-Za-z0-9_+.-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex LinkerLibRegex();

    [GeneratedRegex(@"GICrystal\.require\(""([^""]+)""(?:,\s*""([^""]+)"")?\)")]
    private static partial Regex GiCrystalRequireRegex();

    [GeneratedRegex(@"Namespace ['""]?([A-Za-z0-9_.-]+)['""]?(?:\s+version ['""]?([^'""]+)['""]?)?\s+not found", RegexOptions.IgnoreCase)]
    private static partial Regex GirNamespaceRegex();

    [GeneratedRegex(@":\s*([A-Za-z0-9_+.-]+):\s*(?:not found|command not found)", RegexOptions.IgnoreCase)]
    private static partial Regex MissingCmdRegex();

    [GeneratedRegex(@"^([A-Za-z0-9_.-]+)\s*:(?!=)(.*)$")]
    private static partial Regex MakefileTargetRegex();

    [GeneratedRegex(@"<OutputType>\s*(?:Win)?Exe\s*</OutputType>", RegexOptions.IgnoreCase)]
    private static partial Regex DotNetExecutableOutputTypeRegex();

    [GeneratedRegex(@"<Project\b[^>]*\bSdk\s*=\s*""Microsoft\.NET\.Sdk\.(?:Web|Worker)""", RegexOptions.IgnoreCase)]
    private static partial Regex DotNetExecutableSdkRegex();

    [GeneratedRegex(@"<IsTestProject>\s*true\s*</IsTestProject>", RegexOptions.IgnoreCase)]
    private static partial Regex DotNetTestProjectRegex();

    [GeneratedRegex(@"\bdotnet\b")]
    private static partial Regex DotNetCommandRegex();

    [GeneratedRegex(@"The current \.NET SDK does not support targeting \.NET\s+([0-9]+(?:\.[0-9]+)*)", RegexOptions.IgnoreCase)]
    private static partial Regex DotNetSdkVersionRegex();

    public static SourceProjectInfo? Detect(
        IReadOnlyList<ArchiveEntry> entries,
        string? singleRoot,
        IReadOnlyList<string> executableCandidates,
        string? archivePath = null,
        CancellationToken cancellationToken = default,
        string? makefileContent = null,
        string? gitattributesContent = null,
        IReadOnlyDictionary<string, string>? projectFileContents = null)
    {
        var rootFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        var nestedFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        var sourceDirsFound = new HashSet<string>(StringComparer.Ordinal);
        var repoMarkersFound = new HashSet<string>(StringComparer.Ordinal);
        var sourceFileCount = 0;
        var sharedLibCount = 0;
        var prebuiltMarkers = new HashSet<string>(StringComparer.Ordinal);
        var readmeCandidates = new List<string>();
        string? dotnetRootFile = null;
        var dotnetProjects = new List<string>();

        foreach (var entry in entries)
        {
            var rel = ArchiveInspector.StripRoot(entry.Path, singleRoot);
            if (string.IsNullOrEmpty(rel))
            {
                continue;
            }

            var parts = rel.Split('/');
            var firstLower = parts[0].ToLowerInvariant();
            var lowerRel = rel.ToLowerInvariant();
            var baseLower = parts[^1].ToLowerInvariant();

            if (entry.IsDir)
            {
                if (parts.Length == 1)
                {
                    if (SourceDirs.Contains(firstLower))
                    {
                        sourceDirsFound.Add(parts[0]);
                    }

                    if (RepoMetadataMarkers.Contains(firstLower))
                    {
                        repoMarkersFound.Add(parts[0]);
                    }

                    if (PrebuiltRuntimeDirs.Contains(firstLower))
                    {
                        prebuiltMarkers.Add(parts[0] + "/");
                    }
                }

                continue;
            }

            if (parts.Length == 1)
            {
                rootFiles.TryAdd(baseLower, rel);
                if (RepoMetadataMarkers.Contains(baseLower))
                {
                    repoMarkersFound.Add(rel);
                }

                if (IsDotNetSolutionOrProject(baseLower) &&
                    (dotnetRootFile is null || (!IsDotNetProjectFile(dotnetRootFile) && IsDotNetProjectFile(rel))))
                {
                    dotnetRootFile = rel;
                }

                if (baseLower.StartsWith("readme", StringComparison.Ordinal) ||
                    baseLower.StartsWith("install", StringComparison.Ordinal) ||
                    baseLower.StartsWith("building", StringComparison.Ordinal) ||
                    baseLower.StartsWith("development", StringComparison.Ordinal) ||
                    baseLower.StartsWith("contributing", StringComparison.Ordinal))
                {
                    readmeCandidates.Add(rel);
                }
            }
            else if (parts.Length == 2)
            {
                nestedFiles.TryAdd(baseLower, rel);
                if (RepoMetadataMarkers.Contains(firstLower))
                {
                    repoMarkersFound.Add(parts[0]);
                }
            }

            if (parts.Length >= 2)
            {
                if (SourceDirs.Contains(firstLower))
                {
                    sourceDirsFound.Add(parts[0]);
                }

                if (PrebuiltRuntimeDirs.Contains(firstLower))
                {
                    prebuiltMarkers.Add(parts[0] + "/");
                }
            }

            if (IsDotNetProjectFile(baseLower))
            {
                dotnetProjects.Add(rel);
            }

            var ext = Path.GetExtension(baseLower);
            if (SourceExtensions.Contains(ext))
            {
                sourceFileCount++;
            }

            if (baseLower.EndsWith(".so", StringComparison.Ordinal) || baseLower.Contains(".so.", StringComparison.Ordinal))
            {
                sharedLibCount++;
            }

            if (PrebuiltBundleMarkers.Contains(lowerRel) || (parts.Length <= 2 && ext == ".jar"))
            {
                prebuiltMarkers.Add(rel);
            }
        }

        BuildSystem? detectedSystem = null;
        string? detectedFile = null;

        foreach (var (needle, system) in PrimaryBuildDescriptors)
        {
            if (rootFiles.TryGetValue(needle, out var found))
            {
                detectedSystem = system;
                detectedFile = found;
                break;
            }
        }

        // Prefer .NET over a companion Makefile when actual .NET project files exist
        // (avoids misclassifying C/C++ repos that only ship a Visual Studio .sln + Makefile).
        if (detectedSystem is null && dotnetProjects.Count > 0)
        {
            detectedSystem = BuildSystem.DotNet;
            detectedFile = dotnetRootFile ?? dotnetProjects.OrderBy(p => p.Count(c => c == '/')).ThenBy(p => p, StringComparer.Ordinal).First();
        }

        if (detectedSystem is null)
        {
            foreach (var (needle, system) in SecondaryBuildDescriptors)
            {
                if (rootFiles.TryGetValue(needle, out var found))
                {
                    detectedSystem = system;
                    detectedFile = found;
                    break;
                }
            }
        }

        if (detectedSystem is null && dotnetRootFile is not null)
        {
            detectedSystem = BuildSystem.DotNet;
            detectedFile = dotnetRootFile;
        }

        if (detectedSystem is null && sourceFileCount > 0)
        {
            foreach (var (needle, system) in BuildDescriptors)
            {
                if (nestedFiles.TryGetValue(needle, out var found))
                {
                    detectedSystem = system;
                    detectedFile = found;
                    break;
                }
            }
        }

        var prebuiltExecs = executableCandidates
            .Where(cand => !BuildHelperScripts.Contains(Path.GetFileName(cand).ToLowerInvariant()))
            .ToList();

        if (detectedSystem is null)
        {
            if (prebuiltExecs.Count == 0 && sharedLibCount == 0 && prebuiltMarkers.Count == 0 &&
                sourceFileCount >= 5 && (sourceDirsFound.Count > 0 || repoMarkersFound.Count > 0))
            {
                detectedSystem = BuildSystem.UnknownSource;
                detectedFile = repoMarkersFound.FirstOrDefault() ?? sourceDirsFound.FirstOrDefault() ?? "src";
            }
            else
            {
                return null;
            }
        }

        if (detectedSystem is null || detectedFile is null)
        {
            return null;
        }

        var score = 0;
        var pro = new List<string>();
        var contra = new List<string>();

        score += detectedSystem == BuildSystem.UnknownSource ? 25 : 40;
        pro.Add(detectedFile);

        if (sourceDirsFound.Count > 0)
        {
            score += 20;
            pro.Add(string.Join(", ", sourceDirsFound.OrderBy(d => d, StringComparer.Ordinal).Take(3).Select(d => d + "/")));
        }

        if (repoMarkersFound.Count > 0)
        {
            score += 10;
            if (detectedSystem == BuildSystem.UnknownSource)
            {
                pro.Add("repository metadata");
            }
        }

        if (sourceFileCount >= 3)
        {
            score += 20;
            pro.Add($"{sourceFileCount} source files");
        }
        else if (sourceFileCount >= 1)
        {
            score += 10;
            pro.Add($"{sourceFileCount} source file(s)");
        }

        if (prebuiltExecs.Count == 0 && sharedLibCount == 0 && prebuiltMarkers.Count == 0)
        {
            score += 15;
            pro.Add("no prebuilt binaries");
        }
        else
        {
            if (prebuiltExecs.Count > 0)
            {
                score -= 45;
                contra.Add($"{prebuiltExecs.Count} prebuilt executable(s)");
            }

            if (sharedLibCount > 0)
            {
                score -= 35;
                contra.Add("shared libraries (.so)");
            }

            if (prebuiltMarkers.Count > 0)
            {
                score -= 35;
                contra.Add("prebuilt runtime/bundle");
            }
        }

        var confidence = score >= 45 ? SourceConfidence.High : SourceConfidence.Ambiguous;

        var sortedReadmes = readmeCandidates
            .Distinct(StringComparer.Ordinal)
            .OrderBy(f =>
            {
                var lower = Path.GetFileName(f).ToLowerInvariant();
                if (lower.StartsWith("install", StringComparison.Ordinal))
                {
                    return 0;
                }

                if (lower.StartsWith("building", StringComparison.Ordinal))
                {
                    return 1;
                }

                if (lower.StartsWith("development", StringComparison.Ordinal))
                {
                    return 2;
                }

                if (lower.StartsWith("readme", StringComparison.Ordinal))
                {
                    return 3;
                }

                return 4;
            })
            .ThenBy(f => Path.GetFileName(f).ToLowerInvariant(), StringComparer.Ordinal)
            .ToList();

        var defaultCmds = detectedSystem.Value.DefaultCommands(detectedFile);
        var extraReqs = new List<ToolRequirement>();

        string? companionMakefile = detectedSystem is BuildSystem.Crystal or BuildSystem.DotNet
            ? FindCompanionMakefile(detectedFile, rootFiles, nestedFiles)
            : detectedSystem == BuildSystem.Make
                ? detectedFile
                : null;

        var usedCompanionMakefile = false;
        if (companionMakefile is not null)
        {
            var mfText = makefileContent ?? (archivePath is not null
                ? ExtractDocFile(archivePath, singleRoot, companionMakefile, cancellationToken: cancellationToken)
                : null);

            if (!string.IsNullOrEmpty(mfText))
            {
                var mf = InspectMakefile(mfText);
                if (detectedSystem == BuildSystem.Crystal)
                {
                    var custom = CrystalMakefileRecipe(companionMakefile, mf);
                    if (custom is not null)
                    {
                        defaultCmds = custom.Value.Commands;
                        extraReqs = custom.Value.Tools;
                        usedCompanionMakefile = true;
                        if (!pro.Contains(companionMakefile, StringComparer.Ordinal))
                        {
                            pro.Add(companionMakefile);
                        }
                    }
                }
                else if (detectedSystem == BuildSystem.DotNet)
                {
                    var custom = DotNetMakefileRecipe(companionMakefile, mf);
                    if (custom is not null)
                    {
                        defaultCmds = custom.Value.Commands;
                        extraReqs = custom.Value.Tools;
                        usedCompanionMakefile = true;
                        if (!pro.Contains(companionMakefile, StringComparer.Ordinal))
                        {
                            pro.Add(companionMakefile);
                        }
                    }
                }
                else if (detectedSystem == BuildSystem.Make)
                {
                    var customMake = MakeRecipe(companionMakefile, mf);
                    if (customMake is not null)
                    {
                        defaultCmds = customMake;
                    }

                    extraReqs = MakefileExtraTools(mf, includeMake: false);
                }
            }
        }

        if (detectedSystem == BuildSystem.DotNet && !usedCompanionMakefile && dotnetProjects.Count > 0)
        {
            var dotnetCmds = DotNetPublishRecipe(
                dotnetProjects,
                archivePath,
                singleRoot,
                projectFileContents,
                cancellationToken);
            if (!string.IsNullOrEmpty(dotnetCmds))
            {
                defaultCmds = dotnetCmds;
            }
        }

        var hasGitLfs = false;
        if (rootFiles.TryGetValue(".gitattributes", out var gitattrRel))
        {
            var gitattrText = gitattributesContent ?? (archivePath is not null
                ? ExtractDocFile(archivePath, singleRoot, gitattrRel, maxBytes: 16_384, cancellationToken: cancellationToken)
                : null);
            if (gitattrText is not null && gitattrText.Contains("filter=lfs", StringComparison.Ordinal))
            {
                hasGitLfs = true;
            }
        }

        return new SourceProjectInfo(
            Confidence: confidence,
            BuildSystem: detectedSystem.Value,
            BuildFile: detectedFile,
            Score: score,
            ProReasons: pro,
            ContraReasons: contra,
            ReadmeFiles: sortedReadmes,
            DefaultCommands: defaultCmds,
            ExtraToolRequirements: extraReqs,
            HasGitLfs: hasGitLfs);
    }

    public static ToolCheckResult CheckTools(SourceProjectInfo src, Func<string, bool>? checker = null) =>
        CheckTools(src.BuildSystem, src.BuildFile, checker, src.ExtraToolRequirements);

    public static ToolCheckResult CheckTools(
        BuildSystem buildSystem,
        string buildFile = "",
        Func<string, bool>? checker = null,
        IReadOnlyList<ToolRequirement>? extraRequirements = null)
    {
        var available = new List<string>();
        var missing = new List<string>();
        var availableCmds = new List<string>();
        var missingCmds = new List<string>();

        var probe = checker ?? IsToolAvailable;
        var reqs = buildSystem.ToolRequirements(buildFile);
        var seenPrimary = reqs.Select(r => r.Commands[0]).ToHashSet(StringComparer.Ordinal);

        if (extraRequirements is not null)
        {
            foreach (var req in extraRequirements)
            {
                if (req.Commands.Count == 0 || !seenPrimary.Add(req.Commands[0]))
                {
                    continue;
                }

                reqs.Add(req);
            }
        }

        foreach (var req in reqs)
        {
            var found = req.Commands.FirstOrDefault(probe);
            if (found is not null)
            {
                available.Add(req.AvailableLabel(found));
                availableCmds.Add(found);
            }
            else
            {
                missing.Add(req.MissingLabel);
                missingCmds.Add(req.Commands[0]);
            }
        }

        return new ToolCheckResult(
            Available: available.Distinct(StringComparer.Ordinal).ToList(),
            Missing: missing.Distinct(StringComparer.Ordinal).ToList(),
            AvailableCommands: availableCmds.Distinct(StringComparer.Ordinal).ToList(),
            MissingCommands: missingCmds.Distinct(StringComparer.Ordinal).ToList());
    }

    public static bool IsToolAvailable(string tool)
    {
        try
        {
            if (PrivilegedRunner.IsHostSpawnAvailable() && UnixFs.FindExecutable("flatpak-spawn") is { } spawn)
            {
                var res = SubprocessOutput.Run(
                    [spawn, "--host", "/bin/sh", "-c", "command -v \"$1\" >/dev/null 2>&1", "--", tool],
                    CLocaleEnv);
                return res.Success;
            }

            return UnixFs.FindExecutable(tool) is not null;
        }
        catch
        {
            return false;
        }
    }

    public static string? ExtractDocFile(
        string archivePath,
        string? singleRoot,
        string relPath,
        int maxBytes = 65_536,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var member = !string.IsNullOrEmpty(singleRoot) ? $"{singleRoot}/{relPath}" : relPath;
            if (Normalizer.IsZipArchive(archivePath))
            {
                using var zip = ZipFile.OpenRead(archivePath);
                var entry = zip.Entries.FirstOrDefault(e =>
                {
                    var fn = e.FullName.StartsWith("./", StringComparison.Ordinal) ? e.FullName[2..] : e.FullName;
                    return fn == member;
                });
                if (entry is null)
                {
                    return null;
                }

                using var stream = entry.Open();
                var buf = new byte[maxBytes];
                var read = 0;
                while (read < maxBytes)
                {
                    var n = stream.Read(buf, read, maxBytes - read);
                    if (n <= 0)
                    {
                        break;
                    }

                    read += n;
                }

                return Encoding.UTF8.GetString(buf, 0, read);
            }

            var tar = UnixFs.FindExecutable("tar") ?? "/usr/bin/tar";
            foreach (var candidate in new[] { member, $"./{member}" })
            {
                var res = SubprocessOutput.Run(
                    [tar, "--auto-compress", "-xOf", archivePath, candidate],
                    CLocaleEnv,
                    cancellationToken: cancellationToken);
                if (res.Success && !string.IsNullOrEmpty(res.Stdout))
                {
                    var bytes = Encoding.UTF8.GetBytes(res.Stdout);
                    return bytes.Length <= maxBytes
                        ? res.Stdout
                        : Encoding.UTF8.GetString(bytes, 0, maxBytes);
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    public static string StripAnsi(string text) =>
        AnsiEscapeRegex().Replace(text, string.Empty).Replace("\r", string.Empty, StringComparison.Ordinal);

    public static List<string> DiagnoseFailure(string logText)
    {
        var hints = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddHint(string msg)
        {
            if (hints.Count < 6 && seen.Add(msg))
            {
                hints.Add(msg);
            }
        }

        using var reader = new StringReader(StripAnsi(logText));
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            if (GitLfsRegex().IsMatch(line))
            {
                AddHint("Missing Git LFS files — repository ZIP snapshots omit LFS binary assets; download an official release archive instead");
            }
            else if (CMakeFindRegex().Match(line) is { Success: true } m1)
            {
                AddHint($"Missing CMake dependency: {m1.Groups[1].Value}");
            }
            else if (CMakePackageRegex().Match(line) is { Success: true } m2)
            {
                AddHint($"Missing CMake package: {m2.Groups[1].Value}");
            }
            else if (line.Contains("No CMAKE_CXX_COMPILER could be found", StringComparison.Ordinal))
            {
                AddHint("Missing C++ compiler (g++ or clang++)");
            }
            else if (line.Contains("No CMAKE_C_COMPILER could be found", StringComparison.Ordinal))
            {
                AddHint("Missing C compiler (gcc or clang)");
            }
            else if (PkgConfigRegex().Match(line) is { Success: true } m3)
            {
                AddHint($"Missing pkg-config library: {m3.Groups[1].Value}");
            }
            else if (MesonDepRegex().Match(line) is { Success: true } m4)
            {
                AddHint($"Missing Meson dependency: {m4.Groups[1].Value}");
            }
            else if (HeaderMissingRegex().Match(line) is { Success: true } m5)
            {
                AddHint($"Missing development header: {m5.Groups[1].Value}");
            }
            else if (LinkerLibRegex().Match(line) is { Success: true } m6)
            {
                AddHint($"Missing linker library: lib{m6.Groups[1].Value}");
            }
            else if (GiCrystalRequireRegex().Match(line) is { Success: true } m7)
            {
                var ver = m7.Groups[2].Success ? $" {m7.Groups[2].Value}" : string.Empty;
                AddHint($"Missing GI-Crystal bindings for {m7.Groups[1].Value}{ver} (run ./bin/gi-crystal and ensure the matching .gir development package is installed)");
            }
            else if (GirNamespaceRegex().Match(line) is { Success: true } m8)
            {
                var ver = m8.Groups[2].Success ? $" {m8.Groups[2].Value}" : string.Empty;
                AddHint($"Missing GObject Introspection typelib/GIR: {m8.Groups[1].Value}{ver}");
            }
            else if (MissingCmdRegex().Match(line) is { Success: true } m9)
            {
                AddHint($"Missing command: {m9.Groups[1].Value}");
            }
            else if (DotNetSdkVersionRegex().Match(line) is { Success: true } m10)
            {
                AddHint($"Installed .NET SDK is too old for target framework .NET {m10.Groups[1].Value}");
            }
            else if (line.Contains("NU1301", StringComparison.Ordinal))
            {
                AddHint("NuGet package restore failed (check network access or configured NuGet sources)");
            }
        }

        return hints;
    }

    public static SourceBuildOutcome Build(
        string archivePath,
        string? singleRoot,
        string folderName,
        string targetPath,
        string commands,
        Action<string> onOutput,
        CancellationToken cancellationToken = default)
    {
        var logChunks = new List<string>();
        var workspace = string.Empty;
        var srcDir = string.Empty;

        void Emit(string text)
        {
            logChunks.Add(text);
            onOutput(text);
        }

        try
        {
            var safeSlug = Normalizer.SanitizeSlug(folderName);
            if (string.IsNullOrEmpty(safeSlug))
            {
                safeSlug = "source";
            }

            var useHostSpawn = PrivilegedRunner.IsHostSpawnAvailable();
            var baseTmp = useHostSpawn
                ? (Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } cacheDir ? cacheDir : UnixFs.TempDir)
                : UnixFs.TempDir;

            workspace = Path.Combine(baseTmp, $"archive-installer-build-{safeSlug}-{Environment.ProcessId}-{Random.Shared.Next(100_000)}");
            var extractDir = Path.Combine(workspace, "extract");
            srcDir = Path.Combine(workspace, "src");
            var stageDir = Path.Combine(workspace, "stage");

            Directory.CreateDirectory(extractDir);
            Directory.CreateDirectory(stageDir);

            Emit($"==> Extracting {Path.GetFileName(archivePath)}...\n");
            ExtractArchive(archivePath, extractDir, cancellationToken);

            if (!string.IsNullOrEmpty(singleRoot) && !singleRoot.Contains('/') && singleRoot != "..")
            {
                var candidate = Path.Combine(extractDir, singleRoot);
                if (Directory.Exists(candidate))
                {
                    Directory.Move(candidate, srcDir);
                    UnixFs.DeleteRecursively(extractDir);
                }
                else
                {
                    Directory.Move(extractDir, srcDir);
                }
            }
            else
            {
                Directory.Move(extractDir, srcDir);
            }

            Emit($"==> Running build commands (PREFIX={targetPath})...\n");
            var script = $"set -eu\n{commands}\n";
            var env = new Dictionary<string, string>
            {
                ["PREFIX"] = targetPath,
                ["STAGE"] = stageDir,
                ["LC_ALL"] = "C",
                ["LANG"] = "C",
                ["NO_COLOR"] = "1",
                ["CLICOLOR"] = "0",
                ["TERM"] = "dumb",
            };

            string[] cmd = useHostSpawn && UnixFs.FindExecutable("flatpak-spawn") is { } spawn
                ? [spawn, "--host", "--watch-bus", $"--directory={srcDir}", $"--env=PREFIX={targetPath}", $"--env=STAGE={stageDir}", "--env=LC_ALL=C", "--env=LANG=C", "--env=NO_COLOR=1", "--env=CLICOLOR=0", "--env=TERM=dumb", "/bin/sh", "-c", script]
                : ["/bin/sh", "-c", script];

            var result = SubprocessOutput.Stream(cmd, Emit, env, cwd: srcDir, cancellationToken: cancellationToken);
            var logStr = string.Concat(logChunks);

            if (cancellationToken.IsCancellationRequested)
            {
                return new SourceBuildOutcome(false, true, result.ExitStatus, workspace, srcDir, null, false, logStr, []);
            }

            if (!result.Success)
            {
                Emit($"\n==> Build failed with exit code {result.ExitStatus}.\n");
                var finalLog = string.Concat(logChunks);
                return new SourceBuildOutcome(false, false, result.ExitStatus, workspace, srcDir, null, false, finalLog, DiagnoseFailure(finalLog));
            }

            var stagedRoot = ResolveStagedInstallDir(stageDir, targetPath);
            if (stagedRoot is not null)
            {
                Emit("\n==> Staged clean prefix install ready.\n");
                return new SourceBuildOutcome(true, false, 0, workspace, srcDir, stagedRoot, true, string.Concat(logChunks), []);
            }

            Emit("\n==> No DESTDIR install output detected; installing built project directory directly.\n");
            return new SourceBuildOutcome(true, false, 0, workspace, srcDir, srcDir, false, string.Concat(logChunks), []);
        }
        catch (Exception ex)
        {
            var logStr = string.Concat(logChunks);
            var wasCancelled = cancellationToken.IsCancellationRequested || ex is OperationCanceledException;
            if (!wasCancelled)
            {
                var msg = string.IsNullOrEmpty(ex.Message) ? ex.GetType().Name : ex.Message;
                var errLine = $"\n==> Error: {msg}\n";
                logStr += errLine;
                onOutput(errLine);
            }

            return new SourceBuildOutcome(
                false,
                wasCancelled,
                1,
                workspace,
                srcDir,
                null,
                false,
                logStr,
                wasCancelled ? [] : DiagnoseFailure(logStr));
        }
    }

    public static void CleanupWorkspace(string? workspaceDir)
    {
        try
        {
            if (string.IsNullOrEmpty(workspaceDir))
            {
                return;
            }

            if (!Path.GetFileName(workspaceDir).StartsWith("archive-installer-build-", StringComparison.Ordinal))
            {
                return;
            }

            if (Directory.Exists(workspaceDir))
            {
                UnixFs.DeleteRecursively(workspaceDir);
            }
        }
        catch
        {
        }
    }

    public static string? ResolveStagedInstallDir(string stageDir, string targetPath)
    {
        var relTarget = targetPath.TrimStart('/');
        string[] candidates =
        [
            Path.Combine(stageDir, relTarget),
            Path.Combine(stageDir, "usr", "local"),
            Path.Combine(stageDir, "usr"),
            stageDir,
        ];

        foreach (var cand in candidates)
        {
            if (Directory.Exists(cand) && DirHasFiles(cand))
            {
                return cand;
            }
        }

        return null;
    }

    private static bool DirHasFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(dir);
            }
            catch
            {
                continue;
            }

            foreach (var full in entries)
            {
                try
                {
                    if (UnixFs.IsSymlink(full) || File.Exists(full))
                    {
                        return true;
                    }

                    if (Directory.Exists(full))
                    {
                        stack.Push(full);
                    }
                }
                catch
                {
                }
            }
        }

        return false;
    }

    private static void ExtractArchive(string archivePath, string dest, CancellationToken cancellationToken)
    {
        if (Normalizer.IsZipArchive(archivePath))
        {
            // Prefer bsdtar / python3 over unzip: GNOME Flatpak runtimes ship bsdunzip
            // as /usr/bin/unzip, which silently drops valid in-archive relative "../" symlinks.
            if (UnixFs.FindExecutable("bsdtar") is { } bsdtar)
            {
                var res = SubprocessOutput.Run([bsdtar, "--no-same-owner", "-xf", archivePath, "-C", dest], CLocaleEnv, cancellationToken: cancellationToken);
                if (!res.Success)
                {
                    throw new ArchiveError(string.IsNullOrWhiteSpace(res.Stderr) ? "Zip extraction failed." : res.Stderr.Trim());
                }

                return;
            }

            if (UnixFs.FindExecutable("python3") is { } python3)
            {
                var res = SubprocessOutput.Run([python3, "-c", PrivilegedRunner.ZipExtractPython, archivePath, dest], CLocaleEnv, cancellationToken: cancellationToken);
                if (!res.Success)
                {
                    throw new ArchiveError(string.IsNullOrWhiteSpace(res.Stderr) ? "Zip extraction failed." : res.Stderr.Trim());
                }

                return;
            }

            if (UnixFs.FindExecutable("unzip") is { } unzip)
            {
                var res = SubprocessOutput.Run([unzip, "-q", "-o", archivePath, "-d", dest], CLocaleEnv, cancellationToken: cancellationToken);
                if (!res.Success)
                {
                    throw new ArchiveError(string.IsNullOrWhiteSpace(res.Stderr) ? "Zip extraction failed." : res.Stderr.Trim());
                }

                return;
            }

            ZipFile.ExtractToDirectory(archivePath, dest, overwriteFiles: true);
            return;
        }

        var tar = UnixFs.FindExecutable("tar") ?? "/usr/bin/tar";
        var tarRes = SubprocessOutput.Run([tar, "--auto-compress", "--no-same-owner", "-xf", archivePath, "-C", dest], CLocaleEnv, cancellationToken: cancellationToken);
        if (!tarRes.Success)
        {
            throw new ArchiveError(string.IsNullOrWhiteSpace(tarRes.Stderr) ? "Archive extraction failed." : tarRes.Stderr.Trim());
        }
    }

    private sealed record MakefileInfo(
        Dictionary<string, List<string>> Targets,
        string? FirstTarget,
        bool UsesCrystalFlags,
        bool UsesDestdir,
        bool UsesPrefix,
        bool UsesGResource,
        bool UsesMsgfmt,
        bool UsesDotNet);

    private static bool IsDotNetProjectFile(string name) =>
        name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase);

    private static bool IsDotNetSolutionOrProject(string name) =>
        name.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ||
        IsDotNetProjectFile(name);

    private static string? FindCompanionMakefile(
        string detectedFile,
        Dictionary<string, string> rootFiles,
        Dictionary<string, string> nestedFiles)
    {
        var dir = Path.GetDirectoryName(detectedFile) ?? string.Empty;
        if (string.IsNullOrEmpty(dir) || dir == ".")
        {
            return rootFiles.GetValueOrDefault("gnumakefile") ?? rootFiles.GetValueOrDefault("makefile");
        }

        foreach (var needle in new[] { "gnumakefile", "makefile" })
        {
            if (nestedFiles.TryGetValue(needle, out var cand) && (Path.GetDirectoryName(cand) ?? string.Empty) == dir)
            {
                return cand;
            }
        }

        return null;
    }

    private static MakefileInfo InspectMakefile(string content)
    {
        var targets = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        string? firstTarget = null;
        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrEmpty(line) || line.StartsWith('\t') || line.TrimStart().StartsWith('#'))
            {
                continue;
            }

            var m = MakefileTargetRegex().Match(line);
            if (!m.Success)
            {
                continue;
            }

            var name = m.Groups[1].Value;
            if (name.StartsWith('.'))
            {
                continue;
            }

            firstTarget ??= name;
            var depText = m.Groups[2].Value.Split('#', 2)[0];
            var deps = depText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();
            targets[name] = deps;
        }

        return new MakefileInfo(
            Targets: targets,
            FirstTarget: firstTarget,
            UsesCrystalFlags: content.Contains("CRYSTAL_FLAGS", StringComparison.Ordinal),
            UsesDestdir: content.Contains("DESTDIR", StringComparison.Ordinal),
            UsesPrefix: content.Contains("PREFIX", StringComparison.Ordinal),
            UsesGResource: content.Contains("glib-compile-resources", StringComparison.Ordinal),
            UsesMsgfmt: content.Contains("msgfmt", StringComparison.Ordinal),
            UsesDotNet: DotNetCommandRegex().IsMatch(content));
    }

    private static List<ToolRequirement> MakefileExtraTools(MakefileInfo mf, bool includeMake)
    {
        var tools = new List<ToolRequirement>();
        if (includeMake)
        {
            tools.Add(new("GNU Make", ["make"]));
        }

        if (mf.UsesGResource)
        {
            tools.Add(new("GLib Resource Compiler", ["glib-compile-resources"]));
        }

        if (mf.UsesMsgfmt)
        {
            tools.Add(new("GNU Gettext", ["msgfmt"]));
        }

        if (mf.UsesDotNet)
        {
            tools.Add(new(".NET SDK", ["dotnet"]));
        }

        return tools;
    }

    private static string? MakeRecipe(string makefileRel, MakefileInfo mf)
    {
        var firstIsHelp = mf.FirstTarget is not null &&
            (mf.FirstTarget.Equals("help", StringComparison.OrdinalIgnoreCase) ||
             mf.FirstTarget.Equals("usage", StringComparison.OrdinalIgnoreCase));

        string? buildTarget = null;
        if (firstIsHelp)
        {
            if (mf.Targets.ContainsKey("all"))
            {
                buildTarget = "all";
            }
            else if (mf.Targets.ContainsKey("build"))
            {
                buildTarget = "build";
            }
        }

        if (buildTarget is null)
        {
            return null;
        }

        var dir = Path.GetDirectoryName(makefileRel) ?? string.Empty;
        var subdirPrefix = string.IsNullOrEmpty(dir) || dir == "."
            ? string.Empty
            : $"cd \"{dir.Replace("\"", "\\\"", StringComparison.Ordinal)}\"\n";

        var lines = new List<string>
        {
            $"make -j\"$(nproc)\" PREFIX=\"$PREFIX\" {buildTarget}",
        };

        if (mf.Targets.ContainsKey("install"))
        {
            lines.Add("make DESTDIR=\"$STAGE\" PREFIX=\"$PREFIX\" install || true");
        }

        return subdirPrefix + string.Join('\n', lines);
    }

    private static (string Commands, List<ToolRequirement> Tools)? DotNetMakefileRecipe(string makefileRel, MakefileInfo mf)
    {
        if (!mf.Targets.ContainsKey("install") || !mf.UsesDestdir)
        {
            return null;
        }

        var dir = Path.GetDirectoryName(makefileRel) ?? string.Empty;
        var subdirPrefix = string.IsNullOrEmpty(dir) || dir == "."
            ? string.Empty
            : $"cd \"{dir.Replace("\"", "\\\"", StringComparison.Ordinal)}\"\n";

        var prefixArg = mf.UsesPrefix ? "PREFIX=\"$PREFIX\" " : string.Empty;
        var installDeps = mf.Targets.GetValueOrDefault("install") ?? [];
        var installBuilds =
            installDeps.Contains("build", StringComparer.Ordinal) ||
            installDeps.Contains("all", StringComparer.Ordinal) ||
            installDeps.Contains("publish", StringComparer.Ordinal);

        var lines = new List<string>();
        if (!installBuilds)
        {
            if (mf.Targets.ContainsKey("build"))
            {
                lines.Add($"make {prefixArg}build");
            }
            else if (mf.Targets.ContainsKey("all"))
            {
                lines.Add($"make {prefixArg}all");
            }
        }

        lines.Add($"make DESTDIR=\"$STAGE\" {prefixArg}install");
        return (subdirPrefix + string.Join('\n', lines), MakefileExtraTools(mf, includeMake: true));
    }

    private static string? DotNetPublishRecipe(
        IReadOnlyList<string> dotnetProjects,
        string? archivePath,
        string? singleRoot,
        IReadOnlyDictionary<string, string>? projectFileContents,
        CancellationToken cancellationToken)
    {
        var executableProjects = new List<string>();
        var inspectedAny = false;

        foreach (var projRel in dotnetProjects.OrderBy(p => p, StringComparer.Ordinal).Take(32))
        {
            string? xml = null;
            if (projectFileContents is not null && projectFileContents.TryGetValue(projRel, out var provided))
            {
                xml = provided;
            }
            else if (archivePath is not null)
            {
                xml = ExtractDocFile(archivePath, singleRoot, projRel, maxBytes: 65_536, cancellationToken: cancellationToken);
            }

            if (string.IsNullOrEmpty(xml))
            {
                continue;
            }

            inspectedAny = true;
            if (DotNetTestProjectRegex().IsMatch(xml) ||
                xml.Contains("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (DotNetExecutableOutputTypeRegex().IsMatch(xml) ||
                DotNetExecutableSdkRegex().IsMatch(xml))
            {
                executableProjects.Add(projRel);
            }
        }

        IReadOnlyList<string> targets;
        if (executableProjects.Count > 0)
        {
            targets = executableProjects;
        }
        else if (!inspectedAny)
        {
            // No archive/content available (e.g. synthetic listing): pick non-test projects.
            var nonTests = dotnetProjects
                .Where(p => !p.Contains("test", StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p.Count(c => c == '/'))
                .ThenBy(p => p, StringComparer.Ordinal)
                .ToList();
            if (nonTests.Count == 1)
            {
                targets = nonTests;
            }
            else
            {
                return null;
            }
        }
        else
        {
            return null;
        }

        var lines = new List<string> { "mkdir -p \"$STAGE$PREFIX\"" };
        foreach (var target in targets)
        {
            var escaped = target.Replace("\"", "\\\"", StringComparison.Ordinal);
            lines.Add($"dotnet publish \"{escaped}\" -c Release -p:AllowMissingPrunePackageData=true -o \"$STAGE$PREFIX\"");
        }

        return string.Join('\n', lines);
    }

    private static (string Commands, List<ToolRequirement> Tools)? CrystalMakefileRecipe(string makefileRel, MakefileInfo mf)
    {
        var hasSetup = mf.Targets.ContainsKey("setup");
        var hasBuild = mf.Targets.ContainsKey("build");
        var hasAll = mf.Targets.ContainsKey("all");
        var hasInstall = mf.Targets.ContainsKey("install");
        if (!hasBuild && !hasInstall)
        {
            return null;
        }

        var dir = Path.GetDirectoryName(makefileRel) ?? string.Empty;
        var subdirPrefix = string.IsNullOrEmpty(dir) || dir == "."
            ? string.Empty
            : $"cd \"{dir.Replace("\"", "\\\"", StringComparison.Ordinal)}\"\n";

        var lines = new List<string>();
        if (hasSetup)
        {
            lines.Add("make setup");
        }
        else
        {
            lines.Add("shards install");
            lines.Add("if [ -x bin/gi-crystal ]; then ./bin/gi-crystal; fi");
        }

        var vars = new List<string>();
        if (mf.UsesPrefix)
        {
            vars.Add("PREFIX=\"$PREFIX\"");
        }

        if (mf.UsesCrystalFlags)
        {
            vars.Add("CRYSTAL_FLAGS=\"--release\"");
        }

        var varStr = vars.Count == 0 ? string.Empty : string.Join(' ', vars) + " ";

        var installDeps = mf.Targets.GetValueOrDefault("install") ?? [];
        var installRunsBuild = hasInstall &&
            ((hasBuild && installDeps.Contains("build", StringComparer.Ordinal)) ||
             (hasAll && installDeps.Contains("all", StringComparer.Ordinal)));

        if (hasInstall && mf.UsesDestdir)
        {
            if (!installRunsBuild)
            {
                if (hasBuild)
                {
                    lines.Add($"make {varStr}build");
                }
                else if (hasAll)
                {
                    lines.Add($"make {varStr}all");
                }
            }

            lines.Add($"make DESTDIR=\"$STAGE\" {varStr}install");
        }
        else if (hasInstall)
        {
            if (!installRunsBuild)
            {
                if (hasBuild)
                {
                    lines.Add($"make {varStr}build");
                }
                else if (hasAll)
                {
                    lines.Add($"make {varStr}all");
                }
            }

            lines.Add("make DESTDIR=\"$STAGE\" PREFIX=\"$PREFIX\" install || true");
        }
        else
        {
            lines.Add($"make {varStr}build");
            lines.Add("mkdir -p \"$STAGE$PREFIX/bin\"");
            lines.Add("find bin -maxdepth 1 -type f -executable ! -name 'gi-crystal' -exec cp -a {} \"$STAGE$PREFIX/bin/\" \\;");
        }

        return (subdirPrefix + string.Join('\n', lines), MakefileExtraTools(mf, includeMake: true));
    }
}
