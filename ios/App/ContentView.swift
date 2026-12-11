import SwiftUI

struct ContentView: View {
    @Bindable var model: ProxyModel
    @State private var portText = ""
    @State private var dimmed = false
    @FocusState private var editingPort: Bool

    var body: some View {
        NavigationStack {
            Form {
                Section {
                    Toggle("Share cellular over USB", isOn: Binding(get: { model.isOn }, set: { model.setOn($0) }))
                    LabeledContent("Proxy") { status }
                    LabeledContent("Cellular") {
                        Label(model.cellular, systemImage: "antenna.radiowaves.left.and.right")
                            .foregroundStyle(model.cellularAvailable ? .green : .red)
                    }
                    LabeledContent("Port") {
                        TextField("Port", text: $portText)
                            .keyboardType(.numberPad)
                            .multilineTextAlignment(.trailing)
                            .focused($editingPort)
                            .disabled(model.isOn)
                            .foregroundStyle(model.isOn ? .secondary : .primary)
                    }
                } footer: {
                    if model.isOn { Text("Turn sharing off to change the port.") }
                }

                Section("Traffic") {
                    LabeledContent("Connections", value: "\(model.stats.active) open, \(model.stats.total) total")
                    LabeledContent("Down", value: traffic(model.stats.bytesDown, model.downRate))
                    LabeledContent("Up", value: traffic(model.stats.bytesUp, model.upRate))
                }
                .monospacedDigit()

                Section {
                    Toggle("Keep running in background", isOn: $model.staysAwakeInBackground)
                    if model.isOn, model.staysAwakeInBackground {
                        LabeledContent("Background audio", value: model.backgroundAudioPlaying ? "active" : "interrupted")
                    }
                    if let lastSuspension = model.lastSuspension {
                        LabeledContent("Last paused by iOS", value: lastSuspension)
                    }
                    Button("Dim screen") { dimmed = true }
                } footer: {
                    Text("Plays silence so iOS leaves the app running. For the most reliable link, keep Sidelink open and use Dim screen.")
                }
            }
            .navigationTitle("Sidelink")
            .toolbar {
                ToolbarItemGroup(placement: .keyboard) {
                    Spacer()
                    Button("Done") { editingPort = false }
                }
            }
        }
        .onAppear { portText = String(model.port) }
        .onChange(of: editingPort) { _, editing in
            guard !editing else { return }
            if let port = Int(portText), ProxyModel.isValid(port: port) { model.port = port }
            portText = String(model.port)
        }
        .fullScreenCover(isPresented: $dimmed) { DimView() }
    }

    @ViewBuilder private var status: some View {
        switch model.state {
        case .running: Text("Ready").foregroundStyle(.green)
        case .starting: Text("Starting")
        case .stopped: Text("Off").foregroundStyle(.secondary)
        case .failed(let reason): Text(reason).foregroundStyle(.red)
        }
    }

    private func traffic(_ total: UInt64, _ rate: Double) -> String {
        let total = Int64(clamping: total).formatted(.byteCount(style: .file))
        return "\(total)  (\((rate * 8 / 1e6).formatted(.number.precision(.fractionLength(1)))) Mbps)"
    }
}

/// Black screen at minimum brightness. Tap to return.
private struct DimView: View {
    @Environment(\.dismiss) private var dismiss
    @Environment(\.scenePhase) private var scenePhase
    @State private var original: CGFloat?

    var body: some View {
        Color.black
            .ignoresSafeArea()
            .overlay { Text("Tap to wake").font(.footnote).foregroundStyle(.white.opacity(0.25)) }
            .contentShape(Rectangle())
            .onTapGesture { dismiss() }
            .statusBarHidden()
            .persistentSystemOverlays(.hidden)
            .onAppear(perform: dim)
            .onDisappear(perform: restore)
            // Brightness is system-wide, so give it back when the user leaves the app.
            .onChange(of: scenePhase) { _, phase in phase == .active ? dim() : restore() }
    }

    private func dim() {
        guard original == nil else { return }
        original = UIScreen.main.brightness
        UIScreen.main.brightness = 0
    }

    private func restore() {
        if let original { UIScreen.main.brightness = original }
        original = nil
    }
}
