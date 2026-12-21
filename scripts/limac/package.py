"""Builds the Linux and Mac test packages into .out/ (git-ignored). Run from Git Bash after sourcing env.sh:
    python scripts/limac/package.py [linux-x64] [osx-arm64]
The Mac app is a plain folder in Apple's bundle layout, so it can be made on any system. Nothing here signs the
bundle as a whole: see check_signature for what the files inside carry."""
import hashlib, io, re, shutil, struct, subprocess, sys, tarfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
OUT = ROOT / ".out"
PROJECT = ROOT / "Axiom.Desktop" / "Axiom.Desktop.csproj"
VERSION = re.search(r"<Version>(.+?)</Version>", PROJECT.read_text(encoding="utf-8")).group(1)
MACHO = {b"\xcf\xfa\xed\xfe": "64-bit", b"\xca\xfe\xba\xbe": "universal"}

PLIST = f"""<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleName</key><string>Axiom</string>
  <key>CFBundleDisplayName</key><string>Axiom</string>
  <key>CFBundleIdentifier</key><string>work.axiominference.axiom</string>
  <key>CFBundleExecutable</key><string>Axiom</string>
  <key>CFBundleIconFile</key><string>Axiom</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>{VERSION}</string>
  <key>CFBundleVersion</key><string>{VERSION}</string>
  <key>LSMinimumSystemVersion</key><string>14.0</string>
  <key>LSApplicationCategoryType</key><string>public.app-category.productivity</string>
  <key>NSHighResolutionCapable</key><true/>
</dict></plist>
"""


def publish(runtime):
    folder = ROOT / ".cache" / "publish" / runtime
    shutil.rmtree(folder, ignore_errors=True)
    subprocess.run(["dotnet", "publish", str(PROJECT), "-c", "Release", "-r", runtime, "--self-contained", "-p:DebugType=none",
                    "-o", str(folder), "-v", "q", "-clp:NoSummary;ErrorsOnly"], check=True)
    return folder


def icon():
    from PIL import Image
    source = Image.open(ROOT / "Malx_AI" / "Assets" / "AxiomAppIcon.png").convert("RGBA")
    parts = b""
    for kind, size in ((b"icp5", 32), (b"ic07", 128), (b"ic08", 256), (b"ic09", 512), (b"ic10", 1024)):
        data = io.BytesIO()
        source.resize((size, size), Image.LANCZOS).save(data, "PNG")
        parts += kind + struct.pack(">I", len(data.getvalue()) + 8) + data.getvalue()
    return b"icns" + struct.pack(">I", len(parts) + 8) + parts


def slices(data):
    """The arm64 part of a Mach-O file, whether or not it also holds other processors."""
    if data[:4] == b"\xcf\xfa\xed\xfe":
        return data if struct.unpack_from("<I", data, 4)[0] == 0x0100000C else None
    for i in range(struct.unpack_from(">I", data, 4)[0]):
        cpu, _, offset, size, _ = struct.unpack_from(">5I", data, 8 + i * 20)
        if cpu == 0x0100000C:
            return data[offset:offset + size]
    return None


def check_signature(path):
    """Apple Silicon starts only signed code. Recomputes every page hash of the embedded signature."""
    code = slices(path.read_bytes())
    if code is None:
        return "no arm64 code"
    offset = 32
    for _ in range(struct.unpack_from("<I", code, 16)[0]):
        command, size = struct.unpack_from("<2I", code, offset)
        if command == 0x1D:
            start = struct.unpack_from("<I", code, offset + 8)[0]
            break
        offset += size
    else:
        return "UNSIGNED"
    checked = None
    for i in range(struct.unpack_from(">I", code, start + 8)[0]):
        slot, blob = struct.unpack_from(">2I", code, start + 12 + i * 8)
        directory = start + blob
        if slot != 0 and not 0x1000 <= slot < 0x1005:
            continue
        flags, hashes, _, _, count, limit = struct.unpack_from(">6I", code, directory + 12)
        width, kind, _, page = struct.unpack_from("4B", code, directory + 36)
        digest = {1: hashlib.sha1, 2: hashlib.sha256}.get(kind)
        if digest is None:
            continue
        for n in range(count):
            chunk = code[n << page:min((n + 1) << page, limit)]
            if digest(chunk).digest()[:width] != code[directory + hashes + n * width:directory + hashes + (n + 1) * width]:
                return f"BROKEN signature (page {n})"
        checked = "ad-hoc, hashes match" if flags & 2 else "developer-signed, hashes match"
    return checked or "UNSIGNED"


def archive(name, folder, top, executables):
    """A .tar.gz, because it keeps the run permission that a folder on Windows cannot hold."""
    def permissions(item):
        item.uid = item.gid = 0
        item.uname = item.gname = ""
        relative = item.name[len(top) + 1:]
        item.mode = 0o755 if item.isdir() or relative in executables or relative.endswith((".so", ".dylib")) else 0o644
        return item
    path = OUT / name
    with tarfile.open(path, "w:gz", compresslevel=6) as tar:
        tar.add(folder, arcname=top, filter=permissions)
    return path


def build(runtime):
    files = publish(runtime)
    lines = []
    if runtime.startswith("osx"):
        bundle = OUT / runtime / "Axiom.app"
        shutil.rmtree(bundle, ignore_errors=True)
        (bundle / "Contents" / "Resources").mkdir(parents=True)
        shutil.copytree(files, bundle / "Contents" / "MacOS")
        (bundle / "Contents" / "Info.plist").write_text(PLIST, encoding="utf-8", newline="\n")
        (bundle / "Contents" / "PkgInfo").write_text("APPL????")
        (bundle / "Contents" / "Resources" / "Axiom.icns").write_bytes(icon())
        for path in sorted((bundle / "Contents" / "MacOS").rglob("*")):
            if path.is_file():
                with path.open("rb") as file:
                    if file.read(4) in MACHO:
                        lines.append(f"  {path.name}: {check_signature(path)}")
        package = archive(f"Axiom-{VERSION}-{runtime}.tar.gz", bundle, "Axiom.app", {"Contents/MacOS/Axiom", "Contents/MacOS/createdump"})
    else:
        folder = OUT / runtime / "Axiom"
        shutil.rmtree(folder, ignore_errors=True)
        shutil.copytree(files, folder)
        shutil.copy(ROOT / "Malx_AI" / "Assets" / "AxiomAppIcon.png", folder / "Axiom.png")
        package = archive(f"Axiom-{VERSION}-{runtime}.tar.gz", folder, "Axiom", {"Axiom", "createdump"})
    return "\n".join([f"{package.relative_to(ROOT)}  {package.stat().st_size / 1e6:.0f} MB  sha256 {hashlib.sha256(package.read_bytes()).hexdigest()}"] + lines)


if __name__ == "__main__":
    OUT.mkdir(exist_ok=True)
    for name in sys.argv[1:] or ["linux-x64", "osx-arm64"]:
        print(build(name), flush=True)
