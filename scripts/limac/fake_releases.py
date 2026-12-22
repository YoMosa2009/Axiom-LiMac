"""A local stand-in for GitHub releases, to test updates:  fake_releases.py PORT FOLDER
Serves the packages in FOLDER with their checksums. A file "FOLDER/faults" can hold: "nodelta", "bad-delta" and
"bad-full" (one byte changed on the way), "cut" (the connection ends halfway through every file)."""
import hashlib, json, re, sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

PORT, FOLDER = int(sys.argv[1]), Path(sys.argv[2])
hashes = {}


def digest(path):
    key = (path, path.stat().st_mtime_ns)
    if key not in hashes:
        hashes[key] = hashlib.sha256(path.read_bytes()).hexdigest()
    return hashes[key]


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_GET(self):
        faults = (FOLDER / "faults").read_text().split() if (FOLDER / "faults").exists() else []
        if self.path == "/releases":
            releases = {}
            for path in FOLDER.glob("Axiom-v*"):
                if path.suffix == ".axdelta" and "nodelta" in faults:
                    continue
                version = re.match(r"Axiom-v([\d.]+)-", path.name).group(1)
                releases.setdefault(version, []).append({"name": path.name, "size": path.stat().st_size, "digest": "sha256:" + digest(path),
                                                         "browser_download_url": f"http://127.0.0.1:{PORT}/{path.name}"})
            body = json.dumps([{"tag_name": "v" + version, "prerelease": True, "draft": False, "html_url": "https://example.com", "assets": assets,
                                "body": f"- First change in {version}\n- Second change"} for version, assets in releases.items()]).encode()
        else:
            body = bytearray((FOLDER / Path(self.path).name).read_bytes())
            if ("bad-delta" in faults and self.path.endswith(".axdelta")) or ("bad-full" in faults and self.path.endswith(".tar.gz")):
                body[len(body) // 2] ^= 1
        print("GET", self.path, len(body), *faults, flush=True)
        self.send_response(200)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body[:len(body) // 2] if "cut" in faults and self.path != "/releases" else body)


for package in FOLDER.glob("Axiom-v*"):
    digest(package)  # Before the first request, which the app gives only a few seconds.
server = ThreadingHTTPServer(("127.0.0.1", PORT), Handler)
print("ready", flush=True)
server.serve_forever()
