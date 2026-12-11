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

    func testRejectsBadRequests() {
        guard case .invalid = Socks.parseRequest([5, 1, 0, 9, 0, 0, 0]) else { return XCTFail("address type") }
        guard case .invalid = Socks.parseRequest([5, 1, 0, 3, 0, 0, 80]) else { return XCTFail("empty name") }
    }
}
