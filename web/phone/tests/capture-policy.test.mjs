import test from 'node:test';import assert from 'node:assert/strict';
import {captureConstraints,validateCaptureRate,recordingCadence} from '../src/capture-policy.mjs';
test('ordinary preview can negotiate its actual fps without weakening mandatory recording mode',()=>{
 assert.deepEqual(captureConstraints(120,'preview').video.frameRate,{ideal:120,max:120});
 assert.equal(captureConstraints(120).video.frameRate.exact,120);
 assert.throws(()=>validateCaptureRate({frameRate:60},120));
});
test('120fps is mandatory by default and a lower mode needs explicit selection',()=>{
 assert.equal(captureConstraints().video.frameRate.exact,120);assert.equal(captureConstraints(60).video.frameRate.exact,60);
 assert.throws(()=>validateCaptureRate({frameRate:60},120),/未开始录像/);assert.throws(()=>validateCaptureRate({},120));
 assert.doesNotThrow(()=>validateCaptureRate({frameRate:119.88},120));
});
test('original cadence checks actual PTS and cannot turn 60fps or frame gaps into 120fps',()=>{
 const times=fps=>Array.from({length:121},(_,i)=>10+i/fps);
 assert.equal(recordingCadence(times(60),120).verified,false);assert.equal(recordingCadence(times(120),120).verified,true);
 const gaps=times(120);for(let i=60;i<gaps.length;i++)gaps[i]+=.1;
 assert.equal(recordingCadence(gaps,120).verified,false);assert.equal(recordingCadence([],120).verified,false);
});
