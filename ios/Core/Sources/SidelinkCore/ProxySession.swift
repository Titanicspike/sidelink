import Foundation
import Network

/// One client connection, from handshake to close. Everything runs on `queue`.
///
/// Speaks SOCKS5, and Shadowsocks without encryption, which is just the address followed by the data.
/// The first byte tells them apart: 5 for SOCKS, an address type (1, 3 or 4) for Shadowsocks.
/// Shadowsocks to a special name carries UDP; see `UdpRelay`.
final class ProxySession {
    /// Requests to this name are answered by the app itself instead of going to the internet.
    static let statusHost = "status.sidelink.invalid"

    private static let maxHandshake = 1024
    private static let chunkSize = 256 * 1024
    private static let handshakeTimeout: TimeInterval = 30
    private static let halfClosedTimeout: TimeInterval = 60

    private enum Phase { case greeting, request, connecting, relaying, udp, closed }

    private let client: NWConnection
    private let queue: DispatchQueue
    private let interface: NWInterface.InterfaceType?
    private let counters: Counters
    private let statusBody: () -> Data
    private let onClose: () -> Void

    private var upstream: NWConnection?
    private var udp: UdpRelay?
    private var isShadowsocks = false
    private var phase = Phase.greeting
    private var buffer: [UInt8] = []
    private var upDone = false
    private var downDone = false
    private var lastActivity = DispatchTime.now()

    init(client: NWConnection, queue: DispatchQueue, interface: NWInterface.InterfaceType?,
         counters: Counters, statusBody: @escaping () -> Data, onClose: @escaping () -> Void) {
        self.client = client
        self.queue = queue
        self.interface = interface
        self.counters = counters
        self.statusBody = statusBody
        self.onClose = onClose
    }

    func start() {
        client.stateUpdateHandler = { [weak self] state in
            if case .failed = state { self?.connectionFailed() }
        }
        client.start(queue: queue)
        readHandshake()
    }

    func close() {
        queue.async { self.closeNow() }
    }

    /// Called every few seconds to clear out connections that will never finish.
    func sweep() {
        queue.async {
            let idle = Double(DispatchTime.now().uptimeNanoseconds - self.lastActivity.uptimeNanoseconds) / 1e9
            switch self.phase {
            case .greeting, .request, .connecting:
                if idle > Self.handshakeTimeout { self.closeNow() }
            case .relaying:
                if self.upDone || self.downDone, idle > Self.halfClosedTimeout { self.closeNow() }
            case .udp:
                self.udp?.sweep()
            case .closed:
                break
            }
        }
    }

    /// While relaying, bytes that arrived before the failure may still be on their way to the other
    /// side. The relay normally notices the failure itself; this makes sure nothing is left behind.
    private func connectionFailed() {
        guard phase == .relaying else { return closeNow() }
        queue.asyncAfter(deadline: .now() + 2) { [weak self] in self?.closeNow() }
    }

    /// Ends a connection whose last bytes were just handed over. `cancel` can throw away data that
    /// is accepted but not yet on the wire, so it has to wait a little.
    private func closeAfterFlush() {
        guard phase != .closed else { return }
        phase = .closed
        onClose()
        queue.asyncAfter(deadline: .now() + 2) { [client, upstream] in
            client.cancel()
            upstream?.cancel()
        }
    }

    private func closeNow() {
        guard phase != .closed else { return }
        phase = .closed
        client.stateUpdateHandler = nil
        upstream?.stateUpdateHandler = nil
        client.cancel()
        upstream?.cancel()
        udp?.stop()
        onClose()
    }

    // MARK: Handshake

    private func readHandshake() {
        client.receive(minimumIncompleteLength: 1, maximumLength: Self.maxHandshake) { [weak self] data, _, isComplete, error in
            guard let self, self.phase != .closed else { return }
            if let data { self.buffer.append(contentsOf: data) }
            guard error == nil, !isComplete else { return self.closeNow() }
            self.advanceHandshake()
        }
    }

    private func advanceHandshake() {
        if phase == .greeting, let first = buffer.first, first != 5 {
            switch Socks.parseAddress(buffer, at: 0) {
            case .needMore: return readHandshake()
            case .invalid: return closeNow()
            case .done(let address, let consumed):
                buffer.removeFirst(consumed) // Anything left is early data for the destination.
                isShadowsocks = true
                if case .name(let name, _) = address.host, name == UdpRelay.magicHost {
                    return startUdp()
                }
                phase = .connecting
                return connect(to: Socks.Request(command: .connect, host: address.host, port: address.port))
            }
        }
        if phase == .greeting {
            switch Socks.parseGreeting(buffer) {
            case .needMore: return readHandshake()
            case .invalid: return closeNow()
            case .done(let noAuth, let consumed):
                guard noAuth else { return sendThenClose(Socks.noAcceptableMethod) }
                buffer.removeFirst(consumed)
                phase = .request
                sendToClient(Socks.acceptNoAuth)
            }
        }
        switch Socks.parseRequest(buffer) {
        case .needMore: readHandshake()
        case .invalid: sendThenClose(Socks.reply(.generalFailure))
        case .done(let request, let consumed):
            buffer.removeFirst(consumed) // Anything left is early data for the destination.
            phase = .connecting
            guard request.command == .connect else { return sendThenClose(Socks.reply(.commandNotSupported)) }
            if case .name(let name, _) = request.host, name.lowercased() == Self.statusHost {
                serveStatus()
            } else {
                connect(to: request)
            }
        }
    }

    private func sendToClient(_ data: Data) {
        client.send(content: data, completion: .contentProcessed { [weak self] error in
            if error != nil { self?.closeNow() }
        })
    }

    private func sendThenClose(_ data: Data) {
        client.send(content: data, contentContext: .finalMessage, isComplete: true, completion: .contentProcessed { [weak self] _ in
            self?.closeAfterFlush()
        })
    }

    // MARK: Outbound connection

    private func connect(to request: Socks.Request) {
        let parameters = NWParameters(tls: nil, tcp: ProxyServer.tcpOptions(keepalive: true))
        if let interface { parameters.requiredInterfaceType = interface }
        parameters.preferNoProxies = true
        let upstream = NWConnection(host: request.host, port: request.port, using: parameters)
        self.upstream = upstream
        upstream.stateUpdateHandler = { [weak self] state in self?.upstreamChanged(state) }
        upstream.start(queue: queue)
    }

    private func upstreamChanged(_ state: NWConnection.State) {
        switch state {
        case .ready:
            guard phase == .connecting else { return }
            phase = .relaying
            lastActivity = .now()
            if !isShadowsocks { sendToClient(Socks.reply(.success)) }
            startRelay()
        case .waiting(let error):
            // Network.framework would retry for ever. Clients want an answer, but a sleeping
            // cellular radio gets a moment to wake up first.
            guard phase == .connecting else { return }
            switch error {
            case .posix(.ENETDOWN), .posix(.ENETUNREACH):
                queue.asyncAfter(deadline: .now() + 3) { [weak self] in self?.connectFailed(error) }
            default:
                connectFailed(error)
            }
        case .failed(let error):
            if phase == .connecting { connectFailed(error) } else { connectionFailed() }
        default:
            break
        }
    }

    private func connectFailed(_ error: NWError) {
        guard phase == .connecting else { return }
        upstream?.stateUpdateHandler = nil
        upstream?.cancel()
        // Shadowsocks has no way to report an error, so the connection just closes.
        if isShadowsocks { return closeNow() }
        sendThenClose(Socks.reply(Socks.replyCode(for: error)))
    }

    // MARK: UDP

    private func startUdp() {
        phase = .udp
        let relay = UdpRelay(client: client, queue: queue, interface: interface, counters: counters, received: buffer,
                             onEnd: { [weak self] in self?.closeNow() })
        buffer = []
        udp = relay
        relay.start()
    }

    // MARK: Relay

    private func startRelay() {
        guard let upstream else { return closeNow() }
        if buffer.isEmpty {
            pump(from: client, to: upstream, up: true)
        } else {
            let early = Data(buffer)
            buffer = []
            forward(early, isLast: false, from: client, to: upstream, up: true)
        }
        pump(from: upstream, to: client, up: false)
    }

    private func pump(from source: NWConnection, to target: NWConnection, up: Bool) {
        source.receive(minimumIncompleteLength: 1, maximumLength: Self.chunkSize) { [weak self] data, _, isComplete, error in
            guard let self, self.phase != .closed else { return }
            if let data, !data.isEmpty {
                self.forward(data, isLast: isComplete, from: source, to: target, up: up)
            } else if error != nil {
                self.closeNow()
            } else if isComplete {
                self.finish(target, up: up)
            } else {
                self.pump(from: source, to: target, up: up)
            }
        }
    }

    /// Reads more only once this chunk is accepted, so a slow receiver slows the sender down
    /// instead of filling the phone's memory.
    private func forward(_ data: Data, isLast: Bool, from source: NWConnection, to target: NWConnection, up: Bool) {
        lastActivity = .now()
        counters.add(data.count, up: up)
        if isLast { return finish(target, with: data, up: up) }
        target.send(content: data, completion: .contentProcessed { [weak self] error in
            guard let self, self.phase != .closed else { return }
            if error == nil {
                self.pump(from: source, to: target, up: up)
            } else {
                self.directionEnded(up: up, failed: true)
            }
        })
    }

    /// One direction ended: pass on the end-of-data, along with any final bytes.
    private func finish(_ target: NWConnection, with data: Data? = nil, up: Bool) {
        target.send(content: data, contentContext: .finalMessage, isComplete: true, completion: .contentProcessed { [weak self] error in
            guard let self, self.phase != .closed else { return }
            self.directionEnded(up: up, failed: error != nil)
        })
    }

    private func directionEnded(up: Bool, failed: Bool) {
        // A client that cannot be written to is gone. A server that stopped listening may still
        // be sending its reply, so let that arrive.
        if failed, !up { return closeNow() }
        if up { upDone = true } else { downDone = true }
        if upDone, downDone { closeAfterFlush() }
    }

    // MARK: Status page

    private func serveStatus() {
        sendToClient(Socks.reply(.success))
        if !buffer.isEmpty { return sendStatus() }
        client.receive(minimumIncompleteLength: 1, maximumLength: 16 * 1024) { [weak self] _, _, _, error in
            guard let self, self.phase != .closed else { return }
            error == nil ? self.sendStatus() : self.closeNow()
        }
    }

    private func sendStatus() {
        let body = statusBody()
        let head = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: \(body.count)\r\nConnection: close\r\n\r\n"
        sendThenClose(Data(head.utf8) + body)
    }
}
