import Foundation
import Security

struct KeyStoreFailure: Error {
    let status: OSStatus
}

/// Own generic-password item only. No credential enumeration, cloud sync or plaintext fallback.
final class OPRAKeyStore {
    static let service = "com.chrono.atas-option-keylevels.nq-engine.opra"
    private let service: String
    private let account = "DATABENTO_OPRA_API_KEY"

    init(service: String = OPRAKeyStore.service) { self.service = service }
    private var query: [String: Any] {
        [kSecClass as String: kSecClassGenericPassword,
         kSecAttrService as String: service,
         kSecAttrAccount as String: account,
         kSecAttrSynchronizable as String: false]
    }

    func load() throws -> String? {
        var request = query
        request[kSecReturnData as String] = true
        request[kSecMatchLimit as String] = kSecMatchLimitOne
        var result: CFTypeRef?
        let status = SecItemCopyMatching(request as CFDictionary, &result)
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess else { throw KeyStoreFailure(status: status) }
        guard let data = result as? Data, let value = String(data: data, encoding: .utf8), !value.isEmpty else {
            throw KeyStoreFailure(status: errSecDecode)
        }
        return value
    }

    func save(_ key: String) throws {
        guard !key.isEmpty else { throw KeyStoreFailure(status: errSecParam) }
        let data = Data(key.utf8)
        let update = [kSecValueData as String: data]
        var status = SecItemUpdate(query as CFDictionary, update as CFDictionary)
        if status == errSecItemNotFound {
            var item = query
            item[kSecValueData as String] = data
            item[kSecAttrLabel as String] = "Chrono NQ · Databento OPRA"
            item[kSecAttrAccessible as String] = kSecAttrAccessibleWhenUnlockedThisDeviceOnly
            status = SecItemAdd(item as CFDictionary, nil)
        }
        // Failed updates never delete the old item and never fall back to a file.
        guard status == errSecSuccess else { throw KeyStoreFailure(status: status) }
    }

    func remove() throws {
        let status = SecItemDelete(query as CFDictionary)
        guard status == errSecSuccess || status == errSecItemNotFound else { throw KeyStoreFailure(status: status) }
    }
}
