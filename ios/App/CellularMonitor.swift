import CoreTelephony
import Foundation
import Network

/// Watches the cellular path specifically, so the result is right even while the phone is on Wi-Fi.
final class CellularMonitor: @unchecked Sendable {
    private let monitor = NWPathMonitor(requiredInterfaceType: .cellular)
    private let telephony = CTTelephonyNetworkInfo()
    private let lock = NSLock()
    private var available = false

    init() {
        monitor.pathUpdateHandler = { [weak self] path in
            guard let self else { return }
            self.lock.withLock { self.available = path.status == .satisfied }
        }
        monitor.start(queue: DispatchQueue(label: "sidelink.cellular"))
    }

    var isAvailable: Bool { lock.withLock { available } }

    /// For example "5G", or "unavailable".
    var summary: String {
        guard isAvailable else { return "unavailable" }
        let technologies = telephony.serviceCurrentRadioAccessTechnology ?? [:]
        let current = telephony.dataServiceIdentifier.flatMap { technologies[$0] } ?? technologies.values.first
        switch current {
        case CTRadioAccessTechnologyNR: return "5G"
        case CTRadioAccessTechnologyNRNSA: return "5G (NSA)"
        case CTRadioAccessTechnologyLTE: return "LTE"
        case nil: return "connected"
        default: return "3G or slower"
        }
    }
}
