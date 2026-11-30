require "./archive_inspector"
require "./privileged_runner"

module ArchiveInstaller
  record ExecutableCandidate,
    name : String,
    relative_path : String,
    full_path : String,
    symlink_path : String,
    already_linked : Bool,
    blocked_by_other : Bool

  class SymlinkManager
    getter bin_dir : String
    getter runner : PrivilegedRunner

    def initialize(@runner : PrivilegedRunner, bin_dir : String? = nil)
      @bin_dir = bin_dir || @runner.bin_dir
    end

    # Scans executable files directly in install_dir and install_dir/bin.
    def discover_executables(install_dir : String) : Array(ExecutableCandidate)
      begin
        return [] of ExecutableCandidate unless Dir.exists?(install_dir)
      rescue File::Error
        return [] of ExecutableCandidate
      end
      candidates = [] of ExecutableCandidate
      seen_names = Set(String).new

      scan_dirs = [
        {File.join(install_dir, "bin"), "bin", false},
        {install_dir, "", false},
      ]

      scan_executable_dirs(scan_dirs, seen_names, candidates)

      # Fallback for in-tree source builds (no `make install` target): look for
      # compiled ELF binaries inside `_build/`, `build/`, or `src/`.
      if candidates.empty?
        fallback_dirs = [
          {File.join(install_dir, "_build"), "_build", true},
          {File.join(install_dir, "_build", "src"), "_build/src", true},
          {File.join(install_dir, "build"), "build", true},
          {File.join(install_dir, "build", "src"), "build/src", true},
          {File.join(install_dir, "src"), "src", true},
        ]
        scan_executable_dirs(fallback_dirs, seen_names, candidates)
      end

      candidates.sort_by(&.name)
    end

    private def scan_executable_dirs(
      scan_dirs : Array({String, String, Bool}),
      seen_names : Set(String),
      candidates : Array(ExecutableCandidate),
    ) : Nil
      scan_dirs.each do |dir, rel_prefix, elf_only|
        entries = begin
          next unless Dir.exists?(dir)
          Dir.children(dir).sort
        rescue File::Error
          next
        end

        entries.each do |entry|
          next if entry.starts_with?(".")
          full = File.join(dir, entry)
          is_exec = begin
            File.file?(full) && !File.directory?(full) && File::Info.executable?(full)
          rescue File::Error
            false
          end
          next unless is_exec
          next if skip_file?(entry)
          next unless runnable_executable?(full)
          next if elf_only && !elf_binary?(full)
          next if seen_names.includes?(entry)

          seen_names << entry
          rel = rel_prefix.empty? ? entry : File.join(rel_prefix, entry)
          link_path = File.join(@bin_dir, entry)

          already_linked = false
          blocked = false
          if File.symlink?(link_path)
            begin
              target = File.realpath(link_path)
              expected = File.realpath(full)
              already_linked = (target == expected)
              blocked = !already_linked
            rescue
              blocked = true
            end
          elsif File.exists?(link_path)
            blocked = true
          end

          candidates << ExecutableCandidate.new(
            name: entry,
            relative_path: rel,
            full_path: full,
            symlink_path: link_path,
            already_linked: already_linked,
            blocked_by_other: blocked
          )
        end
      end
    end

    # Returns true only for files the Linux kernel can actually execute:
    # ELF binaries (`\x7fELF`) or scripts with a `#!` shebang. This filters out
    # plain text, config, backup, and Windows files that accidentally carry `+x`.
    private def runnable_executable?(path : String) : Bool
      File.open(path, "rb") do |io|
        buf = Bytes.new(4)
        n = io.read(buf)
        return true if n >= 4 && buf[0] == 0x7f_u8 && buf[1] == 'E'.ord.to_u8 && buf[2] == 'L'.ord.to_u8 && buf[3] == 'F'.ord.to_u8
        return true if n >= 2 && buf[0] == '#'.ord.to_u8 && buf[1] == '!'.ord.to_u8
        false
      end
    rescue File::Error
      false
    end

    private def elf_binary?(path : String) : Bool
      File.open(path, "rb") do |io|
        buf = Bytes.new(4)
        io.read(buf) == 4 && buf[0] == 0x7f_u8 && buf[1] == 'E'.ord.to_u8 && buf[2] == 'L'.ord.to_u8 && buf[3] == 'F'.ord.to_u8
      end
    rescue File::Error
      false
    end

    # Applies the desired set of selected executable candidates and removes any
    # previously managed symlinks that were unchecked.
    def sync(
      selected : Array(ExecutableCandidate),
      previously_managed : Array(String),
    ) : Array(String)
      desired_links = {} of String => String
      selected.each do |candidate|
        next if candidate.blocked_by_other
        desired_links[candidate.symlink_path] = candidate.full_path
      end

      additions = [] of {String, String}
      desired_links.each do |link_path, target_path|
        additions << {link_path, target_path}
      end

      removals = previously_managed.reject { |old_link| desired_links.has_key?(old_link) }

      @runner.run_sync_symlinks(additions, removals)
      desired_links.keys.sort
    end

    INTERNAL_HELPER_BINARIES = Set{
      "chrome-sandbox",
      "chrome_crashpad_handler",
      "crashpad_handler",
      "nacl_helper",
      "nacl_helper_bootstrap",
    }

    private def skip_file?(filename : String) : Bool
      lower = filename.downcase
      return true if lower.ends_with?("~")
      return true if INTERNAL_HELPER_BINARIES.includes?(lower)
      return true if lower.includes?(".so.") || lower.ends_with?(".so")
      ext = File.extname(lower)
      !ext.empty? && ArchiveInspector::SKIP_EXEC_EXTS.includes?(ext)
    end
  end
end
