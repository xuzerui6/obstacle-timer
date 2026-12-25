import test from 'node:test';
import assert from 'node:assert/strict';
import {matchesFinishBasis} from '../src/finish-basis.mjs';

test('automatic mixed timing binds the exact frame to the original Timy3 start', () => {
 const target={recordingId:'A',framePtsUs:5827479};
 const zero={...target,syncBounds:{},startDeviceUs:12000000,deviceUs:20245029,
  proof:{start:{eventId:'gun',deviceTimeUs:12000000}}};
 assert.ok(matchesFinishBasis(zero,target,'gun'));
 assert.equal(matchesFinishBasis(undefined,target,'gun'),false);
 assert.equal(matchesFinishBasis(zero,target,'second-gun'),false);
 for(const change of [{framePtsUs:2867929},{recordingId:'B'},{syncBounds:null},
    {startDeviceUs:11999999},{deviceUs:11999999},{deviceUs:null},{proof:null}])
  assert.equal(matchesFinishBasis({...zero,...change},target,'gun'),false);
});
