require "compress/zip"
require "file_utils"
require "./subprocess_output"

module ArchiveInstaller
  class PrivilegedError < Exception
    getter? cancelled : Bool

    def initialize(message : String, @cancelled : Bool = false)
      super(message)
    end
  end

  # Executes filesystem operations that target /opt or /usr/local/bin.
  # When the target directory is writable by the current user (e.g. in tests),
  # operations run directly in-process. Otherwise they run via pkexec (and
  # flatpak-spawn --host when sandboxed) using a fixed, argument-safe POSIX
  # shell helper with strict path validation and zero string interpolation.
  class PrivilegedRunner
    HELPER_SCRIPT = <<-SH
      set -eu
      op="$1"
      shift

      assert_under_root() {
        root="$1"
        path="$2"
        case "$path" in
          "$root"/*) ;;
          *) echo "Refusing path outside $root: $path" >&2; exit 2 ;;
        esac
        case "$path" in
          */../*|*/..|../*|..) echo "Refusing traversal path: $path" >&2; exit 2 ;;
        esac
      }

      case "$op" in
        install)
          opt_root="$1"
          archive="$2"
          target="$3"
          staging="$4"
          backup="$5"
          single_root="$6"
          shift 6

          assert_under_root "$opt_root" "$target"
          assert_under_root "$opt_root" "$staging"
          if [ -n "$backup" ]; then
            assert_under_root "$opt_root" "$backup"
          fi
          case "$single_root" in
            */*|*..*) echo "Invalid single_root: $single_root" >&2; exit 2 ;;
          esac

          mkdir -p "$opt_root"
          rm -rf "$staging"
          mkdir -p "$staging"
          cleanup_staging() {
            if [ -e "$staging" ]; then
              rm -rf "$staging"
            fi
          }
          trap cleanup_staging EXIT

          case "$archive" in
            *.zip|*.ZIP)
              if command -v unzip >/dev/null 2>&1; then
                unzip -q -o "$archive" -d "$staging"
              elif command -v bsdtar >/dev/null 2>&1; then
                bsdtar --no-same-owner -xf "$archive" -C "$staging"
              elif command -v python3 >/dev/null 2>&1; then
                python3 -c '
    import os, stat, sys, zipfile
    src, dst = sys.argv[1], sys.argv[2]
    with zipfile.ZipFile(src, "r") as zf:
      for info in zf.infolist():
        out = os.path.join(dst, info.filename)
        full_mode = (info.external_attr >> 16) & 0xFFFF
        mode = full_mode & 0o7777
        if stat.S_ISLNK(full_mode):
          os.makedirs(os.path.dirname(out), exist_ok=True)
          if os.path.lexists(out): os.unlink(out)
          os.symlink(zf.read(info).decode("utf-8", "replace"), out)
        elif info.is_dir():
          os.makedirs(out, exist_ok=True)
        else:
          os.makedirs(os.path.dirname(out), exist_ok=True)
          with zf.open(info, "r") as r, open(out, "wb") as w:
            w.write(r.read())
          if mode: os.chmod(out, mode)
    ' "$archive" "$staging"
              else
                echo "Extracting .zip archives requires unzip, bsdtar, or python3." >&2
                exit 6
              fi
              ;;
            *)
              tar --auto-compress --no-same-owner -xf "$archive" -C "$staging"
              ;;
          esac

          extracted="$staging"
          if [ -n "$single_root" ] && [ -d "$staging/$single_root" ]; then
            extracted="$staging/$single_root"
          fi

          chmod -R a+rX "$extracted"

          if [ -e "$target" ]; then
            if [ -z "$backup" ]; then
              echo "Target exists without backup path" >&2
              exit 3
            fi
            mv "$target" "$backup"
          fi

          mv "$extracted" "$target"
          if [ -e "$staging" ]; then
            rm -rf "$staging"
          fi
          trap - EXIT

          for expired in "$@"; do
            assert_under_root "$opt_root" "$expired"
            case "$expired" in
              *.bak.*) rm -rf "$expired" ;;
            esac
          done
          ;;

        install-dir)
          opt_root="$1"
          source_dir="$2"
          target="$3"
          staging="$4"
          backup="$5"
          shift 5

          assert_under_root "$opt_root" "$target"
          assert_under_root "$opt_root" "$staging"
          if [ -n "$backup" ]; then
            assert_under_root "$opt_root" "$backup"
          fi
          case "$source_dir" in
            */../*|*/..|../*|..) echo "Refusing traversal source_dir: $source_dir" >&2; exit 2 ;;
          esac
          if [ ! -d "$source_dir" ]; then
            echo "Source directory does not exist: $source_dir" >&2
            exit 4
          fi

          mkdir -p "$opt_root"
          rm -rf "$staging"
          mkdir -p "$staging"
          cleanup_staging() {
            if [ -e "$staging" ]; then
              rm -rf "$staging"
            fi
          }
          trap cleanup_staging EXIT

          cp -a "$source_dir/." "$staging/"
          chmod -R a+rX "$staging"

          if [ -e "$target" ]; then
            if [ -z "$backup" ]; then
              echo "Target exists without backup path" >&2
              exit 3
            fi
            mv "$target" "$backup"
          fi

          mv "$staging" "$target"
          trap - EXIT

          for expired in "$@"; do
            assert_under_root "$opt_root" "$expired"
            case "$expired" in
              *.bak.*) rm -rf "$expired" ;;
            esac
          done
          ;;

        rollback)
          opt_root="$1"
          target="$2"
          backup="$3"
          stash="$4"

          assert_under_root "$opt_root" "$target"
          assert_under_root "$opt_root" "$backup"
          assert_under_root "$opt_root" "$stash"

          if [ ! -d "$backup" ]; then
            echo "Backup does not exist: $backup" >&2
            exit 4
          fi

          if [ -e "$target" ]; then
            mv "$target" "$stash"
          fi
          mv "$backup" "$target"
          ;;

        remove-paths)
          opt_root="$1"
          shift
          for p in "$@"; do
            assert_under_root "$opt_root" "$p"
            rm -rf "$p"
          done
          ;;

        sync-symlinks)
          opt_root="$1"
          bin_dir="$2"
          add_count="$3"
          shift 3

          mkdir -p "$bin_dir"
          i=0
          while [ "$i" -lt "$add_count" ]; do
            link_path="$1"
            target_path="$2"
            shift 2
            assert_under_root "$bin_dir" "$link_path"
            assert_under_root "$opt_root" "$target_path"
            if [ -e "$link_path" ] && [ ! -L "$link_path" ]; then
              echo "Refusing to overwrite non-symlink: $link_path" >&2
              exit 5
            fi
            ln -sfn "$target_path" "$link_path"
            i=$((i + 1))
          done

          for rem_path in "$@"; do
            assert_under_root "$bin_dir" "$rem_path"
            if [ -L "$rem_path" ]; then
              rm -f "$rem_path"
            fi
          done
          ;;

        replace-appimage)
          src_file="$1"
          target_file="$2"
          mode="$3"

          case "$src_file" in
            /*) ;;
            *) echo "Source path must be absolute: $src_file" >&2; exit 2 ;;
          esac
          case "$target_file" in
            /*) ;;
            *) echo "Target path must be absolute: $target_file" >&2; exit 2 ;;
          esac
          case "$src_file" in
            */../*|*/..|../*|..) echo "Refusing traversal path: $src_file" >&2; exit 2 ;;
          esac
          case "$target_file" in
            */../*|*/..|../*|..) echo "Refusing traversal path: $target_file" >&2; exit 2 ;;
          esac
          case "$mode" in
            [0-7][0-7][0-7]|[0-7][0-7][0-7][0-7]) ;;
            *) echo "Invalid file mode: $mode" >&2; exit 2 ;;
          esac

          if [ ! -f "$src_file" ] || [ -L "$src_file" ]; then
            echo "Source file is missing or invalid: $src_file" >&2
            exit 3
          fi
          if [ ! -f "$target_file" ] || [ -L "$target_file" ]; then
            echo "Target AppImage does not exist as a regular file: $target_file" >&2
            exit 3
          fi

          target_dir="$(dirname "$target_file")"
          staged="$target_dir/.$(basename "$target_file").updating.$$"
          cleanup_staged() {
            rm -f "$staged"
          }
          trap cleanup_staged EXIT
          cp -f "$src_file" "$staged"
          chmod "$mode" "$staged"
          mv -f "$staged" "$target_file"
          trap - EXIT
          rm -f "$src_file"
          ;;

        *)
          echo "Unknown helper operation: $op" >&2
          exit 2
          ;;
      esac
    SH

    getter opt_root : String
    getter bin_dir : String

    def initialize(@opt_root : String = "/opt", @bin_dir : String = "/usr/local/bin")
    end

    def self.sandboxed? : Bool
      File.file?("/.flatpak-info")
    end

    # Returns true only inside a live Flatpak runtime that actually grants
    # host-spawning over D-Bus (`--talk-name=org.freedesktop.Flatpak`), and
    # false during `flatpak-builder` builds where `/.flatpak-info` exists
    # without host bus access.
    def self.host_spawn_available? : Bool
      return false unless sandboxed?
      return false if Process.find_executable("flatpak-spawn").nil?
      return false if ENV["FLATPAK_BUILDER_BUILDDIR"]?
      info = File.read("/.flatpak-info")
      info.matches?(/^org\.freedesktop\.Flatpak=(?!none\b)/m)
    rescue
      false
    end

    def self.pkexec_path(sandboxed : Bool = sandboxed?) : String?
      {"/usr/bin/pkexec", "/run/wrappers/bin/pkexec"}.find do |path|
        candidate = sandboxed ? "/run/host/root#{path}" : path
        File.file?(candidate) && File::Info.executable?(candidate)
      end
    end

    def self.pkexec_available? : Bool
      sandboxed = sandboxed?
      (!sandboxed || !Process.find_executable("flatpak-spawn").nil?) && !pkexec_path(sandboxed).nil?
    end

    def self.portal_document_path?(path : String) : Bool
      expanded = File.expand_path(path)
      return true if expanded.matches?(/\A\/run\/user\/\d+\/doc(?:\/|\z)/)
      if runtime_dir = ENV["XDG_RUNTIME_DIR"]?
        unless runtime_dir.empty?
          rt = runtime_dir.rstrip('/')
          return true if expanded == "#{rt}/doc" || expanded.starts_with?("#{rt}/doc/")
        end
      end
      false
    end

    # Returns true when `path` may not be readable by host `root` via `pkexec`
    # (for example XDG Document Portal / GVFS user-owned FUSE mounts without
    # `allow_other`, or private Flatpak sandbox paths like `/tmp` and `/run`).
    def self.needs_host_staging?(path : String, sandboxed : Bool = sandboxed?) : Bool
      return true if portal_document_path?(path)
      expanded = File.expand_path(path)
      return true if expanded.matches?(/\A\/run\/user\/\d+\/gvfs(?:\/|\z)/)

      if runtime_dir = ENV["XDG_RUNTIME_DIR"]?
        unless runtime_dir.empty?
          rt = runtime_dir.rstrip('/')
          return true if expanded == "#{rt}/gvfs" || expanded.starts_with?("#{rt}/gvfs/")
        end
      end

      if sandboxed
        return true if expanded.starts_with?("/tmp/") ||
                       expanded.starts_with?("/var/tmp/") ||
                       expanded.starts_with?("/app/") ||
                       expanded.starts_with?("/run/")
      end

      false
    end

    # Returns a directory writable by the current process and visible at the
    # exact same path on the host (inside Flatpak, XDG_CACHE_HOME is
    # bind-mounted 1:1 from ~/.var/app/de.magynhard.ArchiveInstaller/cache).
    def self.host_staging_base_dir(sandboxed : Bool = sandboxed?) : String
      if sandboxed
        cache_dir = ENV["XDG_CACHE_HOME"]?
        return cache_dir if cache_dir && !cache_dir.empty?
        return File.join(Path.home.to_s, ".var", "app", "de.magynhard.ArchiveInstaller", "cache")
      end
      Dir.tempdir
    end

    def self.parse_document_info_origin(output : String) : String?
      output.each_line do |line|
        stripped = line.strip
        if stripped.starts_with?("origin:")
          origin = stripped["origin:".size..].strip
          return origin unless origin.empty?
        end
      end
      nil
    end

    # Resolves an XDG Document Portal FUSE path (`/run/user/<uid>/doc/...`) back
    # to its original host path using `flatpak document-info` when available.
    def self.resolve_portal_host_path(path : String) : String?
      return nil unless portal_document_path?(path) && host_spawn_available?
      spawn = Process.find_executable("flatpak-spawn")
      return nil unless spawn

      res = SubprocessOutput.run(
        [spawn, "--host", "--env=LC_ALL=C", "--env=LANG=C", "flatpak", "document-info", path],
        {"LC_ALL" => "C", "LANG" => "C"}
      )
      return nil unless res.success?
      parse_document_info_origin(res.stdout)
    rescue
      nil
    end

    def writable_opt? : Bool
      dir_writable?(@opt_root)
    end

    def writable_bin? : Bool
      dir_writable?(@bin_dir)
    end

    def run_install(
      archive_path : String,
      target_path : String,
      staging_path : String,
      backup_path : String?,
      single_root_dir : String?,
      expired_backups : Array(String),
    ) : Nil
      validate_child!(@opt_root, target_path)
      validate_child!(@opt_root, staging_path)
      validate_child!(@opt_root, backup_path) if backup_path
      expired_backups.each { |p| validate_child!(@opt_root, p) }

      if writable_opt?
        direct_install(archive_path, target_path, staging_path, backup_path, single_root_dir, expired_backups)
      else
        staged_dir, effective_archive = stage_archive_for_host(archive_path)
        begin
          args = [
            "install",
            @opt_root,
            effective_archive,
            target_path,
            staging_path,
            backup_path || "",
            single_root_dir || "",
          ] + expired_backups
          run_privileged(args)
        ensure
          FileUtils.rm_rf(staged_dir) if staged_dir && Dir.exists?(staged_dir)
        end
      end
    end

    # Resolves or stages a host-readable archive path when `archive_path` lives
    # on a user-only FUSE mount (such as Flatpak's XDG Document Portal or GVFS)
    # or a sandbox-private directory that `pkexec` (host root) cannot open.
    # Returns `{cleanup_dir, effective_archive_path}`.
    def stage_archive_for_host(
      archive_path : String,
      sandboxed : Bool = self.class.sandboxed?,
      base_dir : String? = nil,
    ) : {String?, String}
      return {nil, archive_path} unless self.class.needs_host_staging?(archive_path, sandboxed)

      if resolved = self.class.resolve_portal_host_path(archive_path)
        if !self.class.needs_host_staging?(resolved, sandboxed) && host_regular_file?(resolved, sandboxed)
          return {nil, resolved}
        end
      end

      root = base_dir || self.class.host_staging_base_dir(sandboxed)
      stage_dir = File.join(root, "archive-installer-stage-#{Process.pid}-#{Random.rand(100_000)}")
      Dir.mkdir_p(stage_dir)

      base_name = File.basename(archive_path)
      base_name = "archive.tar" if base_name.empty? || base_name == "." || base_name == ".."
      staged_path = File.join(stage_dir, base_name)

      begin
        File.open(archive_path, "rb") do |src|
          File.open(staged_path, "wb") do |dst|
            IO.copy(src, dst)
          end
        end
        File.chmod(staged_path, 0o644) rescue nil
        {stage_dir, staged_path}
      rescue ex
        FileUtils.rm_rf(stage_dir) if Dir.exists?(stage_dir)
        raise PrivilegedError.new("Failed to stage archive for installation: #{ex.message}")
      end
    end

    def run_install_directory(
      source_dir : String,
      target_path : String,
      staging_path : String,
      backup_path : String?,
      expired_backups : Array(String),
    ) : Nil
      validate_child!(@opt_root, target_path)
      validate_child!(@opt_root, staging_path)
      validate_child!(@opt_root, backup_path) if backup_path
      expired_backups.each { |p| validate_child!(@opt_root, p) }
      raise PrivilegedError.new("Source directory does not exist: #{source_dir}") unless Dir.exists?(source_dir)

      if writable_opt?
        direct_install_directory(source_dir, target_path, staging_path, backup_path, expired_backups)
      else
        args = [
          "install-dir",
          @opt_root,
          source_dir,
          target_path,
          staging_path,
          backup_path || "",
        ] + expired_backups
        run_privileged(args)
      end
    end

    def run_rollback(target_path : String, backup_path : String, stash_path : String) : Nil
      validate_child!(@opt_root, target_path)
      validate_child!(@opt_root, backup_path)
      validate_child!(@opt_root, stash_path)

      if writable_opt?
        raise PrivilegedError.new("Backup does not exist: #{backup_path}") unless Dir.exists?(backup_path)
        File.rename(target_path, stash_path) if File.exists?(target_path) || File.symlink?(target_path)
        File.rename(backup_path, target_path)
      else
        run_privileged(["rollback", @opt_root, target_path, backup_path, stash_path])
      end
    end

    def run_remove_paths(paths : Array(String)) : Nil
      return if paths.empty?
      paths.each { |p| validate_child!(@opt_root, p) }

      if writable_opt?
        paths.each { |p| FileUtils.rm_rf(p) if File.exists?(p) || File.symlink?(p) }
      else
        run_privileged(["remove-paths", @opt_root] + paths)
      end
    end

    def run_sync_symlinks(additions : Array({String, String}), removals : Array(String)) : Nil
      return if additions.empty? && removals.empty?
      additions.each do |link_path, target_path|
        validate_child!(@bin_dir, link_path)
        validate_child!(@opt_root, target_path)
      end
      removals.each { |p| validate_child!(@bin_dir, p) }

      if writable_bin?
        Dir.mkdir_p(@bin_dir)
        additions.each do |link_path, target_path|
          if File.exists?(link_path) && !File.symlink?(link_path)
            raise PrivilegedError.new("Refusing to overwrite existing non-symlink file: #{link_path}")
          end
          File.delete(link_path) if File.symlink?(link_path)
          File.symlink(target_path, link_path)
        end
        removals.each do |rem_path|
          File.delete(rem_path) if File.symlink?(rem_path)
        end
      else
        args = ["sync-symlinks", @opt_root, @bin_dir, additions.size.to_s]
        additions.each do |link_path, target_path|
          args << link_path
          args << target_path
        end
        args.concat(removals)
        run_privileged(args)
      end
    end

    def run_replace_appimage(source_file : String, target_file : String, mode : Int32 = 0o755) : Nil
      raise PrivilegedError.new("Source file does not exist: #{source_file}") unless File.file?(source_file) && !File.symlink?(source_file)
      raise PrivilegedError.new("Target AppImage does not exist: #{target_file}") unless File.file?(target_file) && !File.symlink?(target_file)

      target_dir = File.dirname(target_file)
      if dir_writable?(target_dir)
        staged = File.join(target_dir, ".#{File.basename(target_file)}.updating.#{Process.pid}")
        begin
          if File.dirname(source_file) == target_dir
            File.rename(source_file, staged)
          else
            FileUtils.cp(source_file, staged)
            File.delete(source_file) rescue nil
          end
          File.chmod(staged, mode)
          File.rename(staged, target_file)
        ensure
          File.delete(staged) if File.exists?(staged)
        end
      else
        run_privileged(["replace-appimage", source_file, target_file, mode.to_s(8)])
      end
    end

    private def host_regular_file?(host_path : String, sandboxed : Bool) : Bool
      return true if File.file?(host_path)
      return true if sandboxed && File.file?("/run/host/root#{host_path}")
      false
    rescue File::Error
      false
    end

    private def dir_writable?(path : String) : Bool
      return File::Info.writable?(path) if Dir.exists?(path)
      parent = File.dirname(path)
      parent != path && Dir.exists?(parent) && File::Info.writable?(parent)
    end

    private def validate_child!(root : String, path : String) : Nil
      expanded_root = File.expand_path(root)
      expanded_path = File.expand_path(path)
      prefix = expanded_root.ends_with?("/") ? expanded_root : "#{expanded_root}/"
      unless expanded_path.starts_with?(prefix) && expanded_path != expanded_root
        raise PrivilegedError.new("Refusing operation outside #{expanded_root}: #{path}")
      end
    end

    private def direct_install(
      archive_path : String,
      target_path : String,
      staging_path : String,
      backup_path : String?,
      single_root_dir : String?,
      expired_backups : Array(String),
    ) : Nil
      Dir.mkdir_p(@opt_root)
      FileUtils.rm_rf(staging_path) if File.exists?(staging_path)
      Dir.mkdir_p(staging_path)
      begin
        extract_archive_directly(archive_path, staging_path)

        extracted = staging_path
        if single_root_dir && !single_root_dir.empty? && !single_root_dir.includes?("/") && single_root_dir != ".."
          candidate = File.join(staging_path, single_root_dir)
          extracted = candidate if Dir.exists?(candidate)
        end

        chmod = Process.find_executable("chmod") || "/usr/bin/chmod"
        SubprocessOutput.run([chmod, "-R", "a+rX", extracted], {"LC_ALL" => "C", "LANG" => "C"})

        if File.exists?(target_path) || File.symlink?(target_path)
          raise PrivilegedError.new("Target already exists without backup path.") unless backup_path
          File.rename(target_path, backup_path)
        end

        File.rename(extracted, target_path)
      ensure
        FileUtils.rm_rf(staging_path) if File.exists?(staging_path)
      end

      expired_backups.each do |expired|
        FileUtils.rm_rf(expired) if File.basename(expired).includes?(".bak.") && Dir.exists?(expired)
      end
    end

    private def direct_install_directory(
      source_dir : String,
      target_path : String,
      staging_path : String,
      backup_path : String?,
      expired_backups : Array(String),
    ) : Nil
      Dir.mkdir_p(@opt_root)
      FileUtils.rm_rf(staging_path) if File.exists?(staging_path)
      Dir.mkdir_p(staging_path)
      begin
        cp = Process.find_executable("cp") || "/bin/cp"
        res = SubprocessOutput.run([cp, "-a", "#{source_dir}/.", "#{staging_path}/"], {"LC_ALL" => "C", "LANG" => "C"})
        unless res.success?
          detail = res.stderr.strip
          raise PrivilegedError.new(detail.empty? ? "Failed to copy built directory." : detail)
        end

        chmod = Process.find_executable("chmod") || "/usr/bin/chmod"
        SubprocessOutput.run([chmod, "-R", "a+rX", staging_path], {"LC_ALL" => "C", "LANG" => "C"})

        if File.exists?(target_path) || File.symlink?(target_path)
          raise PrivilegedError.new("Target already exists without backup path.") unless backup_path
          File.rename(target_path, backup_path)
        end

        File.rename(staging_path, target_path)
      ensure
        FileUtils.rm_rf(staging_path) if File.exists?(staging_path)
      end

      expired_backups.each do |expired|
        FileUtils.rm_rf(expired) if File.basename(expired).includes?(".bak.") && Dir.exists?(expired)
      end
    end

    ZIP_EXTRACT_PYTHON = <<-PY
    import os, stat, sys, zipfile
    src, dst = sys.argv[1], sys.argv[2]
    with zipfile.ZipFile(src, "r") as zf:
      for info in zf.infolist():
        out = os.path.join(dst, info.filename)
        full_mode = (info.external_attr >> 16) & 0xFFFF
        mode = full_mode & 0o7777
        if stat.S_ISLNK(full_mode):
          os.makedirs(os.path.dirname(out), exist_ok=True)
          if os.path.lexists(out): os.unlink(out)
          os.symlink(zf.read(info).decode("utf-8", "replace"), out)
        elif info.is_dir():
          os.makedirs(out, exist_ok=True)
        else:
          os.makedirs(os.path.dirname(out), exist_ok=True)
          with zf.open(info, "r") as r, open(out, "wb") as w:
            w.write(r.read())
          if mode: os.chmod(out, mode)
    PY

    private def extract_archive_directly(archive_path : String, staging_path : String) : Nil
      if archive_path.downcase.ends_with?(".zip")
        if unzip = Process.find_executable("unzip")
          result = SubprocessOutput.run([unzip, "-q", "-o", archive_path, "-d", staging_path], {"LC_ALL" => "C", "LANG" => "C"})
          unless result.success?
            detail = result.stderr.strip
            raise PrivilegedError.new(detail.empty? ? "Zip extraction failed." : detail)
          end
          return
        elsif bsdtar = Process.find_executable("bsdtar")
          result = SubprocessOutput.run([bsdtar, "--no-same-owner", "-xf", archive_path, "-C", staging_path], {"LC_ALL" => "C", "LANG" => "C"})
          unless result.success?
            detail = result.stderr.strip
            raise PrivilegedError.new(detail.empty? ? "Zip extraction failed." : detail)
          end
          return
        elsif python3 = Process.find_executable("python3")
          result = SubprocessOutput.run([python3, "-c", ZIP_EXTRACT_PYTHON, archive_path, staging_path], {"LC_ALL" => "C", "LANG" => "C"})
          unless result.success?
            detail = result.stderr.strip
            raise PrivilegedError.new(detail.empty? ? "Zip extraction failed." : detail)
          end
          return
        else
          Compress::Zip::File.open(archive_path) do |zip|
            zip.entries.each do |entry|
              dest = File.join(staging_path, entry.filename)
              if entry.dir?
                Dir.mkdir_p(dest)
              else
                Dir.mkdir_p(File.dirname(dest))
                entry.open do |io|
                  File.open(dest, "wb") { |out_io| IO.copy(io, out_io) }
                end
              end
            end
          end
          return
        end
      end

      tar = Process.find_executable("tar") || "/usr/bin/tar"
      cmd = [tar, "--auto-compress", "--no-same-owner", "-xf", archive_path, "-C", staging_path]
      result = SubprocessOutput.run(cmd, {"LC_ALL" => "C", "LANG" => "C"})
      unless result.success?
        detail = result.stderr.strip
        raise PrivilegedError.new(detail.empty? ? "Archive extraction failed." : detail)
      end
    end

    private def run_privileged(helper_args : Array(String)) : Nil
      sandboxed = self.class.sandboxed?
      pkexec = self.class.pkexec_path(sandboxed)
      unless pkexec && (!sandboxed || Process.find_executable("flatpak-spawn"))
        raise PrivilegedError.new("Polkit (pkexec) is required to modify #{@opt_root}.")
      end

      command = [] of String
      if sandboxed
        command.concat(["flatpak-spawn", "--host", "--watch-bus", "--env=LC_ALL=C", "--env=LANG=C"])
      end
      command.concat([pkexec, "--disable-internal-agent", "/bin/sh", "-s", "--"])
      command.concat(helper_args)

      result = SubprocessOutput.run(command, {"LC_ALL" => "C", "LANG" => "C"}, stdin_data: HELPER_SCRIPT)
      return if result.success?

      if result.exit_status == 126 || result.exit_status == 127
        raise PrivilegedError.new("Authorization was cancelled.", cancelled: true)
      end

      detail = result.stderr.strip
      detail = result.stdout.strip if detail.empty?
      raise PrivilegedError.new(detail.empty? ? "Privileged operation failed (exit #{result.exit_status})." : detail)
    end
  end
end
