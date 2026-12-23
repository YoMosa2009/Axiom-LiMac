"""The desktop side of the live Computer Use test (Axiom.Core.Tests/WaylandLiveTests.cs), inside a throwaway container:
  window DIR                 a harmless window: a text field, a password field and a button. What it holds is written to
                             DIR/state.json, and pressing the button writes DIR/pressed.txt
  dialog wait|accept|cancel DIR
                             GNOME: the portal's dialog, found and answered through its accessibility tree
  stop gnome|kde             ends the screen sharing with the desktop's own control, as its user would
  places FILE                GNOME: where the shell says its windows are
  tree NAME FILE             what the programs with this in their name tell about themselves
  png RAW WIDTH HEIGHT FILE  a picture as Axiom got it (blue, green, red, alpha) as a PNG"""
import json, os, sys, time


def window(folder):
    import gi
    gi.require_version("Gtk", "3.0")
    gi.require_version("Gdk", "3.0")  # Without it Debian's GNOME loads Gdk 4 first, and Gtk 3 cannot follow.
    from gi.repository import Gdk, GLib, Gtk

    GLib.set_prgname("live-target")  # Nothing with "portal" in it: that is how the portal's own dialog is found.
    top = Gtk.Window(title="Live target")
    top.set_default_size(700, 480)
    style = Gtk.CssProvider()
    style.load_from_data(b"""#marker { background: #ff00ff; }
        #press { background-image: none; background-color: #00c000; border-image: none; box-shadow: none; }""")
    Gtk.StyleContext.add_provider_for_screen(Gdk.Screen.get_default(), style, Gtk.STYLE_PROVIDER_PRIORITY_APPLICATION)
    box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=20, margin=30)
    field, password = Gtk.Entry(), Gtk.Entry(visibility=False, input_purpose=Gtk.InputPurpose.PASSWORD)
    button = Gtk.Button(label="Press me", name="press")
    button.set_size_request(-1, 110)
    button.set_focus_on_click(False)  # A click leaves the keyboard in the text field.
    marker = Gtk.EventBox(name="marker")
    marker.set_size_request(-1, 140)
    for part in (field, password, button, marker):
        box.pack_start(part, False, False, 0)
    top.add(box)
    pressed = [0]
    pointer = {"doubled": 0, "right": 0, "scrolled": 0, "dragged": 0}
    began = [0, 0]
    marker.add_events(Gdk.EventMask.BUTTON_PRESS_MASK | Gdk.EventMask.BUTTON_MOTION_MASK | Gdk.EventMask.SCROLL_MASK | Gdk.EventMask.SMOOTH_SCROLL_MASK)

    def write(*_):
        with open(os.path.join(folder, "state.tmp"), "w", encoding="utf-8") as file:
            json.dump({"text": field.get_text(), "password": password.get_text(), "pressed": pressed[0], **pointer}, file)
        os.replace(os.path.join(folder, "state.tmp"), os.path.join(folder, "state.json"))

    def press(*_):
        pressed[0] += 1
        with open(os.path.join(folder, "pressed.txt"), "w") as file:
            file.write("pressed\n")
        write()

    def button_down(_, event):
        if event.type == Gdk.EventType._2BUTTON_PRESS:
            pointer["doubled"] += 1
        elif event.type == Gdk.EventType.BUTTON_PRESS and event.button == 3:
            pointer["right"] += 1
        began[:] = event.x, event.y
        write()

    def moved(_, event):
        pointer["dragged"] = max(pointer["dragged"], int(abs(event.x - began[0])))
        write()

    def scrolled(*_):
        pointer["scrolled"] += 1
        write()

    marker.connect("button-press-event", button_down)
    marker.connect("motion-notify-event", moved)
    marker.connect("scroll-event", scrolled)
    field.connect("changed", write)
    password.connect("changed", write)
    button.connect("clicked", press)
    top.connect("destroy", Gtk.main_quit)
    top.show_all()
    field.grab_focus()
    write()
    print("ready", flush=True)
    Gtk.main()


def atspi():
    import gi
    gi.require_version("Atspi", "2.0")
    from gi.repository import Atspi
    return Atspi


def walk(node, depth=0):
    """Every node below, with its depth. A node that went away is left out."""
    try:
        yield node, depth
        children = [node.get_child_at_index(i) for i in range(min(node.get_child_count(), 200))]
    except Exception:
        return
    if depth < 25:
        for child in children:
            if child is not None:
                yield from walk(child, depth + 1)


def describe(Atspi, node):
    try:
        states = node.get_state_set()
        flags = [n for n, s in (("showing", Atspi.StateType.SHOWING), ("sensitive", Atspi.StateType.SENSITIVE),
                                ("checked", Atspi.StateType.CHECKED), ("pressed", Atspi.StateType.PRESSED)) if states.contains(s)]
        try:
            actions = [Atspi.Action.get_action_name(node, i) for i in range(Atspi.Action.get_n_actions(node))]
        except Exception:
            actions = []
        return node.get_role_name(), node.get_name() or "", flags, actions
    except Exception as error:
        return "gone", str(error), [], []


def portal_window(Atspi):
    desktop = Atspi.get_desktop(0)
    for i in range(desktop.get_child_count()):
        app = desktop.get_child_at_index(i)
        try:
            if app is None or "xdg-desktop-portal" not in (app.get_name() or ""):
                continue
            for j in range(app.get_child_count()):
                frame = app.get_child_at_index(j)
                if frame is not None and frame.get_state_set().contains(Atspi.StateType.SHOWING):
                    return frame
        except Exception:
            continue
    return None


def dialog(what, folder):
    Atspi = atspi()
    end = time.time() + 40
    while (frame := portal_window(Atspi)) is None:
        if time.time() > end:
            names = [describe(Atspi, Atspi.get_desktop(0).get_child_at_index(i))[1] for i in range(Atspi.get_desktop(0).get_child_count())]
            raise SystemExit(f"no portal dialog on the accessibility bus; programs there: {names}")
        time.sleep(0.5)
    time.sleep(1.5)

    def nodes():
        return [(node, depth, describe(Atspi, node)) for node, depth in walk(portal_window(Atspi) or frame)]

    def dump(name):
        with open(os.path.join(folder, name), "w", encoding="utf-8") as file:
            for _, depth, (role, label, flags, actions) in nodes():
                file.write(f"{'  ' * depth}{role} '{label}' {','.join(flags)} {actions}\n")

    dump(f"dialog-{what}.txt")
    print(f"dialog '{describe(Atspi, frame)[1]}'", flush=True)
    if what == "wait":
        return

    def act(node):
        try:
            if Atspi.Action.get_n_actions(node) > 0:
                return Atspi.Action.do_action(node, 0)
        except Exception as error:
            print(f"action failed: {error}")
        return False

    def named(label, roles=("button",)):
        return [node for node, _, (role, name, flags, actions) in nodes()
                if name.replace("_", "") == label and "showing" in flags and any(r in role for r in roles) and actions]

    if what == "cancel":
        for node in named("Cancel"):
            if act(node):
                return print("pressed Cancel")
        raise SystemExit("no Cancel button could be pressed")

    # "Allow Remote Interaction": a row holding a switch; the switch is found inside the row, or is the row.
    switched = False
    for node, depth, (role, name, flags, actions) in nodes():
        if "Remote Interaction" not in name.replace("_", ""):
            continue
        for inner, _ in walk(node):
            role, _, flags, actions = describe(Atspi, inner)
            # GNOME 48 calls its switch a check box; what it can do is "toggle".
            if ("switch" in role or "toggle" in role or "toggle" in actions) and actions:
                switched = "checked" in flags or act(inner)
                break
        if switched:
            break
    if not switched:  # The switch beside the label, not inside it.
        for node, _, (role, name, flags, actions) in nodes():
            if ("switch" in role or "toggle button" == role) and actions and name in ("", "Allow Remote Interaction"):
                switched = "checked" in flags or act(node)
                break
    print(f"remote interaction switched on: {switched}")
    time.sleep(0.5)

    # The screen: the "Display" page of the chooser, then the monitor's button on it.
    for node in named("Display", ("button", "tab", "radio")):
        act(node)
        break
    time.sleep(1)
    dump("dialog-display-page.txt")
    skip = {"Window", "Display", "Cancel", "Share", "Allow Remote Interaction", "Remember This Selection", "Remember this selection"}
    chosen = None
    for node, _, (role, name, flags, actions) in nodes():
        if role == "toggle button" and "showing" in flags and "sensitive" in flags and actions and name and name.replace("_", "") not in skip:
            chosen = name if "pressed" in flags or "checked" in flags or act(node) else None
            if chosen is not None:
                break
    print(f"monitor chosen: {chosen!r}")
    time.sleep(0.8)
    dump("dialog-before-share.txt")
    for node in named("Share"):
        if act(node):
            return print("pressed Share")
    raise SystemExit("no Share button could be pressed")


def stop(kind):
    from gi.repository import Gio, GLib
    bus = Gio.bus_get_sync(Gio.BusType.SESSION)

    def call(name, path, interface, method, values=None):
        return bus.call_sync(name, path, interface, method, values, None, Gio.DBusCallFlags.NONE, 10000, None).unpack()

    if kind == "gnome":  # What a click on the orange "stop sharing" button in the top bar runs.
        ok, said = call("org.gnome.Shell", "/org/gnome/Shell", "org.gnome.Shell", "Eval", GLib.Variant("(s)", (
            "const i = Main.panel.statusArea.screenSharing; const n = i._handles.size; i._stopSharing(); n",)))
        print(f"the top bar's sharing button: ok={ok}, sessions stopped={said}")
        if not ok or said in ("", "0"):
            raise SystemExit(1)
        return
    # KDE: the portal's tray icon, whose menu has "End".
    items = call("org.kde.StatusNotifierWatcher", "/StatusNotifierWatcher", "org.freedesktop.DBus.Properties", "Get",
                 GLib.Variant("(ss)", ("org.kde.StatusNotifierWatcher", "RegisteredStatusNotifierItems")))[0]
    seen = []
    for item in items:
        service, _, path = item.partition("/")
        path = "/" + (path or "StatusNotifierItem")
        try:
            props = call(service, path, "org.freedesktop.DBus.Properties", "GetAll", GLib.Variant("(s)", ("org.kde.StatusNotifierItem",)))[0]
        except GLib.Error as error:
            seen.append(f"{item}: {error.message}")
            continue
        seen.append(props.get("Title"))
        menu = props.get("Menu")
        if props.get("Title") not in ("Remote Control", "Screen casting") or not menu:
            continue

        def entries(layout):
            number, properties, children = layout
            yield number, properties.get("label", "")
            for child in children:
                yield from entries(child)

        call(service, menu, "com.canonical.dbusmenu", "AboutToShow", GLib.Variant("(i)", (0,)))
        layout = call(service, menu, "com.canonical.dbusmenu", "GetLayout", GLib.Variant("(iias)", (0, -1, [])))[1]
        for number, label in entries(layout):
            if label.replace("&", "").replace("_", "") == "End":
                call(service, menu, "com.canonical.dbusmenu", "Event", GLib.Variant("(isvu)", (number, "clicked", GLib.Variant("i", 0), 0)))
                print(f"tray icon '{props.get('Title')}': chose '{label}'")
                return
        print(f"tray icon '{props.get('Title')}' has no 'End': {list(entries(layout))}")
    raise SystemExit(f"no sharing icon in the tray; icons: {seen}")


def shell(what, target=None):
    """GNOME Shell's own parts, opened and closed as its keys would; "tree" writes what it says on the accessibility bus."""
    if what == "tree":
        Atspi = atspi()
        desktop = Atspi.get_desktop(0)
        with open(target, "w", encoding="utf-8") as file:
            for i in range(desktop.get_child_count()):
                app = desktop.get_child_at_index(i)
                if app is None or app.get_name() != "gnome-shell":
                    continue
                for node, depth in walk(app):
                    role, label, flags, _ = describe(Atspi, node)
                    try:
                        focused = node.get_state_set().contains(Atspi.StateType.FOCUSED)
                    except Exception:
                        focused = False
                    if focused or depth < 3:
                        file.write(f"{'  ' * depth}{role} '{label}' {','.join(flags)}{' FOCUSED' if focused else ''}\n")
        return
    from gi.repository import Gio, GLib
    code = {"overview": "Main.overview.show()", "overview-close": "Main.overview.hide()",
            "run-dialog": "Main.openRunDialog()", "run-dialog-close": "Main.runDialog.close()"}[what]
    ok, said = Gio.bus_get_sync(Gio.BusType.SESSION).call_sync("org.gnome.Shell", "/org/gnome/Shell", "org.gnome.Shell", "Eval",
                                                               GLib.Variant("(s)", (code,)), None, Gio.DBusCallFlags.NONE, 10000, None).unpack()
    print(f"{what}: ok={ok} {said}")
    if not ok:
        raise SystemExit(1)


def places(target):
    """Where GNOME Shell's accessibility tree puts the windows, beside where they really are (the shell's own answer)."""
    from gi.repository import Gio, GLib
    Atspi = atspi()
    desktop = Atspi.get_desktop(0)

    def area(node, kind):
        try:
            box = Atspi.Component.get_extents(node, kind)
            return f"{box.x},{box.y} {box.width}x{box.height}"
        except Exception as error:
            return f"none ({str(error)[:40]})"

    real = """JSON.stringify(global.get_window_actors().map(a => { const f = a.meta_window.get_frame_rect(), b = a.meta_window.get_buffer_rect();
        return [a.meta_window.title, a.meta_window.get_pid(), [f.x, f.y, f.width, f.height], [b.x, b.y, b.width, b.height], a.meta_window.has_focus()]; }))"""
    with open(target, "w", encoding="utf-8") as file:
        ok, said = Gio.bus_get_sync(Gio.BusType.SESSION).call_sync("org.gnome.Shell", "/org/gnome/Shell", "org.gnome.Shell", "Eval",
                                                                   GLib.Variant("(s)", (real,)), None, Gio.DBusCallFlags.NONE, 10000, None).unpack()
        file.write(f"really: {ok} {said}\n")
        for i in range(desktop.get_child_count()):
            app = desktop.get_child_at_index(i)
            if app is None:
                continue
            shell_itself = app.get_name() == "gnome-shell"
            file.write(f"== {app.get_name()}\n")
            for node, depth in walk(app):
                if shell_itself or depth < 3:
                    role, label, flags, _ = describe(Atspi, node)
                    file.write(f"{'  ' * depth}{role} '{label}' {','.join(flags)} screen {area(node, Atspi.CoordType.SCREEN)} window {area(node, Atspi.CoordType.WINDOW)}\n")


def tree(name, target):
    """Everything a program tells about itself: what is showing, active and focused."""
    Atspi = atspi()
    desktop = Atspi.get_desktop(0)
    kinds = [s for s in ("ACTIVE", "SHOWING", "VISIBLE", "FOCUSED", "FOCUSABLE", "EDITABLE")]
    with open(target, "w", encoding="utf-8") as file:
        for i in range(desktop.get_child_count()):
            app = desktop.get_child_at_index(i)
            if app is None or name.lower() not in (app.get_name() or "").lower():
                continue
            for node, depth in walk(app):
                try:
                    states = node.get_state_set()
                    held = ",".join(kind.lower() for kind in kinds if states.contains(getattr(Atspi.StateType, kind)))
                    file.write(f"{'  ' * depth}{node.get_role_name()} '{(node.get_name() or '')[:60]}' {held}\n")
                except Exception as error:
                    file.write(f"{'  ' * depth}gone: {error}\n")
        wake(name, file)


def wake(name, file):
    """Which question makes a program show what is inside its windows: each is asked once, and the children counted after it."""
    from gi.repository import Gio, GLib
    flags = Gio.DBusConnectionFlags.AUTHENTICATION_CLIENT | Gio.DBusConnectionFlags.MESSAGE_BUS_CONNECTION
    session = Gio.bus_get_sync(Gio.BusType.SESSION)
    address = session.call_sync("org.a11y.Bus", "/org/a11y/bus", "org.a11y.Bus", "GetAddress", None, None, Gio.DBusCallFlags.NONE, 5000, None).unpack()[0]
    bus = Gio.DBusConnection.new_for_address_sync(address, flags, None, None)

    def ask(node, face, method, values=None):
        try:
            return bus.call_sync(node[0], node[1], face, method, values, None, Gio.DBusCallFlags.NONE, 5000, None).unpack()
        except Exception as error:
            return f"error {str(error)[:160]}"

    ACCESSIBLE = "org.a11y.atspi.Accessible"
    for app in ask(("org.a11y.atspi.Registry", "/org/a11y/atspi/accessible/root"), ACCESSIBLE, "GetChildren")[0]:
        called = ask(app, "org.freedesktop.DBus.Properties", "Get", GLib.Variant("(ss)", (ACCESSIBLE, "Name")))
        if name.lower() not in str(called).lower():
            continue
        for frame in ask(app, ACCESSIBLE, "GetChildren")[0]:
            file.write(f"window {frame}\n  children at first: {ask(frame, ACCESSIBLE, 'GetChildren')}\n")
            for face, method, values in ((ACCESSIBLE, "GetRelationSet", None), (ACCESSIBLE, "GetAttributes", None), (ACCESSIBLE, "GetInterfaces", None),
                                         ("org.a11y.atspi.Component", "GetExtents", GLib.Variant("(u)", (1,)))):
                said = ask(frame, face, method, values)
                time.sleep(1.5)
                file.write(f"  after {method} ({str(said)[:100]}): {str(ask(frame, ACCESSIBLE, 'GetChildren'))[:300]}\n")


def png(raw, width, height, target):
    from PIL import Image
    Image.frombytes("RGBA", (int(width), int(height)), open(raw, "rb").read(), "raw", "BGRA").convert("RGB").save(target)


what, args = sys.argv[1], sys.argv[2:]
if what in ("window", "dialog", "stop", "shell", "places", "tree", "png"):
    globals()[what](*args)
else:
    raise SystemExit(__doc__)
