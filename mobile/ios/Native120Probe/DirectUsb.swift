import Foundation
import Network
import CryptoKit

// Two loopback listeners. URLSession remains the TLS client, including exact
// certificate pinning. Only the cable side is dialled by the paired PC (usbmux).
final class DirectUsb {
    private let queue = DispatchQueue(label: "finish.usb.relay", qos: .userInitiated)
    private let secret = SymmetricKey(size: .bits256)
    private var listeners: [NWListener] = []
    private var local: [NWConnection] = [], cable: [NWConnection] = []
    private var live: [ObjectIdentifier: NWConnection] = [:]
    private var partners: [ObjectIdentifier: NWConnection] = [:]
    private var clock: NWConnection?
    private var clockBytes = Data()
    private var clockReply: ((Data, Int64) -> Void)?
    private var clockKey: SymmetricKey?
    private var clockLast: Int64 = 0
    private var ready = Set<Int>()
    private var generation = 0

    var identity: [String: Any]? {
        queue.sync {
            guard ready.count == 2, let api = listeners[0].port, let mux = listeners[1].port else { return nil }
            return ["api": Int(api.rawValue), "mux": Int(mux.rawValue),
                    "key": secret.withUnsafeBytes { Data($0).base64EncodedString() }]
        }
    }

    private static func parameters() -> NWParameters {
        let tcp = NWProtocolTCP.Options()
        tcp.noDelay = true
        let p = NWParameters(tls: nil, tcp: tcp)
        p.requiredLocalEndpoint = .hostPort(host: "127.0.0.1", port: .any)
        return p
    }

    func start() {
        queue.async { [weak self] in self?.listen() }
    }
    private func listen() {
        guard listeners.isEmpty else { return }
        let id = generation
        do {
            for i in 0...1 {
                let listener = try NWListener(using: Self.parameters())
                listeners.append(listener)
                listener.stateUpdateHandler = { [weak self] state in
                    guard let self, self.generation == id else { return }
                    switch state {
                    case .ready: self.ready.insert(i)
                    case .failed: self.restart()
                    default: break
                    }
                }
                listener.newConnectionHandler = { [weak self] c in
                    guard let self, self.generation == id, self.live.count < 40 else { c.cancel(); return }
                    self.accept(c, isCable: i == 1)
                }
                listener.start(queue: queue)
            }
        } catch { restart() }
    }
    private func restart() {
        generation += 1
        ready.removeAll()
        listeners.forEach { $0.cancel() }
        listeners.removeAll()
        for c in Array(live.values) { close(c) }
        queue.asyncAfter(deadline: .now() + 2) { [weak self] in self?.listen() }
    }
    deinit {
        listeners.forEach { $0.cancel() }
        live.values.forEach { $0.cancel() }
    }
    private func close(_ c: NWConnection) {
        let id = ObjectIdentifier(c)
        guard live.removeValue(forKey: id) != nil else { return }
        if clock === c {
            clock = nil; clockKey = nil; clockReply = nil; clockBytes = Data()
        }
        local.removeAll { $0 === c }
        cable.removeAll { $0 === c }
        c.cancel()
        if let other = partners.removeValue(forKey: id) { close(other) }
    }
    private func accept(_ c: NWConnection, isCable: Bool) {
        live[ObjectIdentifier(c)] = c
        c.stateUpdateHandler = { [weak self, weak c] state in
            guard let self, let c else { return }
            switch state {
            case .failed, .cancelled: self.close(c)
            default: break
            }
        }
        c.start(queue: queue)
        queue.asyncAfter(deadline: .now() + 8) { [weak self, weak c] in
            guard let self, let c, self.partners[ObjectIdentifier(c)] == nil,
                  self.clock !== c, !self.cable.contains(where: { $0 === c }) else { return }
            self.close(c)
        }
        guard isCable else { local.append(c); pair(); return }
        // Never offer a local TLS stream to an unauthenticated socket.
        let challenge = SymmetricKey(size: .bits256).withUnsafeBytes { Data($0) }
        c.send(content: challenge, completion: .contentProcessed { [weak self, weak c] error in
            if error != nil, let c { self?.close(c) }
        })
        c.receive(minimumIncompleteLength: 32, maximumLength: 32) { [weak self, weak c] mac, _, done, error in
            guard let self, let c, self.live[ObjectIdentifier(c)] != nil else { return }
            guard let mac, !done, error == nil,
                  HMAC<SHA256>.isValidAuthenticationCode(mac, authenticating: challenge, using: self.secret)
            else { self.close(c); return }
            // Observe idle FIN too, so a replug cannot inherit dead slots.
            self.readCable(c)
            self.cable.append(c)
            self.pair()
        }
    }
    func resetClock() {
        queue.async { [weak self] in
            guard let self, let c = self.clock else { return }
            self.close(c)
        }
    }

    // Only use a lane after capability negotiation over the pinned TLS socket.
    // Challenge MACs use the launch secret. Time messages use the separate
    // current USB lease token, never included in a message.
    func probe(token: String, session: String, epoch: String, id: String,
               reply: @escaping (Data, Int64) -> Void) -> Int64? {
        queue.sync {
            let now = monoUs()
            if let old = clock, now - clockLast > 2_000_000 { close(old) }
            if clock == nil {
                guard !cable.isEmpty else { return nil }
                let c = cable.removeFirst()
                clock = c; clockLast = now
                clockKey = SymmetricKey(data: Data(token.utf8))
                c.send(content: Data([2]), completion: .contentProcessed { [weak self] error in
                    if error != nil { self?.close(c) }
                })
            }
            guard let c = clock, let key = clockKey else { return nil }
            clockReply = reply
            let sent = monoUs()
            var body = Data("\(session)|\(epoch)|\(id)|\(sent)".utf8)
            guard body.count <= 256 else { return nil }
            body.append(Data(repeating: 32, count: 256 - body.count))
            body.append(contentsOf: HMAC<SHA256>.authenticationCode(for: body, using: key))
            c.send(content: body, completion: .contentProcessed { [weak self] error in
                if error != nil { self?.close(c) }
            })
            return sent
        }
    }

    private func readCable(_ c: NWConnection) {
        c.receive(minimumIncompleteLength: 1, maximumLength: 65536) { [weak self] bytes, _, done, error in
            guard let self else { return }
            if self.clock === c {
                let arrived = monoUs()
                guard let bytes, !done, error == nil, let key = self.clockKey else { self.close(c); return }
                self.clockBytes.append(bytes)
                while self.clockBytes.count >= 544 {
                    let body = Data(self.clockBytes.prefix(512))
                    let tag = Data(self.clockBytes.dropFirst(512).prefix(32))
                    self.clockBytes.removeFirst(544)
                    guard HMAC<SHA256>.isValidAuthenticationCode(tag, authenticating: body, using: key)
                    else { self.close(c); return }
                    self.clockLast = arrived
                    self.clockReply?(body, arrived)
                }
                self.readCable(c)
                return
            }
            guard let a = self.partners[ObjectIdentifier(c)], let bytes, !bytes.isEmpty, error == nil
            else { self.close(c); return }
            a.send(content: bytes, completion: .contentProcessed { [weak self] error in
                guard let self else { return }
                if error != nil || done { self.close(c) } else { self.pump(c, a) }
            })
        }
    }
    private func pair() {
        while !local.isEmpty && !cable.isEmpty {
            let a = local.removeFirst(), b = cable.removeFirst()
            partners[ObjectIdentifier(a)] = b
            partners[ObjectIdentifier(b)] = a
            b.send(content: Data([1]), completion: .contentProcessed { [weak self] error in
                guard let self else { return }
                if error != nil { self.close(a); return }
                self.pump(a, b)

            })
        }
    }
    // Exactly one outstanding buffer per direction. Never queue an entire movie.
    private func pump(_ from: NWConnection, _ to: NWConnection) {
        from.receive(minimumIncompleteLength: 1, maximumLength: 65536) { [weak self] bytes, _, done, error in
            guard let self else { return }
            guard let bytes, !bytes.isEmpty, error == nil else { self.close(from); return }
            to.send(content: bytes, completion: .contentProcessed { [weak self] error in
                guard let self else { return }
                if error != nil || done { self.close(from) } else { self.pump(from, to) }
            })
        }
    }
}
