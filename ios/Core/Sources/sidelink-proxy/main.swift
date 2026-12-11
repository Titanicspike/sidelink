import Foundation
import SidelinkCore

setvbuf(stdout, nil, _IOLBF, 0)
guard CommandLine.arguments.count == 2, let port = UInt16(CommandLine.arguments[1]) else {
    print("usage: sidelink-proxy PORT")
    exit(2)
}

let server = ProxyServer(interface: nil)
server.statusDetails = { ["version": "cli", "cellular": "not used"] }
server.onStateChange = { state in
    print(state)
    if case .failed = state { exit(1) }
}
server.start(port: port)
dispatchMain()
