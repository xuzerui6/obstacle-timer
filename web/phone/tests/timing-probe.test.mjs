import test from 'node:test';import assert from 'node:assert/strict';import {summarizeTimingProbe} from '../src/timing-probe.mjs';
test('probe reports round trips without inventing a one-way correction or accuracy pass',()=>{
 const samples=Array.from({length:20},(_,i)=>({t1:i*10000,t2:i*10000+5000,t3:i*10000+5100,t4:i*10000+2100}));
 const s=summarizeTimingProbe(samples);assert.equal(s.minRttUs,2000);assert.equal(s.p95RttUs,2000);assert.equal(s.oneWayDelayUs,null);assert.equal(s.passes10ms,false);
});
test('USB diagnostic keeps reconnects separate and never treats relative mapping as absolute delay',()=>{
 const anchors=[{sessionId:'s',connectionId:'c',deviceId:'d',hostUs:4000000,deviceTimeUs:1000000},{sessionId:'s',connectionId:'c',deviceId:'d',hostUs:5010000,deviceTimeUs:2000000}];
 assert.equal(summarizeTimingProbe([],anchors).usbMappingSpreadUs,10000);
 anchors[1].connectionId='new';assert.equal(summarizeTimingProbe([],anchors).usbMappingSpreadUs,undefined);
});
