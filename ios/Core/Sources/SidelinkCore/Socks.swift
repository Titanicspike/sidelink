import Foundation
import Network

/// The parts of SOCKS5 (RFC 1928) that Sidelink speaks: no authentication, CONNECT only.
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

    static func parseRequest(_ bytes: [UInt8]) -> Parsed<Request> {
        guard let version = bytes.first else { return .needMore }
        guard version == 5 else { return .invalid }
        guard bytes.count >= 5 else { return .needMore }

        let start: Int, length: Int
        switch bytes[3] {
        case 1: (start, length) = (4, 4)
        case 3: (start, length) = (5, Int(bytes[4]))
        case 4: (start, length) = (4, 16)
        default: return .invalid
        }
        let portIndex = start + length
        guard bytes.count >= portIndex + 2 else { return .needMore }

        let address = Data(bytes[start..<portIndex])
        let host: NWEndpoint.Host?
        switch bytes[3] {
        case 1: host = IPv4Address(address).map { .ipv4($0) }
        case 4: host = IPv6Address(address).map { .ipv6($0) }
        // NWEndpoint.Host also recognises IP addresses written as text.
        default: host = String(data: address, encoding: .utf8).flatMap { $0.isEmpty ? nil : NWEndpoint.Host($0) }
        }
        let port = UInt16(bytes[portIndex]) << 8 | UInt16(bytes[portIndex + 1])
        guard let host, let port = NWEndpoint.Port(rawValue: port) else { return .invalid }
        return .done(Request(command: Command(rawValue: bytes[1]), host: host, port: port), consumed: portIndex + 2)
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
