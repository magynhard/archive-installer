require "compress/zip"
require "file_utils"
require "./normalizer"
require "./privileged_runner"
require "./subprocess_output"

module ArchiveInstaller
  record ToolRequirement,
    label : String,
    commands : Array(String) do
    def missing_label : String
      "#{label} (#{commands.first(2).join(" / ")})"
    end

    def available_label(found_command : String) : String
      "#{label} (#{found_command})"
    end
  end

  enum BuildSystem
    CMake
    Meson
    Autotools
    Make
    Cargo
    Go
    Crystal
    NodeJS
    Python
    Maven
    Gradle
    DotNet
    Nix
    UnknownSource
    Custom

    def display_name : String
      case self
      when .c_make?         then "CMake"
      when .meson?          then "Meson"
      when .autotools?      then "Autotools"
      when .make?           then "Make"
      when .cargo?          then "Cargo (Rust)"
      when .go?             then "Go"
      when .crystal?        then "Crystal (Shards)"
      when .node_js?        then "Node.js / npm"
      when .python?         then "Python"
      when .maven?          then "Maven (Java)"
      when .gradle?         then "Gradle (Java)"
      when .dot_net?        then ".NET"
      when .nix?            then "Nix"
      when .unknown_source? then "Source Code"
      else                       "Custom"
      end
    end

    # Returns true for ecosystems with a reliable, self-contained unprivileged
    # build + `/opt` staging recipe. Ecosystems returning false (e.g. Node.js /
    # Electron monorepos, Python, JVM, Nix, or unknown source repos) are still
    # clearly flagged as source code so users do not mistakenly extract raw
    # repository archives expecting prebuilt binaries.
    def auto_build_supported? : Bool
      case self
      when .c_make?, .meson?, .autotools?, .make?, .cargo?, .go?, .crystal?
        true
      else
        false
      end
    end

    def needs_c_compiler? : Bool
      case self
      when .c_make?, .meson?, .autotools?, .make? then true
      else                                             false
      end
    end

    def tool_requirements(build_file : String = "") : Array(ToolRequirement)
      base = File.basename(build_file).downcase
      reqs = case self
             when .c_make?
               [
                 ToolRequirement.new("CMake", ["cmake"]),
                 ToolRequirement.new("GNU Make", ["make"]),
               ]
             when .meson?
               [
                 ToolRequirement.new("Meson", ["meson"]),
                 ToolRequirement.new("Ninja", ["ninja"]),
               ]
             when .autotools?
               list = [] of ToolRequirement
               if base.starts_with?("configure.")
                 list << ToolRequirement.new("GNU Autoconf", ["autoreconf"])
               end
               list << ToolRequirement.new("GNU Make", ["make"])
               list
             when .make?
               [ToolRequirement.new("GNU Make", ["make"])]
             when .cargo?
               [ToolRequirement.new("Rust Cargo", ["cargo"])]
             when .go?
               [ToolRequirement.new("Go Compiler", ["go"])]
             when .crystal?
               [
                 ToolRequirement.new("Shards", ["shards"]),
                 ToolRequirement.new("Crystal", ["crystal"]),
               ]
             when .node_js?
               [
                 ToolRequirement.new("Node.js", ["node"]),
                 ToolRequirement.new("npm", ["npm", "pnpm", "yarn"]),
               ]
             when .python?
               [ToolRequirement.new("Python 3", ["python3", "python"])]
             when .maven?
               [
                 ToolRequirement.new("Apache Maven", ["mvn"]),
                 ToolRequirement.new("Java JDK", ["javac"]),
               ]
             when .gradle?
               [
                 ToolRequirement.new("Gradle", ["gradle"]),
                 ToolRequirement.new("Java JDK", ["javac"]),
               ]
             when .dot_net?
               [ToolRequirement.new(".NET SDK", ["dotnet"])]
             when .nix?
               [ToolRequirement.new("Nix", ["nix"])]
             else
               [ToolRequirement.new("POSIX Shell", ["sh"])]
             end

      if needs_c_compiler?
        reqs << ToolRequirement.new("C/C++ Compiler", ["g++", "clang++", "c++", "gcc", "clang", "cc"])
      end

      reqs
    end

    def required_tools(build_file : String = "") : Array(String)
      tool_requirements(build_file).map(&.commands.first)
    end

    def default_commands(build_file : String = "") : String
      dir = File.dirname(build_file)
      subdir_prefix = (dir.empty? || dir == ".") ? "" : "cd \"#{dir.gsub("\"", "\\\"")}\"\n"
      base = File.basename(build_file).downcase

      body = case self
             when .c_make?
               <<-SH
               cmake -S . -B _build -DCMAKE_BUILD_TYPE=Release -DCMAKE_INSTALL_PREFIX="$PREFIX"
               cmake --build _build -j"$(nproc)"
               DESTDIR="$STAGE" cmake --install _build || true
               SH
             when .meson?
               <<-SH
               meson setup _build --prefix="$PREFIX" --buildtype=release
               meson compile -C _build
               DESTDIR="$STAGE" meson install -C _build || true
               SH
             when .autotools?
               prep = base.starts_with?("configure.") ? "autoreconf -fi\n" : ""
               <<-SH
               #{prep}./configure --prefix="$PREFIX"
               make -j"$(nproc)"
               make DESTDIR="$STAGE" install || true
               SH
             when .make?
               <<-SH
               make -j"$(nproc)" PREFIX="$PREFIX"
               make DESTDIR="$STAGE" PREFIX="$PREFIX" install || true
               SH
             when .cargo?
               <<-SH
               cargo build --release
               mkdir -p "$STAGE$PREFIX/bin"
               find target/release -maxdepth 1 -type f -executable ! -name '*.so' ! -name '*.d' -exec cp -a {} "$STAGE$PREFIX/bin/" \\;
               SH
             when .go?
               <<-SH
               mkdir -p "$STAGE$PREFIX/bin"
               go build -o "$STAGE$PREFIX/bin/" ./...
               SH
             when .crystal?
               <<-SH
               shards install
               if [ -x bin/gi-crystal ]; then ./bin/gi-crystal; fi
               shards build --release
               mkdir -p "$STAGE$PREFIX/bin"
               find bin -maxdepth 1 -type f -executable ! -name 'gi-crystal' -exec cp -a {} "$STAGE$PREFIX/bin/" \\;
               SH
             when .node_js?
               <<-SH
               npm ci
               npm run build
               SH
             when .python?
               <<-SH
               python3 -m pip install --prefix="$PREFIX" --root="$STAGE" .
               SH
             else
               <<-SH
               # Enter custom build commands here (PREFIX=$PREFIX, STAGE=$STAGE)
               SH
             end

      "#{subdir_prefix}#{body}"
    end
  end

  enum SourceConfidence
    None
    Ambiguous
    High
  end

  record SourceProjectInfo,
    confidence : SourceConfidence,
    build_system : BuildSystem,
    build_file : String,
    score : Int32,
    pro_reasons : Array(String),
    contra_reasons : Array(String),
    readme_files : Array(String),
    default_commands : String,
    extra_tool_requirements : Array(ToolRequirement) = [] of ToolRequirement,
    has_git_lfs : Bool = false do
    def likely_source? : Bool
      confidence.high?
    end

    def buildable? : Bool
      !confidence.none?
    end

    def auto_build_supported? : Bool
      build_system.auto_build_supported?
    end

    def has_git_lfs? : Bool
      @has_git_lfs
    end
  end

  record ToolCheckResult,
    available : Array(String),
    missing : Array(String),
    available_commands : Array(String) = [] of String,
    missing_commands : Array(String) = [] of String do
    def all_available? : Bool
      missing.empty?
    end
  end

  record SourceBuildOutcome,
    succeeded : Bool,
    cancelled : Bool,
    exit_status : Int32,
    workspace_dir : String,
    src_dir : String,
    install_source_dir : String?,
    used_prefix_install : Bool,
    log : String,
    hints : Array(String)

  module SourceBuilder
    extend self

    SOURCE_EXTENSIONS = Set{
      ".c", ".cc", ".cpp", ".cxx", ".h", ".hh", ".hpp", ".hxx",
      ".rs", ".go", ".cr", ".zig", ".vala", ".f90", ".f95", ".s",
      ".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs",
      ".py", ".java", ".kt", ".kts", ".rb", ".php", ".cs", ".swift", ".dart", ".scala",
    }

    SOURCE_DIRS = Set{
      "src", "source", "sources", "include", "deps", "third_party",
      "thirdparty", "test", "tests", "cmake", "libsrc", "packages", "crates", "cmd", "pkg",
    }

    REPO_METADATA_MARKERS = Set{
      ".gitignore", ".gitattributes", ".github", "contributing.md", "development.md",
    }

    # Build/autotools helper scripts commonly marked +x in source tarballs.
    BUILD_HELPER_SCRIPTS = Set{
      "configure", "autogen.sh", "bootstrap", "bootstrap.sh", "build.sh",
      "compile", "depcomp", "install-sh", "missing", "mkinstalldirs",
      "config.guess", "config.sub", "ltmain.sh", "test-driver", "ylwrap",
      "gradlew", "mvnw", "waf", "build-secure-wrapper.sh",
    }

    PREBUILT_BUNDLE_MARKERS = Set{
      "apprun", "resources/app.asar",
    }

    PREBUILT_RUNTIME_DIRS = Set{
      "jre", "jbr", "jdk",
    }

    # Priority order for build system descriptors.
    BUILD_DESCRIPTORS = [
      {"cmakelists.txt", BuildSystem::CMake},
      {"meson.build", BuildSystem::Meson},
      {"configure", BuildSystem::Autotools},
      {"configure.ac", BuildSystem::Autotools},
      {"configure.in", BuildSystem::Autotools},
      {"cargo.toml", BuildSystem::Cargo},
      {"go.mod", BuildSystem::Go},
      {"shard.yml", BuildSystem::Crystal},
      {"gnumakefile", BuildSystem::Make},
      {"makefile", BuildSystem::Make},
      {"package.json", BuildSystem::NodeJS},
      {"pyproject.toml", BuildSystem::Python},
      {"setup.py", BuildSystem::Python},
      {"pom.xml", BuildSystem::Maven},
      {"build.gradle", BuildSystem::Gradle},
      {"build.gradle.kts", BuildSystem::Gradle},
      {"flake.nix", BuildSystem::Nix},
    ]

    # Evaluates archive entries with pro/contra heuristics to determine whether
    # the archive is a source-code project that can be built before installing.
    def detect(
      entries : Array(ArchiveEntry),
      single_root : String?,
      executable_candidates : Array(String),
      archive_path : String? = nil,
      cancellable : Gio::Cancellable? = nil,
      makefile_content : String? = nil,
      gitattributes_content : String? = nil,
    ) : SourceProjectInfo?
      root_files = {} of String => String   # lower basename => relative path
      nested_files = {} of String => String # lower basename => relative path (depth 1)
      source_dirs_found = Set(String).new
      repo_markers_found = Set(String).new
      source_file_count = 0
      shared_lib_count = 0
      prebuilt_markers = Set(String).new
      readme_candidates = [] of String
      dotnet_file : String? = nil

      entries.each do |entry|
        rel = strip_root(entry.path, single_root)
        next if rel.empty?

        parts = rel.split('/')
        first_lower = parts.first.downcase
        lower_rel = rel.downcase
        base_lower = parts.last.downcase

        if entry.is_dir
          source_dirs_found << parts.first if parts.size == 1 && SOURCE_DIRS.includes?(first_lower)
          repo_markers_found << parts.first if parts.size == 1 && REPO_METADATA_MARKERS.includes?(first_lower)
          prebuilt_markers << "#{parts.first}/" if parts.size == 1 && PREBUILT_RUNTIME_DIRS.includes?(first_lower)
          next
        end

        if parts.size == 1
          root_files[base_lower] ||= rel
          repo_markers_found << rel if REPO_METADATA_MARKERS.includes?(base_lower)
          dotnet_file ||= rel if base_lower.ends_with?(".sln") || base_lower.ends_with?(".csproj")
          if base_lower.starts_with?("readme") || base_lower.starts_with?("install") ||
             base_lower.starts_with?("building") || base_lower.starts_with?("development") ||
             base_lower.starts_with?("contributing")
            readme_candidates << rel
          end
        elsif parts.size == 2
          nested_files[base_lower] ||= rel
          repo_markers_found << parts.first if REPO_METADATA_MARKERS.includes?(first_lower)
        end

        if parts.size >= 2 && SOURCE_DIRS.includes?(first_lower)
          source_dirs_found << parts.first
        end
        if parts.size >= 2 && PREBUILT_RUNTIME_DIRS.includes?(first_lower)
          prebuilt_markers << "#{parts.first}/"
        end

        ext = File.extname(base_lower)
        if SOURCE_EXTENSIONS.includes?(ext)
          source_file_count += 1
        end

        if base_lower.ends_with?(".so") || base_lower.includes?(".so.")
          shared_lib_count += 1
        end

        if PREBUILT_BUNDLE_MARKERS.includes?(lower_rel) || (parts.size <= 2 && ext == ".jar")
          prebuilt_markers << rel
        end
      end

      detected_system : BuildSystem? = nil
      detected_file : String? = nil

      BUILD_DESCRIPTORS.each do |needle, system|
        if found = root_files[needle]?
          detected_system = system
          detected_file = found
          break
        end
      end

      if detected_system.nil? && dotnet_file
        detected_system = BuildSystem::DotNet
        detected_file = dotnet_file
      end

      unless detected_system
        # Tolerant fallback: allow a build descriptor one folder deep (e.g. src/Makefile)
        # only when there are also source files.
        if source_file_count > 0
          BUILD_DESCRIPTORS.each do |needle, system|
            if found = nested_files[needle]?
              detected_system = system
              detected_file = found
              break
            end
          end
        end
      end

      # Filter out build helper scripts from executable candidates so `./configure`
      # or `autogen.sh` don't count as prebuilt application binaries.
      prebuilt_execs = executable_candidates.reject do |cand|
        BUILD_HELPER_SCRIPTS.includes?(File.basename(cand).downcase)
      end

      # Generic source-repo fallback when no known descriptor matched, yet the
      # archive clearly looks like a source repository with zero prebuilt binaries.
      if detected_system.nil?
        if prebuilt_execs.empty? && shared_lib_count == 0 && prebuilt_markers.empty? &&
           source_file_count >= 5 && (!source_dirs_found.empty? || !repo_markers_found.empty?)
          detected_system = BuildSystem::UnknownSource
          detected_file = repo_markers_found.first? || source_dirs_found.first? || "src"
        else
          return nil
        end
      end

      return nil unless detected_system && detected_file

      score = 0
      pro = [] of String
      contra = [] of String

      score += detected_system.unknown_source? ? 25 : 40
      pro << detected_file

      unless source_dirs_found.empty?
        score += 20
        pro << source_dirs_found.to_a.sort.first(3).map { |d| "#{d}/" }.join(", ")
      end

      unless repo_markers_found.empty?
        score += 10
        pro << "repository metadata" if detected_system.unknown_source?
      end

      if source_file_count >= 3
        score += 20
        pro << "#{source_file_count} source files"
      elsif source_file_count >= 1
        score += 10
        pro << "#{source_file_count} source file(s)"
      end

      if prebuilt_execs.empty? && shared_lib_count == 0 && prebuilt_markers.empty?
        score += 15
        pro << "no prebuilt binaries"
      else
        unless prebuilt_execs.empty?
          score -= 45
          contra << "#{prebuilt_execs.size} prebuilt executable(s)"
        end
        if shared_lib_count > 0
          score -= 35
          contra << "shared libraries (.so)"
        end
        unless prebuilt_markers.empty?
          score -= 35
          contra << "prebuilt runtime/bundle"
        end
      end

      confidence = score >= 45 ? SourceConfidence::High : SourceConfidence::Ambiguous

      sorted_readmes = readme_candidates.uniq.sort_by do |f|
        lower = File.basename(f).downcase
        priority = if lower.starts_with?("install")
                     0
                   elsif lower.starts_with?("building")
                     1
                   elsif lower.starts_with?("development")
                     2
                   elsif lower.starts_with?("readme")
                     3
                   else
                     4
                   end
        {priority, lower}
      end

      default_cmds = detected_system.default_commands(detected_file)
      extra_reqs = [] of ToolRequirement

      companion_makefile : String? = if detected_system.crystal?
        find_companion_makefile(detected_file, root_files, nested_files)
      elsif detected_system.make?
        detected_file
      end

      if companion_makefile
        mf_text = makefile_content || (archive_path ? extract_doc_file(archive_path, single_root, companion_makefile, cancellable: cancellable) : nil)
        if mf_text && !mf_text.empty?
          mf = inspect_makefile(mf_text)
          if detected_system.crystal?
            if custom = crystal_makefile_recipe(companion_makefile, mf)
              default_cmds = custom[0]
              extra_reqs = custom[1]
              pro << companion_makefile unless pro.includes?(companion_makefile)
            end
          elsif detected_system.make?
            extra_reqs = makefile_extra_tools(mf, include_make: false)
          end
        end
      end

      has_git_lfs = false
      if gitattr_rel = root_files[".gitattributes"]?
        gitattr_text = gitattributes_content || (archive_path ? extract_doc_file(archive_path, single_root, gitattr_rel, max_bytes: 16_384, cancellable: cancellable) : nil)
        if gitattr_text && gitattr_text.includes?("filter=lfs")
          has_git_lfs = true
        end
      end

      SourceProjectInfo.new(
        confidence: confidence,
        build_system: detected_system,
        build_file: detected_file,
        score: score,
        pro_reasons: pro,
        contra_reasons: contra,
        readme_files: sorted_readmes,
        default_commands: default_cmds,
        extra_tool_requirements: extra_reqs,
        has_git_lfs: has_git_lfs
      )
    end

    def check_tools(
      src : SourceProjectInfo,
      checker : Proc(String, Bool)? = nil,
    ) : ToolCheckResult
      check_tools(src.build_system, src.build_file, checker, src.extra_tool_requirements)
    end

    def check_tools(
      build_system : BuildSystem,
      build_file : String = "",
      checker : Proc(String, Bool)? = nil,
      extra_requirements : Array(ToolRequirement) = [] of ToolRequirement,
    ) : ToolCheckResult
      available = [] of String
      missing = [] of String
      available_cmds = [] of String
      missing_cmds = [] of String

      probe = checker || ->(tool : String) { tool_available?(tool) }

      reqs = build_system.tool_requirements(build_file).dup
      seen_primary = reqs.map(&.commands.first).to_set
      extra_requirements.each do |req|
        next if req.commands.empty? || seen_primary.includes?(req.commands.first)
        seen_primary << req.commands.first
        reqs << req
      end

      reqs.each do |req|
        found = req.commands.find { |cmd| probe.call(cmd) }
        if found
          available << req.available_label(found)
          available_cmds << found
        else
          missing << req.missing_label
          missing_cmds << req.commands.first
        end
      end

      ToolCheckResult.new(
        available: available.uniq,
        missing: missing.uniq,
        available_commands: available_cmds.uniq,
        missing_commands: missing_cmds.uniq
      )
    end

    def tool_available?(tool : String) : Bool
      if PrivilegedRunner.host_spawn_available? && (spawn = Process.find_executable("flatpak-spawn"))
        res = SubprocessOutput.run([spawn, "--host", "/bin/sh", "-c", "command -v \"$1\" >/dev/null 2>&1", "--", tool], {"LC_ALL" => "C", "LANG" => "C"})
        return res.success?
      end
      !Process.find_executable(tool).nil?
    rescue
      false
    end

    # Extracts a small documentation or build file directly from the archive.
    def extract_doc_file(
      archive_path : String,
      single_root : String?,
      rel_path : String,
      max_bytes : Int32 = 65_536,
      cancellable : Gio::Cancellable? = nil,
    ) : String?
      member = single_root && !single_root.empty? ? "#{single_root}/#{rel_path}" : rel_path

      if Normalizer.zip_archive?(archive_path)
        Compress::Zip::File.open(archive_path) do |zip|
          entry = zip.entries.find { |e| e.filename.lchop("./") == member }
          return nil unless entry
          entry.open do |io|
            buf = Bytes.new(max_bytes)
            n = io.read(buf)
            return String.new(buf[0, n]).scrub
          end
        end
      else
        tar = Process.find_executable("tar") || "/usr/bin/tar"
        [member, "./#{member}"].each do |candidate|
          res = SubprocessOutput.run([tar, "--auto-compress", "-xOf", archive_path, candidate], {"LC_ALL" => "C", "LANG" => "C"}, cancellable: cancellable)
          if res.success? && !res.stdout.empty?
            return res.stdout.byte_slice(0, Math.min(res.stdout.bytesize, max_bytes)).scrub
          end
        end
      end
      nil
    rescue
      nil
    end

    ANSI_ESCAPE_REGEX = /\e(?:\[[0-9;?]*[ -\/]*[@-~]|\][^\a\e]*(?:\a|\e\\))/

    def strip_ansi(text : String) : String
      text.gsub(ANSI_ESCAPE_REGEX, "").gsub('\r', "")
    end

    # Scans a failed build log for common missing-tool or missing-library errors
    # and returns concise, deduplicated diagnostic hints.
    def diagnose_failure(log_text : String) : Array(String)
      hints = [] of String
      seen = Set(String).new

      add_hint = ->(msg : String) {
        return if seen.includes?(msg) || hints.size >= 6
        seen << msg
        hints << msg
      }

      strip_ansi(log_text).each_line do |raw|
        line = raw.strip
        next if line.empty?

        if line.matches?(/git[\s-]*lfs/i)
          add_hint.call("Missing Git LFS files — repository ZIP snapshots omit LFS binary assets; download an official release archive instead")
        elsif m = line.match(/Could NOT find ([A-Za-z0-9_+.-]+)/)
          add_hint.call("Missing CMake dependency: #{m[1]}")
        elsif m = line.match(/Could not find a package configuration file provided by "([^"]+)"/i)
          add_hint.call("Missing CMake package: #{m[1]}")
        elsif line.includes?("No CMAKE_CXX_COMPILER could be found")
          add_hint.call("Missing C++ compiler (g++ or clang++)")
        elsif line.includes?("No CMAKE_C_COMPILER could be found")
          add_hint.call("Missing C compiler (gcc or clang)")
        elsif m = line.match(/No package '([^']+)' found/i)
          add_hint.call("Missing pkg-config library: #{m[1]}")
        elsif m = line.match(/Dependency "([^"]+)" not found/i)
          add_hint.call("Missing Meson dependency: #{m[1]}")
        elsif m = line.match(/fatal error:\s*([^:\s]+):\s*No such file or directory/i)
          add_hint.call("Missing development header: #{m[1]}")
        elsif m = line.match(/cannot find -l([A-Za-z0-9_+.-]+)/i)
          add_hint.call("Missing linker library: lib#{m[1]}")
        elsif m = line.match(/GICrystal\.require\("([^"]+)"(?:,\s*"([^"]+)")?\)/)
          ver = m[2]? ? " #{m[2]}" : ""
          add_hint.call("Missing GI-Crystal bindings for #{m[1]}#{ver} (run ./bin/gi-crystal and ensure the matching .gir development package is installed)")
        elsif m = line.match(/Namespace ['"]?([A-Za-z0-9_.-]+)['"]?(?:\s+version ['"]?([^'"]+)['"]?)?\s+not found/i)
          ver = m[2]? ? " #{m[2]}" : ""
          add_hint.call("Missing GObject Introspection typelib/GIR: #{m[1]}#{ver}")
        elsif m = line.match(/:\s*([A-Za-z0-9_+.-]+):\s*(?:not found|command not found)/i)
          add_hint.call("Missing command: #{m[1]}")
        end
      end

      hints
    end

    # Extracts the archive into an unprivileged temporary workspace and executes
    # `commands`, streaming combined stdout/stderr live to `&on_output`.
    def build(
      archive_path : String,
      single_root : String?,
      folder_name : String,
      target_path : String,
      commands : String,
      cancellable : Gio::Cancellable? = nil,
      &on_output : String ->
    ) : SourceBuildOutcome
      safe_slug = Normalizer.sanitize_slug(folder_name)
      safe_slug = "source" if safe_slug.empty?
      use_host_spawn = PrivilegedRunner.host_spawn_available?
      base_tmp = if use_host_spawn
                   cache_dir = ENV["XDG_CACHE_HOME"]?
                   cache_dir && !cache_dir.empty? ? cache_dir : Dir.tempdir
                 else
                   Dir.tempdir
                 end
      workspace = File.join(base_tmp, "archive-installer-build-#{safe_slug}-#{Process.pid}-#{Random.rand(100_000)}")
      extract_dir = File.join(workspace, "extract")
      src_dir = File.join(workspace, "src")
      stage_dir = File.join(workspace, "stage")
      log_chunks = [] of String

      Dir.mkdir_p(extract_dir)
      Dir.mkdir_p(stage_dir)

      emit = ->(text : String) {
        log_chunks << text
        on_output.call(text)
      }

      emit.call("==> Extracting #{File.basename(archive_path)}...\n")
      extract_archive(archive_path, extract_dir, cancellable)

      if single_root && !single_root.empty? && !single_root.includes?("/") && single_root != ".."
        candidate = File.join(extract_dir, single_root)
        if Dir.exists?(candidate)
          File.rename(candidate, src_dir)
          FileUtils.rm_rf(extract_dir)
        else
          File.rename(extract_dir, src_dir)
        end
      else
        File.rename(extract_dir, src_dir)
      end

      emit.call("==> Running build commands (PREFIX=#{target_path})...\n")
      script = "set -eu\n#{commands}\n"

      env = {
        "PREFIX"   => target_path,
        "STAGE"    => stage_dir,
        "LC_ALL"   => "C",
        "LANG"     => "C",
        "NO_COLOR" => "1",
        "CLICOLOR" => "0",
        "TERM"     => "dumb",
      }

      cmd = if use_host_spawn && (spawn = Process.find_executable("flatpak-spawn"))
              [spawn, "--host", "--watch-bus", "--directory=#{src_dir}", "--env=PREFIX=#{target_path}", "--env=STAGE=#{stage_dir}", "--env=LC_ALL=C", "--env=LANG=C", "--env=NO_COLOR=1", "--env=CLICOLOR=0", "--env=TERM=dumb", "/bin/sh", "-c", script]
            else
              ["/bin/sh", "-c", script]
            end

      result = SubprocessOutput.stream(cmd, env, cwd: src_dir, cancellable: cancellable) do |chunk|
        emit.call(chunk)
      end

      log_str = log_chunks.join
      if cancellable.try(&.is_cancelled)
        return SourceBuildOutcome.new(
          succeeded: false,
          cancelled: true,
          exit_status: result.exit_status,
          workspace_dir: workspace,
          src_dir: src_dir,
          install_source_dir: nil,
          used_prefix_install: false,
          log: log_str,
          hints: [] of String
        )
      end

      unless result.success?
        emit.call("\n==> Build failed with exit code #{result.exit_status}.\n")
        final_log = log_chunks.join
        return SourceBuildOutcome.new(
          succeeded: false,
          cancelled: false,
          exit_status: result.exit_status,
          workspace_dir: workspace,
          src_dir: src_dir,
          install_source_dir: nil,
          used_prefix_install: false,
          log: final_log,
          hints: diagnose_failure(final_log)
        )
      end

      staged_root = resolve_staged_install_dir(stage_dir, target_path)
      if staged_root
        emit.call("\n==> Staged clean prefix install ready.\n")
        SourceBuildOutcome.new(
          succeeded: true,
          cancelled: false,
          exit_status: 0,
          workspace_dir: workspace,
          src_dir: src_dir,
          install_source_dir: staged_root,
          used_prefix_install: true,
          log: log_chunks.join,
          hints: [] of String
        )
      else
        emit.call("\n==> No DESTDIR install output detected; installing built project directory directly.\n")
        SourceBuildOutcome.new(
          succeeded: true,
          cancelled: false,
          exit_status: 0,
          workspace_dir: workspace,
          src_dir: src_dir,
          install_source_dir: src_dir,
          used_prefix_install: false,
          log: log_chunks.join,
          hints: [] of String
        )
      end
    rescue ex
      log_str = log_chunks ? log_chunks.join : ""
      was_cancelled = cancellable.try(&.is_cancelled) == true
      unless was_cancelled
        msg = ex.message || ex.class.name
        log_str += "\n==> Error: #{msg}\n"
        on_output.call("\n==> Error: #{msg}\n")
      end
      SourceBuildOutcome.new(
        succeeded: false,
        cancelled: was_cancelled,
        exit_status: 1,
        workspace_dir: workspace || "",
        src_dir: src_dir || "",
        install_source_dir: nil,
        used_prefix_install: false,
        log: log_str,
        hints: was_cancelled ? [] of String : diagnose_failure(log_str)
      )
    end

    def cleanup_workspace(workspace_dir : String?) : Nil
      return unless workspace_dir && !workspace_dir.empty?
      return unless File.basename(workspace_dir).starts_with?("archive-installer-build-")
      FileUtils.rm_rf(workspace_dir) if Dir.exists?(workspace_dir)
    rescue
      nil
    end

    # Resolves the cleanest populated directory inside `stage_dir` produced by
    # `DESTDIR="$STAGE"` install steps, or returns `nil` when nothing was staged.
    def resolve_staged_install_dir(stage_dir : String, target_path : String) : String?
      rel_target = target_path.lstrip("/")
      candidates = [
        File.join(stage_dir, rel_target),
        File.join(stage_dir, "usr", "local"),
        File.join(stage_dir, "usr"),
        stage_dir,
      ]
      candidates.each do |cand|
        return cand if Dir.exists?(cand) && dir_has_files?(cand)
      end
      nil
    end

    private def dir_has_files?(root : String) : Bool
      stack = [root]
      while dir = stack.pop?
        begin
          Dir.each_child(dir) do |entry|
            full = File.join(dir, entry)
            info = File.info(full, follow_symlinks: false)
            return true if info.file? || info.symlink?
            stack << full if info.directory?
          end
        rescue File::Error
          next
        end
      end
      false
    end

    private def extract_archive(archive_path : String, dest : String, cancellable : Gio::Cancellable?) : Nil
      if Normalizer.zip_archive?(archive_path)
        if unzip = Process.find_executable("unzip")
          res = SubprocessOutput.run([unzip, "-q", "-o", archive_path, "-d", dest], {"LC_ALL" => "C", "LANG" => "C"}, cancellable: cancellable)
          unless res.success?
            detail = res.stderr.strip
            raise ArchiveError.new(detail.empty? ? "Zip extraction failed." : detail)
          end
        elsif bsdtar = Process.find_executable("bsdtar")
          res = SubprocessOutput.run([bsdtar, "--no-same-owner", "-xf", archive_path, "-C", dest], {"LC_ALL" => "C", "LANG" => "C"}, cancellable: cancellable)
          unless res.success?
            detail = res.stderr.strip
            raise ArchiveError.new(detail.empty? ? "Zip extraction failed." : detail)
          end
        elsif python3 = Process.find_executable("python3")
          res = SubprocessOutput.run([python3, "-c", PrivilegedRunner::ZIP_EXTRACT_PYTHON, archive_path, dest], {"LC_ALL" => "C", "LANG" => "C"}, cancellable: cancellable)
          unless res.success?
            detail = res.stderr.strip
            raise ArchiveError.new(detail.empty? ? "Zip extraction failed." : detail)
          end
        else
          Compress::Zip::File.open(archive_path) do |zip|
            zip.entries.each do |entry|
              out_path = File.join(dest, entry.filename)
              if entry.dir?
                Dir.mkdir_p(out_path)
              else
                Dir.mkdir_p(File.dirname(out_path))
                entry.open do |io|
                  File.open(out_path, "wb") { |out_io| IO.copy(io, out_io) }
                end
              end
            end
          end
        end
      else
        tar = Process.find_executable("tar") || "/usr/bin/tar"
        res = SubprocessOutput.run([tar, "--auto-compress", "--no-same-owner", "-xf", archive_path, "-C", dest], {"LC_ALL" => "C", "LANG" => "C"}, cancellable: cancellable)
        unless res.success?
          detail = res.stderr.strip
          raise ArchiveError.new(detail.empty? ? "Archive extraction failed." : detail)
        end
      end
    end

    private record MakefileInfo,
      targets : Hash(String, Array(String)),
      uses_crystal_flags : Bool,
      uses_destdir : Bool,
      uses_prefix : Bool,
      uses_gresource : Bool,
      uses_msgfmt : Bool

    private def find_companion_makefile(
      detected_file : String,
      root_files : Hash(String, String),
      nested_files : Hash(String, String),
    ) : String?
      dir = File.dirname(detected_file)
      if dir.empty? || dir == "."
        root_files["gnumakefile"]? || root_files["makefile"]?
      else
        ["gnumakefile", "makefile"].each do |needle|
          if cand = nested_files[needle]?
            return cand if File.dirname(cand) == dir
          end
        end
        nil
      end
    end

    private def inspect_makefile(content : String) : MakefileInfo
      targets = {} of String => Array(String)
      content.each_line do |line|
        next if line.empty? || line.starts_with?('\t') || line.lstrip.starts_with?('#')
        if m = line.match(/\A([A-Za-z0-9_.-]+)\s*:(?!=)(.*)\z/)
          name = m[1]
          next if name.starts_with?('.')
          deps = m[2].split('#', 2).first.split(/\s+/, remove_empty: true)
          targets[name] = deps
        end
      end

      MakefileInfo.new(
        targets: targets,
        uses_crystal_flags: content.includes?("CRYSTAL_FLAGS"),
        uses_destdir: content.includes?("DESTDIR"),
        uses_prefix: content.includes?("PREFIX"),
        uses_gresource: content.includes?("glib-compile-resources"),
        uses_msgfmt: content.includes?("msgfmt"),
      )
    end

    private def makefile_extra_tools(mf : MakefileInfo, include_make : Bool) : Array(ToolRequirement)
      tools = [] of ToolRequirement
      tools << ToolRequirement.new("GNU Make", ["make"]) if include_make
      tools << ToolRequirement.new("GLib Resource Compiler", ["glib-compile-resources"]) if mf.uses_gresource
      tools << ToolRequirement.new("GNU Gettext", ["msgfmt"]) if mf.uses_msgfmt
      tools
    end

    private def crystal_makefile_recipe(makefile_rel : String, mf : MakefileInfo) : {String, Array(ToolRequirement)}?
      has_setup = mf.targets.has_key?("setup")
      has_build = mf.targets.has_key?("build")
      has_all = mf.targets.has_key?("all")
      has_install = mf.targets.has_key?("install")
      return nil unless has_build || has_install

      dir = File.dirname(makefile_rel)
      subdir_prefix = (dir.empty? || dir == ".") ? "" : "cd \"#{dir.gsub("\"", "\\\"")}\"\n"

      lines = [] of String
      if has_setup
        lines << "make setup"
      else
        lines << "shards install"
        lines << "if [ -x bin/gi-crystal ]; then ./bin/gi-crystal; fi"
      end

      vars = [] of String
      vars << "PREFIX=\"$PREFIX\"" if mf.uses_prefix
      vars << "CRYSTAL_FLAGS=\"--release\"" if mf.uses_crystal_flags
      var_str = vars.empty? ? "" : "#{vars.join(" ")} "

      install_deps = mf.targets["install"]? || [] of String
      install_runs_build = has_install && ((has_build && install_deps.includes?("build")) || (has_all && install_deps.includes?("all")))

      if has_install && mf.uses_destdir
        unless install_runs_build
          if has_build
            lines << "make #{var_str}build"
          elsif has_all
            lines << "make #{var_str}all"
          end
        end
        lines << "make DESTDIR=\"$STAGE\" #{var_str}install"
      elsif has_install
        unless install_runs_build
          if has_build
            lines << "make #{var_str}build"
          elsif has_all
            lines << "make #{var_str}all"
          end
        end
        lines << "make DESTDIR=\"$STAGE\" PREFIX=\"$PREFIX\" install || true"
      else
        lines << "make #{var_str}build"
        lines << "mkdir -p \"$STAGE$PREFIX/bin\""
        lines << "find bin -maxdepth 1 -type f -executable ! -name 'gi-crystal' -exec cp -a {} \"$STAGE$PREFIX/bin/\" \\;"
      end

      {"#{subdir_prefix}#{lines.join("\n")}", makefile_extra_tools(mf, include_make: true)}
    end

    private def strip_root(path : String, single_root : String?) : String
      return path unless single_root
      return "" if path == single_root
      prefix = "#{single_root}/"
      path.starts_with?(prefix) ? path[prefix.size..] : path
    end
  end
end
