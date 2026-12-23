"""Looks for secrets and private details in everything a push would publish: every version of every file, commit
messages, authors, branch and tag names.   python scripts/limac/scan.py REV... [--not REV...] [--files PATH...]
Prints the kind and the place, never the value. Words that belong only to this PC (machine names, addresses) are read
from .cache/private-words.txt, one per line, which is never committed. Author addresses that Axiom's public history
already shows are fine. --allow FILE (JSON, outside git) names values that a package may hold, in Axiom.Core.dll only; in
everything else, git above all, they are findings, whatever they look like. Files that must stay on this PC count as a finding too. Ends with 1 when something was found."""
import argparse, json, math, re, subprocess, sys
from collections import defaultdict
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

sys.stdout.reconfigure(encoding="utf-8")
parser = argparse.ArgumentParser()
parser.add_argument("revisions", nargs="*")
parser.add_argument("--not", dest="known", nargs="*", default=[], help="already public: skipped")
parser.add_argument("--files", nargs="*", default=[], help="also these files and folders, such as a build")
parser.add_argument("--allow", type=Path)
options = parser.parse_args()
allowed = set(json.loads(options.allow.read_text(encoding="utf-8-sig")).values()) if options.allow else set()

KINDS = {
    "private key": r"-----BEGIN [A-Z ]*PRIVATE KEY-----",
    "OpenRouter, OpenAI or Anthropic key": r"\bsk-(?:or-v1-|ant-|proj-)?[A-Za-z0-9_-]{24,}",
    "GitHub token": r"\bgh[pousr]_[A-Za-z0-9]{30,}|\bgithub_pat_[A-Za-z0-9_]{30,}",
    "Google key or secret": r"\bAIza[0-9A-Za-z_-]{35}|\bGOCSPX-[0-9A-Za-z_-]{20,}|\bya29\.[0-9A-Za-z_-]{20,}",
    "Google client ID": r"\b\d{9,}-[a-z0-9]{20,}\.apps\.googleusercontent\.com",
    "AWS key": r"\bA(?:KIA|SIA)[0-9A-Z]{16}\b",
    "Azure key": r"(?i)(?:AccountKey|SharedAccessKey|sig)=[A-Za-z0-9+/%]{40,}",
    "Slack, Stripe or Cloudflare token": r"\bxox[abprs]-[0-9A-Za-z-]{10,}|\b[rs]k_(?:live|test)_[0-9A-Za-z]{16,}|\bwhsec_[0-9A-Za-z]{20,}|\bcfut_[0-9A-Za-z]{20,}",
    "Tailscale key or address": r"\btskey-[a-z]+-[0-9A-Za-z-]{10,}|\b[a-z0-9-]+\.[a-z0-9-]+\.ts\.net\b|\b100\.(?:6[4-9]|[7-9]\d|1[01]\d|12[0-7])\.\d{1,3}\.\d{1,3}\b",
    "signed token": r"\beyJ[A-Za-z0-9_-]{15,}\.eyJ[A-Za-z0-9_-]{15,}\.[A-Za-z0-9_-]{15,}",
    "password in an address": r"\b(?:https?|ftp|ssh|git|smtps?|imaps?|postgres(?:ql)?|mysql|mongodb|redis)://[^\s/:@\"'{}$<]{2,64}:[^\s/@\"'{}$<]{4,128}@",
    "SSH public key": r"\bssh-(?:ed25519|rsa) AAAA[0-9A-Za-z+/]{40,}",
    "email address": r"(?<![A-Za-z0-9._%+-])[A-Za-z0-9._%+-]{1,64}@(?!example\.|users\.noreply\.)[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.(?:com|org|net|io|work|edu|dev|me|co|us|uk|ca|de)\b",
    "folder of a person": r"(?i)\b[a-z]:[\\/]+users[\\/]+(?!public\b|default\b|you\b|name\b|username\b|\W)[\w.-]+|/(?:home|Users)/(?!runner\b|you\b|user\b|me\b|name\b|username\b|someone\b|Shared\b)[a-z][\w.-]+",
    "file that must stay on this PC": r"\x00\x00stays here",
    "private network address": r"\b(?:192\.168|10\.\d{1,3})\.\d{1,3}\.\d{1,3}\b",
}
READABLE, READABLE_16 = re.compile(rb"[\x20-\x7e]{5,}"), re.compile(rb"(?:[\x20-\x7e]\0){5,}")
SECRET = re.compile(r"""(?i)(?:secret|token|passw(?:or)?d|api[_-]?key|credential)\w*["']?\s*[:=]\s*["']([A-Za-z0-9+/=_.~-]{20,})["']""")
kinds = {kind: re.compile(pattern) for kind, pattern in KINDS.items()}
words = Path(__file__).resolve().parents[2] / ".cache" / "private-words.txt"
listed = [word.strip() for word in words.read_text(encoding="utf-8").splitlines() if word.strip()] if words.exists() else []
if listed:
    kinds["word from the private list"] = re.compile("(?i)" + "|".join(map(re.escape, listed)))


if allowed:
    kinds["value for packages only"] = re.compile("|".join(map(re.escape, sorted(allowed))))


def random_looking(text):
    return -sum(text.count(c) / len(text) * math.log2(text.count(c) / len(text)) for c in set(text)) > 3.8 and re.search(r"\d", text)


def look(item):
    data, place = item
    if data is None:  # A file on disk: read here, so that the whole build never waits in memory.
        data = Path(place).read_bytes()
    results = []
    texts = [data.decode("utf-8", "replace")]
    if data[:2] in (b"\xff\xfe", b"\xfe\xff"):
        texts = [data.decode("utf-16", "replace")]
    elif b"\0" in data[:8000]:
        # Only the readable parts of a program, which keeps its texts as plain letters or as UTF-16.
        texts = [b"\n".join(READABLE.findall(data)).decode("ascii"), b"\n".join(READABLE_16.findall(data)).replace(b"\0", b"").decode("ascii")]
    for text in texts:
        hits = [(kind, match) for kind, pattern in kinds.items() for match in pattern.finditer(text)]
        hits += [("random-looking secret", match) for match in SECRET.finditer(text) if random_looking(match.group(1))]
        for kind, match in hits:
            line = text.count("\n", 0, match.start()) + 1
            value = match.group(1) if match.re is SECRET else match.group(0)
            results.append((kind, value, f"{place}:{line}"))
    return results


def git(*command, data=None):
    return subprocess.run(["git", *command], input=data, capture_output=True, check=True).stdout


def everything():
    if options.revisions:
        span = [*options.revisions, *(["--not", *options.known] if options.known else [])]
        names = {}
        for line in git("rev-list", "--objects", *span).decode("utf-8", "replace").splitlines():
            number, _, path = line.partition(" ")
            names.setdefault(number, path)
        out, at = git("cat-file", "--batch", data="\n".join(names).encode() + b"\n"), 0
        while at < len(out):
            end = out.index(b"\n", at)
            number, kind, size = out[at:end].decode().split()
            body = out[end + 1:end + 1 + int(size)]
            at = end + int(size) + 2
            if names[number] in ("PROGRESS.md", "PORTING.md", "CLAUDE.md", "ROADMAP.md"):
                yield b"\0\0stays here", names[number]
            if kind == "blob":
                yield body, f"{names[number]} ({number[:8]})"
            elif kind in ("commit", "tag"):
                yield body, f"{kind} {number[:10]}"
        yield git("for-each-ref", "--format=%(refname) %(contents)", "refs/tags", "refs/heads"), "names of branches and tags"
    for path in options.files:
        for file in [Path(path)] if Path(path).is_file() else sorted(p for p in Path(path).rglob("*") if p.is_file()):
            yield None, str(file)


if __name__ == "__main__":
    found, checked = defaultdict(set), 0
    public = set(git("log", "--format=%ae%n%ce", "upstream/main").decode("utf-8", "replace").split()) | {"noreply@anthropic.com"}
    for shown in ("README.md", "Malx_AI/FeedbackDelivery.cs"):  # Where Axiom's public code names its own addresses.
        public |= set(re.findall(r"[\w.+-]+@[\w.-]+\w", git("show", "upstream/main:" + shown).decode("utf-8")))
    with ProcessPoolExecutor(4) as pool:
        for results in pool.map(look, everything(), chunksize=4):
            checked += 1
            for kind, value, place in results:
                if value in public or value in allowed and re.search(r"[\\/]Axiom\.Core\.dll:\d+$", place):
                    continue
                found[kind, value].add(place)
    for (kind, value), places in sorted(found.items(), key=lambda item: (item[0][0], sorted(item[1])[0])):
        shown = sorted(places)
        print(f"{kind}, {len(value)} characters, starts with {value[:3]!r}: {'; '.join(shown[:4])}{f' and {len(shown) - 4} more' if len(shown) > 4 else ''}")
    print(f"{checked} files, commits and names checked, {len(found)} different findings; looked for {len(listed)} words of the private list" + ("" if listed else ": NO LIST at " + str(words)))
    sys.exit(1 if found or not listed else 0)
