import Network
import XCTest
@testable import SidelinkCore

final class SocksTests: XCTestCase {
    private func request(_ bytes: [UInt8]) -> (Socks.Request, Int)? {
        if case .done(let request, let consumed) = Socks.parseRequest(bytes) { return (request, consumed) }
        return nil
    }

    func testGreeting() {
        guard case .done(true, 3) = Socks.parseGreeting([5, 1, 0, 99]) else { return XCTFail() }
        guard case .done(false, 3) = Socks.parseGreeting([5, 1, 2]) else { return XCTFail() }
        guard case .needMore = Socks.parseGreeting([5, 2, 0]) else { return XCTFail() }
        guard case .invalid = Socks.parseGreeting([4, 1]) else { return XCTFail() }
    }

    func testAddressTypes() {
        XCTAssertEqual(request([5, 1, 0, 1, 1, 2, 3, 4, 1, 187])?.0,
                       .init(command: .connect, host: "1.2.3.4", port: 443))
        XCTAssertEqual(request([5, 1, 0, 4] + [UInt8](repeating: 0, count: 15) + [1, 0, 80])?.0,
                       .init(command: .connect, host: "::1", port: 80))
        let name = request([5, 1, 0, 3, 5] + Array("a.com".utf8) + [0, 80, 7, 7])
        XCTAssertEqual(name?.0, .init(command: .connect, host: "a.com", port: 80))
        XCTAssertEqual(name?.1, 12)
    }

    func testEveryTruncationAsksForMore() {
        let whole: [UInt8] = [5, 1, 0, 3, 5] + Array("a.com".utf8) + [0, 80]
        for length in 0..<whole.count {
            guard case .needMore = Socks.parseRequest(Array(whole[..<length])) else { return XCTFail("\(length)") }
        }
    }

    func testUdpOverTcpAddresses() {
        for (host, port) in [("1.2.3.4", 53), ("::1", 443), ("example.com", 123)] as [(NWEndpoint.Host, NWEndpoint.Port)] {
            let bytes = Socks.udpOverTcpAddress(host, port) + [9, 9]
            guard case .done(let a, let consumed) = Socks.parseAddress(bytes, at: 0, udpOverTcp: true) else { return XCTFail("\(host)") }
            XCTAssertEqual(a, .init(host: host, port: port))
            XCTAssertEqual(consumed, bytes.count - 2)
        }
        XCTAssertEqual(Socks.udpOverTcpAddress("1.2.3.4", 53), [0, 1, 2, 3, 4, 0, 53])
        // Shadowsocks addresses are SOCKS addresses, here after one leading byte.
        guard case .done(let a, 8) = Socks.parseAddress([0, 1, 9, 9, 9, 9, 0, 80], at: 1) else { return XCTFail() }
        XCTAssertEqual(a, .init(host: "9.9.9.9", port: 80))
        guard case .invalid = Socks.parseAddress([3, 0, 1], at: 0, udpOverTcp: true) else { return XCTFail() }
    }

    func testRejectsBadRequests() {
        guard case .invalid = Socks.parseRequest([5, 1, 0, 9, 0, 0, 0]) else { return XCTFail("address type") }
        guard case .invalid = Socks.parseRequest([5, 1, 0, 3, 0, 0, 80]) else { return XCTFail("empty name") }
    }
}
