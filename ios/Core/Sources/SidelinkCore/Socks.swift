import Foundation
import Network

/// The parts of SOCKS5 (RFC 1928) that Sidelink speaks: no authentication, CONNECT only. Also the
/// address formats of Shadowsocks and its UDP over TCP mode, which are SOCKS addresses or close to them.
enum Socks {
    enum Parsed<Value> {
        case needMore
        case invalid
        case done(Value, consumed: Int)
    }

    enum Command: UInt8 {
        case connect = 1, bind = 2, udpAssociate = 3
    }

    struct Request: Equatable {
        var command: Command?
        var host: NWEndpoint.Host
        var port: NWEndpoint.Port
    }

    enum Reply: UInt8 {
        case success = 0, generalFailure = 1, networkUnreachable = 3, hostUnreachable = 4
        case connectionRefused = 5, ttlExpired = 6, commandNotSupported = 7
    }

    static let acceptNoAuth = Data([5, 0])
    static let noAcceptableMethod = Data([5, 0xFF])

    static func reply(_ code: Reply) -> Data {
        Data([5, code.rawValue, 0, 1, 0, 0, 0, 0, 0, 0])
    }

    /// Value is whether the client offered "no authentication".
    static func parseGreeting(_ bytes: [UInt8]) -> Parsed<Bool> {
        guard let version = bytes.first else { return .needMore }
        guard version == 5 else { return .invalid }
        guard bytes.count >= 2 else { return .needMore }
        let end = 2 + Int(bytes[1])
        guard bytes.count >= end else { return .needMore }
        return .done(bytes[2..<end].contains(0), consumed: end)
    }

    struct Address: Equatable {
        var host: NWEndpoint.Host
        var port: NWEndpoint.Port
    }

    static func parseRequest(_ bytes: [UInt8]) -> Parsed<Request> {
        guard let version = bytes.first else { return .needMore }
        guard version == 5 else { return .invalid }
        guard bytes.count >= 4 else { return .needMore }
        switch parseAddress(bytes, at: 3) {
        case .needMore: return .needMore
        case .invalid: return .invalid
        case .done(let a, let end): return .done(Request(command: Command(rawValue: bytes[1]), host: a.host, port: a.port), consumed: end)
        }
    }

    /// Reads an address and port starting at `offset`. `consumed` is where it ends.
    /// - Parameter udpOverTcp: the packet format of UDP over TCP, which numbers the address types
    ///   0 (IPv4), 1 (IPv6) and 2 (name) instead of 1, 4 and 3.
    static func parseAddress(_ bytes: [UInt8], at offset: Int, udpOverTcp: Bool = false) -> Parsed<Address> {
        guard bytes.count > offset else { return .needMore }
        let type: UInt8
        switch (bytes[offset], udpOverTcp) {
        case (1, false), (0, true): type = 1
        case (3, false), (2, true): type = 3
        case (4, false), (1, true): type = 4
        default: return .invalid
        }
        let start: Int, length: Int
        switch type {
        case 1: (start, length) = (offset + 1, 4)
        case 4: (start, length) = (offset + 1, 16)
        default:
            guard bytes.count > offset + 1 else { return .needMore }
            (start, length) = (offset + 2, Int(bytes[offset + 1]))
        }
        let portIndex = start + length
        guard bytes.count >= portIndex + 2 else { return .needMore }

        let address = Data(bytes[start..<portIndex])
        let host: NWEndpoint.Host?
        switch type {
        case 1: host = IPv4Address(address).map { .ipv4($0) }
        case 4: host = IPv6Address(address).map { .ipv6($0) }
        // NWEndpoint.Host also recognises IP addresses written as text.
        default: host = String(data: address, encoding: .utf8).flatMap { $0.isEmpty ? nil : NWEndpoint.Host($0) }
        }
        let port = UInt16(bytes[portIndex]) << 8 | UInt16(bytes[portIndex + 1])
        guard let host, let port = NWEndpoint.Port(rawValue: port) else { return .invalid }
        return .done(Address(host: host, port: port), consumed: portIndex + 2)
    }

    /// An address in the packet format of UDP over TCP.
    static func udpOverTcpAddress(_ host: NWEndpoint.Host, _ port: NWEndpoint.Port) -> [UInt8] {
        let portBytes = [UInt8(port.rawValue >> 8), UInt8(port.rawValue & 0xFF)]
        switch host {
        case .ipv4(let ip): return [0] + [UInt8](ip.rawValue) + portBytes
        case .ipv6(let ip): return [1] + [UInt8](ip.rawValue) + portBytes
        case .name(let name, _):
            let bytes = [UInt8](name.utf8.prefix(255))
            return [2, UInt8(bytes.count)] + bytes + portBytes
        @unknown default: return [0, 0, 0, 0, 0] + portBytes
        }
    }

    static func replyCode(for error: NWError) -> Reply {
        switch error {
        case .posix(.ECONNREFUSED): return .connectionRefused
        case .posix(.ENETDOWN), .posix(.ENETUNREACH): return .networkUnreachable
        case .posix(.EHOSTUNREACH), .posix(.EHOSTDOWN), .posix(.ETIMEDOUT), .dns: return .hostUnreachable
        default: return .generalFailure
        }
    }
}
