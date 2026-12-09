import test from 'node:test';import assert from 'node:assert/strict';
import {nativePlaybackTime,deviceTimeText} from '../src/native-playback-time.mjs';
const archive={frames:{cameraMappingVerified:true,framePtsUs:[0,8300,19400],frameClientUs:[1000000,1008300,1019400]},alignment:{version:2,sessionId:'s',maps:[{id:'map',sessionId:'s',sampledClientUs:1000000,offsetUs:100000,rttUs:1000,jitterUs:10,samples:[1,2,3,4,5]}],anchors:[{id:'usb',sessionId:'s',hostUs:1100000,deviceTimeUs:43200000000,deviceId:'d',connectionId:'c',source:'timy'}],start:{deviceTimeUs:43199000000,hostUs:100000,deviceId:'d',connectionId:'c',source:'timy'}}};
test('scrub time follows actual variable PTS and recording clock, not nominal FPS',()=>{const t=nativePlaybackTime(archive,.0194);assert.equal(t.index,2);assert.equal(t.deviceUs,43200019400);assert.equal(t.elapsedUs,1019400);assert.equal(deviceTimeText(t.deviceUs),'12:00:00.019');});
test('oldest frame, pre-start, missing start and invalid mappings remain explicit',()=>{assert.equal(nativePlaybackTime(archive,0).index,0);const copy=structuredClone(archive);copy.frames.cameraMappingVerified=false;assert.equal(nativePlaybackTime(copy,.0194).deviceUs,null);copy.frames.cameraMappingVerified=true;copy.alignment.start=undefined;assert.equal(nativePlaybackTime(copy,.0194).elapsedUs,null);copy.alignment.invalidFromClientUs=0;assert.equal(nativePlaybackTime(copy,.0194).deviceUs,null);});
test('USB delay envelope and preserved v1 algorithm use their own recording version',()=>{const copy=structuredClone(archive);copy.alignment.anchors.push({...copy.alignment.anchors[0],hostUs:1119300,deviceTimeUs:43199800000});assert.equal(nativePlaybackTime(copy,.0194).deviceUs,43200019400);copy.alignment.version=1;assert.notEqual(nativePlaybackTime(copy,.0194).deviceUs,43200019400);});
test('new automatic clock rate is evaluated at the historical frame while legacy times remain unchanged',()=>{
 const copy=structuredClone(archive);copy.alignment.version=3;
 Object.assign(copy.alignment.maps[0],{algorithm:'auto-clock-offset-drift-v1',driftPpm:100,sampledClientUs:5019400});
 assert.equal(nativePlaybackTime(copy,.0194).deviceUs,43200019000);
 assert.equal(nativePlaybackTime(archive,.0194).deviceUs,43200019400);
});
test('unknown and nonfinite automatic corrections cannot display a manufactured timer time',()=>{
 for(const fields of [{algorithm:'unknown',driftPpm:0},{algorithm:'auto-clock-offset-drift-v1',driftPpm:NaN},{algorithm:'auto-clock-offset-drift-v1',driftPpm:201}]){
  const copy=structuredClone(archive);Object.assign(copy.alignment.maps[0],fields);assert.equal(nativePlaybackTime(copy,.0194).deviceUs,null);
 }
});
