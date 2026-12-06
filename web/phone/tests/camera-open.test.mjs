import test from 'node:test';import assert from 'node:assert/strict';
import {cameraTimeout} from '../src/camera-open.mjs';
test('unanswered camera permission times out and releases a stream granted later',async()=>{
 let grant;let stopped=0;const pending=new Promise(resolve=>{grant=resolve;});
 await assert.rejects(cameraTimeout(pending,10,'相机请求超时',s=>s.stop()),/相机请求超时/);
 grant({stop:()=>stopped++});await new Promise(r=>setTimeout(r,0));assert.equal(stopped,1);
});
test('camera errors surface immediately and successful streams are not stopped',async()=>{
 let stopped=0;const stream={stop:()=>stopped++};assert.equal(await cameraTimeout(Promise.resolve(stream),50,'timeout',s=>s.stop()),stream);
 await assert.rejects(cameraTimeout(Promise.reject(new Error('拒绝相机权限')),50,'timeout'),/拒绝相机权限/);assert.equal(stopped,0);
});
test('video playback cannot keep the camera opening state pending forever',async()=>{
 await assert.rejects(cameraTimeout(new Promise(()=>{}),10,'相机已取得，但画面启动超时'),/画面启动超时/);
});
