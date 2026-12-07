import test from 'node:test';
import assert from 'node:assert/strict';
import {videoZeroTime} from '../src/video-zero-time.mjs';
const data={frames:{cameraMappingVerified:true,framePtsUs:[0,8333,50000,58333],frameClientUs:[1000000,1008333,1050000,1058333]},alignment:{maps:[],anchors:[]}};
const zero={framePtsUs:8333,deviceUs:43200008333,startDeviceUs:43199000000,reason:'estimated'};
test('fixed T0 advances by actual PTS across dropped frames, never by frame count or new USB readings',()=>{
 const t=videoZeroTime(data,zero,.05);assert.equal(t.relativeUs,41667);assert.equal(t.deviceUs,43200050000);assert.equal(t.elapsedUs,1050000);
 const changed=structuredClone(data);changed.alignment.maps=[{offsetUs:99999999}];changed.alignment.anchors=[{deviceTimeUs:1}];
 assert.deepEqual(videoZeroTime(changed,zero,.05),t);
});
test('zero selection is required and does not manufacture a missing historical device time or start',()=>{
 assert.equal(videoZeroTime(data,null,.05).deviceUs,null);
 assert.equal(videoZeroTime(data,{...zero,deviceUs:null},.05).deviceUs,null);
 assert.equal(videoZeroTime(data,{...zero,startDeviceUs:null},.05).elapsedUs,null);
 assert.equal(videoZeroTime(data,zero,0).deviceUs,null);
});
test('midnight, invalidated capture and clock rollback cannot silently yield a valid time',()=>{
 assert.equal(videoZeroTime(data,{...zero,deviceUs:864e8-1},.05).deviceUs,null);
 assert.equal(videoZeroTime({...data,alignment:{invalidFromClientUs:1040000}},zero,.05).deviceUs,null);
 const broken=structuredClone(data);broken.frames.frameClientUs[2]=999999;assert.equal(videoZeroTime(broken,zero,.05).deviceUs,null);
});
test('changing origin does not mutate an earlier saved origin or its computed frame time',()=>{
 const old=videoZeroTime(data,zero,.05),next={...zero,framePtsUs:50000,deviceUs:43200100000};
 assert.equal(videoZeroTime(data,next,.058333).deviceUs,43200108333);assert.deepEqual(videoZeroTime(data,zero,.05),old);
});
