module ArchiveInstaller
  APP_NAME     = "Archive Installer"
  AUTHOR       = "Matthäus J. N. Beyrle"
  AUTHOR_EMAIL = "archive-installer.github.com@mail.magynhard.de"
  VERSION      = {{read_file("#{__DIR__}/../shard.yml").split("version: ")[1].split("\n")[0]}}
end
