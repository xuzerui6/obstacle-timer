import {test} from 'node:test';
import assert from 'node:assert/strict';
import {excludedRanges,selectPortPair,freePortPair} from '../e2e/test-host-port.mjs';

test('Windows reserved ranges are parsed independently of localized headings',()=>{
 assert.deepEqual(excludedRanges('起始端口 结束端口\r\n  30000 30099 *\r\n  41000 41059\r\n invalid 0'),[[30000,30099],[41000,41059]]);
});
test('test hosts skip occupied ports, reserved ranges and an unavailable TLS neighbor',()=>{
 const candidates=[29999,30000,30099,41060,50000];
 assert.equal(selectPortPair(new Set([41061]),[[30000,30099]],()=>candidates.shift()),50000);
});
test('no usable test pair fails explicitly rather than starting a hidden error dialog',()=>{
 assert.throws(()=>selectPortPair(new Set(),[[1,65535]],()=>30000),/No available/);
});
test('the platform test-port inventory produces a usable adjacent port selection',async()=>{
 const port=await freePortPair();assert.ok(Number.isInteger(port)&&port>0&&port<65535);
});
