import AppKit

private final class TerminationGuard: NSObject, NSApplicationDelegate {
    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply { .terminateCancel }
}

@main struct LauncherLifecycleTests {
    static func main() throws {
        let app = NSApplication.shared
        app.setActivationPolicy(.prohibited)
        let guardDelegate = TerminationGuard()
        app.delegate = guardDelegate
        var failed = 0
        func check(_ ok: Bool, _ label: String) {
            print((ok ? "PASS: " : "FAIL: ") + label)
            if !ok { failed += 1 }
        }
        func sleeper() throws -> Process {
            let p = Process(); p.executableURL = URL(fileURLWithPath: "/bin/sleep")
            p.arguments = ["60"]; try p.run(); return p
        }
        let launcher = Launcher()
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 300, height: 200),
                              styleMask: [.titled, .closable], backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        window.delegate = launcher
        launcher.window = window
        let owned = try sleeper(), unrelated = try sleeper()
        defer {
            for p in [owned, unrelated] where p.isRunning { p.terminate(); p.waitUntilExit() }
        }
        launcher.child = owned
        check(!launcher.applicationShouldTerminateAfterLastWindowClosed(app), "last window does not quit background engine")
        window.performClose(nil)
        check(owned.isRunning, "closing actual launcher window retains owned engine")
        _ = launcher.applicationShouldTerminate(app)
        check(!owned.isRunning, "explicit quit stops owned engine")
        check(unrelated.isRunning, "quit never stops an unrelated process")
        // A real inert child uses the production spawn/callback paths, with no API or socket.
        let fixture = FileManager.default.temporaryDirectory.appendingPathComponent("chrono-launcher-fixture-" + UUID().uuidString)
        let engine = fixture.appendingPathComponent("engine")
        try FileManager.default.createDirectory(at: engine, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: fixture) }
        try "import time\ntime.sleep(60)\n".write(to: engine.appendingPathComponent("server.py"), atomically: true, encoding: .utf8)
        let testStore = OPRAKeyStore(service: "com.chrono.nq-engine.fixture." + UUID().uuidString)
        defer { try? testStore.remove() }
        let restart = Launcher(credentials: testStore, engineLocation: EngineLocation(root: fixture.path, python: "/usr/bin/python3"))
        restart.startEngine(key: "fixture-not-a-key")
        let first = restart.child!
        restart.stopEngine()
        restart.startEngine(key: "fixture-not-a-key")
        let replacement = restart.child!, replacementTimer = restart.timer!
        RunLoop.current.run(until: Date().addingTimeInterval(0.15))
        check(!first.isRunning && replacement.isRunning && restart.child === replacement,
              "old exit callback cannot discard replacement child")
        check(restart.timer === replacementTimer && replacementTimer.isValid,
              "old exit callback cannot cancel replacement health timer")
        check(!(replacement.arguments ?? []).contains("fixture-not-a-key"),
              "secret stays out of command-line arguments")
        restart.stop()
        try testStore.save("fixture-not-a-key")
        let reopened = Launcher(credentials: testStore, engineLocation: EngineLocation(root: fixture.path, python: "/usr/bin/python3"))
        reopened.startSavedKey()
        check(reopened.child?.isRunning == true && reopened.keyField.stringValue.isEmpty,
              "reopen starts from saved key without refilling the input")
        _ = reopened.applicationShouldTerminate(app)
        let retainedKey = try testStore.load()
        check(reopened.child == nil && retainedKey == "fixture-not-a-key",
              "explicit quit retains saved key for next launch")
        if failed > 0 { exit(1) }
        print("PASS: native launcher lifecycle (9 checks)")
    }
}
