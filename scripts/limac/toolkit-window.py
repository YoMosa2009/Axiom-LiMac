"""A harmless window in one of the kits that Linux programs are made with, for Computer Use to use:
  toolkit-window.py gtk3|gtk4|gtk4-own|qt6|web FILE    every press of "Add note" adds a line to FILE: what the field and the box hold  (gtk4-own draws its own title bar and shadow, as GNOME's programs do; web is a page in Chromium)"""
import sys

KIT, FILE = sys.argv[1:]
TITLE = "Harbour " + KIT
GREEN = "#00c000"  # The button's colour: the live test finds it in a picture of the screen.


def note(text, kept):
    with open(FILE, "a", encoding="utf-8") as file:
        file.write(f"{text}|{'kept' if kept else 'not kept'}\n")


def gtk(version):
    import gi
    gi.require_version("Gtk", version)
    from gi.repository import GLib, Gtk
    GLib.set_prgname("harbour")
    box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=20)
    label, field = Gtk.Label(label="City"), Gtk.Entry()
    keep, button = Gtk.CheckButton(label="Keep it"), Gtk.Button(label="Add note")
    button.connect("clicked", lambda _: note(field.get_text(), keep.get_active()))
    if version == "3.0":
        field.get_accessible().set_name("City")
        top = Gtk.Window(title=TITLE)
        for part in (label, field, keep, button):
            box.pack_start(part, False, False, 0)
        top.add(box)
        top.show_all()
    else:
        field.update_property([Gtk.AccessibleProperty.LABEL], ["City"])
        top = Gtk.Window(title=TITLE)
        if KIT == "gtk4-own":
            top.set_titlebar(Gtk.HeaderBar())
        for part in (label, field, keep, button):
            box.append(part)
        button.set_name("add")
        button.set_size_request(-1, 60)
        style = Gtk.CssProvider()
        style.load_from_data(f"#add {{ background: {GREEN}; box-shadow: none; }}".encode())
        Gtk.StyleContext.add_provider_for_display(top.get_display(), style, Gtk.STYLE_PROVIDER_PRIORITY_APPLICATION)
        top.set_child(box)
        top.present()
    top.set_default_size(600, 400)
    GLib.MainLoop().run()


def qt():
    from PyQt6.QtWidgets import QApplication, QCheckBox, QFormLayout, QLineEdit, QPushButton, QWidget
    app = QApplication(["harbour"])
    top = QWidget()
    top.setWindowTitle(TITLE)
    top.resize(600, 400)
    top.setStyleSheet(f"QPushButton {{ background: {GREEN}; border: none; min-height: 60px; }}")
    form = QFormLayout(top)
    field, keep, button = QLineEdit(), QCheckBox("Keep it"), QPushButton("Add note")
    form.addRow("City", field)
    form.addRow(keep)
    form.addRow(button)
    button.clicked.connect(lambda: note(field.text(), keep.isChecked()))
    top.show()
    app.exec()


def web():
    import http.server, os, shutil, signal, subprocess, tempfile, threading, urllib.parse
    page = f"""<!doctype html><title>{TITLE}</title><style>body {{ margin: 30px }} input, button {{ display: block; margin: 20px 0 }}
        button {{ background: {GREEN}; border: 0; width: 90%; height: 60px }}</style>
        <label>City <input id=city></label><label>Keep it <input id=keep type=checkbox></label>
        <button onclick="fetch('/?' + new URLSearchParams([['text', city.value], ['kept', keep.checked]]), {{method: 'POST'}})">Add note</button>"""

    class Handler(http.server.BaseHTTPRequestHandler):
        def answer(self, body):
            self.send_response(200)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.end_headers()
            self.wfile.write(body)

        def do_GET(self):
            self.answer(page.encode())

        def do_POST(self):
            sent = dict(urllib.parse.parse_qsl(urllib.parse.urlsplit(self.path).query, keep_blank_values=True))
            note(sent["text"], sent["kept"] == "true")
            self.answer(b"")

        def log_message(self, *_):
            pass

    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    browser = shutil.which("chromium") or shutil.which("chromium-browser")
    child = subprocess.Popen([browser, "--ozone-platform=wayland", "--no-first-run", "--no-default-browser-check", "--password-store=basic",
        "--disable-gpu", "--window-size=600,400", "--user-data-dir=" + tempfile.mkdtemp(), f"http://127.0.0.1:{server.server_port}/"])
    signal.signal(signal.SIGTERM, lambda *_: (child.terminate(), child.wait(10), os._exit(0)))
    child.wait()


web() if KIT == "web" else qt() if KIT == "qt6" else gtk("3.0" if KIT == "gtk3" else "4.0")
