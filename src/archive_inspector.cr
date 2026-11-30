require "compress/zip"
require "json"
require "./normalizer"
require "./subprocess_output"
require "./source_builder"

module ArchiveInstaller
  class ArchiveError < Exception
  end

  class UnsafeArchiveError < ArchiveError
  end

  record ArchiveEntry,
    path : String,
    size : UInt64,
    is_dir : Bool,
    is_executable : Bool,
    is_symlink : Bool,
    link_target : String?

  record ArchiveInfo,
    archive_path : String,
    archive_name : String,
    format_label : String,
    compressed_size : UInt64,
    uncompressed_size : UInt64,
    file_count : Int32,
    dir_count : Int32,
    single_root_dir : String?,
    top_level_entries : Array(String),
    normalized_name : String,
    display_name : String,
    detected_version : String?,
    desktop_files : Array(String),
    executable_candidates : Array(String),
    icon_candidates : Array(String),
    source_project : SourceProjectInfo? = nil

  module ArchiveInspector
    extend self

    ICON_EXTENSIONS = Set{".svg", ".png", ".xpm", ".ico"}
    SKIP_EXEC_EXTS  = Set{
      ".so", ".a", ".la", ".dll", ".dylib", ".exe", ".bat", ".cmd", ".ps1", ".msi",
      ".txt", ".md", ".json", ".xml", ".yml", ".yaml", ".toml", ".ini", ".cfg", ".conf",
      ".konfig", ".config", ".properties", ".rc", ".log", ".lock", ".csv",
      ".png", ".svg", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".xpm",
      ".wav", ".ogg", ".mp3", ".xm", ".ttf", ".otf", ".woff", ".woff2",
      ".desktop", ".css", ".html", ".js", ".py", ".rb", ".h", ".c", ".cpp", ".o",
      ".jar", ".zip", ".gz", ".xz", ".bz2", ".zst", ".pak", ".dat", ".bin",
      ".pdf", ".doc", ".docx", ".bak", ".old", ".orig", ".swp", ".tmp",
    }

    def inspect(archive_path : String, cancellable : Gio::Cancellable? = nil) : ArchiveInfo
      raise ArchiveError.new("Archive does not exist: #{archive_path}") unless File.file?(archive_path)
      unless Normalizer.supported_archive?(archive_path)
        raise ArchiveError.new("Unsupported archive format: #{File.basename(archive_path)}")
      end

      compressed_size = File.size(archive_path).to_u64
      entries = list_entries(archive_path, cancellable: cancellable)
      raise ArchiveError.new("The archive is empty.") if entries.empty?

      validate_safety!(entries)

      single_root = detect_single_root(entries)
      uncompressed_size = 0_u64
      file_count = 0
      dir_count = 0
      top_level = Set(String).new
      desktop_files = [] of String
      executables = [] of String
      icons = [] of String

      entries.each do |entry|
        rel = strip_root(entry.path, single_root)
        next if rel.empty?

        if entry.is_dir
          dir_count += 1
        else
          file_count += 1
          uncompressed_size += entry.size
        end

        first_part = rel.split('/', 2).first
        top_level << first_part unless first_part.empty?

        next if entry.is_dir

        lower = rel.downcase
        if lower.ends_with?(".desktop")
          desktop_files << rel
        end

        if icon_candidate?(rel)
          icons << rel
        end

        if executable_candidate?(rel, entry)
          executables << rel
        end
      end

      normalized = Normalizer.normalize(File.basename(archive_path), single_root)

      sorted_execs = executables.sort!
      source_project = SourceBuilder.detect(
        entries,
        single_root,
        sorted_execs,
        archive_path: archive_path,
        cancellable: cancellable
      )

      ArchiveInfo.new(
        archive_path: File.expand_path(archive_path),
        archive_name: File.basename(archive_path),
        format_label: Normalizer.format_label(archive_path),
        compressed_size: compressed_size,
        uncompressed_size: uncompressed_size,
        file_count: file_count,
        dir_count: dir_count,
        single_root_dir: single_root,
        top_level_entries: top_level.to_a.sort!,
        normalized_name: normalized.folder_name,
        display_name: normalized.display_name,
        detected_version: normalized.detected_version,
        desktop_files: desktop_files.sort!,
        executable_candidates: sorted_execs,
        icon_candidates: rank_icons(icons, normalized.folder_name),
        source_project: source_project
      )
    end

    ZIP_INSPECT_SCRIPT = <<-PY
      import json, stat, sys, zipfile
      entries = []
      with zipfile.ZipFile(sys.argv[1], "r") as zf:
        for info in zf.infolist():
          mode = (info.external_attr >> 16) & 0xFFFF
          is_symlink = stat.S_ISLNK(mode)
          is_dir = info.is_dir() or stat.S_ISDIR(mode)
          is_special = stat.S_ISCHR(mode) or stat.S_ISBLK(mode) or stat.S_ISFIFO(mode) or stat.S_ISSOCK(mode)
          is_exec = (not is_dir) and (not is_symlink) and ((mode & 0o111) != 0)
          target = zf.read(info).decode("utf-8", "replace") if is_symlink else None
          entries.append({
            "path": info.filename,
            "size": info.file_size,
            "is_dir": is_dir,
            "is_executable": is_exec,
            "is_symlink": is_symlink,
            "is_special": is_special,
            "link_target": target,
          })
      print(json.dumps(entries))
    PY

    def list_entries(archive_path : String, cancellable : Gio::Cancellable? = nil) : Array(ArchiveEntry)
      return list_zip_entries(archive_path, cancellable: cancellable) if Normalizer.zip_archive?(archive_path)

      tar = Process.find_executable("tar") || "/usr/bin/tar"
      result = SubprocessOutput.run(
        [tar, "--auto-compress", "-tvf", archive_path],
        {"LC_ALL" => "C", "LANG" => "C", "TZ" => "UTC"},
        cancellable: cancellable
      )
      unless result.success?
        detail = result.stderr.strip
        raise ArchiveError.new(detail.empty? ? "Failed to read archive contents." : detail)
      end
      parse_tar_listing(result.stdout)
    end

    def list_zip_entries(archive_path : String, cancellable : Gio::Cancellable? = nil) : Array(ArchiveEntry)
      if python3 = Process.find_executable("python3")
        result = SubprocessOutput.run(
          [python3, "-c", ZIP_INSPECT_SCRIPT, archive_path],
          {"LC_ALL" => "C", "LANG" => "C"},
          cancellable: cancellable
        )
        unless result.success?
          detail = result.stderr.strip
          raise ArchiveError.new(detail.empty? ? "Failed to read zip archive contents." : detail)
        end
        return parse_zip_json(result.stdout)
      end

      entries = [] of ArchiveEntry
      Compress::Zip::File.open(archive_path) do |zip|
        zip.entries.each do |entry|
          cleaned = normalize_entry_path(entry.filename)
          next if cleaned.empty? || cleaned == "."
          entries << ArchiveEntry.new(
            path: cleaned,
            size: entry.uncompressed_size.to_u64,
            is_dir: entry.dir?,
            is_executable: !entry.dir?,
            is_symlink: false,
            link_target: nil
          )
        end
      end
      entries
    rescue ex : ArchiveError
      raise ex
    rescue ex
      raise ArchiveError.new(ex.message || "Failed to read zip archive contents.")
    end

    private def parse_zip_json(output : String) : Array(ArchiveEntry)
      entries = [] of ArchiveEntry
      parsed = JSON.parse(output).as_a
      parsed.each do |item|
        raw_path = item["path"].as_s
        if item["is_special"]?.try(&.as_bool?) == true
          raise UnsafeArchiveError.new("Archive contains unsupported special file: #{raw_path}")
        end
        cleaned = normalize_entry_path(raw_path)
        next if cleaned.empty? || cleaned == "."
        entries << ArchiveEntry.new(
          path: cleaned,
          size: item["size"].as_i64.to_u64,
          is_dir: item["is_dir"].as_bool,
          is_executable: item["is_executable"].as_bool,
          is_symlink: item["is_symlink"].as_bool,
          link_target: item["link_target"]?.try(&.as_s?)
        )
      end
      entries
    end

    def parse_tar_listing(output : String) : Array(ArchiveEntry)
      entries = [] of ArchiveEntry
      output.each_line do |line|
        next if line.strip.empty?
        # GNU tar -tvf format:
        # drwxr-xr-x user/group 0 2026-11-27 12:00 dir/
        # -rwxr-xr-x user/group 12345 2026-11-27 12:00 dir/bin/app
        # lrwxrwxrwx user/group 0 2026-11-27 12:00 dir/link -> target
        if match = line.match(/\A([\-dlcbps])([rwxstST\-]{9})\s+\S+\s+(\d+(?:,\s*\d+)?)\s+\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}(?::\d{2})?\s+(.+)\z/)
          kind = match[1]
          perms = match[2]
          size_str = match[3]
          raw_path = match[4]

          if kind == "c" || kind == "b" || kind == "p"
            raise UnsafeArchiveError.new("Archive contains unsupported special file: #{raw_path}")
          end

          is_dir = kind == "d"
          is_symlink = kind == "l"
          is_executable = !is_dir && !is_symlink && perms.includes?('x')
          size = size_str.to_u64? || 0_u64

          path = raw_path
          link_target : String? = nil
          if is_symlink && (parts = raw_path.split(" -> ", 2)).size == 2
            path = parts[0]
            link_target = parts[1]
          elsif kind == "h" || raw_path.includes?(" link to ")
            parts = raw_path.split(" link to ", 2)
            path = parts[0]
            link_target = parts[1]?
          end

          cleaned = normalize_entry_path(path)
          next if cleaned.empty? || cleaned == "."
          entries << ArchiveEntry.new(
            path: cleaned,
            size: size,
            is_dir: is_dir,
            is_executable: is_executable,
            is_symlink: is_symlink,
            link_target: link_target
          )
        end
      end
      entries
    end

    def validate_safety!(entries : Array(ArchiveEntry)) : Nil
      entries.each do |entry|
        if entry.path.starts_with?("/") || entry.path.starts_with?("\\")
          raise UnsafeArchiveError.new("Archive contains an absolute path: #{entry.path}")
        end
        segments = entry.path.split(/[\/\\]/)
        if segments.any? { |seg| seg == ".." }
          raise UnsafeArchiveError.new("Archive contains a path traversal entry: #{entry.path}")
        end
        if entry.is_symlink && (target = entry.link_target)
          if target.starts_with?("/")
            # Allow symlinks only if they stay relative; absolute symlinks could be unsafe
            raise UnsafeArchiveError.new("Archive contains an absolute symlink: #{entry.path} -> #{target}")
          end
          # Check if relative symlink escapes archive root
          depth = entry.path.split('/').size - 1
          target.split('/').each do |seg|
            next if seg.empty? || seg == "."
            if seg == ".."
              depth -= 1
              if depth < 0
                raise UnsafeArchiveError.new("Archive contains a symlink escaping target directory: #{entry.path} -> #{target}")
              end
            else
              depth += 1
            end
          end
        end
      end
    end

    def detect_single_root(entries : Array(ArchiveEntry)) : String?
      roots = Set(String).new
      has_root_file = false

      entries.each do |entry|
        parts = entry.path.split('/')
        first = parts.first
        next if first.empty?
        roots << first
        if parts.size == 1 && !entry.is_dir
          has_root_file = true
        end
      end

      return nil if has_root_file || roots.size != 1
      candidate = roots.first
      # Ensure there is at least one entry inside this root directory
      has_children = entries.any? { |e| e.path.starts_with?("#{candidate}/") }
      has_children ? candidate : nil
    end

    def format_bytes(bytes : UInt64) : String
      units = ["B", "KiB", "MiB", "GiB", "TiB"]
      value = bytes.to_f64
      unit_idx = 0
      while value >= 1024.0 && unit_idx < units.size - 1
        value /= 1024.0
        unit_idx += 1
      end
      unit_idx == 0 ? "#{bytes} B" : sprintf("%.1f %s", value, units[unit_idx])
    end

    def rank_icons(paths : Array(String), folder_name : String) : Array(String)
      needle = folder_name.downcase
      paths.uniq.sort_by do |path|
        lower = path.downcase
        base = File.basename(lower)
        score = 0
        score -= 40 if lower.ends_with?(".svg")
        score -= 20 if lower.ends_with?(".png")
        score -= 30 if base.includes?(needle)
        score -= 20 if base.includes?("icon") || base.includes?("logo")
        score -= 15 if lower.includes?("icons/") || lower.includes?("pixmaps/")
        score -= 10 if !path.includes?('/')
        score += path.count('/') * 3
        {score, path}
      end
    end

    private def normalize_entry_path(raw : String) : String
      path = raw.strip
      while path.starts_with?("./")
        path = path[2..]
      end
      path.rstrip("/")
    end

    private def strip_root(path : String, single_root : String?) : String
      return path unless single_root
      return "" if path == single_root
      prefix = "#{single_root}/"
      path.starts_with?(prefix) ? path[prefix.size..] : path
    end

    private def icon_candidate?(rel : String) : Bool
      ext = File.extname(rel).downcase
      return false unless ICON_EXTENSIONS.includes?(ext)
      true
    end

    private def executable_candidate?(rel : String, entry : ArchiveEntry) : Bool
      return false unless entry.is_executable
      parts = rel.split('/')
      # Primarily root-level or bin/ executables
      in_root = parts.size == 1
      in_bin = parts.size == 2 && parts[0] == "bin"
      return false unless in_root || in_bin
      base = parts.last.downcase
      return false if base.starts_with?(".") || base.ends_with?("~")
      ext = File.extname(base)
      return false if !ext.empty? && SKIP_EXEC_EXTS.includes?(ext)
      return false if base.includes?(".so.")
      true
    end
  end
end
