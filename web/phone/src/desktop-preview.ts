import './desktop-preview.css';
const video=document.querySelector<HTMLVideoElement>('#preview')!,status=document.querySelector('#status')!,cadence=document.querySelector('#cadence')!,capture=document.querySelector('#capture')!;
let ws:WebSocket|undefined,peer:RTCPeerConnection|undefined,viewerId='',generation='',queued:{generation:string;candidate:RTCIceCandidateInit}[]=[],last={frames:0,time:0},retry:ReturnType<typeof setTimeout>|undefined,revision=0;
function send(data:any){if(ws?.readyState===WebSocket.OPEN)ws.send(JSON.stringify(data));}
function clearPeer(){revision++;peer?.close();peer=undefined;video.srcObject=null;generation='';queued=[];last={frames:0,time:0};cadence.textContent='接收帧率：等待画面';capture.textContent='手机采集：等待相机';}
async function receive(data:any){
 if(data.kind==='hello'){viewerId=data.viewerId;send({kind:'watch'});return;}
 if(data.kind==='status'){status.textContent=data.status;if(data.closed)clearPeer();return;}
 if(data.viewerId!==viewerId)return;
 if(data.kind==='offer'){
  // Keep candidates that arrived before the offer, but never from another generation.
  const early=queued.filter(c=>c.generation===data.generation);clearPeer();generation=data.generation;queued=early;
  const current=new RTCPeerConnection({iceServers:[]});peer=current;const ticket=revision;
  current.onicecandidate=e=>{if(peer===current&&e.candidate)send({kind:'candidate',generation,candidate:e.candidate.toJSON()});};
  current.ontrack=e=>{if(peer!==current)return;video.srcObject=e.streams[0]??new MediaStream([e.track]);void video.play().catch(()=>{status.textContent='点画面开始播放';});};
  current.onconnectionstatechange=()=>{if(peer!==current)return;status.textContent=current.connectionState==='connected'?'实时画面已连接 · 预览不参与计时':`画面连接：${current.connectionState}`;};
  await current.setRemoteDescription(data.description);if(peer!==current||revision!==ticket)return;
  for(const c of queued){if(peer!==current)return;await current.addIceCandidate(c.candidate);}queued=[];
  await current.setLocalDescription(await current.createAnswer());if(peer!==current)return;
  send({kind:'answer',generation,description:current.localDescription?.toJSON()});
 }else if(data.kind==='candidate'){
  if(peer?.remoteDescription&&generation===data.generation)await peer.addIceCandidate(data.candidate);
  else if(queued.length<64)queued.push({generation:data.generation,candidate:data.candidate});
 }else if(data.kind==='capture')capture.textContent=`手机相机报告 ${data.fps??'未知'} fps · 目标 ${data.target??120} fps · 原片帧率录完核验`;
}
function connect(){
 clearTimeout(retry);const old=ws;ws=undefined;old?.close();clearPeer();viewerId='';
 if(!['127.0.0.1','localhost','[::1]'].includes(location.hostname)){status.textContent='请在计时电脑点击“手机实时画面”打开本机监看';return;}
 const socket=new WebSocket(`${location.protocol==='https:'?'wss:':'ws:'}//${location.host}/api/live-view/ws`);ws=socket;
 socket.onmessage=e=>{if(ws!==socket)return;void receive(JSON.parse(e.data).data).catch(error=>{status.textContent=`画面协商失败：${error.message}，可重新连接`;});};
 socket.onclose=()=>{if(ws!==socket)return;clearPeer();status.textContent='电脑监看连接已断开，正在重试';retry=setTimeout(connect,3000);};
 socket.onerror=()=>{if(ws===socket)status.textContent='本机预览连接失败';};
}
document.querySelector('#reconnect')!.addEventListener('click',connect);video.addEventListener('click',()=>void video.play());
setInterval(()=>{if(!peer||['failed','disconnected','closed'].includes(peer.connectionState)){send({kind:'watch'});return;}void peer.getStats().then(stats=>{for(const r of stats.values())if(r.type==='inbound-rtp'&&r.kind==='video'){
 const frames=r.framesDecoded??0,time=r.timestamp;const fps=last.time>0?(frames-last.frames)*1000/(time-last.time):undefined;last={frames,time};
 cadence.textContent=`接收解码 ${fps==null?'采样中':fps.toFixed(1)+' fps'} · 丢帧 ${r.framesDropped??0}`;
 }}).catch(()=>{});},2000);
window.addEventListener('pagehide',()=>{clearTimeout(retry);const old=ws;ws=undefined;old?.close();clearPeer();});connect();
