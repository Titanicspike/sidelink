import AVFoundation

/// Keeps the app running in the background by playing silence, mixed with other apps' audio.
/// Phone calls and alarms can still interrupt it, so `ensurePlaying` is called regularly to recover.
@MainActor
final class KeepAlive {
    private(set) var isPlaying = false
    private var player: AVAudioPlayer?
    private var enabled = false
    private var observers: [NSObjectProtocol] = []

    init() {
        let names = [
            AVAudioSession.interruptionNotification,
            AVAudioSession.mediaServicesWereResetNotification,
            AVAudioSession.routeChangeNotification,
        ]
        observers = names.map { name in
            NotificationCenter.default.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in
                MainActor.assumeIsolated {
                    if name == AVAudioSession.mediaServicesWereResetNotification { self?.player = nil }
                    self?.ensurePlaying()
                }
            }
        }
    }

    func set(enabled: Bool) {
        self.enabled = enabled
        if enabled {
            ensurePlaying()
        } else {
            player?.stop()
            player = nil
            isPlaying = false
            try? AVAudioSession.sharedInstance().setActive(false, options: .notifyOthersOnDeactivation)
        }
    }

    func ensurePlaying() {
        guard enabled else { return }
        if player?.isPlaying == true {
            isPlaying = true
            return
        }
        do {
            let session = AVAudioSession.sharedInstance()
            try session.setCategory(.playback, options: .mixWithOthers)
            try session.setActive(true)
            let player = try self.player ?? AVAudioPlayer(data: Self.silence)
            player.numberOfLoops = -1
            self.player = player
            isPlaying = player.play()
        } catch {
            isPlaying = false
        }
    }

    /// Ten seconds of silence as an 8 kHz, 16-bit mono WAV file.
    private static let silence: Data = {
        let rate: UInt32 = 8000
        let size = rate * 2 * 10
        var wav = Data()
        func append<T: FixedWidthInteger>(_ value: T) {
            withUnsafeBytes(of: value.littleEndian) { wav.append(contentsOf: $0) }
        }
        wav.append(contentsOf: "RIFF".utf8)
        append(36 + size)
        wav.append(contentsOf: "WAVEfmt ".utf8)
        append(UInt32(16))
        append(UInt16(1)) // PCM
        append(UInt16(1)) // mono
        append(rate)
        append(rate * 2)
        append(UInt16(2))
        append(UInt16(16))
        wav.append(contentsOf: "data".utf8)
        append(size)
        wav.append(Data(count: Int(size)))
        return wav
    }()
}
