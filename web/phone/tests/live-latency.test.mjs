import {test} from 'node:test';
import assert from 'node:assert/strict';
import {LatestFramePainter,latencyParts} from '../src/live-latency.mjs';
test('120 frames resize canvas once per format, close replaced frames and draw only latest',()=>{
 let width=0,height=0,resizes=0,draws=[],closed=[];
 const canvas={get width(){return width;},set width(v){width=v;resizes++;},get height(){return height;},set height(v){height=v;resizes++;}};
 const painter=new LatestFramePainter(canvas,{drawImage:f=>draws.push(f.id)});
 const frame=(id,w=1080,h=1920)=>({id,displayWidth:w,displayHeight:h,close:()=>closed.push(id)});
 for(let i=0;i<120;i++){painter.offer(frame(i),{});painter.paint();}
 assert.equal(resizes,2);assert.equal(draws.length,120);assert.equal(closed.length,120);
 painter.offer(frame(120),{});painter.offer(frame(121),{});painter.paint();assert.equal(draws.at(-1),121);assert.equal(painter.replaced,1);assert.ok(closed.includes(120));
 painter.offer(frame(122,720,1280),{});painter.paint();assert.equal(resizes,4);
});
test('latency phases use paired monotonic clocks and never subtract a fixed guessed delay',()=>{
 const h={clientUs:1000000,encodedClientUs:1010000,sentClientUs:1013000,frameClockVerified:true,clockSessionId:'s',hostSessionId:'s',clockSampledClientUs:1000000,clockOffsetUs:500000,clockRttUs:1000,clockJitterUs:100,hostReceivedUs:1514000};
 const map={sessionId:'s',sampledUs:100000,offsetUs:1400000,rttUs:500};
 const t=latencyParts(h,114000,116000,120000,map);
 assert.equal(t.totalUs,20000);assert.equal(t.captureUs,10000);assert.equal(t.phoneQueueUs,3000);assert.equal(t.wireUs,1000);assert.equal(t.computerUs,6000);assert.equal(t.localUs,6000);assert.equal(t.syncSpreadUs,850);
 assert.equal(latencyParts({...h,frameClockVerified:false},114000,116000,120000,map).totalUs,null);
 assert.equal(latencyParts({...h,clockSessionId:'old'},114000,116000,120000,map).totalUs,null);
 assert.equal(latencyParts(h,6114000,6116000,6120000,map).totalUs,null);
 assert.equal(latencyParts(undefined,114000,116000,120000,map).localUs,6000);
 assert.equal(latencyParts({...h,clockOffsetUs:9e15},114000,116000,120000,map).totalUs,null);
});
