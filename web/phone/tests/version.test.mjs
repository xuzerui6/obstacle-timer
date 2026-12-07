import {test} from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
test('desktop, browser and package release versions agree so stale monitor pages are identifiable',()=>{
 const pkg=JSON.parse(readFileSync(new URL('../package.json',import.meta.url),'utf8'));
 const browser=readFileSync(new URL('../src/protocol.ts',import.meta.url),'utf8').match(/APP_VERSION=['"]([^'"]+)/)?.[1];
 const desktop=readFileSync(new URL('../../../src/ObstacleTimer.Core/Models.cs',import.meta.url),'utf8').match(/AppVersion\s*=\s*"([^"]+)/)?.[1];
 assert.equal(browser,pkg.version);assert.equal(desktop,pkg.version);
});
