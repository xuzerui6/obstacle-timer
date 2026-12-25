// The server revalidates the signed evidence and duration bounds on adoption.
export function matchesFinishBasis(zero, target, startEventId) {
 const start = zero?.proof?.start;
 return !!startEventId && start?.eventId === startEventId &&
  !!zero.syncBounds && zero.recordingId === target.recordingId &&
  Number.isSafeInteger(target.framePtsUs) && zero.framePtsUs === target.framePtsUs &&
  Number.isSafeInteger(zero.startDeviceUs) && start.deviceTimeUs === zero.startDeviceUs &&
  Number.isSafeInteger(zero.deviceUs) && zero.deviceUs >= zero.startDeviceUs;
}
