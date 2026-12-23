"""Makes the setup file for Linux out of a finished package:  python scripts/limac/setup_file.py .out/Axiom-v1.18.0.8-linux-x64.tar.gz
The result, Axiom-Setup-v1.18.0.8-linux-x64.run beside it, is a shell script followed by that package, unchanged."""
import hashlib, re, sys, tarfile
from pathlib import Path

for package in map(Path, sys.argv[1:]):
    version, runtime = re.fullmatch(r"Axiom-v([\d.]+)-(linux-[a-z0-9-]+)\.tar\.gz", package.name).groups()
    data = package.read_bytes()
    with tarfile.open(package) as archive:
        unpacked = sum(member.size for member in archive)
    path = package.with_name(f"Axiom-Setup-v{version}-{runtime}.run")
    head = Path(__file__).with_name("setup_head.sh").read_text(encoding="utf-8")
    for name, value in {"VERSION": version, "RUNTIME": runtime, "FILE": path.name, "SIZE": len(data), "HASH": hashlib.sha256(data).hexdigest(),
                        "NEEDED": (len(data) + 2 * unpacked) // 1024}.items():
        head = head.replace(f"@{name}@", str(value))
    assert "@" not in head, "a place in setup_head.sh was not filled in"
    path.write_bytes(head.encode() + data)
    print(f"{path.name}  {path.stat().st_size / 1e6:.1f} MB  sha256 {hashlib.sha256(path.read_bytes()).hexdigest()}")
