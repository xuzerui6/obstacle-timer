import Foundation

@main struct AlignmentBatch1 {
    static func main() throws {
        let now: Int64 = 40_000_000
        let burst = (0..<800).map { i -> NativeSyncSample in
            let t = now - Int64(800 - i) * 40_000
            return NativeSyncSample(id: "burst-\(i)", proof: "test", t1: t, t2: t + 400, t3: t + 400, t4: t + 800)
        }
        let input = NativeClockMap.fitInput(burst, now: now)
        precondition(input.count <= 120 && input.first?.id == "burst-0" && input.last?.id == "burst-799")
        precondition(NativeClockMap.make(session: "dense", samples: input, now: now, epoch: "test")?.usable == true)
        let session = "session-1"
        let samples = (0..<5).map { index in
            NativeSyncSample(id: "proof-\(index)", proof: "synthetic", t1: now - 3_000, t2: now - 2_000,
                             t3: now - 2_000, t4: now - 1_000)
        }
        let map = NativeClockMap.make(session: session, samples: samples, now: now)!
        let anchor = NativeDeviceClock(id: "anchor", sessionId: session, deviceId: "timy", connectionId: "usb",
                                       source: "timy", raw: "synthetic", deviceTimeUs: 1_000_000, hostUs: now - 500)

        func readiness(paired: Bool = true, authenticated: Bool = true, online: Bool = true, currentSession: String? = nil,
                       map: NativeClockMap?, anchor: NativeDeviceClock?, at time: Int64? = nil) -> NativeRecordingReadiness {
            NativeRecordingReadiness.evaluate(paired: paired, authenticated: authenticated, session: currentSession ?? session, timyOnline: online,
                                              map: map, anchor: anchor, now: time ?? now)
        }
        precondition(readiness(paired: false, map: map, anchor: anchor) == .unpaired)
        precondition(readiness(authenticated: false, map: map, anchor: anchor) == .connecting)
        precondition(readiness(online: false, map: map, anchor: anchor) == .waitingForTimy)
        precondition(readiness(map: nil, anchor: anchor) == .waitingForMap)
        precondition(readiness(map: map, anchor: nil) == .waitingForAnchor)
        precondition(readiness(map: map, anchor: anchor) == .ready)
        precondition(readiness(map: map, anchor: anchor, at: now + NativeSyncLimits.mapAgeUs + 1) == .waitingForMap)
        precondition(readiness(currentSession: "session-2", map: map, anchor: anchor) == .waitingForMap)
        let newSessionMap = NativeClockMap.make(session: "session-2", samples: samples, now: now)!
        precondition(readiness(currentSession: "session-2", map: newSessionMap, anchor: anchor) == .waitingForAnchor)
        let expiredAnchor = NativeDeviceClock(id: "old", sessionId: session, deviceId: "timy", connectionId: "usb",
                                             source: "timy", raw: "old", deviceTimeUs: 500, hostUs: now - NativeSyncLimits.anchorAgeUs - 1)
        precondition(readiness(map: map, anchor: expiredAnchor) == .waitingForAnchor)
        let degradedMap = NativeClockMap(id: "degraded", sessionId: session, sampledClientUs: now, offsetUs: 0,
                                         rttUs: NativeSyncLimits.maxRttUs + 1, jitterUs: 0, samples: samples)
        precondition(readiness(map: degradedMap, anchor: anchor) == .poorMap)
        print("PASS authenticated recording gate rejects stale maps, changed sessions, expired anchors and degraded sync")

        var archive = NativeAlignmentArchive(session: session, heat: nil, maps: [map], anchors: [anchor])
        archive.recordingStartedClientUs = now - 500_000
        archive.evidenceThroughClientUs = now
        archive.interrupt(reason: "link disconnected")
        archive.invalidate(at: now + 500, reason: "later")
        let restored = try JSONDecoder().decode(NativeAlignmentArchive.self, from: JSONEncoder().encode(archive))
        precondition(restored.align(clientUs: now, frameClockVerified: true).deviceTimeUs != nil)
        precondition(restored.invalidFromClientUs == now + 1)
        precondition(restored.align(clientUs: now + 1, frameClockVerified: true).reasons == ["link disconnected"])
        let fixed = NativeReplayZero(requestId: "zero", framePtsUs: 0, version: 1, deviceUs: 1_000_000,
                                     startDeviceUs: nil, reason: "")
        precondition(NativeReplayTimeline.frame(zero: fixed, archive: restored, pts: 12, clientUs: now,
                                               verified: true).deviceTimeUs == 1_000_012)
        precondition(NativeReplayTimeline.frame(zero: fixed, archive: restored, pts: 13, clientUs: now + 1,
                                               verified: true).deviceTimeUs == nil)
        print("PASS the cutoff is exclusive with the same fixed-zero PTS semantics as desktop")
    }
}
