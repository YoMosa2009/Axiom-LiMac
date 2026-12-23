// The Mac's counterpart of toolkit-window.py: a harmless window for Computer Use to use.
//   toolkit-window mac FILE    every press of "Add note" adds a line to FILE: what the field and the box hold
import AppKit

final class Window: NSObject, NSApplicationDelegate {
    let field = NSTextField(string: ""), keep = NSButton(checkboxWithTitle: "Keep it", target: nil, action: nil)
    var top: NSWindow!

    @objc func note(_ sender: Any?) {
        let line = "\(field.stringValue)|\(keep.state == .on ? "kept" : "not kept")\n"
        let file = CommandLine.arguments[2]
        if !FileManager.default.fileExists(atPath: file) { FileManager.default.createFile(atPath: file, contents: nil) }
        let handle = FileHandle(forWritingAtPath: file)!
        handle.seekToEndOfFile()
        handle.write(line.data(using: .utf8)!)
        handle.closeFile()
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        let button = NSButton(title: "Add note", target: self, action: #selector(note(_:)))
        field.setAccessibilityLabel("City")
        field.widthAnchor.constraint(equalToConstant: 300).isActive = true
        let stack = NSStackView(views: [NSTextField(labelWithString: "City"), field, keep, button])
        stack.orientation = .vertical
        stack.spacing = 20
        top = NSWindow(contentRect: NSRect(x: 200, y: 200, width: 600, height: 400), styleMask: [.titled, .closable], backing: .buffered, defer: false)
        top.title = "Harbour mac"
        top.contentView = stack
        top.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }
}

let window = Window()
NSApplication.shared.setActivationPolicy(.regular)
NSApplication.shared.delegate = window
NSApplication.shared.run()
