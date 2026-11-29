require "libadwaita"
require "./i18n"
require "./metadata"
require "./app"
require "./cli"

if exit_code = ArchiveInstaller::CLI.run_if_cli(ARGV)
  exit exit_code
end

exit(ArchiveInstaller::GtkRuntime.run(ArchiveInstaller::App.new, ARGV))
