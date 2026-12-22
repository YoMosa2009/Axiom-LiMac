"""Signs an Axiom.app bundle on any system: what "codesign -s - Axiom.app" does on a Mac. Apple Silicon starts only signed
programs, and the seal over all files lets macOS and Axiom's updater notice a damaged bundle. The main program must be the
only file in Contents/MacOS; everything else is a resource."""
import hashlib, plistlib, struct
from pathlib import Path

PAGE = 4096
OMIT = lambda weight: {"omit": True, "weight": float(weight)}
RULES = {
    "^Resources/": True,
    "^Resources/.*\\.lproj/": {"optional": True, "weight": 1000.0},
    "^Resources/.*\\.lproj/locversion.plist$": OMIT(1100),
    "^Resources/Base\\.lproj/": {"weight": 1010.0},
    "^version.plist$": True,
}
RULES2 = {
    ".*\\.dSYM($|/)": {"weight": 11.0},
    "^(.*/)?\\.DS_Store$": OMIT(2000),
    "^(Frameworks|SharedFrameworks|PlugIns|Plug-ins|XPCServices|Helpers|MacOS|Library/(Automator|Spotlight|LoginItems))/": {"nested": True, "weight": 10.0},
    "^.*": True,
    "^Info\\.plist$": OMIT(20),
    "^PkgInfo$": OMIT(20),
    "^Resources/": {"weight": 20.0},
    "^Resources/.*\\.lproj/": {"optional": True, "weight": 1000.0},
    "^Resources/.*\\.lproj/locversion.plist$": OMIT(1100),
    "^Resources/Base\\.lproj/": {"weight": 1010.0},
    "^[^/]+$": {"nested": True, "weight": 10.0},
    "^embedded\\.provisionprofile$": {"weight": 20.0},
    "^version\\.plist$": {"weight": 20.0},
}
sha256 = lambda data: hashlib.sha256(data).digest()


def blob(magic, body):
    return struct.pack(">2I", magic, len(body) + 8) + body


def seal(contents):
    """Contents/_CodeSignature/CodeResources: the hash of every resource."""
    old, new = {}, {}
    for path in sorted((contents / "Resources").rglob("*")):
        if path.is_file() and path.name != ".DS_Store":  # RULES2 leaves these out, so naming one breaks the seal
            data, name = path.read_bytes(), path.relative_to(contents).as_posix()
            old[name], new[name] = hashlib.sha1(data).digest(), {"hash2": sha256(data)}
    file = contents / "_CodeSignature" / "CodeResources"
    file.parent.mkdir(exist_ok=True)
    file.write_bytes(plistlib.dumps({"files": old, "files2": new, "rules": RULES, "rules2": RULES2}))
    return file.read_bytes()


def commands(code):
    offset = 32
    for _ in range(struct.unpack_from("<I", code, 16)[0]):
        kind, size = struct.unpack_from("<2I", code, offset)
        yield kind, offset
        offset += size


def sign(bundle):
    contents = Path(bundle) / "Contents"
    info = (contents / "Info.plist").read_bytes()
    values = plistlib.loads(info)
    program = contents / "MacOS" / values["CFBundleExecutable"]
    assert [path.name for path in program.parent.iterdir()] == [program.name], "only the main program may be in Contents/MacOS"
    code = bytearray(program.read_bytes())
    assert code[:4] == b"\xcf\xfa\xed\xfe", "not a 64-bit Mac program for one processor"
    segments = {bytes(code[at + 8:at + 24]).rstrip(b"\0"): at for kind, at in commands(code) if kind == 0x19}
    [signature] = [at for kind, at in commands(code) if kind == 0x1D]
    limit = struct.unpack_from("<I", code, signature + 8)[0]
    text_start, text_size = struct.unpack_from("<2Q", code, segments[b"__TEXT"] + 40)

    identity = values["CFBundleIdentifier"].encode() + b"\0"
    requirements = blob(0xFADE0C01, struct.pack(">I", 0))
    special = [sha256(seal(contents)), sha256(requirements), sha256(info)]  # Slots -3, -2, -1.
    pages = -(-limit // PAGE)
    hashes = 88 + len(identity) + 32 * len(special)
    size = -(-(20 + 24 + hashes + 32 * pages + len(requirements) + 8) // 16) * 16 + 16

    # The sizes in the header belong to the hashed part, so they are set first.
    struct.pack_into("<I", code, signature + 12, size)
    link = segments[b"__LINKEDIT"]
    link_start = struct.unpack_from("<Q", code, link + 40)[0]
    struct.pack_into("<Q", code, link + 48, limit + size - link_start)
    struct.pack_into("<Q", code, link + 32, -(-(limit + size - link_start) // 0x4000) * 0x4000)
    del code[limit:]

    directory = blob(0xFADE0C02, struct.pack(">7I4B4I4Q", 0x20400, 2, hashes, 88, len(special), pages, limit, 32, 2, 0, 12, 0, 0, 0, 0, 0, text_start, text_size, 1)
        + identity + b"".join(special)
        + b"".join(sha256(code[at:at + PAGE]) for at in range(0, limit, PAGE)))
    parts, index, at = [(0, directory), (2, requirements), (0x10000, blob(0xFADE0B01, b""))], b"", 12 + 3 * 8
    for slot, part in parts:
        index += struct.pack(">2I", slot, at)
        at += len(part)
    whole = blob(0xFADE0CC0, struct.pack(">I", len(parts)) + index + b"".join(part for _, part in parts))
    assert len(whole) <= size
    program.write_bytes(code + whole + bytes(size - len(whole)))
