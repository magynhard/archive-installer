require "./version"

module ArchiveInstaller
  APP_ID = I18n::DOMAIN

  RESOURCE_DATA = {{read_file("#{__DIR__}/../data/archive-installer.gresource")}}
  RESOURCE      = Gio::Resource.new_from_data(GLib::Bytes.new(RESOURCE_DATA.to_unsafe, RESOURCE_DATA.bytesize))
end
