"""A harmless window in one of the kits that Linux programs are made with, for Computer Use to use:
  toolkit-window.py gtk3|gtk4|gtk4-own|qt6 FILE    every press of "Add note" adds a line to FILE: what the field and the box hold  (gtk4-own draws its own title bar and shadow, as GNOME's programs do)"""
import sys

KIT, FILE = sys.argv[1:]
TITLE = "Harbour " + KIT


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
    form = QFormLayout(top)
    field, keep, button = QLineEdit(), QCheckBox("Keep it"), QPushButton("Add note")
    form.addRow("City", field)
    form.addRow(keep)
    form.addRow(button)
    button.clicked.connect(lambda: note(field.text(), keep.isChecked()))
    top.show()
    app.exec()


qt() if KIT == "qt6" else gtk("3.0" if KIT == "gtk3" else "4.0")
