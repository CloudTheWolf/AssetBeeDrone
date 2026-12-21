import AppKit

/// Help window for the macOS menu-bar app. Explains what AssetBee Drone does with the
/// FileVault recovery key and links to Apple's own documentation.
final class HelpWindowController: NSWindowController {
    private static let appleLinks: [(title: String, url: String)] = [
        ("Protect data on your Mac with FileVault",
         "https://support.apple.com/guide/mac-help/protect-data-on-your-mac-with-filevault-mh11785/mac"),
        ("If you forgot your Mac login password (using a recovery key)",
         "https://support.apple.com/en-us/102633"),
        ("Volume encryption with FileVault in macOS",
         "https://support.apple.com/guide/security/volume-encryption-with-filevault-sec4c6dc1b6e/web"),
        ("Manage FileVault with device management",
         "https://support.apple.com/guide/deployment/manage-filevault-with-mdm-dep0a2cb7686/web"),
    ]

    convenience init() {
        let window = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 560, height: 560),
            styleMask: [.titled, .closable, .resizable, .miniaturizable],
            backing: .buffered,
            defer: false)
        window.title = "AssetBee Drone Help"
        window.isReleasedWhenClosed = false
        window.minSize = NSSize(width: 420, height: 320)
        self.init(window: window)

        let scrollView = NSScrollView(frame: window.contentView!.bounds)
        scrollView.autoresizingMask = [.width, .height]
        scrollView.hasVerticalScroller = true
        scrollView.drawsBackground = false

        let textView = NSTextView(frame: scrollView.bounds)
        textView.autoresizingMask = [.width]
        textView.isEditable = false
        textView.isSelectable = true
        textView.drawsBackground = false
        textView.textContainerInset = NSSize(width: 20, height: 20)
        textView.linkTextAttributes = [
            .foregroundColor: NSColor.linkColor,
            .underlineStyle: NSUnderlineStyle.single.rawValue,
            .cursor: NSCursor.pointingHand,
        ]
        textView.textStorage?.setAttributedString(Self.makeContent())

        scrollView.documentView = textView
        window.contentView = scrollView
    }

    func present() {
        NSApp.activate(ignoringOtherApps: true)
        if window?.isVisible != true {
            window?.center()
        }
        showWindow(nil)
        window?.makeKeyAndOrderFront(nil)
    }

    private static func makeContent() -> NSAttributedString {
        let content = NSMutableAttributedString()

        func heading(_ text: String) {
            content.append(NSAttributedString(
                string: text + "\n",
                attributes: [
                    .font: NSFont.boldSystemFont(ofSize: 15),
                    .foregroundColor: NSColor.labelColor,
                ]))
        }

        func body(_ text: String) {
            let paragraph = NSMutableParagraphStyle()
            paragraph.paragraphSpacing = 10
            content.append(NSAttributedString(
                string: text + "\n",
                attributes: [
                    .font: NSFont.systemFont(ofSize: 13),
                    .foregroundColor: NSColor.labelColor,
                    .paragraphStyle: paragraph,
                ]))
        }

        func link(_ title: String, _ url: String) {
            content.append(NSAttributedString(
                string: "• ",
                attributes: [.font: NSFont.systemFont(ofSize: 13), .foregroundColor: NSColor.labelColor]))
            content.append(NSAttributedString(
                string: title,
                attributes: [.font: NSFont.systemFont(ofSize: 13), .link: URL(string: url)!]))
            content.append(NSAttributedString(string: "\n", attributes: [.font: NSFont.systemFont(ofSize: 13)]))
        }

        heading("AssetBee Drone")
        body("AssetBee Drone is a background service that sends this Mac's hardware, software and " +
             "security details to AssetBee. The menu-bar icon shows when it last synced and lets you " +
             "sync now, check for updates, or start the service if it has stopped.")

        heading("FileVault recovery key")
        body("FileVault encrypts this Mac's startup disk. The recovery key is a 24-character code that " +
             "can unlock the disk if the login password is forgotten. Each Mac has only one valid " +
             "recovery key at a time.")

        heading("How AssetBee Drone backs up the key")
        body("macOS never lets apps read the current recovery key. To give AssetBee a working copy, " +
             "AssetBee Drone asks macOS to create a new recovery key, using the name and password of a " +
             "user who can unlock this Mac, and saves the new key to AssetBee. The previous recovery " +
             "key stops working at that moment.")

        heading("Why System Settings shows a different key")
        body("When FileVault is turned on, macOS saves a copy of the recovery key it created so it can be " +
             "shown later in System Settings > Privacy & Security > FileVault and in the Passwords app " +
             "(synced through iCloud Keychain). macOS does not update that saved copy when the key is " +
             "changed by AssetBee Drone or by your organization's device management.")
        body("After AssetBee Drone backs up the key, the key shown in System Settings and the Passwords " +
             "app is out of date and will not unlock this Mac. The valid key is the one saved in " +
             "AssetBee. Ask your AssetBee administrator for it if you ever need it.")

        heading("If the key is changed somewhere else")
        body("If the recovery key is reset in System Settings or by device management after AssetBee " +
             "Drone backed it up, the copy in AssetBee is the one that is out of date. Choose " +
             "\"Reset FileVault Recovery Key…\" from the AssetBee Drone menu-bar icon to save a new " +
             "key to AssetBee.")

        heading("Using the recovery key")
        body("At the FileVault login screen, press Option-Shift-Return to show the recovery key field, " +
             "or follow the password reset options. A recovery key never contains the letters I or S " +
             "or the numbers 1 or 0.")

        heading("Apple Support")
        for entry in appleLinks {
            link(entry.title, entry.url)
        }

        return content
    }
}
