import assert from 'node:assert/strict';
import test from 'node:test';
import {oneKeyMode,setOneKeyMode,saveAndAdopt,recoverOneKey,savedPending} from '../src/one-key-review.mjs';
import {matchingAdoptionReceipt} from '../src/judging-workspace.mjs';

const before=Object.freeze({recordingId:'original',heatId:'heat',runId:'runner',selection:2,playback:7,
 framePtsUs:50000,zeroId:'zero',zeroVersion:3,expectedVersion:4,requestId:'save',adoptId:'adopt',
 expectedHeatVersion:12,expectedRevision:6,note:'finish'});
const review={recordingId:before.recordingId,runId:before.runId,requestId:before.requestId,
 framePtsUs:before.framePtsUs,zeroId:before.zeroId,zeroVersion:before.zeroVersion,
 version:5,elapsedUs:105000,timingMethod:'fixed-zero-pts-v1'};
const saved={saved:true,receipt:review};
const proof={recordingId:review.recordingId,reviewId:review.requestId,framePtsUs:review.framePtsUs,
 zeroId:review.zeroId,zeroVersion:review.zeroVersion};

test('one-key mode defaults off and persists only in the selected device storage',()=>{
 const storage=()=>{const values=new Map();return {getItem:key=>values.get(key),setItem:(key,value)=>values.set(key,value)};};
 const device=storage();
 assert.equal(oneKeyMode(device),false);
 setOneKeyMode(device,true);
 assert.equal(oneKeyMode(device),true);
 assert.equal(oneKeyMode(storage()),false);
 setOneKeyMode(device,false);
 assert.equal(oneKeyMode(device),false);
 assert.equal(oneKeyMode({getItem(){throw Error('unavailable');}}),false);
});

test('one-key saves first and adopts the exact frozen review with a different request ID',async()=>{
 const stages=[];
 const result=await saveAndAdopt({before,current:()=>({...before,expectedVersion:99,expectedHeatVersion:99,note:'changed'}),
  save:async()=>{stages.push('save');return saved;},
  adopt:async(operation,valid)=>{
   stages.push('adopt');
   assert.equal(valid(),true);
   assert.deepEqual(operation.command,{requestId:'adopt',heatId:'heat',runId:'runner',reviewId:'save',
    expectedHeatVersion:12,expectedRevision:6,note:'finish'});
   assert.notEqual(operation.requestId,before.requestId);
   const receipt={requestId:'adopt',revision:7,manualVideo:proof};
   assert.ok(matchingAdoptionReceipt(operation,receipt,'original'));
   assert.equal(matchingAdoptionReceipt(operation,{...receipt,manualVideo:{...proof,framePtsUs:1}},'original'),false);
   return receipt;
  }});
 assert.deepEqual(stages,['save','adopt']);
 assert.equal(result.saved.receipt,review);
 assert.equal(result.adopted.revision,7);
});

test('adoption conflict returns saved-pending with one submission per stage and no success to advance on',async()=>{
 let saves=0,adoptions=0;
 const result=await saveAndAdopt({before,current:()=>before,
  save:async()=>{saves++;return saved;},adopt:async()=>{adoptions++;throw Error('version conflict');}});
 assert.deepEqual([saves,adoptions],[1,1]);
 assert.deepEqual(result,{saved,state:savedPending,error:'version conflict'});
});

test('a reload recovers the saved review from server data without resuming adoption',()=>{
 const durable=JSON.parse(JSON.stringify(before));
 const workspace={recordingId:'original',heatId:'heat',reviews:[],results:[]};
 assert.deepEqual(recoverOneKey(durable,workspace),{state:'保存尚未确认'});
 workspace.reviews=[review];
 assert.deepEqual(recoverOneKey(durable,workspace),{review,state:savedPending});
 workspace.results=[{runId:'runner',state:'confirmed',adopted:{...proof,reviewId:'other'}}];
 assert.deepEqual(recoverOneKey(durable,workspace),{review,state:savedPending});
 workspace.results[0].adopted=proof;
 assert.deepEqual(recoverOneKey(durable,workspace),{review,state:'已采用'});
 assert.equal(recoverOneKey(durable,{...workspace,heatId:'other'}),undefined);
});

test('change of athlete, original, heat, frame, or zero during save aborts adoption',async()=>{
 for(const changes of [{runId:'other'},{recordingId:'other'},{heatId:'other'},{framePtsUs:1},
  {zeroVersion:4},{selection:4},{playback:8}]){
  let current=before;
  const result=await saveAndAdopt({before,current:()=>current,
   save:async()=>{current={...before,...changes};return saved;},
   adopt:()=>assert.fail('changed target must never be adopted')});
  assert.equal(result.state,savedPending);
 }
});

test('adoption transport can check for selection changes again after the outbox write',async()=>{
 let current=before;
 const result=await saveAndAdopt({before,current:()=>current,save:async()=>saved,
  adopt:async(_operation,valid)=>{
   assert.equal(valid(),true);
   await Promise.resolve();
   current={...before,selection:3};
   if(!valid())throw Error('selection changed during queue write');
   assert.fail('changed target must never be sent');
  }});
 assert.equal(result.state,savedPending);
});

test('no adoption after a failed save, mismatched save receipt, or unverified frame time',async()=>{
 for(const failed of [{saved:false},{saved:true,receipt:{...review,zeroId:'other'}},
  {saved:true,receipt:{...review,elapsedUs:null}},{saved:true,receipt:{...review,precisionEligible:false}}]){
  const result=await saveAndAdopt({before,current:()=>before,save:async()=>failed,
   adopt:()=>assert.fail('unverified review must never be adopted')});
  assert.equal(result.adopted,undefined);
 }
});

test('a mismatched frame preview saves evidence without adopting a different time',async()=>{
 let adopted=false;
 const result=await saveAndAdopt({before:{...before,expectedElapsedUs:review.elapsedUs+1},
  current:()=>before,save:async()=>saved,adopt:async()=>{adopted=true;}});
 assert.equal(adopted,false);
 assert.equal(result.state,savedPending);
 assert.match(result.error,/用时与显示不符/);
});
