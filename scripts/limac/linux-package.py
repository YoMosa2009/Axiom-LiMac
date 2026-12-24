"""Uses a published Linux package as a person does, in a desktop that belongs to nobody (linux-session.sh, package-gnome):
    linux-package.py VERSION NEXT|- OUTDIR
Downloads the setup file, installs and starts it, chats through a server on this computer, takes the update to NEXT and
removes it again. The finished package obeys no test script, so its buttons are pressed through the accessibility tree."""
import hashlib, os, re, subprocess, sys, tarfile, time, urllib.request
from pathlib import Path
import gi
gi.require_version("Atspi", "2.0")
from gi.repository import Atspi
Atspi.set_timeout(20000, 20000)

VERSION, NEXT, OUT = sys.argv[1], sys.argv[2].strip("-"), Path(sys.argv[3])
PAGE = "https://github.com/YoMosa2009/Axiom-LiMac/releases"
HOME = Path.home()
APP, DATA = HOME / ".local/opt/Axiom", HOME / ".local/share/Axiom"
ENTRY = HOME / ".local/share/applications/work.axiominference.axiom.desktop"
WORK = HOME / "package-test"
KEY = "test-key-not-real-123"


def report(good, name, text):
    line = f"{'PASS' if good else 'FAIL'} package/{name}: {text}"
    print(line, flush=True)
    with open(OUT / "report.txt", "a") as file:
        file.write(line + "\n")
    return good


def fetch(version, name):
    """The file, and whether it is the one whose SHA-256 the page shows to visitors."""
    path = WORK / name
    if os.environ.get("AXIOM_ONLY_UI"):  # Trying this script itself, with a copy that is already in place.
        return path, True
    if not path.exists():
        urllib.request.urlretrieve(f"{PAGE}/download/v{version}/{name}", path)
    page = urllib.request.urlopen(f"{PAGE}/expanded_assets/v{version}").read().decode()
    return path, hashlib.sha256(path.read_bytes()).hexdigest() in page


def walk(node, depth=0):
    try:
        yield node
        children = [node.get_child_at_index(i) for i in range(min(node.get_child_count(), 300))]
    except Exception:
        return
    for child in children if depth < 40 else []:
        if child is not None:
            yield from walk(child, depth + 1)


def everything():
    desktop = Atspi.get_desktop(0)
    for i in range(desktop.get_child_count()):
        app = desktop.get_child_at_index(i)
        if app is not None and "axiom" in (app.get_name() or "").lower():
            yield from walk(app)


def tree(name):
    with open(OUT / f"tree-{name}.txt", "w") as file:
        for node in everything():
            try:
                actions = [Atspi.Action.get_action_name(node, i) for i in range(Atspi.Action.get_n_actions(node))]
            except Exception:
                actions = []
            shown = node.get_state_set().contains(Atspi.StateType.SHOWING)
            file.write(f"{node.get_role_name()} | {node.get_name()!r} | {'showing' if shown else ''} | {actions} | {words(node)!r}\n")


def words(node):
    try:
        return Atspi.Text.get_text(node, 0, Atspi.Text.get_character_count(node))
    except Exception:
        return ""


def find(name, role=None, seconds=20):
    end = time.time() + seconds
    while True:
        for node in everything():
            try:
                if (node.get_name() or "").strip() == name and (role is None or node.get_role_name() in (role if isinstance(role, tuple) else (role, "push button" if role == "button" else role))) and node.get_state_set().contains(Atspi.StateType.SHOWING):
                    return node
            except Exception:
                continue
        if time.time() > end:
            tree("missing-" + re.sub(r"\W+", "-", name))
            raise SystemExit(report(False, "find", f"nothing on the screen is called '{name}'"))
        time.sleep(0.5)


def press(name, role="button"):
    node = find(name, role)
    began = time.time()
    Atspi.Action.do_action(node, 0)
    if time.time() - began > 1:
        print(f"INFO '{name}' kept the window busy for {time.time() - began:.1f} s", flush=True)
    time.sleep(1)


class Keys:
    """A keyboard for the desktop under test. That desktop is virtual: GNOME without a screen, or an X server in memory."""
    def __init__(self):
        if os.environ.get("AXIOM_TEST_DESKTOP", "gnome") == "gnome":
            from gi.repository import Gio, GLib
            bus, name = Gio.bus_get_sync(Gio.BusType.SESSION), "org.gnome.Mutter.RemoteDesktop"
            call = lambda at, interface, method, values=None: bus.call_sync(name, at, interface, method, values, None, Gio.DBusCallFlags.NONE, 30000, None)
            session = call("/org/gnome/Mutter/RemoteDesktop", name, "CreateSession").unpack()[0]
            call(session, name + ".Session", "Start")
            self.send = lambda symbol, down: call(session, name + ".Session", "NotifyKeyboardKeysym", GLib.Variant("(ub)", (symbol, down)))
        else:
            from Xlib import X, XK, display
            from Xlib.ext import xtest
            screen = display.Display()

            def send(symbol, down):
                code, column = next((c, i) for c, i in screen.keysym_to_keycodes(symbol) if i < 2)
                if column and down:
                    xtest.fake_input(screen, X.KeyPress, screen.keysym_to_keycode(XK.XK_Shift_L))
                xtest.fake_input(screen, X.KeyPress if down else X.KeyRelease, code)
                if column and not down:
                    xtest.fake_input(screen, X.KeyRelease, screen.keysym_to_keycode(XK.XK_Shift_L))
                screen.sync()
            self.send = send

    def type(self, text):
        for letter in text:
            self.send(ord(letter), True)
            self.send(ord(letter), False)
            time.sleep(0.02)


def write(name, text):
    node = find(name, ("entry", "password text", "text"))  # Not the label beside it, which has the same name.
    Atspi.Component.grab_focus(node)
    time.sleep(0.7)
    keys.type(text)  # Whether it arrived shows in what the server is asked, and in the pictures.
    time.sleep(0.5)


def shown(text, seconds):
    end = time.time() + seconds
    while time.time() < end:
        for node in everything():
            if text in (node.get_name() or "") or text in words(node):
                return True
        time.sleep(1)
    return False


def shot(name):
    kind = os.environ.get("AXIOM_TEST_DESKTOP", "gnome")
    subprocess.run([sys.executable, str(Path(__file__).with_name("linux-desktop.py")), "shot", kind, str(OUT / f"{name}.png")], timeout=60)


def running():
    return subprocess.run(["pgrep", "-f", f"^{APP}/Axiom"], capture_output=True, text=True).stdout.split()


def version():
    try:
        return re.search(r"^# version (.+)$", (APP / "AXIOM_UPDATE_MANIFEST.txt").read_text(), re.M).group(1)
    except OSError:
        return "none"


def same_as_published(wanted):
    """Every file of the installed copy against the published package, nothing missing and nothing left over."""
    path, listed = fetch(wanted, f"Axiom-v{wanted}-linux-x64.tar.gz")
    with tarfile.open(path) as tar:
        theirs = {item.name.partition("/")[2]: hashlib.sha256(tar.extractfile(item).read()).hexdigest() for item in tar if item.isfile()}
    mine = {file.relative_to(APP).as_posix(): hashlib.sha256(file.read_bytes()).hexdigest() for file in APP.rglob("*") if file.is_file()}
    return listed and theirs == mine, f"{len(mine)} files, {sum(theirs.get(name) != value for name, value in mine.items()) + len(theirs.keys() - mine.keys())} differ"


def start():
    log = open(OUT / "app.txt", "a")
    subprocess.Popen(["gio", "launch", str(ENTRY)], stdout=log, stderr=log)
    end = time.time() + 60
    while time.time() < end and not running():
        time.sleep(0.5)


keys = Keys()
WORK.mkdir(exist_ok=True)
if not os.environ.get("AXIOM_ONLY_UI"):
    setup, listed = fetch(VERSION, f"Axiom-Setup-v{VERSION}-linux-x64.run")
    report(listed, "download", f"{setup.name}, {'the same as on the page' if listed else 'DIFFERS from the page'}")
    done = subprocess.run(["sh", str(setup)], capture_output=True, text=True)
    report(done.returncode == 0 and version() == VERSION and ENTRY.exists(), "install", f"version {version()}, in the app menu: {ENTRY.exists()}; {(done.stdout + done.stderr).strip().splitlines()[-1][:160]}")
    good, text = same_as_published(VERSION)
    report(good, "installed-files", text)

start()
find("Skip for now", "button", 60)
shot("1-first-start")
report(True, "start", "from the app menu's entry; the welcome guide is open")
tree("guide")
press("Skip for now")
time.sleep(2)
shot("2-empty")
press("Settings")
press("Cloud AI")
tree("settings")
write("Base URL", "http://127.0.0.1:18080/v1")
write("Model Name", "test-model")
write("Server API Key", KEY)
press("Save")
time.sleep(4)
shot("3-settings")
press("Done")
tree("chat")
write("Message", "Please say hello")
press("Send")
# The chat itself is drawn as one piece and has no names; the line above it counts a reply that has arrived.
report(shown("Last reply", 40), "chat", "the test server's answer has arrived; see 4-chat.png")
tree("answered")
shot("4-chat")
found = subprocess.run(["grep", "-rl", KEY, str(DATA)], capture_output=True, text=True).stdout.split()
report(not found, "key", "in no file of the profile" if not found else "found in " + ", ".join(found))

if NEXT:
    press("Update now")
    end = time.time() + 240
    while time.time() < end and version() != NEXT:
        time.sleep(1)
    time.sleep(15)
    good, text = same_as_published(NEXT)
    report(good and version() == NEXT and bool(running()), "update", f"now {version()}, {text}, running again: {bool(running())}")
    find("Settings", "button", 60)
    report(shown("Please say hello", 20), "after-update", "the chat from before is still there")
    shot("5-updated")

for pid in running():
    subprocess.run(["kill", pid])
if os.environ.get("AXIOM_ONLY_UI"):
    sys.exit()
time.sleep(3)
chats = sorted(file.name for file in (DATA / "ChatHistory").glob("chat_*.json"))
done = subprocess.run(["sh", str(setup), "--remove"], capture_output=True, text=True)
left = [str(path) for path in (APP, ENTRY, HOME / ".local/bin/axiom") if path.exists() or path.is_symlink()]
kept = sorted(file.name for file in (DATA / "ChatHistory").glob("chat_*.json"))
report(done.returncode == 0 and not left and bool(chats) and kept == chats, "remove", f"left over: {left or 'nothing'}; chats kept: {len(kept)} of {len(chats)}")
