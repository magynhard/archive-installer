require "./spec_helper"

describe ArchiveInstaller::ArchiveInspector do
  it "inspects a single-root tar.gz archive and detects desktop files, executables, and icons" do
    SpecHelpers.with_temp_dir do |dir|
      src = File.join(dir, "src")
      root = File.join(src, "mytool-2.5.0-linux-x86_64")
      Dir.mkdir_p(File.join(root, "bin"))
      Dir.mkdir_p(File.join(root, "share", "icons"))

      bin_file = File.join(root, "bin", "mytool")
      File.write(bin_file, "#!/bin/sh\necho hello\n")
      File.chmod(bin_file, 0o755)

      File.write(File.join(root, "mytool.desktop"), "[Desktop Entry]\nName=My Tool\nExec=bin/mytool\nIcon=mytool\n")
      File.write(File.join(root, "share", "icons", "mytool.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\"/>")

      archive = SpecHelpers.create_tar_archive(File.join(dir, "mytool-2.5.0-linux-x86_64.tar.gz"), src, "gz")
      info = ArchiveInstaller::ArchiveInspector.inspect(archive)

      info.single_root_dir.should eq("mytool-2.5.0-linux-x86_64")
      info.normalized_name.should eq("mytool")
      info.detected_version.should eq("2.5.0")
      info.format_label.should eq("TAR.GZ")
      info.desktop_files.should eq(["mytool.desktop"])
      info.executable_candidates.should eq(["bin/mytool"])
      info.icon_candidates.should eq(["share/icons/mytool.svg"])
    end
  end

  it "inspects a flat tar.xz archive without a single root folder" do
    SpecHelpers.with_temp_dir do |dir|
      src = File.join(dir, "flat")
      Dir.mkdir_p(src)
      bin_file = File.join(src, "fastcli")
      File.write(bin_file, "#!/bin/sh\necho ok\n")
      File.chmod(bin_file, 0o755)
      File.write(File.join(src, "README.txt"), "Docs")

      archive = SpecHelpers.create_tar_archive(File.join(dir, "fastcli-v1.0.4-amd64.tar.xz"), src, "xz")
      info = ArchiveInstaller::ArchiveInspector.inspect(archive)

      info.single_root_dir.should be_nil
      info.normalized_name.should eq("fastcli")
      info.detected_version.should eq("1.0.4")
      info.format_label.should eq("TAR.XZ")
      info.executable_candidates.should eq(["fastcli"])
    end
  end

  it "rejects path traversal entries during safety validation" do
    entries = [
      ArchiveInstaller::ArchiveEntry.new(path: "../etc/passwd", size: 10_u64, is_dir: false, is_executable: false, is_symlink: false, link_target: nil),
    ]
    expect_raises(ArchiveInstaller::UnsafeArchiveError) do
      ArchiveInstaller::ArchiveInspector.validate_safety!(entries)
    end
  end

  it "rejects symlinks escaping the target directory" do
    entries = [
      ArchiveInstaller::ArchiveEntry.new(path: "app/link", size: 0_u64, is_dir: false, is_executable: false, is_symlink: true, link_target: "../../etc/shadow"),
    ]
    expect_raises(ArchiveInstaller::UnsafeArchiveError) do
      ArchiveInstaller::ArchiveInspector.validate_safety!(entries)
    end
  end
end
