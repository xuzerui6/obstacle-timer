import assert from 'node:assert/strict';
import {test} from 'node:test';
import {resolveZeroConflict, submitZero} from '../src/zero-save.mjs';

const request = {requestId: 'original', framePtsUs: 8333, expectedVersion: 1};
const conflict = (framePtsUs, sameBasis, version = 2) => ({
    status: 409, body: {reason: 'version-stale', current: {framePtsUs, version}, sameBasis}
});

test('same frame and basis accepts the saved version without another write', () => {
    assert.deepEqual(resolveZeroConflict(conflict(8333, true), request), {
        kind: 'accept', current: {framePtsUs: 8333, version: 2}
    });
    assert.equal(resolveZeroConflict(conflict(8333, false), request).kind, 'check-evidence');
    assert.equal(resolveZeroConflict({status: 412, body: {reason: 'evidence-precondition'}}, request), undefined);
    assert.equal(resolveZeroConflict({status: 409, body: {reason: 'request-content-conflict'}}, request), undefined);
});

test('a different frame still needs a choice after another client wins again', async () => {
    assert.equal(resolveZeroConflict(conflict(0, false), request).kind, 'choose');
    const confirmed = {...request, expectedVersion: 2, requestId: 'confirmed'};
    let calls = 0;
    const competed = Object.assign(new Error('stale'), conflict(16667, false, 3));
    await assert.rejects(submitZero(confirmed, async sent => {
        assert.deepEqual(sent, confirmed);
        calls++;
        throw competed;
    }), error => resolveZeroConflict(error, confirmed).kind === 'choose');
    assert.equal(calls, 1);
});

test('a lost response replays identical content and ID once', async () => {
    let calls = 0;
    const saved = {...request, version: 2};
    const result = await submitZero(request, async sent => {
        assert.strictEqual(sent, request);
        if (++calls === 1) throw new TypeError('response lost after commit');
        return saved;
    });
    assert.strictEqual(result, saved);
    assert.equal(calls, 2);
    calls = 0;
    await assert.rejects(submitZero(request, async sent => {
        assert.strictEqual(sent, request);
        calls++;
        throw new TypeError('network offline');
    }));
    assert.equal(calls, 2);
});
