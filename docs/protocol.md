# Protocol v4 — camera-primary torso events, independent optical backup

## Windows0.7.3 optional notes

Judge operations accept empty notes, including corrections, revoke/restore, binding changes, source selection and group closure/reopen. The engine appends an operation description when no note is supplied. Immutable operation hashes continue to cover the original submitted command, not the generated history description. An explicit event-review action still records confirmation independently from an unreviewed event. Proof, ownership, one-to-one binding, state and version checks are unchanged. Native recording association accepts an empty note and retains its immutable ownership/link checks. Desktop HTML is served with `Cache-Control: no-store`; embedded navigation adds the installed release version without clearing IndexedDB or originals.

## Windows0.7.2 / iPhone0.5.2 display extensions

Native H264 headers optionally carry `finishLine` (finite normalized 0..1 in the upright displayed picture). `frames.json` optionally carries `frameFinishLinePositions`, aligned with original PTS and rotation arrays. Missing values default to0.5. The overlay is not burned into MP4. Manual review submissions/rows optionally carry `finishLine`; screenshot and value append together without changing time or adopted results. Requests without the field retain their legacy hash representation.

Before an explicit zero, replay may display archived per-frame device time and elapsed when a valid matching START exists; it cannot adopt or save a fixed-zero result. Existing invalid/pending zeros never fall back to this preview. The authenticated read-only phone review-state response includes historical same-session START for an original associated later. Missing frame/clock/START evidence remains explicitly missing. Opening/seeking clears the previous picture's time HUD until the corresponding frame is displayed.

## Windows 0.7.0 native API v2 (global transport remains v4)

`GET /api/native/session` advertises nativeApiVersion=2 and feature names. Old clients retain upload compatibility. `POST /api/native/capture-state` sends immutable captureId/deviceId/sessionId/heatId, increasing revision and starting/recording/stopping/saved/failed. Same revision with changed content is409, older versions are acknowledged without changing current state; terminal captures cannot reopen. Stop requests contain both heatId and captureId, acknowledged by saved/failed state, independent from original-transfer receipts.

Local same-origin desktop endpoints: `GET /api/native-view/heats`, `GET /api/native-view/heats/{id}/manual-review`, and `POST /api/native-view/heats/{id}/manual-results/{adopt|revoke|restore|backup}`. Commands contain immutable requestId, heatId, runId, expectedHeatVersion, expectedRevision, reviewId, note. Adoption requires existing fixed-zero-pts-v1 review and verified original, historical signed sync/USB/start/frame proof and screenshot. Missing evidence fails closed. Revoke/restore/backup and replacements require a reason. Save-review is separate from adoption; every adopted result freezes its review/zero/proof identifiers. Duplicate immutable commands return the original response; concurrent revisions409 retain the former result.

Phone `GET /api/native/recordings/{id}/review-state` is authenticated/owner-scoped and read-only. It supplies the desktop zero and adoption state for auxiliary playback, never grants score-write authority. An unassigned original may be explicitly associated through local `POST /api/native-view/recordings/{id}/associate`, only with historical same-session device/start evidence and an audit reason; no direct reassignment after existing ownership/review.

SQLite schema5 indexes native originals, zeros, reviews, capture states and audited links. The desktop monitor IndexedDB2 keeps the old pending-review store plus drafts and operation outbox. Old nested result records and wire v4 origins remain unchanged. Manual result quality is always unverified unless a separate measured validation process supports a future policy; no synthetic profile is imported.

UTF-8 JSON, camelCase, microsecond integer clocks. HTTP8765 supplies setup/CA; HTTPS/WSS8766 supplies phone, pairing and authenticated APIs. Pair/state/health advertise protocol4. v2 clients are rejected by the phone. Legacy result endpoints cannot write any heat-owned runner's official time. Group administration and source selection are local WPF operations, never LAN admin endpoints.

New Heat.finishAuthority is camera-primary; missing historical JSON fields default to timy-device. requireRecordingBeforeStart:false retains manual camera operation. C0/C0M records common start; C1/C1M forms an independent one-to-one backup queue. Hardware backup elapsed uses device-time difference. Only explicit source selection with reason changes official source to photocell-backup. Video, optical and review revisions are independent. All binding/source operations snapshot optical bindings, visual bindings and selected sources in the transaction log.

## Capture and timestamps

RecordingReady adds captureFingerprint and frozen VisionSettings {lineX,top,bottom,left,right,direction,fixedSide}. Fingerprint contains phone device ID, UA, camera ID, actual dimensions/fps, codec, model and frame adapter implementation. A recording retry cannot mutate the fingerprint/settings. Original metadata, actual variable PTS and first preview stamp are diagnostics; recorder-start+PTS never computes primary elapsed.

Phone loads bundled BodyPix2.2.1 MobileNet .75, stride8, quant2, TFJS4.22/WASM. Worker uses torso_front/torso_back (official IDs12/13), largest connected torso mask, conservative multi-target association and a following frame. Pixel bytes are copied synchronously with rVFC metadata before inference. Prefer captureTime if available, else explicitly identify rvfc-presentationTime as requiring calibration. Latest-ready inference has at most one submitted frame: while Worker is busy, recording continues and analysis samples the next fresh frame when ready. Analysis input has a 320px maximum edge; full-resolution originals are retained. Tracker retains crossing-neighbor frames; sparse analysis intervals remain pending through frame-gap gates. Every emitted track is latched. Ambiguous reidentification cannot auto-confirm.

WebSocket sync {id,t1} returns {id,t1,t2,t3,sessionId,proof}. Proof is HMAC-SHA256 over session/device/id/t1/t2/t3 using the server-only pairing secret. Phone appends t4 and stores signed sample windows with immutable frame evidence; server checks signature, clock session and fit. Low RTT is a runtime condition only.

## Visual API

POST /api/vision-events accepts VisionSubmission: requestId,eventId,heatId,recordingId,deviceId,trackId,modelVersion,captureFingerprint,settings,clock,beforeMediaUs,afterMediaUs,maxFrameGapUs,confidence,ambiguous,issues[],frameHashes[3]. clock includes sessionId,pageClockId,mapId,source,mediaUs,clientUs,callbackClientUs,samples[{id,t1,t2,t3,t4,proof}]. Processing completion and arrival times are excluded. Immutable retries are idempotent, one crossing per recording/track, all owners must match.

POST /api/vision-events/{id}/correspondence accepts requestId,eventId,beforePtsUs,framePtsUs,afterPtsUs,maxHashDistance,uniquenessMargin,hashes[3],recordingSha256. Phone decodes actual raw video frames, compares 256-bit pixel difference hashes near a diagnostic search window, requires unique matches and ordered three frames. Search-window estimate never sets finish time. Server verifies original receipt SHA256, ownership, order, hash distances and margins; ambiguous/missing correspondence remains pending. Correspondence reports and changes append history.

GET/POST /api/heat-evidence/{id}/{kind}?heatId=...&offset=...&length=...&sha256=... retains resumable verified uploads. Visual event kinds: image,before,after,mask,metadata. Original uses recordingId/video and is shared once. Upload screenshot/mask metadata before original. Phone retains every source file. Five receipts alone cannot confirm; original correspondence and validated profile must also pass. Existing /api/reviews adds visionEventId; a manual frame change invalidates primary approval if selected PTS lacks matching clock evidence. It cannot overwrite device backup.

## Approval

Candidate estimate = mapped frame client monotonic time − start USB callback host time + measured USB delay correction − measured camera delay correction. Timy hardware start is retained separately. Signed round trips plus affine drift fit supply mapping; wrong session, poor RTT/jitter/age, ambiguous identity, missing frame, poor confidence, incomplete evidence or no matching profile all prevent approval. Primary score is confirmed only after background evidence/frame checks. If already explicitly using backup, later evidence does not silently switch source.

CameraValidationProfile binds rig/capture/model/clock/settings, correction parameters, runtime limits, reference method, reviewer and ≥100 traceable actual comparisons. Max absolute error≤10000us, reference uncertainty≤1000us, unique measurement IDs and normal/congested/long/frame-gap conditions required. No profiles ship. Import is local, append-only and versioned by new profile ID. The operator must substantiate actual measurement truth; software validates reported numeric conditions, not physical truth.

OfficialSource camera requires full eligibility; photocell-backup requires matched verified device event plus explicit reason. Undo of an adopted backup requires renewed source review. Revisions preserve past scores and source. Ranking uses official confirmed results only and heat rounding, excludes simulation and legacy estimates.

SQLite schema4 stores nested visual events with heats and validation_profiles plus existing runs/evidence/audits. Migration from1/2/3 uses SQLite backup API to pre-v4 snapshot before mutation, preserving historical timingMethod and default timy-device authority. Phone IndexedDB schema3 adds analysisJobs while preserving clips/chunks/reviews/visual outbox. Host restart creates a fresh clock epoch: pending old-session candidates cannot be silently mapped into it; accepted historical revisions remain stored.


## 0.4.1 diagnostics and explicit pending closure

Authenticated WSS visionStatus carries heatId,recordingId,status,captured,analyzed,people,torsoPixels,queued,generated,saved,lastError. The host checks ownership and displays recent per-group diagnostics. It is operational status, not timing evidence. Ending a group locally can explicitly close with pending records: original unmatched events remain unassigned, existing statuses/results remain, unfinished athletes receive an append-only pending revision and require source review. closedWithPending/closureNote and an audit record retain the decision. The phone stops and saves its recording when that group becomes closed. Strict complete closure remains available. No LAN group-administration endpoint is added.

## v4 candidate origins, sessions and original reanalysis

App version0.5.0 is advertised alongside protocol4 in pairing, state and health. New model version is bodypix-2.2.1-m075-s8-q2-torso-v2. The capture and rig fingerprints include new session/pixel adapters; legacy measured profiles cannot enable this pipeline.

VisionSubmission adds origin (live/offline/manual), geometry {width,height,hashVersion:dhash256-v1}, originalFramePtsUs and analysisRunId. Live still requires pixel-bound FrameClockEvidence. Offline/manual explicitly use clock:null, actual original PTS, and an analysis configuration key. POST /api/vision-candidates/offline checks device/heat/shared-recording ownership and immutable request IDs, rejects supplied clocks, and can only produce unmapped candidates with estimatedElapsedUs:null and eligible:false. It cannot update an official score. Rescan identity binds recording/config/PTS/person instance/mask, distinguishing people in the same frame. Old POST /api/vision-events payloads and evidence are accepted conservatively; missing geometry/legacy model stays pending.

Worker RPC carries requestId plus sessionId and checks worker epoch on delivery. Each recording, reset and offline task starts a fresh session. Load timeout30s, frame timeout10s; live recovery retries at most twice before explicit manual retry. No stale response can complete a new session request. Original recording remains independent.

Offline jobs persist ranges, last processed actual PTS and progress in IndexedDB3. Resume replays a small overlap to reconstruct continuity; immutable candidate IDs suppress repeats. Recording preempts the task. MP4 indexing honors tfdt fragment boundaries rather than smoothing gaps with an estimated previous duration; WebM metadata indexing skips encoded payloads with bounded reads. Original frame matching uses stored analysis geometry/hash version. No offline PTS is converted to official elapsed time.

## v4 stop requests and file verification

State.recordingStopRequests is an array of {heatId,recordingId} for all device-owned unacknowledged requests, including archived groups. Empty recordingId permits first metadata registration after closure. POST /api/recording-ready can acknowledge that immutable late registration without reopening timing. POST /api/recording-status with recording:false separately confirms saved state; a newer active group never changes the ownership of an older acknowledgment. Heat.stopRecordingRequested and recordingSaveConfirmed are distinct from business closure/recordingStopped.

VisionEvent.fileVerificationState (queued/verified/needs-review/unmapped) and verificationNote are independent of evidence receipts. POST /api/vision-events/{id}/verification accepts {state,reason}; verified requires a server-accepted SHA-bound FrameCorrespondence. A file upload cannot assert clock validity. Correspondence failures can be retried. Lightweight candidate/screenshots, chunked originals and decoding verification use separate scheduling; recording preempts original transfer between chunks and decoding between frames. HTTP timeout/backoff applies, 401/403 asks for re-pairing, 409 blocks the immutable item for review. Neither pairing nor upgrades erase files.

WSS visionStatus also carries stage and analysisSessionId with counters. These are operational diagnostics only. DNS/DNF/DSQ state is protected against asynchronous evidence and unbinding; source selection and score revisions remain transactional and idempotent.
