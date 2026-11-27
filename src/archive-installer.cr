require "libadwaita"
require "./i18n"
require "./metadata"
require "./app"

if ARGV.includes?("--version") || ARGV.includes?("-v")
  puts "#{ArchiveInstaller::APP_NAME} #{ArchiveInstaller::VERSION}"
  exit 0
end

exit(ArchiveInstaller::GtkRuntime.run(ArchiveInstaller::App.new, ARGV))
