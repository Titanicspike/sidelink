import Foundation
import Network

public struct ProxyStats: Equatable, Sendable {
    public var active = 0
    public var total = 0
    public var bytesUp: UInt64 = 0
    public var bytesDown: UInt64 = 0

    public init() {}
}

final class Counters {
    private let lock = NSLock()
    private var stats = ProxyStats()

    var snapshot: ProxyStats { lock.withLock { stats } }

    func add(_ count: Int, up: Bool) {
        lock.withLock {
            if up { stats.bytesUp += UInt64(count) } else { stats.bytesDown += UInt64(count) }
        }
    }

    func opened() { lock.withLock { stats.active += 1; stats.total += 1 } }
    func closed() { lock.withLock { stats.active -= 1 } }
}

/// SOCKS5 server on the loopback interface. USB connections arrive there through Apple's usbmux
/// service, so nothing on Wi-Fi or cellular can reach it.
public final class ProxyServer {
    public enum State: Equatable, Sendable {
        case stopped, starting, running, failed(String)
    }

    private static let maxSessions = 1024

    /// Called on an internal queue.
    public var onStateChange: ((State) -> Void)?
    /// Extra fields for the status page, called on an internal queue.
    public var statusDetails: (() -> [String: String])?

    private let interface: NWInterface.InterfaceType?
    private let counters = Counters()
    private let control = DispatchQueue(label: "sidelink.control")
    private let workers = (0..<4).map { DispatchQueue(label: "sidelink.worker.\($0)", qos: .userInitiated) }
    private var nextWorker = 0
    private var listener: NWListener?
    private var sweeper: DispatchSourceTimer?
    private var sessions: [ObjectIdentifier: ProxySession] = [:]

    /// - Parameter interface: the only kind of interface outbound connections may use; nil for any.
    public init(interface: NWInterface.InterfaceType?) {
        self.interface = interface
    }

    public var stats: ProxyStats { counters.snapshot }

    public func start(port: UInt16) {
        control.async { self.startNow(port: port) }
    }

    public func stop() {
        control.async {
            self.stopNow()
            self.onStateChange?(.stopped)
        }
    }

    private func startNow(port: UInt16) {
        stopNow()
        guard let port = NWEndpoint.Port(rawValue: port), port != .any else {
            onStateChange?(.failed("Invalid port"))
            return
        }
        let parameters = NWParameters(tls: nil, tcp: Self.tcpOptions(keepalive: false))
        parameters.allowLocalEndpointReuse = true
        parameters.requiredLocalEndpoint = .hostPort(host: .ipv4(.loopback), port: port)
        onStateChange?(.starting)
        do {
            let listener = try NWListener(using: parameters)
            self.listener = listener
            listener.stateUpdateHandler = { [weak self, weak listener] state in
                guard let self, let listener, self.listener === listener else { return }
                switch state {
                case .ready: self.onStateChange?(.running)
                case .waiting(let error), .failed(let error):
                    self.stopNow()
                    self.onStateChange?(.failed(error.localizedDescription))
                default: break
                }
            }
            listener.newConnectionHandler = { [weak self] in self?.accept($0) }
            listener.start(queue: control)
        } catch {
            onStateChange?(.failed(error.localizedDescription))
            return
        }
        let sweeper = DispatchSource.makeTimerSource(queue: control)
        sweeper.schedule(deadline: .now() + 10, repeating: 10)
        sweeper.setEventHandler { [weak self] in self?.sessions.values.forEach { $0.sweep() } }
        sweeper.resume()
        self.sweeper = sweeper
    }

    private func stopNow() {
        sweeper?.cancel()
        sweeper = nil
        listener?.cancel()
        listener = nil
        sessions.values.forEach { $0.close() }
    }

    private func accept(_ connection: NWConnection) {
        guard sessions.count < Self.maxSessions else { return connection.cancel() }
        let id = ObjectIdentifier(connection)
        let worker = workers[nextWorker]
        nextWorker = (nextWorker + 1) % workers.count
        let session = ProxySession(
            client: connection, queue: worker, interface: interface, counters: counters,
            statusBody: { [weak self] in self?.statusBody() ?? Data() },
            onClose: { [weak self] in
                guard let self else { return }
                self.counters.closed()
                self.control.async { self.sessions[id] = nil }
            })
        sessions[id] = session
        counters.opened()
        worker.async { session.start() }
    }

    private func statusBody() -> Data {
        let stats = counters.snapshot
        var fields: [String: Any] = statusDetails?() ?? [:]
        fields["active"] = stats.active
        fields["total"] = stats.total
        fields["bytesUp"] = stats.bytesUp
        fields["bytesDown"] = stats.bytesDown
        fields["udp"] = true // Tells the PC that this version carries UDP.
        return (try? JSONSerialization.data(withJSONObject: fields, options: .sortedKeys)) ?? Data("{}".utf8)
    }

    static func tcpOptions(keepalive: Bool) -> NWProtocolTCP.Options {
        let tcp = NWProtocolTCP.Options()
        tcp.noDelay = true
        tcp.connectionTimeout = 15
        if keepalive {
            // Notices servers that vanish, such as when the cellular connection changes.
            tcp.enableKeepalive = true
            tcp.keepaliveIdle = 60
            tcp.keepaliveInterval = 15
            tcp.keepaliveCount = 4
        }
        return tcp
    }
}
