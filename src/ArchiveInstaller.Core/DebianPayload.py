"""List or repack a standalone Debian application without extracting package paths."""
import contextlib
import io
import json
import os
import posixpath
import re
import sys
import tarfile
from pathlib import PurePosixPath


class MemberReader:
    """Keep the tar decompressor inside one ar member."""

    def __init__(self, source, remaining):
        self.source = source
        self.remaining = remaining

    def read(self, size):
        data = self.source.read(min(size, self.remaining))
        self.remaining -= len(data)
        return data


def data_member(source):
    if source.read(8) != b"!<arch>\n":
        raise ValueError("Invalid Debian ar container.")
    length = os.fstat(source.fileno()).st_size
    version = False
    control = False
    payload = None
    while header := source.read(60):
        if len(header) != 60 or header[58:] != b"`\n":
            raise ValueError("Invalid Debian member header.")
        name = header[:16].rstrip(b" /")
        size = int(header[48:58])
        start = source.tell()
        if size < 0 or start + size > length:
            raise ValueError("Truncated Debian member.")
        if name == b"debian-binary":
            version = size == 4 and source.read(4) == b"2.0\n"
        elif name == b"control.tar" or name.startswith(b"control.tar."):
            control = True
        elif name == b"data.tar" or name.startswith(b"data.tar."):
            if payload:
                raise ValueError("Multiple Debian data archives.")
            payload = (start, size, name)
        source.seek(start + size + size % 2)
    if not version or not control or not payload:
        raise ValueError("Expected a Debian 2.0 package containing control and data archives.")
    start, size, name = payload
    source.seek(start)
    modes = {b"data.tar": "r|", b"data.tar.gz": "r|gz", b"data.tar.xz": "r|xz",
             b"data.tar.bz2": "r|bz2", b"data.tar.zst": "r|zst"}
    if name not in modes:
        raise ValueError(f"Unsupported Debian payload compression: {name!r}")
    return tarfile.open(fileobj=MemberReader(source, size), mode=modes[name])


def relocate_launcher(content, root, aliases, programs):
    lines = content.decode("utf-8").splitlines()
    section = None
    resolved = False
    for index, line in enumerate(lines):
        if line.startswith("["):
            section = line.strip()
        if line.startswith("DBusActivatable=true"):
            raise ValueError("D-Bus activated Debian launchers are not supported.")
        if not line.startswith("Exec="):
            continue
        # Only relocate a direct executable, never guess through shell wrappers.
        match = re.fullmatch(r'Exec=(?:"([^"]+)"|([^\s"]+))(\s.*)?', line)
        if not match or resolved or section != "[Desktop Entry]":
            raise ValueError("Unsupported Debian desktop launch command.")
        command = match[1] or match[2]
        absolute = aliases.get(command, command)
        prefix = "/" + str(root) + "/"
        if not absolute.startswith(prefix) or absolute[len(prefix):] not in programs:
            raise ValueError(f"Desktop command does not resolve to an application executable: {command}")
        relative = absolute[len(prefix):]
        if not re.fullmatch(r"[a-zA-Z0-9._+/ -]+", relative):
            raise ValueError(f"Unsupported desktop executable name: {relative}")
        lines[index] = f'Exec="./{relative}"{match[3] or ""}'
        resolved = True
    if not resolved:
        raise ValueError("Expected a desktop entry with an executable launch command.")
    return ("\n".join(lines) + "\n").encode()


def project(source, output, accepted_profile):
    root = None
    entries = []
    kinds = {}
    launchers = {}
    aliases = {}
    programs = set()
    profile = None
    for member in source:
        path = PurePosixPath(member.name)
        if path.is_absolute() or ".." in path.parts or "\\" in member.name or any(
                ord(c) < 32 for c in member.name):
            raise ValueError(f"Unsafe Debian path: {member.name!r}")
        parts = path.parts
        integration_parts = ("usr", *parts[2:]) if parts[:2] == ("usr", "local") else parts
        # Electron packages may ship the profile in the bundle and install it
        # from a maintainer script. Never run that script to discover paths.
        embedded_profile = (parts[-2:] == ("resources", "apparmor-profile") and
                            ((len(parts) == 4 and parts[0] == "opt") or
                             (len(parts) == 5 and parts[:2] == ("usr", "lib"))))
        system_profile = len(parts) == 3 and parts[:2] == ("etc", "apparmor.d")
        if (system_profile or embedded_profile) and member.isfile():
            if profile:
                raise ValueError("Multiple AppArmor profiles are not supported.")
            profile = "/" + str(path)
            if output and profile != accepted_profile:
                raise ValueError(f"Explicit consent required to omit {profile}.")
            continue
        if ((parts[:1] == ("opt",) and len(parts) >= 2)
                or (parts[:2] == ("usr", "lib") and len(parts) >= 3)):
            depth = 2 if parts[0] == "opt" else 3
            candidate = PurePosixPath(*parts[:depth])
            if root and root != candidate:
                raise ValueError("Expected exactly one private application directory.")
            root = candidate
            if len(parts) == depth and member.isdir():
                continue
            if len(parts) <= depth or parts[depth] == "debian-integration":
                raise ValueError(f"Unsupported application path: {path}")
            rel = PurePosixPath(*parts[depth:])
            if member.isfile() and member.mode & 0o111:
                programs.add(str(rel))
        elif (integration_parts[:3] in (("usr", "share", "applications"), ("usr", "share", "icons"),
                            ("usr", "share", "pixmaps")) and member.isfile()
              and path.suffix.lower() in (".desktop", ".svg", ".png", ".xpm", ".ico")):
            rel = PurePosixPath("debian-integration", *integration_parts[2:])
            if integration_parts[2] == "applications" and path.suffix.lower() == ".desktop":
                if member.size > 262144 or rel in launchers:
                    raise ValueError(f"Unsupported desktop entry: {path}")
                launchers[rel] = (source.extractfile(member).read(), parts[:2] == ("usr", "local"))
                continue
        elif (len(integration_parts) == 5 and integration_parts[:4] == ("usr", "share", "mime", "packages")
              and path.suffix == ".xml" and member.isfile()):
            # Shared MIME database input is desktop integration, not app data.
            continue
        elif len(integration_parts) == 3 and integration_parts[:2] == ("usr", "bin") and member.issym():
            target = posixpath.normpath(posixpath.join("/" + str(path.parent), member.linkname))
            if path.name in aliases:
                raise ValueError(f"Duplicate command alias: {path}")
            aliases[path.name] = aliases["/" + str(path)] = target
            continue
        elif (member.isdir() or parts[:3] in (("usr", "share", "doc"), ("usr", "share", "man"),
                                             ("usr", "share", "lintian"), ("usr", "share", "metainfo"),
                                             ("usr", "share", "appdata"), ("usr", "share", "swcatalog"))):
            continue
        elif integration_parts[:2] == ("usr", "bin"):
            prefix = "/usr/local" if parts[:2] == ("usr", "local") else "/usr"
            raise ValueError(f"Package installs a program into the shared {prefix} prefix (/{path}). "
                             "Import requires a private application directory under opt/<app>/ or usr/lib/<app>/.")
        else:
            raise ValueError(f"Package requires an unsupported system path: {path}")

        if not (member.isdir() or member.isfile() or member.issym()):
            raise ValueError(f"Unsupported Debian entry type: {path}")
        if member.issym():
            target = PurePosixPath(member.linkname)
            # Leading parent steps are safe up to the application root. Later
            # ones could traverse another symlink before changing directory.
            parents = target.parts.count("..")
            if (not member.linkname or target.is_absolute() or parents >= len(rel.parts)
                    or ".." in target.parts[parents:] or any(ord(c) < 32 for c in member.linkname)):
                raise ValueError(f"Unsupported application symlink: {path}")
        if rel in kinds:
            raise ValueError(f"Duplicate application path: {rel}")
        kinds[rel] = member.isdir()
        if output:
            # Build fresh headers: never forward owners, special modes or PAX overrides.
            clean = tarfile.TarInfo(str(rel))
            clean.type = (tarfile.DIRTYPE if member.isdir() else
                          tarfile.SYMTYPE if member.issym() else tarfile.REGTYPE)
            clean.mode = 0o755 if member.isdir() or member.mode & 0o111 else 0o644
            clean.size = member.size if member.isfile() else 0
            clean.linkname = member.linkname if member.issym() else ""
            output.addfile(clean, source.extractfile(member) if member.isfile() else None)
        else:
            entries.append(dict(path=str(rel), size=member.size, is_dir=member.isdir(),
                                is_executable=member.isfile() and bool(member.mode & 0o111),
                                is_symlink=member.issym(), link_target=member.linkname or None))
    if not root or not programs:
        raise ValueError("Expected a standalone executable under opt/<app>/ or usr/lib/<app>/.")
    if profile and profile not in (f"/etc/apparmor.d/{root.name}", f"/{root}/resources/apparmor-profile"):
        raise ValueError(f"Unrelated AppArmor profile: {profile}")
    private_lib = root.parts[:2] == ("usr", "lib")
    if private_lib and not launchers:
        raise ValueError("Expected a desktop launcher for the application under usr/lib/.")
    for rel, (content, local_launcher) in launchers.items():
        if private_lib or local_launcher:
            content = relocate_launcher(content, root, aliases, programs)
        kinds[rel] = False
        if output:
            clean = tarfile.TarInfo(str(rel))
            clean.size = len(content)
            clean.mode = 0o644
            output.addfile(clean, io.BytesIO(content))
        else:
            entries.append(dict(path=str(rel), size=len(content)))
    for path in kinds:
        if any(kinds.get(parent) is False for parent in path.parents):
            raise ValueError(f"Non-directory parent of application path: {path}")
    if not output:
        for entry in entries:
            entry["path"] = root.name + "/" + entry["path"]
        print(json.dumps(dict(entries=entries, profile=profile)))


try:
    with open(sys.argv[1], "rb") as package, data_member(package) as source:
        with (tarfile.open(sys.argv[2], "w") if len(sys.argv) > 2
              else contextlib.nullcontext()) as output:
            project(source, output, sys.argv[3] if len(sys.argv) > 3 else None)
except (OSError, ValueError, tarfile.TarError, EOFError) as error:
    sys.exit(f"Cannot import Debian package: {error}")
