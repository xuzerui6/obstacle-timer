import test from 'node:test';import assert from 'node:assert/strict';
import {selectFrameClock} from '../src/frame-clock.mjs';
test('Safari zero, foreign-epoch and future capture clocks fall back to a sane presentation clock',()=>{
 for(const captureTime of [0,999999999,1400,NaN,undefined]){const r=selectFrameClock({captureTime,presentationTime:1200},1300000);assert.equal(r.source,'rvfc-presentationTime');assert.equal(r.clientUs,1200000);}
});
test('unavailable or invalid native frame clocks use an explicitly estimated callback timestamp',()=>{
 const r=selectFrameClock({captureTime:0,presentationTime:0},1300000);assert.equal(r.source,'rvfc-callback-estimate');assert.equal(r.clientUs,1300000);assert.match(r.clockIssue,/估算/);
 assert.equal(selectFrameClock({captureTime:1250,presentationTime:1260},1300000).source,'rvfc-captureTime');
});
