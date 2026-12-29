import test from 'node:test';
import assert from 'node:assert/strict';
import {requestGeneration,retainedRunner,matchingRunner,judgingRoster,nextRunnerAfterAdoption,closingSections} from '../src/judging-workspace.mjs';
import {adjacentFrameGap,stepFrame,framePresentation,photocellFrame,photocellLocation,finishReference} from '../src/judging-frames.mjs';
import {videoZeroTime} from '../src/video-zero-time.mjs';

const members=[{runId:'first',bib:'07',name:'甲'},{runId:'second',bib:'7',name:'乙'},{runId:'third',bib:'17',name:'丙'}];
const proof={reviewId:'review-1',recordingId:'original'};
const workspace={
 recordingId:'original',heatId:'heat',heatVersion:11,members,
 reviewList:[{runId:'first',state:'待判'},{runId:'third',state:'待判'}],
 results:[{runId:'second',state:'confirmed',revision:2,latestReview:'review-1',adopted:proof}]
};

test('out-of-order roster requests are rejected, and a missing selection stays empty',async()=>{
 const requests=requestGeneration(),old=requests.next();
 let release;
 let selected='first';
 const slow=new Promise(resolve=>{release=resolve;}).then(()=>{
  if(requests.accepts(old))selected=retainedRunner(members,'first');
 });
 const refreshed=requests.next();
 assert.ok(requests.accepts(refreshed));
 selected='third';
 release();
 await slow;
 assert.equal(selected,'third');
 assert.equal(retainedRunner(members,'third'),'third');
 assert.equal(retainedRunner(members.slice(0,2),'third'),'');
 assert.equal(retainedRunner(members,''),'');
});

test('exact bib matching preserves leading zero and refuses partial or ambiguous numbers',()=>{
 assert.equal(matchingRunner(members,'07')?.runId,'first');
 assert.equal(matchingRunner(members,'7')?.runId,'second');
 assert.equal(matchingRunner(members,'1'),undefined);
 assert.equal(matchingRunner([...members,{runId:'other',bib:'07'}],'07'),undefined);
});

test('roster presents pending review, pending adoption and adopted states',()=>{
 assert.deepEqual(judgingRoster(workspace).map(row=>row.state),['待判','已采用','待判']);
 const updated={...workspace,reviewList:[...workspace.reviewList,{runId:'second',state:'待采用'}]};
 assert.equal(judgingRoster(updated)[1].newReview,true);
});

test('only a fresh, matching adoption receipt and unchanged selection can advance',()=>{
 const before={recordingId:'original',heatId:'heat',runId:'second',selection:3};
 const operation={action:'adopt',command:{requestId:'adopt-1',heatId:'heat',runId:'second',reviewId:'review-1',expectedHeatVersion:10,expectedRevision:1}};
 const receipt={requestId:'adopt-1',manualVideo:proof,revision:2};
 const input={before,current:before,operation,receipt,workspace};
 assert.equal(nextRunnerAfterAdoption(input)?.runId,'third');
 assert.equal(nextRunnerAfterAdoption({...input,workspace:{...workspace,reviewList:workspace.reviewList.slice(0,1)}})?.runId,'first');
 for(const override of [
  {receipt:undefined},{receipt:{...receipt,requestId:'old'}},{receipt:{...receipt,manualVideo:{...proof,recordingId:'other'}}},
  {operation:{...operation,action:'backup'}},{current:{...before,selection:4}},{current:{...before,runId:'third'}},
  {current:{...before,recordingId:'other'}},{workspace:undefined},{workspace:{...workspace,heatVersion:10}},
  {workspace:{...workspace,heatId:'other'}},{workspace:{...workspace,reviewList:[]}},
  {workspace:{...workspace,results:[{...workspace.results[0],latestReview:'newer-review'}]}}
 ])assert.equal(nextRunnerAfterAdoption({...input,...override}),undefined);
});

test('frame and second steps use different axes on a variable-rate recording',()=>{
 const pts=[0,50_000,150_000,230_000,250_000,510_000,600_000,740_000,790_000,900_000,990_000,1_050_000,1_300_000,2_200_000];
 assert.equal(stepFrame(pts,50_000,10,'frames'),1_050_000);
 assert.equal(stepFrame(pts,1_050_000,-10,'frames'),50_000);
 assert.equal(stepFrame(pts,230_000,1,'seconds'),1_300_000);
 assert.equal(stepFrame(pts,1_300_000,-1,'seconds'),250_000);
 assert.equal(stepFrame(pts,50_000,-10,'frames'),0);
 assert.equal(stepFrame(pts,1_300_000,10,'frames'),2_200_000);
});

test('save requires the active seek generation, matching media position and exact indexed frame',()=>{
 const state=framePresentation(),pts=[0,50_000,150_000,230_000];
 const older=state.reset(50_000),current=state.reset(150_000);
 state.present(older,.05);
 assert.equal(state.savePts(pts,.16),undefined);
 state.present(current,.05);
 assert.equal(state.savePts(pts,.16),undefined);
 state.present(current,.149999);
 assert.equal(state.savePts(pts,.16),150_000);
 assert.equal(state.savePts(pts,.23),undefined);
 state.present(current,.16);
 assert.equal(state.savePts(pts,.16),undefined);
});

test('optical seek uses the fixed origin and requires covered, continuous and matching evidence',()=>{
 const zero={framePtsUs:100_000,deviceUs:5_000_000,startDeviceUs:4_000_000,proof:{start:{}},timingEvidenceHash:'known'};
 const timing={evidenceHash:'known',frames:{framePtsUs:[0,100_000,200_000,300_000,2_000_000],
  frameClientUs:[800_000,900_000,1_000_000,1_100_000,2_800_000],cameraMappingVerified:true}};
 assert.equal(photocellFrame(timing,zero,5_102_000),200_000);
 assert.equal(photocellFrame(timing,zero,4_900_000),0);
 assert.equal(photocellLocation(timing,zero,4_900_000).beforeZero,true);
 assert.equal(videoZeroTime(timing,zero,0).elapsedUs,null,'navigation before zero cannot create a pre-zero score');
 for(const deviceUs of [undefined,5_900_000,7_000_000]){
  assert.equal(photocellFrame(timing,zero,deviceUs),undefined);
 }
 assert.equal(photocellFrame({...timing,evidenceHash:'different'},zero,5_100_000),undefined);
 assert.equal(photocellFrame({...timing,alignment:{invalidFromClientUs:1_000_000}},zero,5_100_000),undefined);
});

function opticalArchive(){
 const start={eventId:'start',deviceTimeUs:4_000_000,hostUs:500_000,deviceId:'timy',connectionId:'usb',source:'timy'};
 return {evidenceHash:'known',frames:{cameraMappingVerified:true,
  framePtsUs:Array.from({length:121},(_,i)=>Math.round(i*1e6/120)),
  frameClientUs:Array.from({length:121},(_,i)=>1_000_000+Math.round(i*1e6/120))},
  alignment:{version:3,sessionId:'s',start,maps:[{sessionId:'s',sampledClientUs:1_500_000,offsetUs:100_000,rttUs:2000,jitterUs:0,samples:[1,2,3,4,5]}],
   anchors:[{sessionId:'s',hostUs:1_100_000,deviceTimeUs:5_000_000,deviceId:'timy',connectionId:'usb',source:'timy'}]}};
}
test('optical navigation works before any zero is saved and does not manufacture a timing origin',()=>{
 const timing=opticalArchive(),before=JSON.stringify(timing);
 const found=photocellLocation(timing,undefined,5_500_000,'start');
 assert.equal(found.ptsUs,500_000);assert.equal(found.method,'archived-clock');
 assert.equal(JSON.stringify(timing),before);
 assert.equal(videoZeroTime(timing,undefined,.5).elapsedUs,null);
});
test('optical navigation explains unmatched, out-of-clip and interrupted records without clamping to an edge',()=>{
 const timing=opticalArchive();
 assert.match(photocellLocation(timing,undefined,undefined,'start').reason,/匹配/);
 assert.match(photocellLocation(timing,undefined,6_500_000,'start').reason,/不在这段录像/);
 assert.match(photocellLocation({...timing,alignment:{...timing.alignment,invalidFromClientUs:1_400_000}},undefined,5_500_000,'start').reason,/不在这段录像|中断/);
 const wrong=opticalArchive();wrong.alignment.anchors[0].connectionId='different';
 assert.equal(photocellLocation(wrong,undefined,5_500_000,'start').ptsUs,undefined);
 const missing=opticalArchive();missing.frames.cameraMappingVerified=false;
 assert.match(photocellLocation(missing,undefined,5_500_000,'start').reason,/逐帧时间/);
});
test('optical navigation uses the archived clock drift and variable PTS, not nominal frame count',()=>{
 const timing=opticalArchive();Object.assign(timing.alignment.maps[0],{algorithm:'auto-clock-offset-drift-v1',driftPpm:100});
 timing.frames.framePtsUs=[0,120_000,330_000,510_000,780_000,1_000_000];
 timing.frames.frameClientUs=timing.frames.framePtsUs.map(p=>1_000_000+p);
 assert.equal(photocellLocation(timing,undefined,5_500_000,'start').ptsUs,510_000);
 timing.alignment.maps[0].algorithm='unknown';
 assert.equal(photocellLocation(timing,undefined,5_500_000,'start').ptsUs,undefined);
});
test('optical navigation freezes existing origin and rejects stale evidence even when raw maps exist',()=>{
 const timing=opticalArchive();const zero={framePtsUs:750_000,deviceUs:5_750_000,startDeviceUs:4_000_000,proof:{start:timing.alignment.start},timingEvidenceHash:'known'};
 const snapshot=JSON.stringify(zero),location=photocellLocation(timing,zero,5_500_000);
 assert.equal(location.ptsUs,500_000);assert.equal(location.beforeZero,true);assert.equal(JSON.stringify(zero),snapshot);
 assert.equal(photocellLocation({...timing,evidenceHash:'changed'},zero,5_500_000).ptsUs,undefined);
});

test('closing check renders every read-only category including empty categories',()=>{
 assert.deepEqual(closingSections({reviewList:[{bib:'007',name:'甲',state:'待判'},{bib:'8',name:'乙',state:'待采用'}],
  unmatchedFinishes:['C1'],evidenceGaps:[]}),[
  ['待判',['007 · 甲']],['待采用 / 待复核',['8 · 乙']],['未匹配光电',['C1']],['证据不完整',[]]
 ]);
});

test('photocell cutoff uses only the monotonic prefix and archived START must match the workspace',()=>{
 const timing=opticalArchive();
 assert.equal(photocellLocation(timing,undefined,5_500_000,'other-start').ptsUs,undefined);
 assert.equal(photocellLocation(timing,undefined,5_500_000).ptsUs,undefined);
 assert.equal(photocellLocation(timing,undefined,5_500_000,null).ptsUs,undefined);
 assert.equal(photocellLocation(timing,undefined,5_500_000,'start').ptsUs,500_000);
 const rolled=opticalArchive();
 for(let i=40;i<rolled.frames.frameClientUs.length;i++)rolled.frames.frameClientUs[i]-=400_000;
 rolled.alignment.invalidFromClientUs=1_167_000;
 const zero={framePtsUs:0,deviceUs:5_000_000,startDeviceUs:4_000_000,
  proof:{start:rolled.alignment.start},timingEvidenceHash:'known'};
 assert.equal(photocellLocation(rolled,zero,5_250_000,'start').ptsUs,undefined);
 assert.equal(photocellLocation(rolled,zero,5_125_000,'start').ptsUs,125_000);
});

test('G uses the selected runner’s C1 or C1M reference without changing the frame mapping',()=>{
 const timing=opticalArchive();
 for(const [field,label] of [['photocellDeviceUs','光电定位'],['manualStopDeviceUs','手动 STOP 定位']]){
  const ref=finishReference({[field]:5_500_000});
  assert.equal(ref.label,label);
  assert.equal(photocellLocation(timing,undefined,ref.deviceUs,'start').ptsUs,500_000);
 }
 assert.match(finishReference({}).reason,/匹配/);
 assert.equal(finishReference({photocellDeviceUs:10,manualStopDeviceUs:20}).deviceUs,undefined);
});

test('flag gaps adjacent to a review frame using actual Build 31 final timestamps',()=>{
 const pts=[68472020,68497037,68505376];
 assert.equal(adjacentFrameGap(pts,1,120),'前帧间隔 25.0 ms');
 assert.equal(adjacentFrameGap(pts,0,120),'后帧间隔 25.0 ms');
 assert.equal(adjacentFrameGap(pts,2,120),'');
 assert.equal(adjacentFrameGap([17987408,17995747,18004086],1,120),'');
 assert.equal(adjacentFrameGap([0,16667],1,60),'');
 assert.equal(adjacentFrameGap(undefined,-1,120),'');
});
