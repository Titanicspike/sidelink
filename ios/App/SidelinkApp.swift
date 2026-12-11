import SwiftUI

@main
struct SidelinkApp: App {
    @State private var model = ProxyModel()

    var body: some Scene {
        WindowGroup {
            ContentView(model: model)
        }
    }
}
