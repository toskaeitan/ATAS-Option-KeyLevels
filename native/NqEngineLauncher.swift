import AppKit

struct EngineLocation {
    let root: String
    let python: String
    static var current: EngineLocation? {
        let args = CommandLine.arguments
        if args.count == 3 { return EngineLocation(root: args[1], python: args[2]) }
        guard let root = Bundle.main.object(forInfoDictionaryKey: "ChronoEngineRoot") as? String,
              let python = Bundle.main.object(forInfoDictionaryKey: "ChronoPython") as? String else { return nil }
        return EngineLocation(root: root, python: python)
    }
}

// The API key lives in one local Keychain item and transient process memory only.
// Closing the window hides it; explicit Quit ends the owned engine process.
final class Launcher: NSObject, NSApplicationDelegate, NSWindowDelegate {
    var window: NSWindow!
    let keyField = NSSecureTextField()
    let status = NSTextField(wrappingLabelWithString: "")
    let start = NSButton(title: "保存并启动", target: nil, action: nil)
    let keyState = NSTextField(labelWithString: "首次输入并保存即可")
    let credentials: OPRAKeyStore
    let engineLocation: EngineLocation?
    var child: Process?
    var timer: Timer?
    var statusItem: NSStatusItem?
    var startItem: NSMenuItem?, stopItem: NSMenuItem?
    var savedKeyAvailable = false
    var polls = 0
    var reopenObserver: NSObjectProtocol?

    init(credentials: OPRAKeyStore = OPRAKeyStore(), engineLocation: EngineLocation? = .current) {
        self.credentials = credentials; self.engineLocation = engineLocation; super.init()
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        configureMenus()
        window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 480, height: 300),
                          styleMask: [.titled, .closable, .miniaturizable], backing: .buffered, defer: false)
        window.title = "Chrono · NQ 期权引擎"
        window.delegate = self
        window.isReleasedWhenClosed = false
        window.center()
        let view = window.contentView!
        func label(_ text: String, _ y: CGFloat, _ height: CGFloat, _ size: CGFloat) {
            let item = NSTextField(wrappingLabelWithString: text)
            item.frame = NSRect(x: 28, y: y, width: 424, height: height)
            item.font = .systemFont(ofSize: size)
            view.addSubview(item)
        }
        label("NDXP → NQ / MNQ", 245, 28, 21)
        label("只需输入一次，安全保存到本机钥匙串。关闭窗口后继续在菜单栏运行。", 194, 42, 13)
        keyField.frame = NSRect(x: 28, y: 151, width: 424, height: 28)
        keyField.placeholderString = "Databento OPRA API key"
        keyField.setAccessibilityLabel("Databento OPRA API key（密码输入）")
        view.addSubview(keyField)
        label("历史费用上限 $0.00 · 菜单栏 NQ → 退出引擎 才会停止服务", 119, 22, 11)
        status.frame = NSRect(x: 28, y: 60, width: 424, height: 48)
        status.font = .systemFont(ofSize: 12)
        status.textColor = .secondaryLabelColor
        status.stringValue = "首次粘贴 key；以后打开会自动读取，不回填输入框。"
        view.addSubview(status)
        start.frame = NSRect(x: 304, y: 18, width: 150, height: 32)
        start.bezelStyle = .rounded
        start.target = self
        start.action = #selector(launch)
        start.keyEquivalent = "\r"
        view.addSubview(start)
        keyState.frame = NSRect(x: 28, y: 21, width: 270, height: 24)
        keyState.font = .systemFont(ofSize: 11)
        keyState.textColor = .secondaryLabelColor
        view.addSubview(keyState)
        showWindow()
        startSavedKey()
    }

    func configureMenus() {
        func item(_ title: String, _ action: Selector) -> NSMenuItem {
            let i = NSMenuItem(title: title, action: action, keyEquivalent: ""); i.target = self; return i
        }
        let menu = NSMenu(); menu.autoenablesItems = false
        menu.addItem(item("显示引擎窗口", #selector(showWindow)))
        startItem = item("启动引擎", #selector(launch)); menu.addItem(startItem!)
        stopItem = item("停止引擎", #selector(stopEngine)); menu.addItem(stopItem!)
        menu.addItem(.separator())
        menu.addItem(item("更换 API key…", #selector(changeKey)))
        menu.addItem(item("移除保存的 API key", #selector(forgetKey)))
        menu.addItem(.separator())
        let quit = item("退出引擎", #selector(quitEngine)); quit.keyEquivalent = "q"
        menu.addItem(quit)
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        statusItem?.button?.title = "NQ"
        statusItem?.button?.toolTip = "Chrono NQ 期权引擎"
        statusItem?.menu = menu
        let main = NSMenu(), appMenu = NSMenu(), root = NSMenuItem()
        appMenu.addItem(item("显示引擎窗口", #selector(showWindow)))
        let appQuit = item("退出引擎", #selector(quitEngine)); appQuit.keyEquivalent = "q"
        appMenu.addItem(appQuit); root.submenu = appMenu; main.addItem(root); NSApp.mainMenu = main
        reopenObserver = DistributedNotificationCenter.default().addObserver(
            forName: NSNotification.Name("com.chrono.atas-option-keylevels.nq-engine.reopen"), object: nil, queue: .main
        ) { [weak self] _ in self?.showWindow() }
        updateControls()
    }

    @objc func showWindow() {
        window?.makeKeyAndOrderFront(nil)
        if child == nil && !savedKeyAvailable { window?.makeFirstResponder(keyField) }
        NSApp.activate(ignoringOtherApps: true)
    }

    func startSavedKey() {
        guard child == nil else { return }
        do {
            guard let key = try credentials.load() else {
                savedKeyAvailable = false
                updateControls(); showWindow(); status.stringValue = "请先粘贴 API key，保存后下次会自动读取。"; return
            }
            savedKeyAvailable = true
            startEngine(key: key)
        } catch { keyStoreError(error) }
    }

    @objc func launch() {
        guard child == nil else { return }
        var key = keyField.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
        keyField.stringValue = ""
        if key.isEmpty { startSavedKey(); return }
        do {
            try credentials.save(key)
            savedKeyAvailable = true
            startEngine(key: key)
        } catch { keyStoreError(error) }
        key = ""
    }

    func keyStoreError(_ error: Error) {
        let code = (error as? KeyStoreFailure)?.status ?? -1
        status.stringValue = "无法访问本机钥匙串（\(code)）。请解锁或允许访问后重试；不会保存为明文。"
        updateControls()
        showWindow()
    }

    func startEngine(key: String) {
        guard child == nil else { return }
        guard !key.isEmpty else { status.stringValue = "请先粘贴 API key。"; return }
        guard let location = engineLocation else {
            status.stringValue = "请通过 launch-engine-nq.command 准备启动器。"; return
        }
        let root = URL(fileURLWithPath: location.root)
        let process = Process()
        process.executableURL = URL(fileURLWithPath: location.python)
        let data = FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent(".local/share/atas-option-keylevels").path
        process.arguments = ["-W", "ignore", root.appendingPathComponent("engine/server.py").path,
                             "--underlying", "NDXP", "--host", "127.0.0.1", "--port", "47616",
                             "--env", "", "--data", data, "--max-cost", "0",
                             "--license-dir", root.appendingPathComponent("engine/public-license").path]
        var environment = ProcessInfo.processInfo.environment
        environment.removeValue(forKey: "PYTHONPATH")
        environment["DATABENTO_OPRA_API_KEY"] = key
        environment["PYTHONUNBUFFERED"] = "1"
        process.environment = environment
        process.standardInput = FileHandle.nullDevice
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        process.terminationHandler = { [weak self] finished in
            DispatchQueue.main.async {
                // A delayed old exit cannot discard a replacement child or its timer.
                guard let self = self, self.child === finished else { return }
                self.timer?.invalidate(); self.timer = nil; self.child = nil
                self.status.stringValue = "引擎已退出；key 仍保存在钥匙串，可重新启动或从菜单更换。"
                self.updateControls()
            }
        }
        do {
            try process.run()
            child = process
            status.stringValue = "正在启动 NDXP 引擎…"
            polls = 0
            timer = Timer.scheduledTimer(withTimeInterval: 2, repeats: true) { [weak self] _ in self?.checkHealth() }
        } catch { status.stringValue = "无法启动 Python 引擎。请检查启动器的 Python 路径。" }
        // Foundation forbids changing Process configuration after run(). Its
        // environment remains in this owned Process's memory until it is released.
        environment.removeValue(forKey: "DATABENTO_OPRA_API_KEY")
        updateControls()
    }

    func updateControls() {
        let running = child != nil
        keyField.isEnabled = !running
        start.isEnabled = !running
        start.title = savedKeyAvailable ? "启动引擎" : "保存并启动"
        keyState.stringValue = savedKeyAvailable ? "API key 已保存到本机钥匙串" : "首次输入并保存即可"
        startItem?.isEnabled = !running
        stopItem?.isEnabled = running
    }

    func checkHealth() {
        guard let requestedChild = child, requestedChild.isRunning else { return }
        polls += 1
        let url = URL(string: "http://127.0.0.1:47616/v1/health")!
        var request = URLRequest(url: url); request.timeoutInterval = 2
        let config = URLSessionConfiguration.ephemeral; config.connectionProxyDictionary = [:]
        let session = URLSession(configuration: config)
        session.dataTask(with: request) { [weak self] data, response, _ in
            defer { session.finishTasksAndInvalidate() }
            DispatchQueue.main.async {
                guard let self = self, self.child === requestedChild, requestedChild.isRunning else { return }
                guard let data = data, let http = response as? HTTPURLResponse, http.statusCode == 200,
                      let body = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else {
                    if self.polls > 15 { self.status.stringValue = "引擎尚未就绪，请检查运行环境。" }; return
                }
                guard EngineHealth.matches(body, pid: requestedChild.processIdentifier) else {
                    self.status.stringValue = "47616 端口上的服务不是本窗口的 NDXP 引擎，不能接管。"; return
                }
                self.status.stringValue = EngineHealth.text(body)
            }
        }.resume()
    }

    @objc func stopEngine() { stop(); status.stringValue = "引擎已停止；已保存的 key 会在下次启动时自动读取。" }
    @objc func changeKey() { stop(); showWindow(); window?.makeFirstResponder(keyField); status.stringValue = "粘贴新的 API key 并保存。保存成功前保留原钥匙串条目。" }
    @objc func forgetKey() {
        do { try credentials.remove(); savedKeyAvailable = false; stop(); status.stringValue = "已移除本机保存的 key。" }
        catch { keyStoreError(error) }
    }
    @objc func quitEngine() { NSApp.terminate(nil) }
    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool { showWindow(); return true }
    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply { stop(); return .terminateNow }
    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { false }
    func windowShouldClose(_ sender: NSWindow) -> Bool { sender.orderOut(nil); return false }
    func stop() {
        keyField.stringValue = ""
        timer?.invalidate(); timer = nil
        let owned = child
        child = nil
        if let owned = owned, owned.isRunning { owned.terminate(); owned.waitUntilExit() }
        updateControls()
    }
}

#if !LAUNCHER_TESTS
@main struct NqEngineApp {
    static func main() {
        // LaunchServices normally reopens one instance. Direct invocation also must
        // only wake an existing owner, before reading Keychain or spawning a child.
        let app = NSApplication.shared
        if let id = Bundle.main.bundleIdentifier,
           let existing = NSRunningApplication.runningApplications(withBundleIdentifier: id)
            .first(where: { $0.processIdentifier != ProcessInfo.processInfo.processIdentifier }) {
            DistributedNotificationCenter.default().postNotificationName(
                NSNotification.Name("com.chrono.atas-option-keylevels.nq-engine.reopen"), object: nil, userInfo: nil, deliverImmediately: true)
            existing.activate(options: [])
            return
        }
        app.setActivationPolicy(.regular)
        let delegate = Launcher(); app.delegate = delegate
        withExtendedLifetime(delegate) { app.run() }
    }
}
#endif
