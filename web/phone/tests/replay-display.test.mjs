import {test} from 'node:test';
import assert from 'node:assert/strict';
import {replayDisplayTime} from '../src/replay-display.mjs';
import {imageFitRect,linePosition,recordedLine,drawFinishLine} from '../src/finish-line.mjs';
const data={frames:{cameraMappingVerified:true,framePtsUs:[0,8333],frameClientUs:[1000000,1008333]},alignment:{sessionId:'s',version:2,maps:[{sessionId:'s',sampledClientUs:1000000,offsetUs:100000,rttUs:1000,jitterUs:0,samples:[1,2,3,4,5]}],anchors:[{sessionId:'s',hostUs:1100000,deviceTimeUs:43200000000,deviceId:'d',connectionId:'c',source:'timy'}],start:{deviceTimeUs:43199000000,hostUs:100000,deviceId:'d',connectionId:'c',source:'timy'}}};
test('replay shows archived device and elapsed preview before zero without enabling adoption',()=>{
 const t=replayDisplayTime(data,null,.008333);assert.equal(t.deviceUs,43200008333);assert.equal(t.elapsedUs,1008333);assert.equal(t.previewOnly,true);assert.match(t.reason,/尚未固定/);
 const noStart=structuredClone(data);delete noStart.alignment.start;const no=replayDisplayTime(noStart,null,.008333);assert.equal(no.deviceUs,43200008333);assert.equal(no.elapsedUs,null);assert.match(no.reason,/未关联本组起跑/);
 const zero={framePtsUs:0,deviceUs:43201000000,startDeviceUs:43199000000,reason:'fixed'};
 const fixed=replayDisplayTime(data,zero,.008333);assert.equal(fixed.deviceUs,43201008333);assert.equal(fixed.previewOnly,false);
 assert.equal(replayDisplayTime(data,{...zero,deviceUs:null},.008333).deviceUs,null);
 assert.equal(replayDisplayTime({...data,alignment:null},null,.008333).deviceUs,null);
});
test('line follows actual upright picture rather than letterbox and preserves normalized archive position',()=>{
 const close=(actual,expected)=>{for(const key of Object.keys(expected))assert.ok(Math.abs(actual[key]-expected[key])<1e-8);};
 close(imageFitRect(1000,500,1080,1920),{left:359.375,top:0,width:281.25,height:500});
 close(imageFitRect(1000,500,1920,1080),{left:55.55555555555554,top:0,width:888.8888888888889,height:500});
 assert.equal(linePosition(NaN),.5);assert.equal(linePosition(2),.5);
 assert.equal(recordedLine({framePtsUs:[0,8333],frameFinishLinePositions:[.3,.7]},8333),.7);assert.equal(recordedLine({},0),.5);
 const calls=[],context={save(){},restore(){},beginPath(){},moveTo:(x,y)=>calls.push([x,y]),lineTo:(x,y)=>calls.push([x,y]),stroke(){}};
 drawFinishLine({width:1920,height:1080},context,.75);assert.deepEqual(calls,[[1440,0],[1440,1080]]);
});
