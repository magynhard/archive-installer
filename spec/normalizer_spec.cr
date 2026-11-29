require "./spec_helper"

describe ArchiveInstaller::Normalizer do
  it "recognizes all supported archive formats" do
    %w(
      app.tar.gz app.tgz app.tar.xz app.txz
      app.tar.zst app.tzst app.tar.bz2 app.tbz2 app.tbz app.tar app.zip
      APP-1.0.TAR.GZ APP-1.0.ZIP
    ).each do |name|
      ArchiveInstaller::Normalizer.supported_archive?(name).should be_true
    end

    ArchiveInstaller::Normalizer.supported_archive?("app.rar").should be_false
    ArchiveInstaller::Normalizer.supported_archive?("README.md").should be_false
  end

  it "normalizes single root folders and strips version and platform tokens" do
    res = ArchiveInstaller::Normalizer.normalize("blender-4.3.2-linux-x64.tar.xz", "blender-4.3.2-linux-x64")
    res.folder_name.should eq("blender")
    res.display_name.should eq("Blender")
    res.detected_version.should eq("4.3.2")
  end

  it "normalizes flat archives from their filename" do
    res = ArchiveInstaller::Normalizer.normalize("ripgrep-14.1.1-x86_64-unknown-linux-musl.tar.gz", nil)
    res.folder_name.should eq("ripgrep")
    res.display_name.should eq("Ripgrep")
    res.detected_version.should eq("14.1.1")
  end

  it "extracts version from archive name even if root folder has no version" do
    res = ArchiveInstaller::Normalizer.normalize("firefox-132.0.1.tar.bz2", "firefox")
    res.folder_name.should eq("firefox")
    res.display_name.should eq("Firefox")
    res.detected_version.should eq("132.0.1")
  end

  it "handles embedded version tokens like go1.23.1" do
    res = ArchiveInstaller::Normalizer.normalize("go1.23.1.linux-amd64.tar.gz", "go")
    res.folder_name.should eq("go")
    res.detected_version.should eq("1.23.1")
  end

  it "validates folder names strictly" do
    ArchiveInstaller::Normalizer.valid_folder_name?("blender").should be_true
    ArchiveInstaller::Normalizer.valid_folder_name?("my-app_2.0").should be_true
    ArchiveInstaller::Normalizer.valid_folder_name?("").should be_false
    ArchiveInstaller::Normalizer.valid_folder_name?("..").should be_false
    ArchiveInstaller::Normalizer.valid_folder_name?(".hidden").should be_false
    ArchiveInstaller::Normalizer.valid_folder_name?("foo/bar").should be_false
    ArchiveInstaller::Normalizer.valid_folder_name?("app.bak.2026-11-27").should be_false
    ArchiveInstaller::Normalizer.valid_folder_name?("app.installing.123").should be_false
  end
end
