import AppKit
import Foundation

/// Minimal menu-bar companion for AssetBee Drone on macOS.
/// Talks to the LaunchDaemon via the same file IPC as the Windows tray
/// (/var/lib/AssetBee/Drone/status.json + *.request).

private let ipcDirectory = "/var/lib/AssetBee/Drone"
private let statusPath = ipcDirectory + "/status.json"
private let syncRequestPath = ipcDirectory + "/sync.request"
private let checkUpdateRequestPath = ipcDirectory + "/checkupdate.request"
private let installRequestPath = ipcDirectory + "/install.request"
private let fileVaultRequestPath = ipcDirectory + "/filevault.request"
private let fileVaultRequestTimeout: TimeInterval = 150
private let trayBundleIdentifier = "com.assetbee.drone.tray"
private let daemonLabel = "com.assetbee.drone"
private let daemonPlistPath = "/Library/LaunchDaemons/com.assetbee.drone.plist"
private let daemonPlistSourcePath = "/Library/AssetBee/Drone/com.assetbee.drone.plist"
private let fileVaultAutoPromptedDefaultsKey = "FileVaultKeyPromptShown"
private let backUpFileVaultTitle = "Back Up FileVault Recovery Key…"
private let resetFileVaultTitle = "Reset FileVault Recovery Key…"
private let staleSettingsKeyNotice =
    "Afterwards, the recovery key shown in System Settings and the Passwords app will be out of date. " +
    "The valid key will be the one saved in AssetBee."

private struct TrayStatus: Decodable {
    var lastSuccessUtc: String?
    var lastError: String?
    var running: Bool?
    var busy: Bool?
    var message: String?
    var serviceAliveUtc: String?
    var updateAvailable: Bool?
    var updateVersion: String?
    var updateState: String?
    var quitTray: Bool?
    var serviceVersion: String?
    var lastUpdateCheckMessage: String?
    var fileVaultEnabled: Bool?
    var fileVaultKeyStored: Bool?
    var fileVaultBusy: Bool?
    var fileVaultResult: String?
    var fileVaultResultUtc: String?
    var fileVaultResultSucceeded: Bool?
}

private struct PendingFileVaultRequest {
    let submittedAt: Date
    let credentialsURL: URL
}

final class AppDelegate: NSObject, NSApplicationDelegate {
    private var statusItem: NSStatusItem!
    private var refreshTimer: Timer?
    private var startedAt = Date()
    private var lastServiceVersion: String?
    private var pendingFileVault: PendingFileVaultRequest?
    private var startingService = false
    private var fileVaultKeyStored = false
    private var fileVaultAutoPromptScheduled = false
    private lazy var helpWindow = HelpWindowController()

    private let lastSyncItem = NSMenuItem(title: "Last sync: …", action: nil, keyEquivalent: "")
    private let startServiceItem = NSMenuItem(title: "Start Service…", action: #selector(startService), keyEquivalent: "")
    private let syncNowItem = NSMenuItem(title: "Sync Now", action: #selector(syncNow), keyEquivalent: "")
    private let checkUpdatesItem = NSMenuItem(title: "Check for Updates", action: #selector(checkUpdates), keyEquivalent: "")
    private let installUpdateItem = NSMenuItem(title: "Install Update", action: #selector(installUpdate), keyEquivalent: "")
    private let fileVaultItem = NSMenuItem(title: backUpFileVaultTitle, action: #selector(backUpFileVaultKey), keyEquivalent: "")
    private let helpItem = NSMenuItem(title: "Help…", action: #selector(showHelp), keyEquivalent: "")
    private let aboutItem = NSMenuItem(title: "About", action: #selector(showAbout), keyEquivalent: "")
    private let quitItem = NSMenuItem(title: "Quit", action: #selector(quitTray), keyEquivalent: "q")

    func applicationDidFinishLaunching(_ notification: Notification) {
        lastSyncItem.isEnabled = false
        installUpdateItem.isHidden = true
        fileVaultItem.isHidden = true
        startServiceItem.isHidden = true

        let menu = NSMenu()
        menu.addItem(lastSyncItem)
        menu.addItem(startServiceItem)
        menu.addItem(NSMenuItem.separator())
        menu.addItem(syncNowItem)
        menu.addItem(checkUpdatesItem)
        menu.addItem(installUpdateItem)
        menu.addItem(fileVaultItem)
        menu.addItem(NSMenuItem.separator())
        menu.addItem(helpItem)
        menu.addItem(aboutItem)
        menu.addItem(quitItem)

        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        if let button = statusItem.button {
            button.toolTip = "AssetBee Drone"
            if let image = loadTrayIcon() {
                button.image = image
                button.title = ""
            } else {
                button.title = "AB"
            }
        }
        statusItem.menu = menu

        refreshStatus()
        refreshTimer = Timer.scheduledTimer(withTimeInterval: 1.0, repeats: true) { [weak self] _ in
            self?.refreshStatus()
        }
    }

    @objc private func syncNow() {
        touch(syncRequestPath)
    }

    @objc private func checkUpdates() {
        touch(checkUpdateRequestPath)
    }

    @objc private func installUpdate() {
        touch(installRequestPath)
    }

    @objc private func showAbout() {
        let status = readStatus()
        let alive = isServiceAlive(status)
        let service = alive ? (status?.serviceVersion ?? "running") : "not running"
        let tray = Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "1.0"
        let alert = makeAlert()
        alert.messageText = "AssetBee Drone"
        alert.informativeText = "Service: \(service)\nMenu bar: \(tray)\n\nInventory agent for AssetBee."
        alert.addButton(withTitle: "OK")
        if !alive {
            alert.addButton(withTitle: startingService ? "Starting Service…" : "Start Service")
            alert.buttons[1].isEnabled = !startingService
        }
        if alert.runModal() == .alertSecondButtonReturn {
            startService()
        }
    }

    /// The LaunchDaemon runs as root, so starting it needs an administrator password.
    @objc private func startService() {
        guard !startingService else { return }
        startingService = true
        startServiceItem.isEnabled = false

        let command =
            "[ -f \(daemonPlistPath) ] || /usr/bin/install -o root -g wheel -m 0644 \(daemonPlistSourcePath) \(daemonPlistPath); " +
            "/bin/launchctl bootstrap system \(daemonPlistPath) 2>/dev/null; " +
            "/bin/launchctl enable system/\(daemonLabel) && /bin/launchctl kickstart -k system/\(daemonLabel)"
        let script =
            "do shell script \"\(command)\" with administrator privileges " +
            "with prompt \"AssetBee Drone needs to start its background service.\""

        DispatchQueue.global(qos: .userInitiated).async {
            let process = Process()
            process.executableURL = URL(fileURLWithPath: "/usr/bin/osascript")
            process.arguments = ["-e", script]
            let errorPipe = Pipe()
            process.standardError = errorPipe
            process.standardOutput = FileHandle.nullDevice

            var failure: String?
            do {
                try process.run()
                process.waitUntilExit()
                let errorText = String(
                    data: errorPipe.fileHandleForReading.readDataToEndOfFile(),
                    encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
                // -128 is the user pressing Cancel on the password prompt.
                if process.terminationStatus != 0 && !errorText.contains("-128") {
                    failure = errorText.isEmpty ? "launchctl exited with status \(process.terminationStatus)." : errorText
                }
            } catch {
                failure = error.localizedDescription
            }

            DispatchQueue.main.async {
                self.startingService = false
                self.startServiceItem.isEnabled = true
                self.refreshStatus()
                if let failure {
                    let alert = self.makeAlert()
                    alert.alertStyle = .warning
                    alert.messageText = "Could not start the AssetBee Drone service"
                    alert.informativeText = failure
                    alert.runModal()
                }
            }
        }
    }

    @objc private func backUpFileVaultKey() {
        promptForFileVaultKey(automatic: false)
    }

    @objc private func showHelp() {
        helpWindow.present()
    }

    private func promptForFileVaultKey(automatic: Bool) {
        guard pendingFileVault == nil else { return }

        let alert = makeAlert()
        if fileVaultKeyStored {
            alert.messageText = "Reset FileVault Recovery Key"
            alert.informativeText =
                "AssetBee Drone will create a new FileVault recovery key and send it to AssetBee. " +
                "The current recovery key, including the one already saved in AssetBee, will stop working.\n\n" +
                staleSettingsKeyNotice + "\n\n" +
                "Enter the name and password of a user who can unlock this Mac."
        } else {
            alert.messageText = "Back Up FileVault Recovery Key"
            alert.informativeText =
                (automatic ? "FileVault is turned on, but AssetBee does not have this Mac's recovery key yet.\n\n" : "") +
                "macOS does not allow the current recovery key to be read, so AssetBee Drone will " +
                "create a new one and send it to AssetBee. The old recovery key will stop working.\n\n" +
                staleSettingsKeyNotice + "\n\n" +
                "Enter the name and password of a user who can unlock this Mac." +
                (automatic ? "\n\nYou can do this later from the AssetBee Drone menu-bar icon." : "")
        }

        let userField = NSTextField(frame: NSRect(x: 0, y: 30, width: 280, height: 24))
        userField.placeholderString = "User name"
        userField.stringValue = NSUserName()
        let passwordField = NSSecureTextField(frame: NSRect(x: 0, y: 0, width: 280, height: 24))
        passwordField.placeholderString = "Password"
        let fields = NSView(frame: NSRect(x: 0, y: 0, width: 280, height: 54))
        fields.addSubview(userField)
        fields.addSubview(passwordField)
        alert.accessoryView = fields
        alert.addButton(withTitle: "Create Key")
        alert.addButton(withTitle: automatic ? "Not Now" : "Cancel")
        alert.addButton(withTitle: "Help…")
        alert.window.initialFirstResponder = passwordField

        let response = alert.runModal()
        if response == .alertThirdButtonReturn {
            showHelp()
            return
        }
        guard response == .alertFirstButtonReturn else { return }

        let user = userField.stringValue.trimmingCharacters(in: .whitespaces)
        let password = passwordField.stringValue
        guard !user.isEmpty, !password.isEmpty else {
            showFileVaultResult("A user name and password are required.")
            return
        }

        do {
            pendingFileVault = try submitFileVaultRequest(user: user, password: password)
            fileVaultItem.isEnabled = false
            fileVaultItem.title = "Creating FileVault Recovery Key…"
        } catch {
            showFileVaultResult("Could not send the request to the AssetBee Drone service. \(error.localizedDescription)")
        }
    }

    /// Credentials go in a file only this user can read (in the per-user temp folder); the
    /// root service reads it, passes it to fdesetup, and deletes it.
    private func submitFileVaultRequest(user: String, password: String) throws -> PendingFileVaultRequest {
        let credentials = try PropertyListSerialization.data(
            fromPropertyList: ["Username": user, "Password": password],
            format: .xml,
            options: 0)
        let credentialsURL = FileManager.default.temporaryDirectory
            .appendingPathComponent("assetbee-filevault-\(UUID().uuidString).plist")
        guard FileManager.default.createFile(
            atPath: credentialsURL.path,
            contents: credentials,
            attributes: [.posixPermissions: 0o600]) else {
            throw CocoaError(.fileWriteUnknown)
        }

        do {
            let request = try JSONSerialization.data(withJSONObject: ["credentialsPath": credentialsURL.path])
            try request.write(to: URL(fileURLWithPath: fileVaultRequestPath), options: .atomic)
        } catch {
            try? FileManager.default.removeItem(at: credentialsURL)
            throw error
        }

        return PendingFileVaultRequest(submittedAt: Date(), credentialsURL: credentialsURL)
    }

    private func checkPendingFileVault(_ status: TrayStatus?) {
        guard let pending = pendingFileVault else { return }

        var message: String?
        var succeeded = false
        if let result = status?.fileVaultResult,
           let resultUtc = status?.fileVaultResultUtc,
           let date = parseIso8601(resultUtc),
           date >= pending.submittedAt.addingTimeInterval(-1) {
            message = result
            succeeded = status?.fileVaultResultSucceeded == true
        } else if Date().timeIntervalSince(pending.submittedAt) > fileVaultRequestTimeout {
            message = "The AssetBee Drone service did not respond. Make sure it is running and try again."
        }

        guard let message else { return }
        try? FileManager.default.removeItem(at: pending.credentialsURL)
        pendingFileVault = nil
        fileVaultItem.title = fileVaultKeyStored ? resetFileVaultTitle : backUpFileVaultTitle
        if succeeded {
            showFileVaultSaved()
        } else {
            showFileVaultResult(message)
        }
    }

    private func showFileVaultSaved() {
        let alert = makeAlert()
        alert.messageText = "FileVault Recovery Key Saved"
        alert.informativeText =
            "A new FileVault recovery key was created and saved to AssetBee.\n\n" +
            "The recovery key shown in System Settings > Privacy & Security > FileVault and in the " +
            "Passwords app is now out of date and will not unlock this Mac. macOS does not update " +
            "that copy when the key changes.\n\n" +
            "If you ever need the recovery key, ask your AssetBee administrator."
        alert.addButton(withTitle: "OK")
        alert.addButton(withTitle: "Learn More…")
        if alert.runModal() == .alertSecondButtonReturn {
            showHelp()
        }
    }

    /// Ask once, as soon as the service reports FileVault is on without a stored key,
    /// instead of waiting for the user to find the menu item. Declining leaves the
    /// menu item as the way back.
    private func promptForFileVaultKeyOnFirstRun(_ status: TrayStatus?) {
        guard !fileVaultAutoPromptScheduled,
              pendingFileVault == nil,
              status?.fileVaultEnabled == true,
              status?.fileVaultKeyStored == false,
              status?.fileVaultBusy != true,
              !UserDefaults.standard.bool(forKey: fileVaultAutoPromptedDefaultsKey) else {
            return
        }
        fileVaultAutoPromptScheduled = true
        UserDefaults.standard.set(true, forKey: fileVaultAutoPromptedDefaultsKey)
        DispatchQueue.main.async { [weak self] in
            self?.promptForFileVaultKey(automatic: true)
        }
    }

    private func showFileVaultResult(_ message: String) {
        let alert = makeAlert()
        alert.messageText = "FileVault Recovery Key"
        alert.informativeText = message
        alert.addButton(withTitle: "OK")
        alert.addButton(withTitle: "Help…")
        if alert.runModal() == .alertSecondButtonReturn {
            showHelp()
        }
    }

    private func makeAlert() -> NSAlert {
        let alert = NSAlert()
        alert.alertStyle = .informational
        if let url = Bundle.main.url(forResource: "logo", withExtension: "png"),
           let icon = NSImage(contentsOf: url) {
            alert.icon = icon
        }
        NSApp.activate(ignoringOtherApps: true)
        return alert
    }

    @objc private func quitTray() {
        NSApp.terminate(nil)
    }

    private func refreshStatus() {
        let status = readStatus()
        let alive = isServiceAlive(status)

        if let status, (status.quitTray == true), Date().timeIntervalSince(startedAt) > 15 {
            NSApp.terminate(nil)
            return
        }

        checkPendingFileVault(status)

        startServiceItem.isHidden = alive
        statusItem.button?.appearsDisabled = !alive
        if !alive {
            lastSyncItem.title = "Last sync: service not running"
            syncNowItem.isEnabled = false
            checkUpdatesItem.isEnabled = false
            installUpdateItem.isHidden = true
            fileVaultItem.isHidden = pendingFileVault == nil
            statusItem.button?.toolTip = "AssetBee Drone (service not running)"
            return
        }

        syncNowItem.isEnabled = !(status?.busy == true || status?.running == true)
        checkUpdatesItem.isEnabled = true

        // Stays in the menu once a key is stored so the user can rotate it again.
        fileVaultKeyStored = status?.fileVaultKeyStored == true
        fileVaultItem.isHidden = status?.fileVaultEnabled != true && pendingFileVault == nil
        fileVaultItem.isEnabled = pendingFileVault == nil && status?.fileVaultBusy != true
        if pendingFileVault == nil {
            fileVaultItem.title = fileVaultKeyStored ? resetFileVaultTitle : backUpFileVaultTitle
        }
        promptForFileVaultKeyOnFirstRun(status)

        if let last = status?.lastSuccessUtc, let date = parseIso8601(last) {
            let formatter = RelativeDateTimeFormatter()
            formatter.unitsStyle = .full
            lastSyncItem.title = "Last sync: \(formatter.localizedString(for: date, relativeTo: Date()))"
        } else {
            lastSyncItem.title = "Last sync: never"
        }

        let updateAvailable = status?.updateAvailable == true
        installUpdateItem.isHidden = !updateAvailable
        installUpdateItem.isEnabled = updateAvailable
        if let version = status?.updateVersion, !version.isEmpty {
            installUpdateItem.title = "Install Update (\(version))"
        } else {
            installUpdateItem.title = "Install Update"
        }

        var tip = "AssetBee Drone"
        if let version = status?.serviceVersion {
            tip += " \(version)"
            lastServiceVersion = version
        }
        if let message = status?.message, !message.isEmpty {
            tip += " — \(message)"
        }
        statusItem.button?.toolTip = tip
    }

    private func readStatus() -> TrayStatus? {
        guard let data = try? Data(contentsOf: URL(fileURLWithPath: statusPath)),
              !data.isEmpty else {
            return nil
        }
        return try? JSONDecoder().decode(TrayStatus.self, from: data)
    }

    private func isServiceAlive(_ status: TrayStatus?) -> Bool {
        guard let alive = status?.serviceAliveUtc, let date = parseIso8601(alive) else {
            return false
        }
        return Date().timeIntervalSince(date) <= 5
    }

    private func parseIso8601(_ value: String) -> Date? {
        let withFractional = ISO8601DateFormatter()
        withFractional.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        if let date = withFractional.date(from: value) {
            return date
        }
        let plain = ISO8601DateFormatter()
        plain.formatOptions = [.withInternetDateTime]
        return plain.date(from: value)
    }

    private func touch(_ path: String) {
        try? FileManager.default.createDirectory(
            atPath: ipcDirectory,
            withIntermediateDirectories: true)
        FileManager.default.createFile(atPath: path, contents: Data(), attributes: nil)
    }

    // logo.png as a template image: the logo's dark linework becomes ink and its light
    // fills drop out, so macOS tints it for light/dark menu bars and the highlighted state.
    private func loadTrayIcon() -> NSImage? {
        guard let url = Bundle.main.url(forResource: "logo", withExtension: "png"),
              let logo = NSImage(contentsOf: url),
              let source = logo.cgImage(forProposedRect: nil, context: nil, hints: nil) else {
            return nil
        }

        let width = source.width
        let height = source.height
        guard let context = CGContext(
            data: nil, width: width, height: height, bitsPerComponent: 8,
            bytesPerRow: width * 4, space: CGColorSpaceCreateDeviceRGB(),
            bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue),
              let data = context.data else {
            return nil
        }
        context.draw(source, in: CGRect(x: 0, y: 0, width: width, height: height))

        let pixels = data.bindMemory(to: UInt8.self, capacity: width * height * 4)
        for i in stride(from: 0, to: width * height * 4, by: 4) {
            let alpha = Double(pixels[i + 3]) / 255
            guard alpha > 0 else { continue }
            let luminance = (0.299 * Double(pixels[i]) + 0.587 * Double(pixels[i + 1]) +
                             0.114 * Double(pixels[i + 2])) / 255 / alpha
            let ink = min(1, max(0, (0.7 - luminance) / 0.2)) * alpha
            pixels[i] = 0
            pixels[i + 1] = 0
            pixels[i + 2] = 0
            pixels[i + 3] = UInt8((ink * 255).rounded())
        }

        guard let output = context.makeImage() else {
            return nil
        }
        let image = NSImage(cgImage: output, size: NSSize(width: 18, height: 18))
        image.isTemplate = true
        image.accessibilityDescription = "AssetBee Drone"
        return image
    }
}

// Opening the app from /Applications while the LaunchAgent copy is running would
// otherwise add a second menu-bar icon. Exit 0 so launchd's KeepAlive does not respawn.
let otherInstances = NSRunningApplication
    .runningApplications(withBundleIdentifier: trayBundleIdentifier)
    .filter { $0.processIdentifier != ProcessInfo.processInfo.processIdentifier }
if !otherInstances.isEmpty {
    exit(0)
}

let app = NSApplication.shared
let delegate = AppDelegate()
app.delegate = delegate
app.setActivationPolicy(.accessory)
app.run()
