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
        {File.join(install_dir, "bin"), "bin"},
        {install_dir, ""},
      ]

      scan_dirs.each do |dir, rel_prefix|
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

      candidates.sort_by(&.name)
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
      return true if INTERNAL_HELPER_BINARIES.includes?(lower)
      return true if lower.includes?(".so.") || lower.ends_with?(".so")
      ext = File.extname(lower)
      !ext.empty? && ArchiveInspector::SKIP_EXEC_EXTS.includes?(ext)
    end
  end
end
