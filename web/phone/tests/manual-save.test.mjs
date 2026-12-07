import {test} from 'node:test';
import assert from 'node:assert/strict';
import {manualBlockReason,selectedNativePts,saveManual} from '../src/manual-save.mjs';
test('missing frame index cannot slip through NaN arithmetic before screenshot error handling',()=>{
 for(const pts of [undefined,null,[]])assert.throws(()=>selectedNativePts(pts,.5),/帧/);
 assert.equal(selectedNativePts([0,8333,16667],.012),8333);
 const state={recordingId:'video',runner:'run',seconds:.5,seeking:false,paused:true,ready:true,width:1080,height:1920,pts:undefined};
 assert.match(manualBlockReason(state),/帧索引/);assert.equal(manualBlockReason({...state,pts:[0,8333]}),'');
 assert.match(manualBlockReason({...state,pts:[0],seeking:true}),/定位/);
});
test('canvas/UUID failures produce a visible failure and always leave the request retryable',async()=>{
 let kept=false;const stages=[];
 const result=await saveManual({capture:()=>{throw Error('canvas blocked');},keep:()=>{kept=true;},submit:()=>{},acknowledge:()=>{},onStage:s=>stages.push(s)});
 assert.equal(result.saved,false);assert.equal(result.error,'canvas blocked');assert.equal(result.queued,false);assert.equal(kept,false);assert.ok(stages[0].includes('截图'));
});
test('storage, HTTP and cleanup failures distinguish unsaved, locally queued and computer-saved outcomes',async()=>{
 const request={requestId:'one'},base={request,capture:()=>{throw Error('must not recapture');},keep:async()=>{},submit:async()=>({version:1}),acknowledge:async()=>{}};
 const local=await saveManual({...base,keep:async()=>{throw Error('storage timeout');}});assert.equal(local.saved,false);assert.equal(local.queued,false);assert.equal(local.request,request);
 const network=await saveManual({...base,submit:async()=>{throw Error('HTTP 503');}});assert.equal(network.queued,true);assert.equal(network.saved,false);
 const cleanup=await saveManual({...base,acknowledge:async()=>{throw Error('cleanup timeout');}});assert.equal(cleanup.saved,true);assert.equal(cleanup.receipt.version,1);assert.equal(cleanup.cleanupError,'cleanup timeout');
 const retry=await saveManual(base);assert.equal(retry.saved,true);assert.equal(retry.request,request);
});
