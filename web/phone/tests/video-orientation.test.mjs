import {test} from 'node:test';
import assert from 'node:assert/strict';
import {frameRotation,displayRotation,drawUpright,rotatedSize} from '../src/video-orientation.mjs';
import {LatestFramePainter} from '../src/live-latency.mjs';
test('four frame orientations keep exact PTS selection, legacy defaults and manual override',()=>{
 const frames={framePtsUs:[0,8333,16667,25000],frameRotationDegrees:[0,90,180,270]};
 assert.deepEqual(frames.framePtsUs.map(p=>frameRotation(frames,p)),[0,90,180,270]);
 assert.equal(frameRotation(frames,20000),180);assert.equal(frameRotation({framePtsUs:[0]},0),0);
 assert.equal(displayRotation(270,'auto'),270);assert.equal(displayRotation(270,'90'),90);
 assert.equal(displayRotation(45,'auto'),0);assert.deepEqual(rotatedSize(1080,1920,90),{width:1920,height:1080});
});
test('renderer rotates around center without cropping and always releases video frames',()=>{
 for(const rotation of [0,90,180,270]){
  const operations=[],canvas={width:0,height:0,dataset:{}},source={displayWidth:1080,displayHeight:1920};
  const context={drawImage:(...x)=>operations.push(['draw',...x.slice(1)]),save:()=>operations.push(['save']),restore:()=>operations.push(['restore']),translate:(...x)=>operations.push(['translate',...x]),rotate:x=>operations.push(['rotate',x])};
  drawUpright(canvas,context,source,rotation);assert.deepEqual({width:canvas.width,height:canvas.height},rotatedSize(1080,1920,rotation));
  if(rotation){assert.deepEqual(operations[1],['translate',canvas.width/2,canvas.height/2]);assert.deepEqual(operations[2],['rotate',rotation*Math.PI/180]);assert.deepEqual(operations[3],['draw',-540,-960,1080,1920]);assert.deepEqual(operations.at(-1),['restore']);}
  let closed=0;const painter=new LatestFramePainter(canvas,context,()=>{},()=>String(rotation));painter.offer({...source,close:()=>closed++},{header:{rotationDegrees:0,ptsUs:12345}});painter.paint();assert.equal(closed,1);assert.equal(canvas.dataset.rotation,String(rotation));
 }
});
