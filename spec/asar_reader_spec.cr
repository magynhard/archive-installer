require "./spec_helper"
require "../src/asar_reader"
require "../src/desktop_entry"

private def build_asar(path : String, files : Hash(String, Bytes)) : String
  root = {} of String => JSON::Any
  payload = IO::Memory.new

  insert_entry = ->(tree : Hash(String, JSON::Any), parts : Array(String), size : Int32, offset : Int64) {
    current = tree
    parts[0...-1].each do |dir|
      unless current.has_key?(dir)
        current[dir] = JSON::Any.new({"files" => JSON::Any.new({} of String => JSON::Any)})
      end
      current = current[dir].as_h["files"].as_h
    end
    current[parts.last] = JSON::Any.new({
      "size"   => JSON::Any.new(size.to_i64),
      "offset" => JSON::Any.new(offset.to_s),
    })
  }

  files.each do |rel, bytes|
    off = payload.pos.to_i64
    payload.write(bytes)
    insert_entry.call(root, rel.split('/'), bytes.size, off)
  end

  json_str = JSON::Any.new({"files" => JSON::Any.new(root)}).to_json
  json_bytes = json_str.to_slice
  pad = (4 - (json_bytes.size % 4)) % 4
  header_obj_size = (json_bytes.size + pad + 4).to_u32
  header_size = (header_obj_size + 4).to_u32

  File.open(path, "wb") do |io|
    io.write_bytes(4_u32, IO::ByteFormat::LittleEndian)
    io.write_bytes(header_size, IO::ByteFormat::LittleEndian)
    io.write_bytes(header_obj_size, IO::ByteFormat::LittleEndian)
    io.write_bytes(json_bytes.size.to_u32, IO::ByteFormat::LittleEndian)
    io.write(json_bytes)
    pad.times { io.write_byte(0_u8) }
    io.write(payload.to_slice)
  end
  path
end

describe ArchiveInstaller::AsarReader do
  it "extracts ranked app icons from Electron resources/app.asar, skips node_modules, and reads package.json for StartupWMClass" do
    SpecHelpers.with_temp_dir do |dir|
      install_dir = File.join(dir, "opt", "myelectron")
      apps_dir = File.join(dir, "applications")
      icons_dir = File.join(dir, "icons")
      Dir.mkdir_p(File.join(install_dir, "resources"))

      exe = File.join(install_dir, "myelectron")
      File.write(exe, "\x7fELF" + ("0" * 60))
      File.chmod(exe, 0o755)

      svg_data = %(<svg xmlns="http://www.w3.org/2000/svg" width="64" height="64"></svg>).to_slice
      png_data = Bytes[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02]
      pkg_json = %({"name": "my-electron-wm", "productName": "My Electron App"}).to_slice

      asar_path = File.join(install_dir, "resources", "app.asar")
      build_asar(asar_path, {
        "package.json"               => pkg_json,
        "assets/myelectron.svg"      => svg_data,
        "build/icon.png"             => png_data,
        "node_modules/pkg/graph.svg" => svg_data,
        "tests/fixture.png"          => png_data,
      })

      mgr = ArchiveInstaller::DesktopEntryManager.new(applications_dir: apps_dir, icons_dir: icons_dir)

      # StartupWMClass resolved from package.json inside app.asar
      mgr.detect_startup_wm_class(install_dir, exe, "myelectron").should eq("my-electron-wm")

      # Icons discovered from app.asar (skipping node_modules and tests)
      found_icons = mgr.find_icons(install_dir, "myelectron")
      found_icons.size.should eq(2)
      found_icons.first.should end_with("myelectron.svg")
      found_icons.none?(&.includes?("graph.svg")).should be_true
      found_icons.none?(&.includes?("fixture.png")).should be_true
      File.read(found_icons.first).should eq(String.new(svg_data))

      # Creating a custom .desktop launcher copies the extracted ASAR icon permanently into icons_dir
      cfg = ArchiveInstaller::DesktopEntryConfig.new(
        display_name: "My Electron App",
        exec_path: exe,
        icon_path: found_icons.first,
        categories: ["Utility"]
      )
      desktop_path = mgr.create_desktop_entry("myelectron", install_dir, cfg)
      desktop_text = File.read(desktop_path)
      desktop_text.should contain("StartupWMClass=my-electron-wm")
      expected_icon = File.join(icons_dir, "myelectron.svg")
      desktop_text.should contain("Icon=#{expected_icon}")
      File.file?(expected_icon).should be_true
      File.read(expected_icon).should eq(String.new(svg_data))
    end
  end

  it "scans companion resources/*.asar bundles (e.g. obsidian.asar) when app.asar has no icons" do
    SpecHelpers.with_temp_dir do |dir|
      install_dir = File.join(dir, "opt", "obsidian")
      apps_dir = File.join(dir, "applications")
      icons_dir = File.join(dir, "icons")
      Dir.mkdir_p(File.join(install_dir, "resources"))

      png_data = Bytes[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x10, 0x20]
      svg_data = %(<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16"></svg>).to_slice

      build_asar(File.join(install_dir, "resources", "app.asar"), {
        "package.json" => %({"name": "obsidian"}).to_slice,
        "main.js"      => "console.log('stub')".to_slice,
      })
      build_asar(File.join(install_dir, "resources", "obsidian.asar"), {
        "package.json"                         => %({"name": "obsidian-dev"}).to_slice,
        "icon.png"                             => png_data,
        "lib/pdfjs/images/annotation-note.svg" => svg_data,
        "public/external-link.svg"             => svg_data,
      })

      mgr = ArchiveInstaller::DesktopEntryManager.new(applications_dir: apps_dir, icons_dir: icons_dir)

      # app.asar retains priority for StartupWMClass
      mgr.detect_startup_wm_class(install_dir, nil, "obsidian").should eq("obsidian")

      # icon.png is extracted from obsidian.asar, ranked first, and pdfjs icons are skipped
      found_icons = mgr.find_icons(install_dir, "obsidian")
      found_icons.size.should eq(2)
      found_icons.first.should end_with("icon.png")
      found_icons.none?(&.includes?("annotation-note.svg")).should be_true
      File.read(found_icons.first).to_slice.should eq(png_data)
    end
  end

  it "returns nil cleanly for truncated or malformed ASAR files" do
    SpecHelpers.with_temp_dir do |dir|
      bad = File.join(dir, "app.asar")
      File.write(bad, "not-an-asar-file")
      ArchiveInstaller::AsarReader.read_index(bad).should be_nil
      ArchiveInstaller::AsarReader.read_text(bad, "package.json").should be_nil
      ArchiveInstaller::AsarReader.extract_icon_candidates(bad, "bad", File.join(dir, "out")).should be_empty
    end
  end
end
