export const validRotation=value=>Number.isInteger(value)&&[0,90,180,270].includes(value);
export function displayRotation(automatic,override='auto'){const value=override==='auto'?automatic:Number(override);return validRotation(value)?value:0;}
export function frameRotation(frames,ptsUs){
 const pts=frames?.framePtsUs,rotations=frames?.frameRotationDegrees;if(!pts?.length||rotations?.length!==pts.length)return 0;
 let a=0,b=pts.length;while(a<b){const m=(a+b)>>>1;if(pts[m]<=ptsUs)a=m+1;else b=m;}
 const rotation=rotations[Math.max(0,a-1)];return validRotation(rotation)?rotation:0;
}
export function rotatedSize(width,height,rotation){return rotation===90||rotation===270?{width:height,height:width}:{width,height};}
export function drawUpright(canvas,context,source,rotation){
 const width=source.displayWidth??source.videoWidth??source.naturalWidth??source.width,height=source.displayHeight??source.videoHeight??source.naturalHeight??source.height;
 const size=rotatedSize(width,height,rotation);
 if(canvas.width!==size.width)canvas.width=size.width;if(canvas.height!==size.height)canvas.height=size.height;
 if(!rotation){context.drawImage(source,0,0);return;}
 context.save();try{context.translate(size.width/2,size.height/2);context.rotate(rotation*Math.PI/180);context.drawImage(source,-width/2,-height/2,width,height);}finally{context.restore();}
}
