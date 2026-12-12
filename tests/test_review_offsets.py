import hashlib
import json
from pathlib import Path
import runpy
import sqlite3
import tempfile
import unittest

compare = runpy.run_path(str(Path(__file__).resolve().parents[1] / 'scripts/review-offsets.py'))['compare']


class ReviewOffsets(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.folder = self.root / 'native-recordings' / 'rec'
        self.folder.mkdir(parents=True)
        self.db = sqlite3.connect(self.root / 'timing.sqlite')
        self.addCleanup(self.db.close)
        for name in ['runs','native_manual_reviews','native_video_zeros','device_impulses','native_recordings']:
            self.db.execute(f'create table {name}(json text)')
        start = dict(deviceTimeUs=1000000, connectionId='usb', source='test', deviceId='timer')
        self.add('runs', dict(id='run',heatId='heat',backupElapsedUs=2000000,finishEventId='finish',start=start))
        self.add('device_impulses', dict(start,deviceTimeUs=3000000,manual=False,channel='C1',eventId='finish'))
        self.add('native_recordings', dict(recordingId='rec',heatId='heat'))
        self.add('native_video_zeros', dict(recordingId='rec',requestId='basis',version=1,
            framePtsUs=25000,startDeviceUs=1000000,deviceUs=3000000))
        for version in (1,2):
            self.add('native_manual_reviews', dict(recordingId='rec',runId='run',version=version,
                zeroId='basis',zeroVersion=1,framePtsUs=111490,elapsedUs=2086490))
        for name, data in [('video.mp4',b'fixture'),('alignment.json',b'{}'),
                           ('frames.json',json.dumps(dict(cameraMappingVerified=True,
                             framePtsUs=[25000,111490],frameClientUs=[1,86491])).encode())]:
            (self.folder / name).write_bytes(data)
            (self.folder / (name+'.upload.json')).write_text(json.dumps(dict(sha256=hashlib.sha256(data).hexdigest())))

    def add(self, table, row):
        self.db.execute(f'insert into {table} values (?)',(json.dumps(row),))
        self.db.commit()

    def test_versions_count_once_and_use_actual_pts(self):
        report = compare(self.root)
        self.assertEqual(len(report['latestReviewPairs']),1)
        self.assertEqual(report['meanDifferenceUs'],86490)
        self.assertEqual(report['latestReviewPairs'][0]['clockVsPtsUs'],0)

    def test_callback_lag_is_diagnostic_only(self):
        data = json.dumps(dict(frameClientUs=[1,86491],frameCallbackLagUs=[5000,7000])).encode()
        (self.folder / 'session.json').write_bytes(data)
        (self.folder / 'session.json.upload.json').write_text(json.dumps(dict(sha256=hashlib.sha256(data).hexdigest())))
        pair = compare(self.root)['latestReviewPairs'][0]
        self.assertEqual(pair['callbackLagUs'],7000)
        self.assertEqual(pair['differenceUs'],86490)

    def test_drop_damaged_evidence(self):
        (self.folder / 'video.mp4').write_bytes(b'changed')
        self.assertEqual(compare(self.root)['excluded'],{'invalidFrame':1})

    def test_manual_button_is_not_a_photocell(self):
        self.db.execute("update device_impulses set json=json_set(json,'$.channel','C1M')")
        self.db.commit()
        self.assertEqual(compare(self.root)['excluded'],{'noExternalC1':1})
