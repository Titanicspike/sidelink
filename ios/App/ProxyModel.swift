import Foundation
import Observation
import SidelinkCore
import UIKit

@MainActor
@Observable
final class ProxyModel {
    /// Not 1080, the usual SOCKS port, because other proxy and VPN apps on the phone may use it.
    static let defaultPort = 47080

    private(set) var isOn = false
    private(set) var state = ProxyServer.State.stopped
    private(set) var stats = ProxyStats()
    private(set) var upRate = 0.0
    private(set) var downRate = 0.0
    private(set) var cellular = "checking"
    private(set) var cellularAvailable = false
    private(set) var backgroundAudioPlaying = false
    private(set) var lastSuspension: String?

    var port: Int {
        didSet { UserDefaults.standard.set(port, forKey: "port") }
    }

    var staysAwakeInBackground: Bool {
        didSet {
            UserDefaults.standard.set(staysAwakeInBackground, forKey: "background")
            keepAlive.set(enabled: isOn && staysAwakeInBackground)
        }
    }

    @ObservationIgnored private let server = ProxyServer(interface: .cellular)
    @ObservationIgnored private let keepAlive = KeepAlive()
    @ObservationIgnored private let monitor = CellularMonitor()
    @ObservationIgnored private var timer: Timer?
    @ObservationIgnored private var lastTick = Date()

    init() {
        let defaults = UserDefaults.standard
        let savedPort = defaults.integer(forKey: "port")
        port = Self.isValid(port: savedPort) ? savedPort : Self.defaultPort
        staysAwakeInBackground = defaults.object(forKey: "background") as? Bool ?? true

        let version = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "?"
        server.statusDetails = { [monitor] in ["version": version, "cellular": monitor.summary] }
        server.onStateChange = { [weak self] state in
            Task { @MainActor in self?.serverChanged(state) }
        }
        let timer = Timer(timeInterval: 1, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.tick() }
        }
        // Common modes keep it running while the user scrolls.
        RunLoop.main.add(timer, forMode: .common)
        self.timer = timer
        setOn(true)
    }

    static func isValid(port: Int) -> Bool { (1024...65535).contains(port) }

    func setOn(_ on: Bool) {
        isOn = on
        UIApplication.shared.isIdleTimerDisabled = on
        keepAlive.set(enabled: on && staysAwakeInBackground)
        if on { server.start(port: UInt16(port)) } else { server.stop() }
    }

    private func serverChanged(_ newState: ProxyServer.State) {
        // Restarting reports a stop first; ignore updates that no longer match the switch.
        if !isOn, newState != .stopped { return }
        state = newState
    }

    private func tick() {
        let now = Date()
        let elapsed = now.timeIntervalSince(lastTick)
        lastTick = now

        if elapsed > 10 {
            // The timer only stops when iOS suspends the app. It may have taken the listening
            // socket away too, so open a fresh one.
            lastSuspension = "\(now.formatted(date: .omitted, time: .shortened)), for \(Int(elapsed)) s"
            if isOn { server.start(port: UInt16(port)) }
        } else if isOn, case .failed = state {
            server.start(port: UInt16(port))
        }

        let new = server.stats
        if elapsed > 0 {
            upRate = Double(new.bytesUp - stats.bytesUp) / elapsed
            downRate = Double(new.bytesDown - stats.bytesDown) / elapsed
        }
        stats = new
        cellularAvailable = monitor.isAvailable
        cellular = monitor.summary
        keepAlive.ensurePlaying()
        backgroundAudioPlaying = keepAlive.isPlaying
    }
}
