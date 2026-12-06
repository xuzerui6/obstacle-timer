import Foundation
func check(_ value: Bool, _ label: String) { precondition(value, label); print("PASS \(label)") }
let session = "test-session"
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
