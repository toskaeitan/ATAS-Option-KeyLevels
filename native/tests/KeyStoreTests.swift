import Foundation

@main struct KeyStoreTests {
    static func main() throws {
        // Only this independently named fake-secret item is ever touched by the test.
        let service = "com.chrono.nq-engine.fixture." + UUID().uuidString
        let first = OPRAKeyStore(service: service)
        defer { try? first.remove() }
        var failed = 0
        func check(_ ok: Bool, _ label: String) {
            print((ok ? "PASS: " : "FAIL: ") + label)
            if !ok { failed += 1 }
        }
        check(try first.load() == nil, "missing own item requests initial input")
        try first.save("fixture-not-a-provider-key")
        check(try first.load() == "fixture-not-a-provider-key", "saved key is reusable")
        let reopened = OPRAKeyStore(service: service)
        check(try reopened.load() == "fixture-not-a-provider-key", "new store instance reuses persisted item")
        try reopened.save("replacement-fixture")
        check(try first.load() == "replacement-fixture", "replace updates the same own item")
        let isolated = OPRAKeyStore(service: service + ".other")
        check(try isolated.load() == nil, "different service cannot read own saved item")
        try first.remove()
        check(try reopened.load() == nil, "forget removes only the saved own item")
        if failed > 0 { exit(1) }
        print("PASS: isolated real Keychain persistence (6 checks)")
    }
}
