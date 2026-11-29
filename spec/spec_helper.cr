require "spec"
require "file_utils"
require "../src/normalizer"
require "../src/archive_inspector"
require "../src/state_store"
require "../src/privileged_runner"
require "../src/installer"
require "../src/desktop_entry"
require "../src/symlink_manager"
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
end
