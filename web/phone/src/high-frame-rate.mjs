export function unpackHfr(buffer){
 const bytes=new Uint8Array(buffer);if(bytes.length<8||bytes.length>2097152)throw Error('帧长度无效');
 const n=new DataView(buffer).getUint32(0);if(n<2||n>16384||n+4>=bytes.length)throw Error('帧头无效');
 const header=JSON.parse(new TextDecoder().decode(bytes.subarray(4,4+n)));
 if(header.v!==1||!Number.isSafeInteger(header.sequence)||header.sequence<1||!Number.isSafeInteger(header.ptsUs)||header.ptsUs<0)throw Error('帧身份无效');
 return {header,data:bytes.subarray(n+4)};
}
export class HfrDecoder {
 constructor({Decoder=globalThis.VideoDecoder,Chunk=globalThis.EncodedVideoChunk,output,error}){
  this.Decoder=Decoder;this.Chunk=Chunk;this.output=output;this.error=error;this.stream='';this.sequence=0;this.pts=-1;this.missing=0;this.overload=0;this.decoded=0;this.reset();
 }
 reset(){this.ticket=(this.ticket??0)+1;const ticket=this.ticket;this.decoder?.close();this.waitKey=true;this.decoder=new this.Decoder({output:frame=>{if(ticket!==this.ticket){frame.close();return;}this.decoded++;this.output(frame);},error:e=>{if(ticket!==this.ticket)return;this.waitKey=true;this.error(e);}});}
 push(buffer){
  const {header:h,data}=unpackHfr(buffer);
  if(h.streamId!==this.stream){this.reset();this.stream=h.streamId;this.sequence=0;this.pts=-1;}
  if(h.sequence<=this.sequence||h.ptsUs<=this.pts)throw Error('重复或回拨帧');
  if(this.sequence&&h.sequence!==this.sequence+1){this.missing+=h.sequence-this.sequence-1;this.reset();}
  this.sequence=h.sequence;this.pts=h.ptsUs;
  if(this.decoder.decodeQueueSize>=24){this.overload++;this.reset();}
  if(this.waitKey){if(!h.key)return h;
   if(!h.description||!/^avc1\.[0-9a-f]{6}$/i.test(h.codec))throw Error('缺少编码配置');
   this.decoder.configure({codec:h.codec,codedWidth:h.width,codedHeight:h.height,description:Uint8Array.from(atob(h.description),c=>c.charCodeAt(0)),optimizeForLatency:true});this.waitKey=false;
  }
  this.decoder.decode(new this.Chunk({type:h.key?'key':'delta',timestamp:h.ptsUs,data}));return h;
 }
 close(){this.decoder?.close();}
}
export function startHighFrameRate({canvas,status,cadence,onActive}){
 let ws,decoder,retry,closed=false,lastFrame,received=0,shown=0,lastAt=performance.now(),lastReceived=0,lastDecoded=0,decoded=0,lastShown=0,lastFrameAt=0,raf;
 let active=false;
 const context=canvas.getContext('2d',{alpha:false});
 function setActive(value){if(active!==value){active=value;canvas.hidden=!value;onActive(value);}}
 function paint(){if(closed)return;if(lastFrame){const f=lastFrame;lastFrame=undefined;canvas.width=f.displayWidth;canvas.height=f.displayHeight;context.drawImage(f,0,0);f.close();shown++;}raf=requestAnimationFrame(paint);}
 function connect(){
  if(closed)return;
  if(!globalThis.VideoDecoder){status.textContent='当前监看组件不支持高帧率解码，请更新WebView2；不自动降为5fps';return;}
  decoder?.close();lastFrame?.close();lastFrame=undefined;
  decoder=new HfrDecoder({output:f=>{decoded++;lastFrame?.close();lastFrame=f;lastFrameAt=performance.now();setActive(true);},error:e=>{status.textContent=`高帧率解码失败：${e.message}；等待关键帧`;}});
  const current=new WebSocket(`${location.protocol==='https:'?'wss:':'ws:'}//${location.host}/api/native-view/hfr/ws`);ws=current;current.binaryType='arraybuffer';
  current.onmessage=e=>{if(ws!==current)return;try{const h=decoder.push(e.data);received++;status.textContent=`原生H264实时流 · 手机目标 ${h.fps}fps · ${h.width}×${h.height} · 监看不参与计时`;}catch(error){status.textContent=`视频流待恢复：${error.message}`;current.close();}};
  current.onclose=()=>{if(ws!==current||closed)return;setActive(false);status.textContent='高帧率视频流断开，正在重连；手机原片继续保存';retry=setTimeout(connect,1000);};
 }
 const timer=setInterval(()=>{const now=performance.now(),dt=(now-lastAt)/1000;
  canvas.dataset.received=String(received);canvas.dataset.decoded=String(decoded);canvas.dataset.shown=String(shown);
  if(active){cadence.textContent=`实收 ${((received-lastReceived)/dt).toFixed(1)} fps · 解码 ${((decoded-lastDecoded)/dt).toFixed(1)} fps · 屏幕呈现 ${((shown-lastShown)/dt).toFixed(1)} fps · 缺帧 ${decoder.missing} · 解码过载 ${decoder.overload}`;
   if(now-lastFrameAt>2500){setActive(false);status.textContent='高帧率画面已停止或中断，等待手机相机';}}
  lastAt=now;lastReceived=received;lastDecoded=decoded;lastShown=shown;
 },1000);
 paint();connect();return ()=>{closed=true;clearInterval(timer);clearTimeout(retry);cancelAnimationFrame(raf);ws?.close();decoder?.close();lastFrame?.close();};
}
