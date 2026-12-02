require "./spec_helper"
require "../src/state_store"
require "../src/xdg_paths"

describe ArchiveInstaller::XdgPaths do
  it "resolves host ~/.local/share inside Flatpak when XDG_DATA_HOME points to ~/.var/app/..." do
    fake_home = "/home/tester"
    flatpak_data = "/home/tester/.var/app/de.magynhard.ArchiveInstaller/data"

    # Flatpak sandboxed: redirects ~/.var/app/... back to ~/.local/share
    ArchiveInstaller::XdgPaths.host_data_home(
      sandboxed: true,
      env_xdg_data_home: flatpak_data,
      home_dir: fake_home
    ).should eq("/home/tester/.local/share")

    ArchiveInstaller::XdgPaths.legacy_flatpak_data_dir(
      sandboxed: true,
      env_xdg_data_home: flatpak_data
    ).should eq("#{flatpak_data}/de.magynhard.ArchiveInstaller")

    # Native / AppImage: respects custom XDG_DATA_HOME and falls back to ~/.local/share
    ArchiveInstaller::XdgPaths.host_data_home(
      sandboxed: false,
      env_xdg_data_home: "/custom/data",
      home_dir: fake_home
    ).should eq("/custom/data")

    ArchiveInstaller::XdgPaths.host_data_home(
      sandboxed: false,
      env_xdg_data_home: nil,
      home_dir: fake_home
    ).should eq("/home/tester/.local/share")

    ArchiveInstaller::XdgPaths.legacy_flatpak_data_dir(
      sandboxed: false,
      env_xdg_data_home: flatpak_data
    ).should be_nil
  end

  it "migrates legacy Flatpak sandbox state.json only when host state.json does not exist yet" do
    SpecHelpers.with_temp_dir do |dir|
      host_dir = File.join(dir, "host-data", "de.magynhard.ArchiveInstaller")
      legacy_dir = File.join(dir, "sandbox-data", "de.magynhard.ArchiveInstaller")

      legacy_store = ArchiveInstaller::StateStore.new(legacy_dir)
      legacy_store.record_install(
        folder_name: "obsidian",
        normalized_name: "obsidian",
        display_name: "Obsidian",
        target_path: "/opt/obsidian",
        archive_name: "obsidian-1.15.1.tar.gz",
        version: "1.15.1",
        overwritten: false,
        backup_path: nil
      )

      # First run with no host state.json -> migrates legacy Flatpak state
      ArchiveInstaller::StateStore.migrate_legacy_flatpak_state(host_dir, legacy_dir).should be_true
      migrated = ArchiveInstaller::StateStore.new(host_dir)
      migrated.app("obsidian").should_not be_nil
      migrated.app("obsidian").not_nil!.current_version.should eq("1.15.1")

      # Update host state and ensure a second migration call never overwrites host state
      migrated.record_install(
        folder_name: "obsidian",
        normalized_name: "obsidian",
        display_name: "Obsidian",
        target_path: "/opt/obsidian",
        archive_name: "obsidian-1.16.0.tar.gz",
        version: "1.16.0",
        overwritten: true,
        backup_path: "/opt/obsidian.bak.2026-12-02"
      )
      ArchiveInstaller::StateStore.migrate_legacy_flatpak_state(host_dir, legacy_dir).should be_false
      ArchiveInstaller::StateStore.new(host_dir).app("obsidian").not_nil!.current_version.should eq("1.16.0")
    end
  end
end
