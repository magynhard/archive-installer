module ArchiveInstaller::Normalizer
  extend self

  SUPPORTED_EXTENSIONS = %w(
    .tar.gz
    .tgz
    .tar.xz
    .txz
    .tar.zst
    .tzst
    .tar.bz2
    .tbz2
    .tbz
    .tar
    .zip
  )

  NOISE_TOKENS = Set{
    "linux", "gnu", "glibc", "musl", "unknown", "pc",
    "x86_64", "x86-64", "x86", "x64", "amd64", "aarch64", "arm64",
    "armv7", "armv7l", "armv6", "armhf", "i686", "i586", "i386",
    "riscv64", "ppc64le", "s390x", "32bit", "64bit", "32-bit", "64-bit",
    "static", "portable", "standalone", "release", "dist", "bin", "binary",
    "binaries", "bundle", "bundled", "pkg", "package", "tarball",
    "gtk", "gtk3", "gtk4", "qt", "qt5", "qt6", "wayland", "x11",
    "official", "universal", "prebuilt", "archive",
  }

  PRERELEASE_TOKENS = Set{
    "alpha", "beta", "rc", "pre", "dev", "nightly", "snapshot", "canary",
    "preview", "testing", "test", "final", "stable", "lts", "ga", "ce", "ee",
    "ic", "iu", "eap",
  }

  record Result, folder_name : String, display_name : String, detected_version : String?

  def supported_archive?(path : String) : Bool
    lower = File.basename(path).downcase
    SUPPORTED_EXTENSIONS.any? { |ext| lower.ends_with?(ext) }
  end

  def zip_archive?(path : String) : Bool
    File.basename(path).downcase.ends_with?(".zip")
  end

  def strip_archive_extension(filename : String) : String
    base = File.basename(filename)
    lower = base.downcase
    SUPPORTED_EXTENSIONS.each do |ext|
      return base[0, base.size - ext.size] if lower.ends_with?(ext)
    end
    base
  end

  def format_label(path : String) : String
    lower = File.basename(path).downcase
    case
    when lower.ends_with?(".tar.gz"), lower.ends_with?(".tgz")   then "TAR.GZ"
    when lower.ends_with?(".tar.xz"), lower.ends_with?(".txz")   then "TAR.XZ"
    when lower.ends_with?(".tar.zst"), lower.ends_with?(".tzst") then "TAR.ZST"
    when lower.ends_with?(".tar.bz2"), lower.ends_with?(".tbz2"), lower.ends_with?(".tbz")
      "TAR.BZ2"
    when lower.ends_with?(".zip") then "ZIP"
    when lower.ends_with?(".tar") then "TAR"
    else                               "TAR"
    end
  end

  def normalize(archive_filename : String, single_root_dir : String? = nil) : Result
    archive_stem = strip_archive_extension(archive_filename)
    root_stem = single_root_dir.try(&.strip("/"))

    primary_source = root_stem && !root_stem.empty? ? root_stem : archive_stem
    name_tokens, version_from_primary = extract_name_and_version(primary_source)
    _, version_from_archive = extract_name_and_version(archive_stem)

    if name_tokens.empty? && primary_source != archive_stem
      name_tokens, _ = extract_name_and_version(archive_stem)
    end

    detected_version = version_from_primary || version_from_archive
    folder = sanitize_slug(name_tokens.join("-"))
    folder = "application" if folder.empty?

    display = prettify_display_name(name_tokens.empty? ? [folder] : name_tokens)
    Result.new(folder_name: folder, display_name: display, detected_version: detected_version)
  end

  def valid_folder_name?(name : String) : Bool
    return false if name.empty? || name == "." || name == ".."
    return false if name.starts_with?(".") || name.includes?("/") || name.includes?("\\")
    return false if name.includes?(".bak.") || name.ends_with?(".bak") || name.includes?(".installing.")
    !!(name =~ /\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z/)
  end

  def sanitize_slug(raw : String) : String
    cleaned = raw.downcase.gsub(/[^a-z0-9._-]+/, "-").gsub(/-{2,}/, "-")
    cleaned = cleaned.lstrip("-._").rstrip("-._")
    cleaned
  end

  private def extract_name_and_version(source : String) : {Array(String), String?}
    # Split primarily on -, _, and whitespace while keeping dotted versions intact
    raw_tokens = source.split(/[-_\s+]+/).reject(&.empty?)
    # Handle version tokens with trailing OS tags (1.23.1.linux),
    # embedded versions (go1.23.1, blender4.3.2), and dot-separated versions (firefox.128.0)
    tokens = [] of String
    raw_tokens.each do |tok|
      if match = tok.match(/\A(v?\d+(?:\.\d+)+(?:(?:alpha|beta|rc|pre|dev|post|p|b|a)\d*)?)(?:\.([A-Za-z][A-Za-z0-9]*))?\z/i)
        tokens << match[1]
        tokens << match[2] if match[2]?
      elsif match = tok.match(/\A([A-Za-z][A-Za-z-]*?)(v?\d+(?:\.\d+)+)(?:\.([A-Za-z][A-Za-z0-9]*))?\z/i)
        tokens << match[1]
        tokens << match[2]
        tokens << match[3] if match[3]?
      elsif match = tok.match(/\A([A-Za-z][A-Za-z0-9]*)\.(v?\d+(?:\.\d+)+)(?:\.([A-Za-z][A-Za-z0-9]*))?\z/i)
        tokens << match[1]
        tokens << match[2]
        tokens << match[3] if match[3]?
      else
        tokens << tok
      end
    end

    version : String? = nil
    kept = [] of String
    version_seen = false

    tokens.each_with_index do |token, idx|
      lower = token.downcase

      # Skip noise/platform/architecture tokens once we have at least one name token,
      # or even before if there are other tokens
      if NOISE_TOKENS.includes?(lower)
        next
      end

      # Check for version token (e.g. v1.2.3, 4.3.2, 2026.11.27, 243.21565.193, 1.2.3-rc1, r123)
      if ver = parse_version_token(token, idx > 0)
        version ||= ver
        version_seen = true
        next
      end

      # If a version was already seen, strip trailing prerelease/edition/hash/numeric tags
      if version_seen
        if PRERELEASE_TOKENS.includes?(lower) || lower =~ /\A(rc|beta|alpha|pre|dev|b|a|p|r)\d+\z/ ||
           lower =~ /\A[0-9a-f]{7,}\z/ || lower =~ /\A\d+\z/
          if PRERELEASE_TOKENS.includes?(lower) || lower =~ /\A(rc|beta|alpha|pre|dev)\d*\z/
            version = "#{version}-#{lower}" if version && !version.includes?("-")
          end
          next
        end
        # Also stop collecting name tokens after version for typical release names like app-1.2.3-debian12
        next
      end

      # Handle embedded version at the end of a single token like "blender4.3.2" or "go1.23.1"
      if match = token.match(/\A([A-Za-z][A-Za-z-]{1,})(v?\d+(?:\.\d+)+)\z/i)
        kept << match[1]
        version ||= match[2].lstrip("vV")
        version_seen = true
        next
      end

      # Standalone edition markers right before a version (e.g. idea-IC-243.21565)
      if !kept.empty? && idx + 1 < tokens.size && parse_version_token(tokens[idx + 1], true)
        if {"ic", "iu", "ce", "ee", "oss", "pro", "lts"}.includes?(lower)
          kept << token
          next
        end
      end

      kept << token
    end

    {kept, version}
  end

  private def parse_version_token(token : String, allow_short : Bool) : String?
    clean = token.strip
    # Semver / dotted version: v1.2.3, 1.2, 2026.11.27, 4.3.2rc1, 1.2.3.4
    if match = clean.match(/\Av?(\d+\.\d+(?:\.\d+)*(?:(?:alpha|beta|rc|pre|dev|post|p|b|a)\d*)?)\z/i)
      return match[1]
    end
    # Date stamp: 20261127
    if allow_short && clean =~ /\A20\d{6}\z/
      return "#{clean[0, 4]}-#{clean[4, 2]}-#{clean[6, 2]}"
    end
    # v2, v18, r42
    if allow_short && (match = clean.match(/\Av(\d+)\z/i))
      return match[1]
    end
    # Pure number after name token if it looks like a year/build/major version (e.g. 2026 or 128)
    if allow_short && clean =~ /\A\d{2,}\z/
      return clean
    end
    nil
  end

  private def prettify_display_name(tokens : Array(String)) : String
    tokens.map do |tok|
      if tok.size <= 3 && tok == tok.upcase && tok =~ /[A-Z]/
        tok
      elsif tok =~ /[A-Z]/ && tok =~ /[a-z]/
        # Preserve existing CamelCase like LibreWolf or AppImage
        tok
      else
        tok.capitalize
      end
    end.join(" ")
  end
end
