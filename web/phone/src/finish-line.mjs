export function linePosition(value,fallback=.5){return typeof value==='number'&&Number.isFinite(value)&&value>=0&&value<=1?value:fallback;}
export function imageFitRect(stageWidth,stageHeight,width,height){
 if(!(width>0&&height>0))return {left:0,top:0,width:stageWidth,height:stageHeight};
 const scale=Math.min(stageWidth/width,stageHeight/height),w=width*scale,h=height*scale;return {left:(stageWidth-w)/2,top:(stageHeight-h)/2,width:w,height:h};
}
export function recordedLine(frames,ptsUs){
 const pts=frames?.framePtsUs,lines=frames?.frameFinishLinePositions;if(!pts?.length||lines?.length!==pts.length)return .5;
 let a=0,b=pts.length;while(a<b){const m=(a+b)>>>1;if(pts[m]<=ptsUs)a=m+1;else b=m;}return linePosition(lines[Math.max(0,a-1)]);
}
export function drawFinishLine(canvas,context,position){
 context.save();try{const x=canvas.width*linePosition(position);context.beginPath();context.strokeStyle='#00ff6a';context.lineWidth=Math.max(2,canvas.width/700);context.moveTo(x,0);context.lineTo(x,canvas.height);context.stroke();}finally{context.restore();}
}
