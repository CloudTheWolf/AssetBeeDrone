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
}

final class AppDelegate: NSObject, NSApplicationDelegate {
    private var statusItem: NSStatusItem!
    private var refreshTimer: Timer?
    private var startedAt = Date()
    private var lastServiceVersion: String?

    private let lastSyncItem = NSMenuItem(title: "Last sync: …", action: nil, keyEquivalent: "")
    private let syncNowItem = NSMenuItem(title: "Sync Now", action: #selector(syncNow), keyEquivalent: "")
    private let checkUpdatesItem = NSMenuItem(title: "Check for Updates", action: #selector(checkUpdates), keyEquivalent: "")
    private let installUpdateItem = NSMenuItem(title: "Install Update", action: #selector(installUpdate), keyEquivalent: "")
    private let aboutItem = NSMenuItem(title: "About", action: #selector(showAbout), keyEquivalent: "")
    private let quitItem = NSMenuItem(title: "Quit", action: #selector(quitTray), keyEquivalent: "q")

    func applicationDidFinishLaunching(_ notification: Notification) {
        lastSyncItem.isEnabled = false
        installUpdateItem.isHidden = true

        let menu = NSMenu()
        menu.addItem(lastSyncItem)
        menu.addItem(NSMenuItem.separator())
        menu.addItem(syncNowItem)
        menu.addItem(checkUpdatesItem)
        menu.addItem(installUpdateItem)
        menu.addItem(NSMenuItem.separator())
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
        let service = status?.serviceVersion ?? "…"
        let tray = Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "1.0"
        let alert = NSAlert()
        alert.messageText = "AssetBee Drone"
        alert.informativeText = "Service: \(service)\nMenu bar: \(tray)\n\nInventory agent for AssetBee."
        alert.alertStyle = .informational
        if let url = Bundle.main.url(forResource: "logo", withExtension: "png"),
           let icon = NSImage(contentsOf: url) {
            alert.icon = icon
        }
        NSApp.activate(ignoringOtherApps: true)
        alert.runModal()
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

        if !alive {
            lastSyncItem.title = "Last sync: service not running"
            syncNowItem.isEnabled = false
            checkUpdatesItem.isEnabled = false
            installUpdateItem.isHidden = true
            statusItem.button?.toolTip = "AssetBee Drone (service not running)"
            return
        }

        syncNowItem.isEnabled = !(status?.busy == true || status?.running == true)
        checkUpdatesItem.isEnabled = true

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

    private func loadTrayIcon() -> NSImage? {
        guard let url = Bundle.main.url(forResource: "logo", withExtension: "png"),
              let image = NSImage(contentsOf: url) else {
            return nil
        }
        let size = NSSize(width: 18, height: 18)
        image.size = size
        // Keep brand colors in the menu bar (not a monochrome template).
        image.isTemplate = false
        return image
    }
}

let app = NSApplication.shared
let delegate = AppDelegate()
app.delegate = delegate
app.setActivationPolicy(.accessory)
app.run()
