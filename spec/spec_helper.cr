require "spec"
require "file_utils"
require "../src/normalizer"
require "../src/archive_inspector"
require "../src/state_store"
require "../src/privileged_runner"
require "../src/installer"
require "../src/desktop_entry"
require "../src/symlink_manager"
require "../src/health_and_usage"
require "../src/app_launcher"
require "../src/cli"

module SpecHelpers
  extend self

  def with_temp_dir(&block : String ->)
    dir = File.tempname("archive-installer-spec")
    Dir.mkdir_p(dir)
    begin
      yield dir
    ensure
      FileUtils.rm_rf(dir)
    end
  end

  def create_tar_archive(archive_path : String, staging_root : String, compression : String = "gz") : String
    tar = Process.find_executable("tar") || "/usr/bin/tar"
    flag = case compression
           when "gz"  then "-czf"
           when "xz"  then "-cJf"
           when "bz2" then "-cjf"
           when "zst" then "--zstd"
           when "tar" then "-cf"
           else            "-czf"
           end

    args = if compression == "zst"
             ["--zstd", "-cf", archive_path, "-C", staging_root, "."]
           else
             [flag, archive_path, "-C", staging_root, "."]
           end

    err = IO::Memory.new
    status = Process.run(tar, args, output: Process::Redirect::Close, error: err)
    raise "tar creation failed: #{err}" unless status.success?
    archive_path
  end

  def create_zip_archive(archive_path : String, staging_root : String) : String
    python3 = Process.find_executable("python3") || "/usr/bin/python3"
    script = <<-PY
      import os, stat, sys, zipfile
      out_zip, root = sys.argv[1], sys.argv[2]
      with zipfile.ZipFile(out_zip, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        for dirpath, dirnames, filenames in os.walk(root):
          rel_dir = os.path.relpath(dirpath, root)
          if rel_dir != ".":
            zi = zipfile.ZipInfo(rel_dir.rstrip("/") + "/")
            zi.external_attr = (os.lstat(dirpath).st_mode & 0xFFFF) << 16
            zf.writestr(zi, b"")
          for name in sorted(filenames):
            full = os.path.join(dirpath, name)
            rel = os.path.relpath(full, root)
            st = os.lstat(full)
            zi = zipfile.ZipInfo(rel)
            zi.external_attr = (st.st_mode & 0xFFFF) << 16
            if stat.S_ISLNK(st.st_mode):
              zf.writestr(zi, os.readlink(full).encode("utf-8"))
            else:
              with open(full, "rb") as f:
                zf.writestr(zi, f.read())
    PY
    err = IO::Memory.new
    status = Process.run(python3, ["-c", script, archive_path, staging_root], output: Process::Redirect::Close, error: err)
    raise "zip creation failed: #{err}" unless status.success?
    archive_path
  end
end
