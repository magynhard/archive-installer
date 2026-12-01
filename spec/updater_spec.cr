require "./spec_helper"
require "../src/updater"

describe ArchiveInstaller::Updater do
  it "compares semantic versions accurately" do
    ArchiveInstaller::Updater.version_newer?("0.1.5", "0.1.4").should be_true
    ArchiveInstaller::Updater.version_newer?("v0.2.0", "0.1.9").should be_true
    ArchiveInstaller::Updater.version_newer?("0.10.0", "0.9.9").should be_true
    ArchiveInstaller::Updater.version_newer?("1.0.0", "0.9.9").should be_true
    ArchiveInstaller::Updater.version_newer?("0.1.4", "0.1.4").should be_false
    ArchiveInstaller::Updater.version_newer?("0.1.3", "0.1.4").should be_false
    ArchiveInstaller::Updater.version_newer?("0.1.4-rc1", "0.1.4").should be_false
    ArchiveInstaller::Updater.version_newer?("0.1.4", "0.1.4-rc1").should be_true
  end

  it "enforces the 24-hour daily update check cooldown" do
    now = Time.utc(2026, 12, 1, 12, 0, 0)
    ArchiveInstaller::Updater.check_due?(nil, now).should be_true
    ArchiveInstaller::Updater.check_due?("", now).should be_true
    ArchiveInstaller::Updater.check_due?("invalid-ts", now).should be_true
    ArchiveInstaller::Updater.check_due?((now - 23.hours).to_rfc3339, now).should be_false
    ArchiveInstaller::Updater.check_due?((now - 24.hours).to_rfc3339, now).should be_true
    ArchiveInstaller::Updater.check_due?((now - 25.hours).to_rfc3339, now).should be_true
  end

  it "validates GitHub HTTPS download URLs strictly" do
    ArchiveInstaller::Updater.allowed_download_url?("https://github.com/magynhard/archive-installer.cr/releases/download/0.1.5/Archive_Installer-0.1.5-x86_64.AppImage").should be_true
    ArchiveInstaller::Updater.allowed_download_url?("https://objects.githubusercontent.com/github-production-release-asset/foo").should be_true
    ArchiveInstaller::Updater.allowed_download_url?("http://github.com/magynhard/archive-installer.cr/releases/download/0.1.5/a.AppImage").should be_false
    ArchiveInstaller::Updater.allowed_download_url?("https://evil.example.com/a.AppImage").should be_false
  end

  it "parses GitHub release JSON, skips drafts/prereleases, and selects matching AppImage + SHA-256 assets" do
    json = <<-JSON
    {
      "tag_name": "0.1.5",
      "draft": false,
      "prerelease": false,
      "html_url": "https://github.com/magynhard/archive-installer.cr/releases/tag/0.1.5",
      "body": "- Added in-app AppImage updater\\n- Bug fixes",
      "assets": [
        {
          "name": "Archive_Installer-0.1.5-x86_64.AppImage",
          "size": 37000000,
          "browser_download_url": "https://github.com/magynhard/archive-installer.cr/releases/download/0.1.5/Archive_Installer-0.1.5-x86_64.AppImage"
        },
        {
          "name": "Archive_Installer-0.1.5-x86_64.AppImage.sha256",
          "size": 106,
          "browser_download_url": "https://github.com/magynhard/archive-installer.cr/releases/download/0.1.5/Archive_Installer-0.1.5-x86_64.AppImage.sha256"
        },
        {
          "name": "Archive_Installer-0.1.5-x86_64.flatpak",
          "size": 1700000,
          "browser_download_url": "https://github.com/magynhard/archive-installer.cr/releases/download/0.1.5/Archive_Installer-0.1.5-x86_64.flatpak"
        }
      ]
    }
    JSON

    rel = ArchiveInstaller::Updater.parse_github_release(json, arch: "x86_64").not_nil!
    rel.version.should eq("0.1.5")
    rel.tag_name.should eq("0.1.5")
    rel.asset_name.should eq("Archive_Installer-0.1.5-x86_64.AppImage")
    rel.can_self_update?.should be_true
    rel.asset_size.should eq(37_000_000_u64)
    rel.notes.should contain("Added in-app AppImage updater")

    # No matching aarch64 AppImage in assets
    arm_rel = ArchiveInstaller::Updater.parse_github_release(json, arch: "aarch64").not_nil!
    arm_rel.can_self_update?.should be_false

    # Prerelease ignored
    pre_json = json.sub("\"prerelease\": false", "\"prerelease\": true")
    ArchiveInstaller::Updater.parse_github_release(pre_json, arch: "x86_64").should be_nil
  end

  it "detects runtime kind and host software center in Flatpak mode" do
    SpecHelpers.with_temp_dir do |dir|
      fake_appimage = File.join(dir, "Archive_Installer-0.1.4-x86_64.AppImage")
      File.write(fake_appimage, "appimage-v1")

      ArchiveInstaller::Updater.detect_runtime(appimage_env: fake_appimage, sandboxed: false).should eq(ArchiveInstaller::RuntimeKind::AppImage)
      ArchiveInstaller::Updater.detect_runtime(appimage_env: nil, sandboxed: false).should eq(ArchiveInstaller::RuntimeKind::Native)
      ArchiveInstaller::Updater.detect_runtime(appimage_env: fake_appimage, sandboxed: true).should eq(ArchiveInstaller::RuntimeKind::Flatpak)

      fake_host = File.join(dir, "host-root")
      Dir.mkdir_p(File.join(fake_host, "usr", "bin"))
      gs = File.join(fake_host, "usr", "bin", "gnome-software")
      File.write(gs, "#!/bin/sh\n")
      File.chmod(gs, 0o755)

      sc = ArchiveInstaller::Updater.detect_software_center(
        sandboxed: true,
        host_spawn: true,
        host_root_prefix: fake_host
      ).not_nil!
      sc.name.should eq("GNOME Software")
      sc.command.should eq(["flatpak-spawn", "--host", "gnome-software", "--details=de.magynhard.ArchiveInstaller"])
    end
  end

  it "verifies SHA-256 and atomically replaces the running AppImage, rejecting corrupted downloads" do
    SpecHelpers.with_temp_dir do |dir|
      target = File.join(dir, "Archive_Installer-0.1.4-x86_64.AppImage")
      File.write(target, "old-appimage-binary")
      File.chmod(target, 0o755)

      new_bytes = "new-appimage-binary-0.1.5"
      new_tmp_src = File.join(dir, "release-src.AppImage")
      File.write(new_tmp_src, new_bytes)
      good_sha = ArchiveInstaller::Updater.compute_sha256(new_tmp_src)

      rel = ArchiveInstaller::UpdateReleaseInfo.new(
        version: "0.1.5",
        tag_name: "0.1.5",
        release_url: "https://github.com/magynhard/archive-installer.cr/releases/tag/0.1.5",
        notes: "New release",
        asset_name: "Archive_Installer-0.1.5-x86_64.AppImage",
        asset_url: "https://github.com/magynhard/archive-installer.cr/releases/download/0.1.5/Archive_Installer-0.1.5-x86_64.AppImage",
        sha256_url: "https://github.com/magynhard/archive-installer.cr/releases/download/0.1.5/Archive_Installer-0.1.5-x86_64.AppImage.sha256",
        asset_size: new_bytes.bytesize.to_u64
      )

      runner = ArchiveInstaller::PrivilegedRunner.new(opt_root: File.join(dir, "opt"), bin_dir: File.join(dir, "bin"))

      # Corrupted download must fail verification and leave original AppImage untouched
      expect_raises(ArchiveInstaller::UpdateError, /SHA-256/) do
        ArchiveInstaller::Updater.install_appimage_update(
          rel,
          target,
          runner: runner,
          text_fetcher: ->(_u : String) { "#{good_sha}  Archive_Installer-0.1.5-x86_64.AppImage\n" },
          downloader: ->(_u : String, dest : String) { File.write(dest, "corrupted-bytes") }
        ) { |_| }
      end
      File.read(target).should eq("old-appimage-binary")

      # Valid download replaces target atomically and preserves executable permission
      stages = [] of String
      updated = ArchiveInstaller::Updater.install_appimage_update(
        rel,
        target,
        runner: runner,
        text_fetcher: ->(_u : String) { "#{good_sha}  Archive_Installer-0.1.5-x86_64.AppImage\n" },
        downloader: ->(_u : String, dest : String) { File.write(dest, new_bytes) }
      ) { |prog| stages << prog.stage }

      updated.should eq(File.realpath(target))
      File.read(target).should eq(new_bytes)
      File::Info.executable?(target).should be_true
      stages.should contain("downloading")
      stages.should contain("verifying")
      stages.should contain("installing")
      stages.should contain("done")
    end
  end

  it "persists last_update_check_at in StateStore" do
    SpecHelpers.with_temp_dir do |dir|
      store = ArchiveInstaller::StateStore.new(dir)
      store.last_update_check_at.should be_nil

      now = Time.utc(2026, 12, 1, 9, 0, 0)
      store.record_update_check(now)
      store.last_update_check_at.should eq(now.to_rfc3339)

      reloaded = ArchiveInstaller::StateStore.new(dir)
      reloaded.last_update_check_at.should eq(now.to_rfc3339)
    end
  end
end
