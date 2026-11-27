module ArchiveInstaller
  APP_ID       = I18n::DOMAIN
  APP_NAME     = "Archive Installer"
  AUTHOR       = "Matthäus J. N. Beyrle"
  AUTHOR_EMAIL = "archive-installer.github.com@mail.magynhard.de"
  VERSION      = {{read_file("#{__DIR__}/../shard.yml").split("version: ")[1].split("\n")[0]}}

  RESOURCE_DATA = {{read_file("#{__DIR__}/../data/archive-installer.gresource")}}
  RESOURCE      = Gio::Resource.new_from_data(GLib::Bytes.new(RESOURCE_DATA.to_unsafe, RESOURCE_DATA.bytesize))
end
