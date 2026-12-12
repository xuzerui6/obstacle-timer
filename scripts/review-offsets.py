"""Compare saved manual decisions with independent C1 impulses on an offline copy."""
import argparse
import hashlib
import json
from pathlib import Path
import sqlite3
from statistics import mean
from collections import Counter


def compare(root):
    db = sqlite3.connect((root / 'timing.sqlite').resolve().as_uri() + '?mode=ro', uri=True)
    def rows(table):
        return [json.loads(line) for line, in db.execute('SELECT json FROM ' + table + ' ORDER BY rowid')]
    try:
        if db.execute('pragma quick_check').fetchall() != [('ok',)]:
            raise ValueError('SQLite integrity check failed')
        runs = rows('runs')
        reviews = rows('native_manual_reviews')
        zeros = {z['requestId']: z for z in rows('native_video_zeros')}
        impulses = {i['eventId']: i for i in rows('device_impulses')}
        records = {r['recordingId']: r for r in rows('native_recordings')}
    finally:
        db.close()
    skipped = Counter()
    pairs = []
    cache = {}
    callback = {}
    groups = {}
    for run in runs:
        if run.get('heatDeleted'):
            skipped['deleted'] += 1
            continue
        candidates = [r for r in reviews if r['runId'] == run['id']]
        if not candidates:
            skipped['noReview'] += 1
            continue
        if len({r['recordingId'] for r in candidates}) > 1:
            skipped['multipleRecordings'] += 1
            continue
        v = max(candidates, key=lambda r: r['version'])
        event = impulses.get(run.get('finishEventId'))
        start = run.get('start')
        if not start or not event or event['manual'] or event['channel'] != 'C1' or run.get('backupManual'):
            skipped['noExternalC1'] += 1
            continue
        key = v['recordingId']
        z = zeros.get(v.get('zeroId'))
        optical = event['deviceTimeUs'] - start['deviceTimeUs']
        if (not z or z['recordingId'] != key or z['version'] != v['zeroVersion']
                or records.get(key, {}).get('heatId') != run['heatId']
                or start['deviceTimeUs'] != z['startDeviceUs'] or optical != run.get('backupElapsedUs')
                or any(event[k] != start[k] for k in ('connectionId','deviceId','source'))
                or v.get('elapsedUs') is None or z.get('deviceUs') is None):
            skipped['inconsistentEvidence'] += 1
            continue
        if key not in cache:
            folder = (root / 'native-recordings' / key).resolve()
            if folder.parent != (root / 'native-recordings').resolve():
                raise ValueError('Invalid recording folder')
            try:
                for name in ('video.mp4','frames.json','alignment.json'):
                    receipt = json.loads((folder / (name + '.upload.json')).read_bytes())
                    with (folder / name).open('rb') as stream:
                        if hashlib.file_digest(stream, 'sha256').hexdigest() != receipt['sha256'].lower():
                            raise ValueError('Receipt mismatch')
                frames = json.loads((folder / 'frames.json').read_bytes())
                if not frames['cameraMappingVerified']:
                    raise ValueError('Invalid camera mapping')
                cache[key] = dict(zip(frames['framePtsUs'], frames['frameClientUs'], strict=True))
            except (OSError, KeyError, ValueError):
                cache[key] = {}
            session = folder / 'session.json'
            if cache[key] and session.is_file():
                try:
                    data = session.read_bytes()
                    digest = json.loads((folder / 'session.json.upload.json').read_bytes())['sha256']
                    if hashlib.sha256(data).hexdigest() == digest.lower():
                        saved = json.loads(data)
                        delay = saved.get('frameCallbackLagUs')
                        if (delay and len(delay) == len(cache[key])
                                and saved.get('frameClientUs') == list(cache[key].values())
                                and all(type(x) is int for x in delay)):
                            callback[key] = dict(zip(cache[key], delay))
                except (OSError, ValueError, KeyError, TypeError):
                    pass  # Legacy recordings need not carry callback diagnostics.
        index = cache[key]
        delta = v['framePtsUs'] - z['framePtsUs']
        if (v['framePtsUs'] not in index or z['framePtsUs'] not in index
                or z['deviceUs'] + delta - start['deviceTimeUs'] != v['elapsedUs']):
            skipped['invalidFrame'] += 1
            continue
        pairs.append(dict(group=groups.setdefault(run['heatId'], len(groups)+1),
                          versions=len(candidates), videoUs=v['elapsedUs'], opticalUs=optical,
                          differenceUs=v['elapsedUs']-optical, relativeUs=delta,
                          callbackLagUs=callback.get(key, {}).get(v['framePtsUs']),
                          clockVsPtsUs=index[v['framePtsUs']]-index[z['framePtsUs']]-delta))
    diffs = [p['differenceUs'] for p in pairs]
    return dict(runs=len(runs), excluded=dict(skipped), latestReviewPairs=pairs,
                meanDifferenceUs=mean(diffs) if diffs else None,
                maxAbsoluteUs=max(map(abs,diffs),default=None))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('backup', type=Path)
    args = parser.parse_args()
    print(json.dumps(compare(args.backup), indent=2))
