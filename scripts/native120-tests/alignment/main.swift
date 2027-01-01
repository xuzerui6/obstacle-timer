import Foundation
// Timed takes should retry before the old half-second trigger. Neither
// a retry nor a stale sample may extend the one-second support window.
do {
    let now: Int64 = 40_000_000
    let burst = (0..<800).map { i -> NativeSyncSample in
            let t = now - Int64(800 - i) * 40_000
            return NativeSyncSample(id: "burst-\(i)", proof: "test", t1: t, t2: t + 400, t3: t + 400, t4: t + 800)
        }
        let input = NativeClockMap.fitInput(burst, now: now)
        precondition(input.count <= 120 && input.first?.id == "burst-0" && input.last?.id == "burst-799")
        precondition(NativeClockMap.make(session: "dense", samples: input, now: now, epoch: "test")?.usable == true)
    let first = NativeProbeSchedule.CableBurst(started: now)
    precondition(first.following(rtt: 1_500, now: now + 2_000) == nil)
    precondition(first.following(rtt: 1_501, now: now + 15_000) == nil)
    precondition(first.following(rtt: 1_501, now: now - 1) == nil)
    var slow = first
    for i in 1...3 {
        slow = slow.following(rtt: 2_100, now: now + Int64(i * 2_200))!
        precondition(slow.retries == i && slow.started == now)
    }
    precondition(slow.following(rtt: 2_100, now: now + 9_000) == nil)
    let delay = NativeProbeSchedule.delayNs
    precondition(delay(false, false, nil) == 125_000_000)
    precondition(delay(false, true, nil) == 100_000_000)
    precondition(delay(true, false, 199_999) == 67_000_000)
    precondition(delay(true, false, 200_000) == 43_000_000)
    precondition(delay(true, true, 0) == 43_000_000)
    precondition(delay(true, false, nil) == 43_000_000)
    precondition(NativeClockPrecision.maxRtt == 3600 && NativeClockPrecision.supportAge == 1_000_000)
    var elapsed = 0
    var attempts = 0
    while elapsed < 1_000_000 {
        elapsed += Int(delay(true, false, Double(elapsed)) / 1000)
        if elapsed < 1_000_000 { attempts += 1 }
    }
    precondition(attempts >= 20)
}

// The desktop owns adoption; phone replay only applies a frozen zero to actual PTS.
let zero = NativeReplayZero(requestId: "z", framePtsUs: 8_333, version: 2, deviceUs: 43_200_008_333, startDeviceUs: 43_199_000_000, reason: "fixture")
precondition(zero.frame(pts: 50_000, clientUs: 1_050_000, verified: true, invalidFrom: nil).deviceTimeUs == 43_200_050_000)
precondition(zero.frame(pts: 50_000, clientUs: 1_050_000, verified: true, invalidFrom: nil).elapsedUs == 1_050_000)
precondition(zero.frame(pts: 0, clientUs: 1_000_000, verified: true, invalidFrom: nil).elapsedUs == nil)
precondition(zero.frame(pts: 50_000, clientUs: 1_050_000, verified: false, invalidFrom: nil).elapsedUs == nil)
precondition(zero.frame(pts: 50_000, clientUs: 1_050_000, verified: true, invalidFrom: 1_020_000).elapsedUs == nil)
let restoredZero = try JSONDecoder().decode(NativeReplayZero.self, from: JSONEncoder().encode(zero))
precondition(restoredZero.version == 2 && restoredZero.requestId == "z")
print("PASS readonly replay uses frozen zero and actual PTS; missing clocks, pre-zero frames and interruption never produce an elapsed time")
func check(_ value: Bool, _ label: String) { precondition(value, label); print("PASS \(label)") }
let session = "test-session"
for state in [NativeRecordingReadiness.waitingForMap, .calibrating, .slowLink, .poorMap, .waitingForAnchor] {
    check(state.captureBlock(orderOnly: false) == nil && state.quality != "ready", "capture and timing remain independent")
}
for state in [NativeRecordingReadiness.unpaired, .connecting, .unsupportedComputer] {
    check(state.captureBlock(orderOnly: true) != nil && state.captureBlock(orderOnly: false) != nil, "require authenticated computer")
}
check(NativeRecordingReadiness.waitingForTimy.captureBlock(orderOnly: true) == nil &&
      NativeRecordingReadiness.waitingForTimy.captureBlock(orderOnly: false) != nil, "only PK can omit Timy")
let pk = try JSONDecoder().decode(NativeHeat.self, from: Data(#"{"id":"pk","name":"pk","sessionId":"test-session","state":"running","orderOnly":true}"#.utf8))
check(pk.orderOnly == true, "read desktop order-only flag")
do {
    // Only one in three round trips qualifies. 4 Hz still supplies five
    // observations in the last five seconds without relaxing the RTT budget.
    let ticks: [NativeSyncSample] = (0...239).map { i in
        let end = Int64(10_000_000 + i * 250_000)
        let half: Int64 = i % 3 == 0 ? 500 : 2_000
        return NativeSyncSample(id: "probe-\(i)", proof: "test", t1: end - 2 * half,
                                t2: end - half, t3: end - half, t4: end)
    }
    func fitWindow(_ source: [NativeSyncSample]) -> NativeClockMap {
        let tick = source.last!.t4
        let input = NativeClockMap.fitInput(source, now: tick)
        return NativeClockMap.make(session: session, samples: input, now: tick, epoch: "test")!
    }
    func state(_ m: NativeClockMap) -> NativeRecordingReadiness {
        NativeRecordingReadiness.evaluate(paired: true, authenticated: true, session: session,
            timyOnline: true, map: m, anchor: nil, now: m.sampledClientUs)
    }
    for rtt: Int64 in [1505,1506,1750,1751,2000,2300,2350,2351,3000,3600,3601] {
        let series = ticks.map { sample in
            NativeSyncSample(id: sample.id, proof: sample.proof, t1: sample.t4 - rtt,
                             t2: sample.t4 - rtt / 2, t3: sample.t4 - rtt / 2, t4: sample.t4)
        }
        let candidate = fitWindow(series)
        if rtt == 3000 {
            let bound = candidate.prediction(at: candidate.sampledClientUs) ?? 0
            check(bound > 1500 && bound <= 2500, "grade B reports actual estimate")
        }
        check(candidate.usable == (rtt <= 3600), "USB RTT bound \(rtt) us")
    }
    let partial = fitWindow(Array(ticks.prefix(32)))
    check(state(partial) == .calibrating && !partial.usable, "warmup is waiting and cannot start")
    let stable = fitWindow(ticks)
    check(stable.usable && state(stable) == .waitingForAnchor, "intermittent RTT spikes preserve qualified support")
    check(stable.sampleSpanUs! > 50_000_000 && stable.samples.count <= 120, "one minute retained within evidence budget")
    let replay = NativeClockMap.make(session: session, samples: stable.samples, now: stable.sampledClientUs, epoch: "test")!
    check(replay.offsetUs == stable.offsetUs && replay.driftPpm == stable.driftPpm, "compact proof replays identically")
    let previous = fitWindow(Array(ticks.dropLast()))
    check(previous.canBridge(stable, observation: ticks.last!), "previous proof still covers this instant")
    let expired = fitWindow(Array(ticks.dropLast(8)))
    check(!expired.canBridge(stable, observation: ticks.last!), "never extend expired support")
    check(previous.overlaps(stable), "two qualified maps cover the same instant")
    check(!expired.overlaps(stable), "cannot bridge a gap beyond local support")
    let newEpoch = NativeClockMap.make(session: session, samples: stable.samples, now: stable.sampledClientUs, epoch: "new")!
    check(!previous.overlaps(newEpoch), "cannot bridge a clock reset")
    let shifted = fitWindow(ticks.map { NativeSyncSample(id: $0.id, proof: $0.proof, t1: $0.t1, t2: $0.t2 + 600, t3: $0.t3 + 600, t4: $0.t4) })
    check(shifted.usable && !previous.overlaps(shifted), "reject independently good but inconsistent clocks")
    // Reproduce 933 ms of aging support followed by a 200 ms recovery.
    // Both fits cover the handoff, but old support expires before midpoint.
    let edge = ticks.last!.t4 + 432_720
    func probe(_ time: Int64, _ half: Int64, shift: Int64 = 0) -> NativeSyncSample {
        NativeSyncSample(id: "edge-\(time)", proof: "test", t1: time - 2 * half,
            t2: time - half + shift, t3: time - half + shift, t4: time)
    }
    let tail = ticks + [probe(edge, 2_000)]
    let stale = fitWindow(tail)
    let recovered = fitWindow(tail + [probe(edge + 200_000, 500)])
    check(stale.usable && !stale.usable(at: edge + 100_000), "old support expires before midpoint")
    check(stale.overlaps(recovered), "recover with independently covered handoff")
    check(!stale.overlaps(fitWindow(tail + [probe(edge + 200_000, 2_000)])), "no fresh support")
    check(!stale.overlaps(fitWindow(tail + [probe(edge + 200_000, 500, shift: 4_000)])), "no clock step")
    check(!stale.overlaps(fitWindow(tail + [probe(edge + 1_100_000, 500)])), "no long gap")
    let t = stable.sampledClientUs
    let noisy = ticks + [probe(t + 50_000, 550, shift: 650), probe(t + 100_000, 500)]
    let early = fitWindow(noisy)
    let later = fitWindow(noisy + [probe(t + 250_000, 500)])
    check(early.usable && !stable.overlaps(early), "early midpoint fails on a noisy observation")
    check(stable.canWaitForOverlap(early, now: t + 101_000), "wait without adopting unsupported midpoint")
    check(stable.overlaps(later), "later candidate proves overlap against original proof")
    check(!stable.canWaitForOverlap(early, now: t + 1_000_000), "waiting never extends support")
    check(!previous.canWaitForOverlap(shifted, now: t), "contradictory clocks fail immediately")
    check(!previous.canWaitForOverlap(newEpoch, now: t), "changed epoch fails immediately")
    let slow = fitWindow(ticks.filter { $0.rtt > 3_600 })
    check(!slow.usable && state(slow) == .slowLink, "sustained latency still blocks recording")
}
let samples = (0..<10).map { i in
    let t1 = Int64(1_000_000 + i * 1000)
    return NativeSyncSample(id: "sample-\(i)", proof: "synthetic", t1: t1, t2: t1 + 102_000, t3: t1 + 102_100, t4: t1 + 4_100)
}
let map = NativeClockMap.make(session: session, samples: samples, now: 1_020_000)!
check(map.offsetUs == 100_000 && map.rttUs == 4000, "four timestamps recover PC minus phone offset while removing server processing time")
check(NativeClockMap.make(session: session, samples: Array(samples.prefix(4)), now: 1_020_000) == nil, "fewer than five samples cannot establish a mapping")
check(NativeClockMap.make(session: session, samples: samples, now: 20_000_000) == nil, "old samples expire instead of anchoring a new recording")
let start = NativeRaceStart(eventId: "start", deviceId: "timy", connectionId: "usb", source: "simulation", raw: "C0", deviceTimeUs: 43_199_000_000, hostUs: 100_000)
let heat = NativeHeat(id: "heat", sessionId: session, name: "fixture", state: "running", start: start)
let anchor = NativeDeviceClock(id: "clock", sessionId: session, deviceId: "timy", connectionId: "usb", source: "simulation", raw: "TIMY: fixture", deviceTimeUs: 43_200_000_000, hostUs: 1_120_000)
var archive = NativeAlignmentArchive(session: session, heat: heat, maps: [map], anchors: [anchor])
let finish = archive.align(clientUs: 1_028_333, frameClockVerified: true)
let previewBeforeZero = NativeReplayTimeline.frame(zero: nil, archive: archive, pts: 8_333, clientUs: 1_028_333, verified: true)
check(previewBeforeZero.deviceTimeUs == 43_200_008_333 && previewBeforeZero.elapsedUs == 1_008_333, "phone replay previews archived device and common-start elapsed before a desktop zero exists")
check(NativeReplayTimeline.frame(zero: nil, archive: nil, pts: 8_333, clientUs: 1_028_333, verified: true).deviceTimeUs == nil, "missing recording clock remains explicit instead of using the current timer")
check(finish.deviceTimeUs == 43_200_008_333 && finish.elapsedUs == 1_008_333, "frame host clock maps through USB anchor to Timy3 time and common START")
check(!finish.timingAccuracyVerified && finish.reasons.count >= 2, "RTT and timestamp alignment do not certify USB latency or timing accuracy")
check(archive.align(clientUs: 1_028_333, frameClockVerified: false).deviceTimeUs == nil, "unverified frame correspondence cannot produce a finish time")
check(archive.align(clientUs: 10_000_000, frameClockVerified: true).deviceTimeUs == nil, "stale network mapping never extrapolates indefinitely")
let farAnchor = NativeDeviceClock(id: "old", sessionId: session, deviceId: "timy", connectionId: "usb", source: "simulation", raw: "fixture", deviceTimeUs: 43_200_000_000, hostUs: 30_000_000)
check(NativeAlignmentArchive(session: session, heat: heat, maps: [map], anchors: [farAnchor]).align(clientUs: 1_028_333, frameClockVerified: true).deviceTimeUs == nil, "stale USB data prevents a mapped video time")
let other = NativeDeviceClock(id: "other", sessionId: session, deviceId: "timy", connectionId: "other-usb", source: "simulation", raw: "fixture", deviceTimeUs: 43_200_000_000, hostUs: 1_120_000)
check(NativeAlignmentArchive(session: session, heat: heat, maps: [map], anchors: [other]).align(clientUs: 1_028_333, frameClockVerified: true).deviceTimeUs == nil, "START and frame anchor must belong to the same device connection")
let before = NativeHeat(id: "early", sessionId: session, name: "fixture", state: "running", start: NativeRaceStart(eventId: "later", deviceId: "timy", connectionId: "usb", source: "simulation", raw: "C0", deviceTimeUs: 43_201_000_000, hostUs: 2_120_000))
let preStart = NativeAlignmentArchive(session: session, heat: before, maps: [map], anchors: [anchor]).align(clientUs: 1_028_333, frameClockVerified: true)
check(preStart.deviceTimeUs != nil && preStart.elapsedUs == nil, "pre-start video keeps device time but never invents positive elapsed")
let noStart = NativeAlignmentArchive(session: session, heat: nil, maps: [map], anchors: [anchor]).align(clientUs: 1_028_333, frameClockVerified: true)
check(noStart.deviceTimeUs != nil && noStart.elapsedUs == nil, "without START only the mapped device timestamp is available")
archive.invalidate(at: 0, reason: "USB changed")
check(archive.align(clientUs: 1_028_333, frameClockVerified: true).elapsedUs == nil, "connection interruption cannot silently resume the same recording")
let restored = try JSONDecoder().decode(NativeAlignmentArchive.self, from: JSONEncoder().encode(archive))
check(restored.align(clientUs: 1_028_333, frameClockVerified: true).reasons == ["USB changed"], "saved clock version and invalidation survive recovery")
let mismatch = NativeAlignmentArchive(session: "new-session", heat: heat, maps: [map], anchors: [anchor])
check(mismatch.align(clientUs: 1_028_333, frameClockVerified: true).deviceTimeUs == nil, "old maps and anchors cannot cross a PC restart")
let highRTT = NativeClockMap(id: "bad", sessionId: session, sampledClientUs: 1_020_000, offsetUs: 100_000, rttUs: 110_000, jitterUs: 0, samples: samples)
check(NativeAlignmentArchive(session: session, heat: heat, maps: [highRTT], anchors: [anchor]).align(clientUs: 1_028_333, frameClockVerified: true).elapsedUs == nil, "congested timing stays pending")
let midnight = NativeDeviceClock(id: "midnight", sessionId: session, deviceId: "timy", connectionId: "usb", source: "simulation", raw: "fixture", deviceTimeUs: 86_399_999_999, hostUs: 1_120_000)
check(NativeAlignmentArchive(session: session, heat: heat, maps: [map], anchors: [midnight]).align(clientUs: 1_028_333, frameClockVerified: true).deviceTimeUs == nil, "midnight is never unwrapped automatically")
let huge = NativeClockMap(id: "overflow", sessionId: session, sampledClientUs: 1_020_000, offsetUs: Double.greatestFiniteMagnitude, rttUs: 100, jitterUs: 0, samples: samples)
check(NativeAlignmentArchive(session: session, heat: heat, maps: [huge], anchors: [anchor]).align(clientUs: 1_028_333, frameClockVerified: true).deviceTimeUs == nil, "numeric overflow returns a pending record without a Swift trap")
let target = try NativePairTarget.parse("http://172.20.10.3:8765/setup#secret=synthetic")
check(target.server.absoluteString == "https://172.20.10.3:8766" && target.secret == "synthetic", "current desktop QR opens the matching HTTPS endpoint for native pairing")
check(try NativePairTarget.parse("https://172.20.10.3:8766/phone/#secret=synthetic").server == target.server, "web camera QR is also supported")
check(try NativePairTarget.parse("{\"server\":\"http://172.20.10.3:8765\",\"secret\":\"synthetic\"}").server == target.server, "legacy JSON pairing is handled without reusing the old v1 protocol")
for text in ["http://127.0.0.1:8765/setup", "file:///tmp/#secret=synthetic", "https://user:password@127.0.0.1/#secret=synthetic"] {
    do { _ = try NativePairTarget.parse(text); fatalError("unsafe pairing was accepted") }
    catch { print("PASS invalid pairing input rejected") }
}
print("Native Timy3 alignment computation checks passed; synthetic clock data only")
let delayed = NativeDeviceClock(id: "late", sessionId: session, deviceId: "timy", connectionId: "usb", source: "simulation", raw: "fixture", deviceTimeUs: 43_200_000_000, hostUs: 1_350_000)
let stable = NativeAlignmentArchive(session: session, heat: heat, maps: [map], anchors: [anchor, delayed])
check(stable.align(clientUs: 1_260_000, frameClockVerified: true).deviceTimeUs == 43_200_240_000, "230ms USB callback delay does not become a 230ms video timing shift")
var seeker = NativeFrameSeek()
check(seeker.request(0) == 0, "scrub starts one decoder operation")
for i in 1...1000 { precondition(seeker.request(i) == nil, "decoder backlog at \(i)") }
check(seeker.finished() == 1000 && seeker.finished() == nil && !seeker.busy, "rapid scrubbing decodes only the newest pending target without a backlog")

// Identical synthetic clock scenarios to NativeAutoSyncTests.cs. These measure
// computation consistency, not real USB/camera accuracy.
func driftSample(_ i: Int, ppm: Double = 80) -> NativeSyncSample {
    let t1 = Int64(100_000_000 + i * 500_000)
    let offset = 1_000_000 + Int64((ppm / 1_000_000 * Double(t1 + 1_000 - 100_000_000)).rounded())
    return NativeSyncSample(id: String(format: "s%03d", i), proof: "synthetic-not-acceptance",
                            t1: t1, t2: t1 + 1_000 + offset, t3: t1 + 1_000 + offset, t4: t1 + 2_000)
}
let driftSamples = (0..<120).map { driftSample($0) }, driftNow = driftSamples.last!.t4
let fit = NativeClockMap.make(session: session, samples: driftSamples, now: driftNow)!
check(fit.driftState == "tracking" && abs(fit.driftPpm! - 80) < 0.01, "automatic clock fitting tracks 80ppm instead of retaining the old offset-only aging error")
check(abs(fit.offset(at: driftNow - 2_000_000) - (1_000_000 + 0.00008 * Double(driftNow - 2_000_000 - 100_000_000))) < 1, "automatic offset belongs to the historical frame clock")
let repeatedFit = NativeClockMap.make(session: session, samples: fit.samples, now: driftNow)!
check(fit.samples.count <= 36 && repeatedFit.offsetUs == fit.offsetUs && repeatedFit.driftPpm == fit.driftPpm && repeatedFit.fitResidualUs == fit.fitResidualUs, "compact signed inputs reproduce the full automatic fit")
let warmFit = NativeClockMap.make(session: session, samples: Array(driftSamples.suffix(10)), now: driftNow)!
check(warmFit.driftState == "collecting" && warmFit.driftPpm == 0, "short history never invents a clock rate")
let burstSamples = driftSamples.enumerated().map { i, s in
    i % 7 == 0 ? NativeSyncSample(id: s.id, proof: s.proof, t1: s.t1, t2: s.t2 + 5_000, t3: s.t3 + 5_000, t4: s.t4 + 10_000) : s
}
check(abs(NativeClockMap.make(session: session, samples: burstSamples, now: driftNow)!.driftPpm! - 80) < 0.01, "queued roundtrips do not become drift corrections")
let stepSamples = driftSamples.enumerated().map { i, s in
    i >= 100 ? NativeSyncSample(id: s.id, proof: s.proof, t1: s.t1, t2: s.t2 + 8_000, t3: s.t3 + 8_000, t4: s.t4) : s
}
let stepFit = NativeClockMap.make(session: session, samples: stepSamples, now: driftNow)!
check(stepFit.driftState == "unstable" && stepFit.driftPpm == 0 && stepFit.offsetUs > fit.offsetUs + 7_000, "abrupt time changes use recent samples without a spurious fitted rate")
let gapSamples = driftSamples.enumerated().filter { $0.offset < 40 || $0.offset > 70 }.map(\.element)
check(NativeClockMap.make(session: session, samples: gapSamples, now: driftNow)!.driftPpm == 0, "sampling interruption disables rate extrapolation")
check(NativeClockMap.make(session: session, samples: driftSamples, now: driftNow + 6_000_000) == nil, "long history cannot substitute for fresh synchronization")
check(NativeClockMap.make(session: session, samples: Array(driftSamples.prefix(119)) + [driftSamples[0]], now: driftNow) == nil, "duplicate signed sample identities are rejected")
let asymmetricSamples = driftSamples.map { s in NativeSyncSample(id: s.id, proof: s.proof, t1: s.t1, t2: s.t2 + 4_000, t3: s.t3 + 4_000, t4: s.t4 + 4_000) }
let asymmetricFit = NativeClockMap.make(session: session, samples: asymmetricSamples, now: driftNow + 4_000)!
check(abs(asymmetricFit.offset(at: driftNow) - fit.offsetUs - 2_000) < 2, "unknown one-way asymmetry remains uncalibrated rather than being called zero delay")
let host = Double(driftNow) + fit.offset(at: driftNow)
let inverseAnchor = NativeDeviceClock(id: "inverse", sessionId: session, deviceId: "timy", connectionId: "usb", source: "timy", raw: "fixture", deviceTimeUs: 1_000_000, hostUs: Int64(host.rounded()))
check(abs(inverseAnchor.clientTime(using: fit)! - driftNow) <= 1, "anchor inverse mapping uses the same rate as forward frame mapping")
let negativeFit = NativeClockMap.make(session: session, samples: (0..<120).map { driftSample($0, ppm: -125) }, now: driftNow)!
check(negativeFit.driftState == "tracking" && abs(negativeFit.driftPpm! + 125) < 0.1, "negative clock drift stays stable")
let legacyJSON = "{\"id\":\"old\",\"sessionId\":\"test-session\",\"sampledClientUs\":100,\"offsetUs\":12345,\"rttUs\":1000,\"jitterUs\":0,\"samples\":[]}"
let oldMap = try JSONDecoder().decode(NativeClockMap.self, from: Data(legacyJSON.utf8))
check(oldMap.algorithm == nil && oldMap.offset(at: 999) == 12345, "old recordings decode and keep their original offset-only mapping")

let usbCert = Data(repeating: 1, count: 128).base64EncodedString()
let usbBootstrap = NativeUsbBootstrap(version: 1, deviceId: "phone", server: URL(string: "https://172.20.10.3:8766")!,
    token: String(repeating: "a", count: 64), bootstrapId: "bootstrap", computerId: "computer", sessionId: "usb-session",
    rootCertificate: usbCert, serverCertificate: usbCert)
let usbBytes = try JSONEncoder().encode(usbBootstrap)
check(try NativeUsbBootstrap.parse(usbBytes, deviceID: "phone") == usbBootstrap, "USB metadata is device-bound and accepts the local wired endpoint")
for device in ["other-phone", ""] {
    do { _ = try NativeUsbBootstrap.parse(usbBytes, deviceID: device); fatalError("cross-device USB metadata accepted") }
    catch { print("PASS foreign USB identity rejected") }
}
for endpoint in ["http://172.20.10.3:8765", "https://example.com:8766", "https://172.20.10.3:8766/private", "https://user:pass@172.20.10.3:8766", "https://127.0.0.1:8766"] {
    let invalid = NativeUsbBootstrap(version: 1, deviceId: "phone", server: URL(string: endpoint)!, token: usbBootstrap.token,
        bootstrapId: "test", computerId: "pc", sessionId: "s", rootCertificate: usbCert, serverCertificate: usbCert)
    do { _ = try NativeUsbBootstrap.parse(JSONEncoder().encode(invalid), deviceID: "phone"); fatalError("unsafe USB endpoint accepted") }
    catch { print("PASS non-USB endpoint metadata rejected") }
}

// Readiness applies the stricter native gate while old recordings still replay.
let qualified = driftSamples.map {
    NativeSyncSample(id: $0.id, proof: $0.proof, t1: $0.t1, t2: $0.t2 - 500, t3: $0.t3 - 500, t4: $0.t4 - 1_000)
}
let qualifiedNow = qualified.last!.t4
let qualifiedMap = NativeClockMap.make(session: session, samples: qualified, now: qualifiedNow, epoch: "gate-fixture")!
check(qualifiedMap.usable, "qualified continuous tracking can arm native capture")
check(!qualifiedMap.usable(at: qualifiedNow + 1_001_000) && !fit.usable && !warmFit.usable && !map.usable,
      "stale, epochless, collecting and legacy fits are rejected")
