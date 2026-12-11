import Foundation
import Network

/// Carries UDP packets inside one TCP connection, using the "UDP over TCP" protocol (version 2) that
/// mihomo and sing-box speak. It starts with a request: a byte that says whether all packets go to one
/// address, then that address. Then each packet is [address, unless connected][length: 2 bytes][data],
/// in both directions. Everything runs on `queue`.
final class UdpRelay {
    static let magicHost = "sp.v2.udp-over-tcp.arpa"

    private static let maxFlows = 256
    private static let flowIdleTimeout: TimeInterval = 120
    private static let maxPending = 32
    /// Replies waiting to go to the PC. Beyond this they are dropped, as UDP allows.
    private static let maxQueuedDown = 4 << 20

    private final class Flow {
        let connection: NWConnection
        let target: Socks.Address
        var replyAddress: [UInt8]
        var pending: [Data] = []
        var ready = false
        var lastUsed = DispatchTime.now()

        init(connection: NWConnection, target: Socks.Address) {
            self.connection = connection
            self.target = target
            replyAddress = Socks.udpOverTcpAddress(target.host, target.port)
        }
    }

    private let client: NWConnection
    private let queue: DispatchQueue
    private let interface: NWInterface.InterfaceType?
    private let counters: Counters
    private let onEnd: () -> Void

    private var buffer: [UInt8]
    private var connectedTo: Socks.Address?
    private var hasRequest = false
    private var flows: [String: Flow] = [:]
    private var queuedDown = 0
    private var stopped = false

    init(client: NWConnection, queue: DispatchQueue, interface: NWInterface.InterfaceType?,
         counters: Counters, received: [UInt8], onEnd: @escaping () -> Void) {
        self.client = client
        self.queue = queue
        self.interface = interface
        self.counters = counters
        buffer = received
        self.onEnd = onEnd
    }

    func start() {
        parse()
    }

    /// Ends every flow. The client connection belongs to the caller.
    func stop() {
        guard !stopped else { return }
        stopped = true
        flows.values.forEach { $0.connection.stateUpdateHandler = nil; $0.connection.cancel() }
        flows = [:]
    }

    func sweep() {
        let now = DispatchTime.now().uptimeNanoseconds
        for (key, flow) in flows where Double(now - flow.lastUsed.uptimeNanoseconds) / 1e9 > Self.flowIdleTimeout {
            remove(key, flow)
        }
    }

    private func end() {
        guard !stopped else { return }
        stop()
        onEnd()
    }

    // MARK: From the PC

    private func read() {
        client.receive(minimumIncompleteLength: 1, maximumLength: 256 * 1024) { [weak self] data, _, isComplete, error in
            guard let self, !self.stopped else { return }
            if let data { self.buffer.append(contentsOf: data) }
            guard error == nil, !isComplete else { return self.end() }
            self.parse()
        }
    }

    private func parse() {
        var at = 0
        defer { if at > 0 { buffer.removeFirst(at) } }
        if !hasRequest {
            guard buffer.count >= 1 else { return read() }
            switch Socks.parseAddress(buffer, at: 1) {
            case .needMore: return read()
            case .invalid: return end()
            case .done(let address, let consumed):
                if buffer[0] != 0 { connectedTo = address }
                hasRequest = true
                at = consumed
            }
        }
        while true {
            var target: Socks.Address
            var lengthAt = at
            if let connectedTo {
                target = connectedTo
            } else {
                switch Socks.parseAddress(buffer, at: at, udpOverTcp: true) {
                case .needMore: return read()
                case .invalid: return end()
                case .done(let address, let consumed): (target, lengthAt) = (address, consumed)
                }
            }
            guard buffer.count >= lengthAt + 2 else { return read() }
            let length = Int(buffer[lengthAt]) << 8 | Int(buffer[lengthAt + 1])
            guard buffer.count >= lengthAt + 2 + length else { return read() }
            let packet = Data(buffer[(lengthAt + 2)..<(lengthAt + 2 + length)])
            at = lengthAt + 2 + length
            send(packet, to: target)
        }
    }

    // MARK: To the internet

    private func send(_ packet: Data, to target: Socks.Address) {
        counters.add(packet.count, up: true)
        let flow = flow(for: target)
        flow.lastUsed = .now()
        if flow.ready {
            flow.connection.send(content: packet, completion: .idempotent)
        } else if flow.pending.count < Self.maxPending {
            flow.pending.append(packet)
        }
    }

    private func flow(for target: Socks.Address) -> Flow {
        let key = "\(target.host)|\(target.port)"
        if let flow = flows[key] { return flow }
        if flows.count >= Self.maxFlows, let oldest = flows.min(by: { $0.value.lastUsed < $1.value.lastUsed }) {
            remove(oldest.key, oldest.value)
        }
        let parameters = NWParameters.udp
        if let interface { parameters.requiredInterfaceType = interface }
        parameters.preferNoProxies = true
        let connection = NWConnection(host: target.host, port: target.port, using: parameters)
        let flow = Flow(connection: connection, target: target)
        flows[key] = flow
        connection.stateUpdateHandler = { [weak self, weak flow] state in
            guard let self, let flow, !self.stopped else { return }
            switch state {
            case .ready:
                flow.ready = true
                // mihomo matches replies by IP address, so give the one a name resolved to.
                if case .hostPort(let host, let port)? = connection.currentPath?.remoteEndpoint {
                    switch host {
                    case .ipv4, .ipv6: flow.replyAddress = Socks.udpOverTcpAddress(host, port)
                    default: break
                    }
                }
                flow.pending.forEach { connection.send(content: $0, completion: .idempotent) }
                flow.pending = []
                self.receive(flow)
            case .waiting, .failed:
                // No route, such as when cellular is off. Packets are dropped; the next one tries again.
                self.remove(key, flow)
            default:
                break
            }
        }
        connection.start(queue: queue)
        return flow
    }

    private func remove(_ key: String, _ flow: Flow) {
        flow.connection.stateUpdateHandler = nil
        flow.connection.cancel()
        if flows[key] === flow { flows[key] = nil }
    }

    // MARK: Back to the PC

    private func receive(_ flow: Flow) {
        flow.connection.receiveMessage { [weak self, weak flow] data, _, _, error in
            guard let self, let flow, !self.stopped else { return }
            if let data, !data.isEmpty {
                flow.lastUsed = .now()
                self.reply(data, from: flow)
            }
            if error == nil { self.receive(flow) }
        }
    }

    private func reply(_ data: Data, from flow: Flow) {
        guard data.count <= 0xFFFF, queuedDown + data.count <= Self.maxQueuedDown else { return }
        counters.add(data.count, up: false)
        var frame = Data(connectedTo == nil ? flow.replyAddress : [])
        frame.append(contentsOf: [UInt8(data.count >> 8), UInt8(data.count & 0xFF)])
        frame.append(data)
        queuedDown += frame.count
        client.send(content: frame, completion: .contentProcessed { [weak self] error in
            guard let self else { return }
            self.queuedDown -= frame.count
            if error != nil { self.end() }
        })
    }
}
