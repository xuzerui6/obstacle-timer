import {latencyParts,LatestFramePainter} from './live-latency.mjs';
import {validRotation} from './video-orientation.mjs';
export function unpackHfr(buffer){
 const bytes=new Uint8Array(buffer);if(bytes.length<8||bytes.length>2097152)throw Error('帧长度无效');
 const n=new DataView(buffer).getUint32(0);if(n<2||n>16384||n+4>=bytes.length)throw Error('帧头无效');
 const header=JSON.parse(new TextDecoder().decode(bytes.subarray(4,4+n)));
 if(header.v!==1||!Number.isSafeInteger(header.sequence)||header.sequence<1||!Number.isSafeInteger(header.ptsUs)||header.ptsUs<0)throw Error('帧身份无效');
 if(header.rotationDegrees!=null&&!validRotation(header.rotationDegrees))throw Error('画面方向无效');
 return {header,data:bytes.subarray(n+4)};
}
export class HfrDecoder {
 constructor({Decoder=globalThis.VideoDecoder,Chunk=globalThis.EncodedVideoChunk,output,error}){
  this.Decoder=Decoder;this.Chunk=Chunk;this.output=output;this.error=error;this.stream='';this.sequence=0;this.pts=-1;this.missing=0;this.overload=0;this.decoded=0;this.pending=new Map();this.reset();
 }
 reset(){this.ticket=(this.ticket??0)+1;const ticket=this.ticket;if(this.decoder?.state!=='closed')this.decoder?.close();this.pending.clear();this.waitKey=true;this.decoder=new this.Decoder({output:frame=>{if(ticket!==this.ticket){frame.close();return;}this.decoded++;const meta=this.pending.get(frame.timestamp);this.pending.delete(frame.timestamp);this.output(frame,meta);},error:e=>{if(ticket!==this.ticket)return;if(this.usbSoftware)this.useDefault=true;this.reset();this.error(e);}});}
 push(buffer,receivedUs=performance.now()*1000){
  const {header:h,data}=unpackHfr(buffer);
  if(h.streamId!==this.stream){this.reset();this.stream=h.streamId;this.sequence=0;this.pts=-1;}
  if(h.sequence<=this.sequence||h.ptsUs<=this.pts)throw Error('重复或回拨帧');
  if(this.sequence&&h.sequence!==this.sequence+1){this.missing+=h.sequence-this.sequence-1;this.reset();}
  this.sequence=h.sequence;this.pts=h.ptsUs;
  // Reset only on sustained overload (about 250ms of decode lag at 120fps);
  // tighter bounds reset on transient stalls and lose up to a second of live frames.
  if(this.decoder.decodeQueueSize>=30||this.pending.size>=60){this.overload++;this.reset();}
  if(this.waitKey){if(!h.key)return h;
   if(!h.description||!/^avc1\.[0-9a-f]{6}$/i.test(h.codec))throw Error('缺少编码配置');
   // WebView2 may hold six frames in the hardware AVC pipeline. Only
   // the small USB monitor stream should prefer the low-buffer CPU path.
   this.usbSoftware=!this.useDefault&&h.encoderMode==='usb-preview'&&Math.max(h.width,h.height)<=768&&h.fps<=30;
   const config={codec:h.codec,codedWidth:h.width,codedHeight:h.height,description:Uint8Array.from(atob(h.description),c=>c.charCodeAt(0)),optimizeForLatency:true};
   try{this.decoder.configure(this.usbSoftware?{...config,hardwareAcceleration:'prefer-software'}:config);}
   catch(error){
    if(!this.usbSoftware)throw error;
    this.useDefault=true;this.usbSoftware=false;this.reset();this.decoder.configure(config);
   }
   this.waitKey=false;
  }
  this.pending.set(h.ptsUs,{header:h,receivedUs});
  this.decoder.decode(new this.Chunk({type:h.key?'key':'delta',timestamp:h.ptsUs,data}));return h;
 }
 close(){this.ticket++;this.pending.clear();if(this.decoder?.state!=='closed')this.decoder?.close();}
}
export function startHighFrameRate({canvas,status,cadence,onActive,latency,rotationOverride,onMetadata}){
 let ws,decoder,retry,closed=false,received=0,shown=0,lastAt=performance.now(),lastReceived=0,lastDecoded=0,decoded=0,lastShown=0,lastFrameAt=0,raf,lastTiming;
 let active=false,clockMap,clockSamples=[],clockBusy=false;
 const context=canvas.getContext('2d',{alpha:false,desynchronized:true});
 const painter=new LatestFramePainter(canvas,context,meta=>{shown++;const now=performance.now()*1000;lastTiming=latencyParts(meta?.header,meta?.receivedUs,meta?.decodedUs,now,clockMap);},rotationOverride);
 function setActive(value){if(active!==value){active=value;canvas.hidden=!value;onActive(value);}}
 function setStatus(text){if(status.textContent!==text)status.textContent=text;}
 async function sampleClock(){
  if(closed||clockBusy)return;clockBusy=true;
  try{const t1=performance.now()*1000,response=await fetch('/api/native-view/hfr/clock',{cache:'no-store',signal:AbortSignal.timeout(1500)}),body=await response.json(),t4=performance.now()*1000;
   if(closed||!response.ok||!Number.isSafeInteger(body.hostUs)||t4-t1>20000)return;
   const sample={sessionId:body.sessionId,sampledUs:t4,offsetUs:body.hostUs-(t1+t4)/2,rttUs:t4-t1};
   clockSamples=clockSamples.filter(s=>s.sessionId===sample.sessionId&&t4-s.sampledUs<=5e6);clockSamples.push(sample);
   clockMap=clockSamples.reduce((best,s)=>s.rttUs<best.rttUs?s:best,sample);
  }catch{}finally{clockBusy=false;}
 }
 function paint(){if(closed)return;painter.paint();raf=requestAnimationFrame(paint);}
 function connect(){
  if(closed)return;
  if(!globalThis.VideoDecoder){setStatus('当前电脑的播放组件需要更新，暂时不能显示手机画面');return;}
  decoder?.close();painter.clear();lastTiming=undefined;
  decoder=new HfrDecoder({output:(f,meta)=>{decoded++;painter.offer(f,{...meta,decodedUs:performance.now()*1000});lastFrameAt=performance.now();setActive(true);},error:e=>{setStatus(`高帧率解码失败：${e.message}；等待关键帧`);}});
  const current=new WebSocket(`${location.protocol==='https:'?'wss:':'ws:'}//${location.host}/api/native-view/hfr/ws`);ws=current;current.binaryType='arraybuffer';
  current.onmessage=e=>{if(ws!==current)return;try{const h=decoder.push(e.data,performance.now()*1000);onMetadata?.(h);received++;setStatus(`手机画面已连接 · 目标每秒${h.fps}帧`);}catch(error){setStatus(`视频流待恢复：${error.message}`);current.close();}};
  current.onclose=()=>{if(ws!==current||closed)return;painter.clear();setActive(false);setStatus('高帧率视频流断开，正在重连；手机原片继续保存');retry=setTimeout(connect,500);};
 }
 const clockTimer=setInterval(()=>void sampleClock(),1000);void sampleClock();
 const timer=setInterval(()=>{const now=performance.now(),dt=(now-lastAt)/1000;
  canvas.dataset.received=String(received);canvas.dataset.decoded=String(decoded);canvas.dataset.shown=String(shown);
  if(active){cadence.textContent=`实收 ${((received-lastReceived)/dt).toFixed(1)} fps · 解码 ${((decoded-lastDecoded)/dt).toFixed(1)} fps · 屏幕呈现 ${((shown-lastShown)/dt).toFixed(1)} fps · 缺帧 ${decoder.missing} · 解码过载 ${decoder.overload}`;
   if(now-lastFrameAt>2500){painter.clear();setActive(false);setStatus('高帧率画面已停止或中断，等待手机相机');}}
  if(latency){const t=lastTiming,ms=value=>value==null?'待测':(value/1000).toFixed(1)+'ms';
   latency.textContent=t?`相机帧到电脑绘制（估算）：${ms(t.totalUs)} · 采集至打包 ${ms(t.captureUs)} · 手机发送等待 ${ms(t.phoneQueueUs)} · 传输（估算）${ms(t.wireUs)} · 电脑接收至绘制 ${ms(t.computerUs??t.localUs)} · 编码模式 ${t.encoderMode==='usb-preview'?'USB 预览':t.encoderMode==='low-latency-rate-control'?'低延迟':t.encoderMode==='realtime-compatible'?'兼容模式':'待测'} · 同步采样散布 ${ms(t.syncSpreadUs)}。不含屏幕扫描/曝光标定，不用于成绩校正。`:'延迟诊断：等待相机帧；旧App仅能测电脑侧耗时';
   if(t){latency.dataset.localMs=String((t.localUs??0)/1000);latency.dataset.totalMs=t.totalUs==null?'':String(t.totalUs/1000);}
  }
  lastAt=now;lastReceived=received;lastDecoded=decoded;lastShown=shown;
 },1000);
 paint();connect();return ()=>{closed=true;clearInterval(timer);clearInterval(clockTimer);clearTimeout(retry);cancelAnimationFrame(raf);ws?.close();decoder?.close();painter.clear();};
}
