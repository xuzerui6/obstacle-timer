import test from 'node:test';
import assert from 'node:assert/strict';
import {requestGeneration,retainedRunner,matchingRunner,judgingRoster,nextRunnerAfterAdoption,closingSections} from '../src/judging-workspace.mjs';
import {stepFrame,framePresentation,photocellFrame} from '../src/judging-frames.mjs';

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
 for(const deviceUs of [undefined,4_900_000,5_900_000,7_000_000]){
  assert.equal(photocellFrame(timing,zero,deviceUs),undefined);
 }
 assert.equal(photocellFrame({...timing,evidenceHash:'different'},zero,5_100_000),undefined);
 assert.equal(photocellFrame({...timing,alignment:{invalidFromClientUs:1_000_000}},zero,5_100_000),undefined);
});

test('closing check renders every read-only category including empty categories',()=>{
 assert.deepEqual(closingSections({reviewList:[{bib:'007',name:'甲',state:'待判'},{bib:'8',name:'乙',state:'待采用'}],
  unmatchedFinishes:['C1'],evidenceGaps:[]}),[
  ['待判',['007 · 甲']],['待采用 / 待复核',['8 · 乙']],['未匹配光电',['C1']],['证据不完整',[]]
 ]);
});
