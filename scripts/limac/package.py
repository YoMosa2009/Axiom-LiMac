"""Builds the Linux and Mac packages, and the small update packages, into .out/ (git-ignored). From Git Bash, after env.sh:
    python scripts/limac/package.py [--version 1.18.0.2] [--from 1.18.0.1] [--test] [linux-x64 linux-musl-x64 osx-arm64 osx-x64]
--from needs the payload of that version, which its own run left in .out/payload. --test makes a copy that looks for its
updates among the development repo's builds. --gateway-file names a text file, outside git, that holds the public address
of the Axiom Cloud server and nothing else; without it the package has no Axiom Cloud sign-in. --connectors-file names a
JSON file, outside git, with the name that GitHub knows Axiom by, as in the Windows release. Google and Todoist are not
built in: they would need a secret in every copy. The Mac app is a plain folder in Apple's bundle layout and is signed here
too, so no Mac is needed to make it."""
import argparse, hashlib, io, json, os, re, shutil, struct, subprocess, tarfile, urllib.request, zipfile
from contextlib import contextmanager
from pathlib import Path
import macsign, musl_libs

ROOT = Path(__file__).resolve().parents[2]
OUT = ROOT / ".out"
PROJECT = ROOT / "Axiom.Desktop" / "Axiom.Desktop.csproj"
MANIFEST = "AXIOM_UPDATE_MANIFEST.txt"
parser = argparse.ArgumentParser()
parser.add_argument("--version", default=re.search(r"<Version>(.+?)</Version>", PROJECT.read_text(encoding="utf-8")).group(1))
parser.add_argument("--from", dest="base")
parser.add_argument("--test", action="store_true")
parser.add_argument("--dev-script", action="store_true", help="for test runs only: the copy obeys AXIOM_DEV_SCRIPT")
parser.add_argument("--gateway-file", type=Path)
parser.add_argument("--connectors-file", type=Path)
parser.add_argument("runtimes", nargs="*")
OPTIONS = parser.parse_args()
VERSION = OPTIONS.version
CPU = {"osx-arm64": 0x0100000C, "osx-x64": 0x01000007}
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
  <key>NSMicrophoneUsageDescription</key><string>Voice typing turns what you say into text in the prompt box. The audio stays on this Mac.</string>
  <key>NSLocalNetworkUsageDescription</key><string>Axiom connects to your own AI server if it runs on another computer in your network.</string>
</dict></plist>
"""


# The same files, place and checksums as Malx_AI.csproj (IncludeSpeechModel).
MODELS = ROOT / "Malx_AI" / "obj" / "speech-model"
MODEL_URL = "https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/"
SPEECH_MODELS = {"ggml-base-q5_1.bin": "422F1AE452ADE6F30A004D7E5C6A43195E4433BC370BF23FAC9CC591F01A8898",
                 "ggml-small-q5_1.bin": "AE85E4A935D7A567BD102FE55AFC16BB595BDB618E11B2FC7591BC08120411BB"}


def speech_models():
    MODELS.mkdir(parents=True, exist_ok=True)
    for name, sha256 in SPEECH_MODELS.items():
        path = MODELS / name
        if not path.is_file():
            print("fetching", name, flush=True)
            urllib.request.urlretrieve(MODEL_URL + name, path)
        with path.open("rb") as file:
            if hashlib.file_digest(file, "sha256").hexdigest().upper() != sha256:
                path.unlink()
                raise SystemExit(f"{name} did not match its SHA-256 and was deleted; run again")


# .NET 10.0.12 does not start where only OpenSSL 4 is installed, such as Fedora 45; this version does.
OLDEST_DOTNET = "10.0.16"


def dotnet_version():
    """The .NET that goes into the package: what this computer's SDK brings, or newer."""
    known = subprocess.run(["dotnet", "msbuild", str(PROJECT), "-getProperty:BundledNETCoreAppPackageVersion"], capture_output=True, text=True, check=True).stdout.strip()
    return max(known, OLDEST_DOTNET, key=lambda version: [int(part) for part in version.split(".")])


def publish(runtime):
    if "musl" not in runtime:
        speech_models()
    # Not downloadable by the build, as on Windows. Without it retrieval ranks by keywords only.
    if not list((ROOT / "Malx_AI" / "EmbeddingModels").glob("*.gguf")):
        print("WARNING: no embedding model in Malx_AI/EmbeddingModels, so this package gets none", flush=True)
    folder = ROOT / ".cache" / "publish" / runtime
    shutil.rmtree(folder, ignore_errors=True)
    subprocess.run(["dotnet", "publish", str(PROJECT), "-c", "Release", "-r", runtime, "--self-contained", "-p:DebugType=none", f"-p:Version={VERSION}", f"-p:RuntimeFrameworkVersion={dotnet_version()}",
                    f"-p:TestBuild={str(OPTIONS.test).lower()}", f"-p:DevScript={str(OPTIONS.dev_script).lower()}",
                    "-o", str(folder), "-v", "q", "-clp:NoSummary;ErrorsOnly"], check=True)
    for litter in folder.rglob(".DS_Store"):  # came with three.js
        litter.unlink()
    if "musl" in runtime:
        assert musl_libs.fix(folder), "the llama.cpp libraries are missing"
    return folder


@contextmanager
def built_in(name, space, kind, values):
    """Values reach the app through the same git-ignored file as on Windows, which is there only while the build runs."""
    path = ROOT / "Malx_AI" / name
    if path.exists():
        raise SystemExit(f"{path.name} is left over; look at it and remove it first")
    if not values:
        yield
        return
    if subprocess.run(["git", "check-ignore", "-q", str(path)], cwd=ROOT).returncode != 0:
        raise SystemExit(f"git does not ignore {path.name}, so what it holds could be published")
    try:
        path.write_text(f"namespace {space}\n{{\n    internal static partial class {kind}\n    {{\n"
                        + "".join(f'        static partial void TryGet{key}(ref string value) => value = "{value}";\n' for key, value in values.items())
                        + "    }\n}\n", encoding="utf-8")
        yield
    finally:
        path.unlink(missing_ok=True)


def gateway_address(path):
    if path is None:
        return None
    address = path.read_text(encoding="utf-8-sig").strip()
    # The same rule as AxiomAccountClient.ParseEndpoint: https, no name, password or key in it, and it ends in /v1.
    if not re.fullmatch(r"https://[a-z0-9-]+(\.[a-z0-9-]+)+(:\d+)?/v1/?", address):
        raise SystemExit("the gateway file must hold one https address that ends in /v1, and nothing else")
    return address


# Only GitHub's app ID, and never its secret: the sign-in by device code does not need one (see Generate-McpOAuthBuiltIns.ps1).
CONNECTORS = ("GitHubClientId",)
NOT_BUILT_IN = ("GoogleClientId", "GoogleClientSecret", "GitHubClientSecret", "TodoistClientId", "TodoistClientSecret")


def connector_values(path):
    if path is None:
        return {}
    values = json.loads(path.read_text(encoding="utf-8-sig"))
    # Names only in the messages, never a value.
    if not isinstance(values, dict) or not values or set(values) - set(CONNECTORS):
        raise SystemExit("the connectors file must hold only: " + ", ".join(CONNECTORS))
    for key, value in values.items():
        if not isinstance(value, str) or not re.fullmatch(r"[A-Za-z0-9._-]{10,200}", value):
            raise SystemExit(f"{key} in the connectors file does not look right")
    return values


def check_built_in(payload, address, connectors):
    core = next(payload.rglob("Axiom.Core.dll")).read_bytes()
    if address and address.encode("utf-16-le") not in core:
        raise SystemExit("the package does not hold the gateway address")
    for key, value in connectors.items():
        if value.encode("utf-16-le") not in core:
            raise SystemExit(f"the package does not hold {key}")
    # The compiler drops the method that would give a value when the build brings none, so its name shows that there is one.
    held = [key for key in (*NOT_BUILT_IN, *(key for key in CONNECTORS if key not in connectors)) if b"TryGet" + key.encode() in core]
    if held or re.search(rb"(?s)G\0O\0C\0S\0P\0X\0-\0|\d\0-\0(?:[a-z0-9]\0){20,}\.\0a\0p\0p\0s\0\.\0g\0o\0o\0g\0l\0e\0u\0s\0e\0r", core):
        raise SystemExit("the package holds a sign-in value that must not be in it: " + (", ".join(held) or "one of Google's"))
    print("  Axiom Cloud:", "address built in" if address else "not in this package", flush=True)
    print("  Sign-in built in for:", ", ".join(key[:-8] for key in connectors if key.endswith("ClientId")) or "no connector", flush=True)


def check_dotnet(payload):
    included = json.loads(next(payload.rglob("Axiom.runtimeconfig.json")).read_text(encoding="utf-8"))["runtimeOptions"]["includedFrameworks"]
    version = next(item["version"] for item in included if item["name"] == "Microsoft.NETCore.App")
    if [int(part) for part in version.split(".")] < [int(part) for part in OLDEST_DOTNET.split(".")]:
        raise SystemExit(f"the package holds .NET {version}, older than {OLDEST_DOTNET}")
    print("  .NET", version, flush=True)


def check_clean(payload):
    """Every copy starts as an empty app: no data, no logs, no switches for tests and no address of a test server."""
    names = [name for name in files_of(payload) if re.search(r"(?i)\.(pdb|db|db-wal|db-shm|sqlite3?|log|bak|tmp|kvstate)$|(^|/)(chat_\d+|chats_index|branches_\d+|keys|workplace_[a-z_]+|agent_settings)\.json$", name)]
    # .NET keeps the texts of a program as UTF-16 and the names of its types as plain letters.
    marks = {"a switch for tests": ["AXIOM_DEV_", "AXIOM_UPDATE_FEED", "AXIOM_FINAL_FEED", "AXIOM_FEEDBACK_ENDPOINT"], "the address of a test server": ["127.0.0.1:18080", "localhost:18080"]}
    for file in (path for path in payload.rglob("Axiom*.dll")):
        data = file.read_bytes()
        names += [f"{file.name} holds {what}" for what, texts in marks.items() if any(text.encode("utf-16-le") in data for text in texts)]
        if b"DevScript" in data:
            names.append(f"{file.name} obeys test scripts")
    if names and not OPTIONS.dev_script:
        raise SystemExit("this package is not a clean app: " + "; ".join(names))
    print("  Clean app:", "no data, logs, test switches or test addresses" if not names else "NO, made for test runs", flush=True)


def picture(size):
    from PIL import Image
    return Image.open(ROOT / "Malx_AI" / "Assets" / "AxiomAppIcon.png").convert("RGBA").resize((size, size), Image.LANCZOS)


def icon():
    parts = b""
    for kind, size in ((b"icp5", 32), (b"ic07", 128), (b"ic08", 256), (b"ic09", 512), (b"ic10", 1024)):
        data = io.BytesIO()
        picture(size).save(data, "PNG")
        parts += kind + struct.pack(">I", len(data.getvalue()) + 8) + data.getvalue()
    return b"icns" + struct.pack(">I", len(parts) + 8) + parts


def slices(data, wanted):
    """The part of a Mach-O file for one processor, whether or not it also holds others."""
    if data[:4] == b"\xcf\xfa\xed\xfe":
        return data if struct.unpack_from("<I", data, 4)[0] == wanted else None
    for i in range(struct.unpack_from(">I", data, 4)[0]):
        cpu, _, offset, size, _ = struct.unpack_from(">5I", data, 8 + i * 20)
        if cpu == wanted:
            return data[offset:offset + size]
    return None


def check_signature(path, runtime):
    """Apple Silicon starts only signed code; an Intel Mac also checks a signature that is there. Recomputes every page hash of the embedded signature."""
    code = slices(path.read_bytes(), CPU[runtime])
    if code is None:
        return "NO CODE for " + runtime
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


def is_program(name):
    """The same rule as PortUpdater.IsProgram, which sets the permissions after an update."""
    return Path(name).name in ("Axiom", "createdump") or name.endswith((".so", ".dylib", ".sh"))


def files_of(folder):
    names = sorted(path.relative_to(folder).as_posix() for path in folder.rglob("*") if path.is_file())
    assert len({name.lower() for name in names}) == len(names), "two files differ only in upper and lower case"
    return names


def write_manifest(folder, manifest, runtime, extra=()):
    """The complete list of files, itself included. Updates accept nothing else and replace nothing else."""
    names = sorted({*files_of(folder), manifest, *extra})
    (folder / manifest).write_text(f"# version {VERSION}\n# runtime {runtime}\n" + "\n".join(names) + "\n", encoding="utf-8", newline="\n")


def archive(path, folder):
    """A .tar.gz, because it keeps the run permission that a folder on Windows cannot hold."""
    def permissions(item):
        item.uid = item.gid = 0
        item.uname = item.gname = ""
        item.mode = 0o755 if item.isdir() or is_program(item.name) else 0o644
        return item
    with tarfile.open(path, "w:gz", compresslevel=6) as tar:
        tar.add(folder, arcname=folder.name, filter=permissions)
    return path


def move_program_path(host):
    """Points the start program at ../Resources/app/Axiom.dll. Beside the main program a signed bundle may hold only
    other signed programs, and .NET's libraries are not that, so they live in Resources."""
    data = host.read_bytes()
    place = data.index(b"Axiom.dll" + bytes(64))
    assert data.count(b"Axiom.dll" + bytes(64)) == 1
    path = b"../Resources/app/Axiom.dll"
    host.write_bytes(data[:place] + path + data[place + len(path):])


def payload_folder(version, runtime):
    return OUT / "payload" / version / runtime / ("Axiom.app" if runtime.startswith("osx") else "Axiom")


def add_licenses(folder):
    """Axiom's own licence and the notices that the shipped libraries ask for, copied from their packages."""
    folder.mkdir()
    shutil.copy(ROOT / "LICENSE", folder / "Axiom.txt")
    shutil.copy(ROOT / "THIRD-PARTY-NOTICES.md", folder)
    packages = Path(os.environ["NUGET_PACKAGES"])
    used = json.loads(next(folder.parent.rglob("Axiom.deps.json")).read_text(encoding="utf-8"))["libraries"]
    for name in used:
        package = packages / name.lower()
        for notice in ("LICENSE.txt", "THIRD-PARTY-NOTICES.txt"):
            if (package / notice).is_file():
                shutil.copy(package / notice, folder / f"{name.split('/')[0]}-{notice}")


def build_payload(runtime):
    files, payload = publish(runtime), payload_folder(VERSION, runtime)
    shutil.rmtree(payload.parent, ignore_errors=True)
    if runtime.startswith("osx"):
        contents = payload / "Contents"
        (contents / "MacOS").mkdir(parents=True)
        shutil.copytree(files, contents / "Resources" / "app")
        shutil.move(contents / "Resources" / "app" / "Axiom", contents / "MacOS" / "Axiom")
        move_program_path(contents / "MacOS" / "Axiom")
        (contents / "Info.plist").write_text(PLIST, encoding="utf-8", newline="\n")
        (contents / "PkgInfo").write_text("APPL????")
        (contents / "Resources" / "Axiom.icns").write_bytes(icon())
        add_licenses(contents / "Resources" / "licenses")
        # The signature comes last and seals the list, so the list has to name it in advance.
        write_manifest(payload, "Contents/Resources/" + MANIFEST, runtime, ["Contents/_CodeSignature/CodeResources"])
        macsign.sign(payload)
    else:
        shutil.copytree(files, payload)
        picture(512).save(payload / "Axiom.png")
        add_licenses(payload / "licenses")
        for script in ("install.sh", "allow-commands.sh"):
            (payload / script).write_bytes((ROOT / "scripts" / "limac" / script).read_bytes().replace(b"\r", b""))
        write_manifest(payload, MANIFEST, runtime)
    return payload


def delta(base, runtime):
    """Only what changed since the base version, and the SHA-256 of every file: the format of New-DeltaPackage.ps1."""
    old, new = payload_folder(base, runtime), payload_folder(VERSION, runtime)
    digest = lambda path: hashlib.sha256(path.read_bytes()).hexdigest().upper()
    hashes = {name: digest(new / name) for name in files_of(new)}
    changed = [name for name in hashes if not (old / name).is_file() or digest(old / name) != hashes[name]]
    path = OUT / f"Axiom-v{VERSION}-{runtime}-delta-from-v{base}.axdelta"
    with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as package:
        package.writestr("AXIOM_DELTA.json", json.dumps({"base": base, "target": VERSION, "files": hashes}, indent=1))
        for name in changed:
            package.write(new / name, name)
    return path, f"  {len(changed)} of {len(hashes)} files changed: " + ", ".join(changed[:12])


def describe(path):
    return f"{path.relative_to(ROOT).as_posix()}  {path.stat().st_size / 1e6:.1f} MB  sha256 {hashlib.sha256(path.read_bytes()).hexdigest()}"


def build(runtime, base, address, connectors):
    payload = build_payload(runtime)
    check_dotnet(payload)
    check_built_in(payload, address, connectors)
    check_clean(payload)
    lines = [describe(archive(OUT / f"Axiom-v{VERSION}-{runtime}.tar.gz", payload))]
    if base:
        path, changes = delta(base, runtime)
        lines += [describe(path), changes]
    if runtime.startswith("osx"):
        for path in sorted(payload.rglob("*")):
            if path.is_file():
                with path.open("rb") as file:
                    if file.read(4) in MACHO:
                        lines.append(f"  {path.name}: {check_signature(path, runtime)}")
    return "\n".join(lines)


if __name__ == "__main__":
    OUT.mkdir(exist_ok=True)
    address, connectors = gateway_address(OPTIONS.gateway_file), connector_values(OPTIONS.connectors_file)
    with (built_in("AxiomAccountBuiltIns.Generated.cs", "Malx_AI", "AxiomAccountBuiltIns", {"ManagedGatewayUrl": address} if address else {}),
          built_in("Mcp/McpOAuthBuiltIns.Generated.cs", "Malx_AI.Mcp", "McpOAuthBuiltIns", connectors)):
        for name in OPTIONS.runtimes or ["linux-x64", "osx-arm64"]:
            print(build(name, OPTIONS.base, address, connectors), flush=True)
