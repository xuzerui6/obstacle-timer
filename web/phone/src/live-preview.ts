// Preview owns peer connections only. It never stops or reconfigures capture tracks.
export class LivePreviewPublisher {
 private stream?:MediaStream;private viewer='';private peer?:RTCPeerConnection;private generation='';private pending:RTCIceCandidateInit[]=[];
 constructor(private send:(data:any)=>void,private status:(value:string)=>void){}
 setStream(stream?:MediaStream){this.stream=stream;this.close();if(this.viewer)void this.offer();}
 disconnected(){this.close();this.viewer='';this.status('电脑预览已断开；本机录像独立保存');}
 private close(){const old=this.peer;this.peer=undefined;this.generation='';this.pending=[];old?.close();}
 private async offer(){
  const viewer=this.viewer;if(!viewer)return;
  if(!this.stream?.getVideoTracks().some(t=>t.readyState==='live')){this.send({viewerId:viewer,kind:'status',status:'相机关闭；等待手机手动开启',closed:true});return;}
  this.close();const generation=crypto.randomUUID(),peer=new RTCPeerConnection({iceServers:[]});this.peer=peer;this.generation=generation;
  const current=()=>this.peer===peer&&this.viewer===viewer&&this.generation===generation;
  try{
   for(const track of this.stream.getVideoTracks())peer.addTrack(track,this.stream);
   peer.onicecandidate=e=>{if(current()&&e.candidate)this.send({viewerId:viewer,generation,kind:'candidate',candidate:e.candidate.toJSON()});};
   peer.onconnectionstatechange=()=>{if(!current())return;this.status(peer.connectionState==='connected'?'电脑实时预览已连接':`电脑预览：${peer.connectionState}；本机录像独立保存`);};
   await peer.setLocalDescription(await peer.createOffer());if(!current())return;
   this.send({viewerId:viewer,generation,kind:'offer',description:peer.localDescription?.toJSON()});
   this.send({viewerId:viewer,generation,kind:'capture',fps:this.stream?.getVideoTracks()[0]?.getSettings().frameRate,target:Number(sessionStorage.getItem('obstacle-target-fps')??120)});
  }catch(error){if(current()){this.close();this.status(`预览未连接：${(error as Error).message}；录像不受影响`);}}
 }
 async receive(data:any){
  if(data.kind==='watch'){
   if(this.viewer===data.viewerId&&this.peer&&!['failed','disconnected','closed'].includes(this.peer.connectionState))return;
   this.viewer=data.viewerId;await this.offer();return;
  }
  if(data.viewerId!==this.viewer)return;
  if(data.kind==='stop'){this.close();this.viewer='';this.status('电脑预览已关闭；本机录像独立保存');return;}
  const peer=this.peer;if(!peer||data.generation!==this.generation)return;
  try{
   if(data.kind==='answer'){
    await peer.setRemoteDescription(data.description);if(this.peer!==peer)return;
    const pending=this.pending;this.pending=[];for(const candidate of pending){if(this.peer!==peer)return;await peer.addIceCandidate(candidate);}
   }else if(data.kind==='candidate'){
    if(peer.remoteDescription)await peer.addIceCandidate(data.candidate);else if(this.pending.length<64)this.pending.push(data.candidate);
   }
  }catch(error){if(this.peer===peer)this.status(`预览协商待重试：${(error as Error).message}；录像不受影响`);}
 }
}
