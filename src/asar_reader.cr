require "file_utils"
require "json"
require "./archive_inspector"
require "./normalizer"

module ArchiveInstaller
  record AsarEntry,
    path : String,
    size : UInt64,
    offset : UInt64,
    unpacked : Bool = false

  # Read-only parser for Electron ASAR archives (`resources/*.asar`, `*.asar`).
  #
  # ASAR uses Chromium's Pickle framing:
  #   bytes  0..3  : uint32 LE = 4 (size of the outer pickle payload)
  #   bytes  4..7  : uint32 LE = header_size (size of the JSON pickle)
  #   bytes  8..11 : uint32 LE = header_object_size
  #   bytes 12..15 : uint32 LE = json_size (UTF-8 byte length of index JSON)
  #   bytes 16..   : JSON index `{"files": {...}}`, padded to 8 + header_size
  #   base_offset  : 8 + header_size (start of concatenated file payloads)
  module AsarReader
    extend self

    MAX_HEADER_BYTES = 16_777_216_u32
    MAX_DEPTH        =             20
    MAX_ENTRIES      =        100_000
    SKIP_PATH_PARTS  = {"node_modules", "tests", "test", "__tests__", "docs", "doc", "examples", "fixtures", "pdfjs", "vendor", "third_party"}

    def locate_asars(install_dir : String) : Array(String)
      results = [] of String
      seen = Set(String).new

      [File.join(install_dir, "resources"), install_dir].each do |dir|
        next unless Dir.exists?(dir)
        begin
          Dir.each_child(dir) do |entry|
            next unless entry.downcase.ends_with?(".asar")
            path = File.join(dir, entry)
            next if seen.includes?(path)
            next unless begin
                          File.file?(path) && !File.symlink?(path) && File::Info.readable?(path)
                        rescue File::Error
                          false
                        end
            seen << path
            results << path
          end
        rescue File::Error
          next
        end
      end

      results.sort_by do |path|
        base = File.basename(path).downcase
        in_resources = File.basename(File.dirname(path)) == "resources" ? 0 : 1
        priority = if base == "app.asar"
                     0
                   elsif base == "default_app.asar"
                     2
                   else
                     1
                   end
        {priority, in_resources, base, path}
      end
    end

    def locate_asar(install_dir : String) : String?
      locate_asars(install_dir).first?
    end

    def read_index(asar_path : String) : {UInt64, Array(AsarEntry)}?
      return nil unless File.file?(asar_path) && !File.symlink?(asar_path)
      file_size = File.size(asar_path).to_u64
      return nil if file_size < 16_u64

      File.open(asar_path, "rb") do |io|
        hdr = Bytes.new(16)
        return nil unless io.read_fully?(hdr)

        pickle_len = IO::ByteFormat::LittleEndian.decode(UInt32, hdr[0, 4])
        header_size = IO::ByteFormat::LittleEndian.decode(UInt32, hdr[4, 4])
        json_size = IO::ByteFormat::LittleEndian.decode(UInt32, hdr[12, 4])

        return nil unless pickle_len == 4_u32
        return nil if json_size == 0_u32 || json_size > MAX_HEADER_BYTES
        return nil if header_size.to_u64 < json_size.to_u64 + 8_u64

        base_offset = 8_u64 + header_size.to_u64
        return nil if base_offset > file_size
        return nil if 16_u64 + json_size.to_u64 > base_offset

        json_bytes = Bytes.new(json_size)
        return nil unless io.read_fully?(json_bytes)

        parsed = JSON.parse(String.new(json_bytes))
        entries = [] of AsarEntry
        walk_node(parsed, "", 0, base_offset, file_size, entries)
        {base_offset, entries}
      end
    rescue
      nil
    end

    def read_file(asar_path : String, rel_path : String, max_bytes : Int64 = 1_048_576_i64) : Bytes?
      index = read_index(asar_path)
      return nil unless index
      base_offset, entries = index

      cleaned = rel_path.lstrip('/').lchop("./")
      entry = entries.find { |e| e.path == cleaned } ||
              entries.find { |e| e.path.downcase == cleaned.downcase }
      return nil unless entry
      read_entry_bytes(asar_path, base_offset, entry, max_bytes)
    rescue
      nil
    end

    def read_text(asar_path : String, rel_path : String, max_bytes : Int64 = 262_144_i64) : String?
      bytes = read_file(asar_path, rel_path, max_bytes)
      return nil unless bytes
      String.new(bytes).scrub
    end

    def extract_icon_candidates(
      asar_path : String,
      folder_name : String,
      dest_dir : String,
      limit : Int32 = 12,
    ) : Array(String)
      extract_icon_candidates([asar_path], folder_name, dest_dir, limit)
    end

    def extract_icon_candidates(
      asar_paths : Array(String),
      folder_name : String,
      dest_dir : String,
      limit : Int32 = 12,
    ) : Array(String)
      return [] of String if asar_paths.empty?

      primary = asar_paths.reject { |p| File.basename(p).downcase == "default_app.asar" }
      fallback = asar_paths.select { |p| File.basename(p).downcase == "default_app.asar" }

      groups = [] of Array(String)
      groups << primary unless primary.empty?
      groups << fallback unless fallback.empty?

      groups.each do |group|
        extracted = extract_icon_candidates_from_group(group, folder_name, dest_dir, limit)
        return extracted unless extracted.empty?
      end

      [] of String
    rescue
      [] of String
    end

    private def extract_icon_candidates_from_group(
      asar_paths : Array(String),
      folder_name : String,
      dest_dir : String,
      limit : Int32,
    ) : Array(String)
      by_path = {} of String => {String, UInt64, AsarEntry}

      asar_paths.each do |asar_path|
        index = read_index(asar_path)
        next unless index
        base_offset, entries = index

        entries.each do |entry|
          next if entry.size == 0_u64 || entry.size > 1_048_576_u64
          ext = File.extname(entry.path).downcase
          next unless ArchiveInspector::ICON_EXTENSIONS.includes?(ext)
          parts = entry.path.downcase.split('/')
          next if parts.any? { |part| SKIP_PATH_PARTS.includes?(part) }

          by_path[entry.path] ||= {asar_path, base_offset, entry}
        end
      end

      return [] of String if by_path.empty?

      ranked = ArchiveInspector.rank_icons(by_path.keys, folder_name).first(limit)
      return [] of String if ranked.empty?

      Dir.mkdir_p(dest_dir)
      extracted = [] of String

      ranked.each_with_index do |rel, idx|
        source = by_path[rel]?
        next unless source
        asar_path, base_offset, entry = source
        bytes = read_entry_bytes(asar_path, base_offset, entry, 1_048_576_i64)
        next unless bytes && !bytes.empty?

        safe_base = File.basename(rel).gsub(/[^A-Za-z0-9._-]/, "_")
        out_path = File.join(dest_dir, "#{idx}_#{safe_base}")
        File.write(out_path, bytes)
        extracted << out_path
      end

      extracted
    end

    private def read_entry_bytes(
      asar_path : String,
      base_offset : UInt64,
      entry : AsarEntry,
      max_bytes : Int64,
    ) : Bytes?
      return nil if entry.size == 0_u64 || entry.size > max_bytes.to_u64

      if entry.unpacked
        unpacked_path = File.join("#{asar_path}.unpacked", entry.path)
        return nil unless File.file?(unpacked_path) && !File.symlink?(unpacked_path)
        return nil if File.size(unpacked_path) > max_bytes
        return File.read(unpacked_path).to_slice
      end

      File.open(asar_path, "rb") do |io|
        io.seek((base_offset + entry.offset).to_i64)
        buf = Bytes.new(entry.size.to_i)
        return io.read_fully?(buf) ? buf : nil
      end
    rescue
      nil
    end

    private def walk_node(
      node : JSON::Any,
      prefix : String,
      depth : Int32,
      base_offset : UInt64,
      file_size : UInt64,
      entries : Array(AsarEntry),
    ) : Nil
      return if depth > MAX_DEPTH || entries.size >= MAX_ENTRIES
      files = node["files"]?.try(&.as_h?)
      return unless files

      files.each do |name, child|
        break if entries.size >= MAX_ENTRIES
        next if name.empty? || name == "." || name == ".." || name.includes?('/') || name.includes?('\0')
        next if child["link"]?

        rel = prefix.empty? ? name : "#{prefix}/#{name}"
        if child["files"]?
          walk_node(child, rel, depth + 1, base_offset, file_size, entries)
        elsif size_any = child["size"]?
          size_i64 = size_any.as_i64?
          next unless size_i64 && size_i64 >= 0
          size = size_i64.to_u64
          unpacked = child["unpacked"]?.try(&.as_bool?) == true
          offset = if off_any = child["offset"]?
                     off_any.as_s?.try(&.to_u64?) || off_any.as_i64?.try { |v| v >= 0 ? v.to_u64 : nil } || 0_u64
                   else
                     0_u64
                   end
          next if !unpacked && (base_offset + offset + size > file_size)
          entries << AsarEntry.new(path: rel, size: size, offset: offset, unpacked: unpacked)
        end
      end
    end
  end
end
