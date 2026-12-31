import {test} from 'node:test';
import assert from 'node:assert/strict';
import {HfrDecoder,unpackHfr} from '../src/high-frame-rate.mjs';
function packet(sequence,key=false,streamId='stream',extra={}){
 const header=new TextEncoder().encode(JSON.stringify({v:1,sequence,ptsUs:sequence*8333,streamId,key,width:320,height:180,codec:'avc1.64002A',description:'AWQAKv/hAA==',...extra}));
 const bytes=new Uint8Array(header.length+10);new DataView(bytes.buffer).setUint32(0,header.length);bytes.set(header,4);bytes.set([0,0,0,2,key?0x65:0x41,sequence%256],header.length+4);return bytes.buffer;
}
class Decoder {
 static instances=[];
 constructor(callbacks){this.callbacks=callbacks;this.decodeQueueSize=0;this.frames=[];Decoder.instances.push(this);}
 configure(config){this.config=config;}
 decode(chunk){this.frames.push(chunk);this.callbacks.output({timestamp:chunk.timestamp,close(){}});}
 close(){this.closed=true;}
}
class Chunk{constructor(data){Object.assign(this,data);}}
test('1200 actual packets decode once each; no synthesized frames or nominal-fps timestamps',()=>{
 const d=new HfrDecoder({Decoder,Chunk,output:()=>{},error:()=>{}});
 for(let n=1;n<=1200;n++)d.push(packet(n,n===1));
 assert.equal(d.decoder.frames.length,1200);assert.equal(d.decoder.frames[1199].timestamp,1200*8333);assert.equal(d.missing,0);d.close();
});
test('gaps, decoder overload and new sessions require key frames; late callbacks are closed',()=>{
 let emitted=0,closed=false;const d=new HfrDecoder({Decoder,Chunk,output:()=>emitted++,error:()=>{}});
 d.push(packet(1,true));const old=d.decoder;d.push(packet(3));assert.equal(d.missing,1);assert.equal(d.decoder.frames.length,0);
 old.callbacks.output({close:()=>{closed=true;}});assert.ok(closed);assert.equal(emitted,1);
 d.push(packet(4,true));assert.equal(d.decoder.frames.length,1);d.decoder.decodeQueueSize=30;d.push(packet(5));assert.equal(d.overload,1);assert.equal(d.decoder.frames.length,0);
 d.push(packet(1,false,'new'));assert.equal(d.decoder.frames.length,0);d.push(packet(2,true,'new'));assert.equal(d.decoder.frames.length,1);
 assert.throws(()=>d.push(packet(2,true,'new')),/重复/);d.close();
});
test('bounded packet framing rejects malformed headers before decoding',()=>{
 assert.throws(()=>unpackHfr(new ArrayBuffer(4)));const p=packet(1,true);new DataView(p).setUint32(0,20000);assert.throws(()=>unpackHfr(p));
});

test('only small USB previews prefer software decode and recover on a key frame',()=>{
 const usb={encoderMode:'usb-preview',width:768,height:432,fps:15};
 const d=new HfrDecoder({Decoder,Chunk,output:()=>{},error:()=>{}});
 d.push(packet(1,true,'original',{fps:120}));
 assert.equal(d.decoder.config.hardwareAcceleration,undefined);
 d.push(packet(1,true,'large',{...usb,width:1920}));
 assert.equal(d.decoder.config.hardwareAcceleration,undefined);
 d.push(packet(1,true,'usb',usb));
 assert.equal(d.decoder.config.hardwareAcceleration,'prefer-software');
 const old=d.decoder;old.callbacks.error(new Error('unsupported'));
 assert.notEqual(old,d.decoder);
 d.push(packet(2,false,'usb',usb));assert.equal(d.decoder.frames.length,0);
 d.push(packet(3,true,'usb',usb));assert.equal(d.decoder.frames.length,1);
 assert.equal(d.decoder.config.hardwareAcceleration,undefined);d.close();
});
test('USB configure rejection retries the same key frame with platform defaults',()=>{
 class DefaultOnly extends Decoder {configure(config){if(config.hardwareAcceleration)throw Error('unsupported');super.configure(config);}}
 const d=new HfrDecoder({Decoder:DefaultOnly,Chunk,output:()=>{},error:()=>{}});
 d.push(packet(1,true,'usb',{encoderMode:'usb-preview',fps:15}));
 assert.equal(d.decoder.frames.length,1);assert.equal(d.decoder.config.hardwareAcceleration,undefined);d.close();
});
