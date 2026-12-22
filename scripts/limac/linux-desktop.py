"""What the Linux desktop test does from outside the app (linux-session.sh):
  shot gnome|kde|x11 FILE    a picture of the whole screen (GNOME Shell takes it; on X11 and KDE it is read from the X server)
  scale FACTOR               GNOME: the scale of its monitor
  keyboard                   GNOME: gives the seat a keyboard and holds it until stopped (a screenless seat has none)
  drop X Y FILE              drags FILE from this X11 program onto the window at screen point X, Y (the XDND protocol,
                             with no mouse or keyboard input)
  pixels FILE R G B          how much of a picture has this colour, and where
  resample IN OUT            a WAV file as 16 kHz mono 16-bit, for the speech engine's test
  wallet LOG                 KDE: starts the wallet's daemon the way the login module (pam_kwallet5) does at sign-in, with a
                             made-up password, so the wallet is open. Only in a throwaway container: it makes the wallet"""
import os, sys, time


def kwin_shot(path):
    """From KWin itself, on its virtual screen: it writes the pixels into a pipe and says their shape in its answer."""
    import threading
    from gi.repository import Gio, GLib
    from PIL import Image
    bus = Gio.bus_get_sync(Gio.BusType.SESSION)
    read, write = os.pipe()
    data = bytearray()

    def drain():
        with os.fdopen(read, "rb") as stream:
            data.extend(stream.read())

    reader = threading.Thread(target=drain)
    reader.start()
    handles = Gio.UnixFDList.new()
    handle = handles.append(write)
    os.close(write)
    try:
        answer, _ = bus.call_with_unix_fd_list_sync("org.kde.KWin", "/org/kde/KWin/ScreenShot2", "org.kde.KWin.ScreenShot2", "CaptureActiveScreen",
                                                    GLib.Variant("(a{sv}h)", ({}, handle)), None, Gio.DBusCallFlags.NONE, 30000, handles, None)
    finally:
        del handles  # Its copy of the pipe's end would keep the reader waiting.
    reader.join(30)
    result = answer.unpack()[0]
    # QImage formats: 16 to 18 (RGBA8888) are red first, the others here blue first.
    order = "RGBA" if result.get("format") in (16, 17, 18) else "BGRA"
    Image.frombuffer("RGBA", (result["width"], result["height"]), bytes(data), "raw", order, result["stride"], 1).convert("RGB").save(path)


def shot(kind, path):
    if kind == "kde" and not os.environ.get("KDE_SCREEN"):
        return kwin_shot(path)
    if kind in ("x11", "kde"):  # KDE: the screen that KWin draws into (linux-session.sh).
        import subprocess
        screen = ["-display", os.environ["KDE_SCREEN"]] if kind == "kde" else []
        subprocess.run(["import", *screen, "-window", "root", path], check=True, timeout=30)
        return
    from gi.repository import Gio, GLib
    bus = Gio.bus_get_sync(Gio.BusType.SESSION)
    done = bus.call_sync("org.gnome.Shell.Screenshot", "/org/gnome/Shell/Screenshot", "org.gnome.Shell.Screenshot", "Screenshot",
                         GLib.Variant("(bbs)", (False, False, os.path.abspath(path))), None, Gio.DBusCallFlags.NONE, 30000, None)
    if not done.unpack()[0]:
        raise SystemExit("GNOME Shell took no picture")


def scale(wanted):
    from gi.repository import Gio, GLib
    bus = Gio.bus_get_sync(Gio.BusType.SESSION)
    name, path = "org.gnome.Mutter.DisplayConfig", "/org/gnome/Mutter/DisplayConfig"
    serial, monitors, _, _ = bus.call_sync(name, path, name, "GetCurrentState", None, None, Gio.DBusCallFlags.NONE, 30000, None).unpack()
    (connector, *_), modes, _ = monitors[0]
    mode = next((m for m in modes if m[6].get("is-current")), modes[0])
    chosen = min(mode[5], key=lambda s: abs(s - wanted))
    logical = [(0, 0, chosen, 0, True, [(connector, mode[0], {})])]
    bus.call_sync(name, path, name, "ApplyMonitorsConfig", GLib.Variant("(uua(iiduba(ssa{sv}))a{sv})", (serial, 1, logical, {})),
                  None, Gio.DBusCallFlags.NONE, 30000, None)
    print(f"scale asked {wanted}, set {chosen}, offered {[round(s, 3) for s in mode[5]]}")


def keyboard():
    from gi.repository import Gio, GLib
    bus = Gio.bus_get_sync(Gio.BusType.SESSION)
    name, path = "org.gnome.Mutter.RemoteDesktop", "/org/gnome/Mutter/RemoteDesktop"

    def call(at, interface, method, values=None):
        return bus.call_sync(name, at, interface, method, values, None, Gio.DBusCallFlags.NONE, 30000, None)

    session = call(path, name, "CreateSession").unpack()[0]
    call(session, name + ".Session", "Start")
    for down in (True, False):  # Mutter makes the device at the first key: Shift, which types nothing.
        call(session, name + ".Session", "NotifyKeyboardKeycode", GLib.Variant("(ub)", (42, down)))
    print("the seat has a keyboard", flush=True)
    GLib.MainLoop().run()  # The keyboard goes when this connection does.


def drop(x, y, file):
    from pathlib import Path
    from Xlib import X, display, protocol
    screen = display.Display()
    root = screen.screen().root
    atom = screen.intern_atom
    aware = atom("XdndAware")

    def find(window):
        """The topmost, innermost window under the point that says it takes drops."""
        found = None
        for child in window.query_tree().children:
            try:
                if child.get_attributes().map_state != X.IsViewable:
                    continue
                corner = root.translate_coords(child, 0, 0)
                shape = child.get_geometry()
                if not (corner.x <= x < corner.x + shape.width and corner.y <= y < corner.y + shape.height):
                    continue
                inner = find(child) or (child if child.get_full_property(aware, X.AnyPropertyType) else None)
                found = inner or found
            except Exception:  # A window that went away meanwhile.
                continue
        return found

    target = find(root)
    if target is None:
        print(f"xdnd no window that takes drops at {x},{y}")
        return
    source = root.create_window(0, 0, 1, 1, 0, X.CopyFromParent)
    source.set_selection_owner(atom("XdndSelection"), X.CurrentTime)
    uris = (Path(file).resolve().as_uri() + "\r\n").encode()

    def send(kind, data):
        target.send_event(protocol.event.ClientMessage(window=target, client_type=atom(kind), data=(32, data)), event_mask=0)
        screen.flush()

    send("XdndEnter", [source.id, 5 << 24, atom("text/uri-list"), 0, 0])
    send("XdndPosition", [source.id, 0, (x << 16) | y, X.CurrentTime, atom("XdndActionCopy")])
    said, dropped, end = [], False, time.time() + 12
    while time.time() < end:
        if not screen.pending_events():
            time.sleep(0.05)
            continue
        event = screen.next_event()
        if event.type == X.SelectionRequest:
            event.requestor.change_property(event.property, event.target, 8, uris)
            event.requestor.send_event(protocol.event.SelectionNotify(time=event.time, requestor=event.requestor, selection=event.selection,
                                                                      target=event.target, property=event.property))
            screen.flush()
            said.append("data read")
        elif event.type == X.ClientMessage and event.client_type == atom("XdndStatus"):
            accepted = event.data[1][1] & 1
            said.append(f"status accepted={accepted}")
            if accepted and not dropped:
                dropped = True
                send("XdndDrop", [source.id, 0, X.CurrentTime, 0, 0])
        elif event.type == X.ClientMessage and event.client_type == atom("XdndFinished"):
            said.append("finished")
            break
    print(f"xdnd to window {target.id:#x} at {x},{y}: {', '.join(said) or 'no answer'}")


def pixels(path, red, green, blue):
    from PIL import Image, ImageChops
    image = Image.open(path).convert("RGB")
    near = [band.point(lambda value, want=want: 255 if abs(value - want) <= 12 else 0) for band, want in zip(image.split(), (red, green, blue))]
    mask = ImageChops.darker(ImageChops.darker(near[0], near[1]), near[2])
    share = mask.histogram()[255] / (image.width * image.height)
    print(f"{share:.1%} of a {image.width}x{image.height} picture, in the box {mask.getbbox()}")
    sys.exit(0 if share > 0.02 else 1)


def resample(source, target):
    import array, wave
    with wave.open(source, "rb") as sound:
        rate, channels = sound.getframerate(), sound.getnchannels()
        assert sound.getsampwidth() == 2
        samples = array.array("h", sound.readframes(sound.getnframes()))[::channels]
    step = rate / 16000
    out = array.array("h")
    for i in range(int((len(samples) - 1) / step)):
        at = i * step
        low = int(at)
        out.append(int(samples[low] + (samples[low + 1] - samples[low]) * (at - low)))
    with wave.open(target, "wb") as sound:
        sound.setnchannels(1)
        sound.setsampwidth(2)
        sound.setframerate(16000)
        sound.writeframes(out.tobytes())


def wallet(log):
    """What pam_kwallet5 does (plasma/kwallet-pam, pam_kwallet.c): a salt beside the wallets, the password hashed with it,
    the daemon started with that hash in a pipe, and the session's variables sent to its socket."""
    import glob, hashlib, re, shutil, socket, subprocess
    if not (os.path.exists("/.dockerenv") or os.path.exists("/run/.containerenv")):
        raise SystemExit("refusing: this is not a container")
    daemon = None
    for module in glob.glob("/usr/lib*/security/pam_kwallet5.so") + glob.glob("/usr/lib/*/security/pam_kwallet5.so"):
        found = re.search(rb"(/[\w./+-]+/(?:ksecretd|kwalletd6))\x00", open(module, "rb").read())
        if found:
            daemon = found.group(1).decode()
            break
    if not daemon or not os.path.exists(daemon):
        print(f"no login module, or the daemon it names is missing ({daemon})", file=sys.stderr)
        daemon = shutil.which("ksecretd") or shutil.which("kwalletd6")
    if not daemon:
        raise SystemExit("no wallet daemon")
    folder = os.path.expanduser("~/.local/share/kwalletd")
    os.makedirs(folder, mode=0o700, exist_ok=True)
    salt_file = os.path.join(folder, "kdewallet.salt")
    if not os.path.exists(salt_file):
        with open(salt_file, "wb") as file:
            file.write(os.urandom(56))
        os.chmod(salt_file, 0o600)
    key = hashlib.pbkdf2_hmac("sha512", b"made-up-login-password", open(salt_file, "rb").read(), 50000, 56)
    path = os.path.join(os.environ["XDG_RUNTIME_DIR"], "kwallet5.socket")
    if os.path.exists(path):
        os.unlink(path)
    server = socket.socket(socket.AF_UNIX)
    server.bind(path)
    server.listen(1)
    read_end, write_end = os.pipe()
    environment = dict(os.environ, PAM_KWALLET5_LOGIN=path, QT_FORCE_STDERR_LOGGING="1", QT_LOGGING_RULES="kf.wallet.*=true")
    with open(log, "a") as output:
        subprocess.Popen([daemon, "--pam-login", str(read_end), str(server.fileno())], pass_fds=(read_end, server.fileno()),
                         env=environment, stdin=subprocess.DEVNULL, stdout=output, stderr=output, start_new_session=True)
    os.write(write_end, key)
    os.close(write_end)
    client = socket.socket(socket.AF_UNIX)
    client.connect(path)
    client.sendall("".join(f"{name}={value}\n" for name, value in environment.items() if "\n" not in value and len(name) + len(value) < 990).encode())
    client.close()
    print(os.path.basename(daemon))


what, args = sys.argv[1], sys.argv[2:]
if what == "shot":
    shot(*args)
elif what == "scale":
    scale(float(args[0]))
elif what == "keyboard":
    keyboard()
elif what == "drop":
    drop(int(args[0]), int(args[1]), args[2])
elif what == "pixels":
    pixels(args[0], *map(int, args[1:]))
elif what == "resample":
    resample(*args)
elif what == "wallet":
    wallet(*args)
else:
    raise SystemExit(__doc__)
