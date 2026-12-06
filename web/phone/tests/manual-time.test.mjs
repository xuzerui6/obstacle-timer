import test from 'node:test';
import assert from 'node:assert/strict';
import {deviceTime,elapsedTime,reviewTime,firstTimedFrameIndex,referenceDiagnostics} from '../src/manual-time.mjs';
const make=()=>({recorderStartedClientUs:999999999,view:{heat:{sessionId:'s',start:{deviceId:'usb',connectionId:'c',source:'timy',deviceTimeUs:43200e6,hostUs:10e6}}},timeReferences:[
 {sessionId:'s',pageClockId:'p',mapId:'m',source:'rvfc-presentationTime',mediaUs:10e6,clientUs:20e6,callbackClientUs:20e6+10000,samples:Array(5).fill({}),
  map:{sessionId:'s',offsetUs:1e6,sampledClientUs:20e6},device:{id:'anchor',sessionId:'s',deviceId:'usb',connectionId:'c',source:'timy',deviceTimeUs:43210e6,hostUs:21e6}}
]});
test('manual review derives frame device time and elapsed from captured frame reference, not recorder button time',()=>{
 const c=make(),result=reviewTime(c,2.1e6,.1e6);assert.equal(result.elapsedUs,12e6);assert.equal(result.finishDeviceTimeUs,43212e6);assert.equal(result.evidence.originalOriginPtsUs,.1e6);
 c.recorderStartedClientUs=-999;assert.equal(reviewTime(c,2.1e6,.1e6).elapsedUs,12e6);assert.match(result.quality,/估算/);
});
test('restoring persisted metadata keeps the same offline manual estimate without a live PC connection',()=>{
 const c=make();assert.deepEqual(reviewTime(JSON.parse(JSON.stringify(c)),2e6,0),reviewTime(c,2e6,0));
});
test('missing mapping, device replug, wrong session and late extrapolation cannot invent totals',()=>{
 assert.equal(reviewTime({},2e6,0).elapsedUs,undefined);
 const old=make();delete old.timeReferences;assert.equal(reviewTime(old,2e6,0).elapsedUs,undefined);
 for(const [key,value] of [['connectionId','other'],['deviceId','other'],['sessionId','other'],['id','']]){const c=make();c.timeReferences[0].device[key]=value;assert.equal(reviewTime(c,2e6,0).elapsedUs,undefined);}
 assert.equal(reviewTime(make(),100e6,0).elapsedUs,undefined);
 const delayed=make();delayed.timeReferences[0].device.hostUs-=4e6;assert.equal(reviewTime(delayed,2e6,0).elapsedUs,undefined);
});
test('file PTS offset, reverse frames and midnight stay explicit; cut/up/round use group display rules',()=>{
 assert.equal(reviewTime(make(),0,1).elapsedUs,undefined);
 const c=make();c.view.heat.start.deviceTimeUs=86399e6;assert.equal(reviewTime(c,2e6,0).elapsedUs,undefined);
 assert.equal(elapsedTime(12345678,{unitUs:10000,rounding:'cut'}),'12.34');assert.equal(elapsedTime(12345678,{unitUs:10000,rounding:'up'}),'12.35');assert.equal(elapsedTime(12345678,{unitUs:10000,rounding:'round'}),'12.35');
 assert.equal(deviceTime(43210190000),'12:00:10.19');assert.equal(deviceTime(undefined),'—');
});
test('recording before START retains pre-start reference and opens review at the first timed frame',()=>{
 const c=make();c.view.heat.start.deviceTimeUs+=15e6;c.view.heat.start.hostUs=26e6;
 const before=reviewTime(c,.1e6,.1e6);assert.match(before.reason,/起跑前/);assert.equal(before.finishDeviceTimeUs,43210e6);assert.equal(before.elapsedUs,undefined);
 const after=reviewTime(c,7.1e6,.1e6);assert.equal(after.elapsedUs,2e6);
 assert.equal(firstTimedFrameIndex(c,[.1,1.1,2.1,3.1,4.1,5.1,6.1,7.1]),5);
});
test('legacy invalid frame clock can recover from its saved callback and signed network sample pool',()=>{
 const c=make(),r=c.timeReferences[0];r.originalClientUs=0;r.clientUs=0;r.map=undefined;
 const samples=Array.from({length:5},(_,i)=>({id:String(i),t1:19e6+i*100,t2:20e6+i*100,t3:20e6+i*100,t4:19e6+i*100,proof:'saved'}));
 r.samples=samples;r.callbackClientUs=20e6;
 const result=reviewTime(c,2.1e6,.1e6);assert.equal(result.elapsedUs,12e6);assert.equal(result.evidence.referenceFrame.source,'rvfc-callback-estimate');assert.equal(c.timeReferences[0].clientUs,0);
 assert.equal(referenceDiagnostics(c).mapped,1);
});
test('experimental fixed correction is subtracted once and keeps the uncorrected timestamp',()=>{
 const c=make();c.delayCorrectionUs=50000;const r=reviewTime(c,2.1e6,.1e6);
 assert.equal(r.elapsedUs,11950000);assert.equal(r.uncorrectedFinishDeviceTimeUs-r.finishDeviceTimeUs,50000);
 assert.equal(r.evidence.delayCorrectionUs,50000);assert.equal(c.timeReferences[0].device.deviceTimeUs,43210e6);
 c.delayCorrectionUs=2e6+1;assert.equal(reviewTime(c,2.1e6,.1e6).elapsedUs,undefined);
});
