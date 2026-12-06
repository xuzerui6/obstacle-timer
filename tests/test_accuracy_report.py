"""Regression checks for measured reports; synthetic pairs are never profiles."""
import csv
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

SCRIPT = Path(__file__).resolve().parents[1] / 'scripts' / 'accuracy-report.py'


class AccuracyReportTests(unittest.TestCase):
    def report(self, error=9000, uncertainty=1000, count=100, duplicate=False):
        with tempfile.TemporaryDirectory() as folder:
            source, output = Path(folder) / 'pairs.csv', Path(folder) / 'report.json'
            with source.open('w', newline='', encoding='utf-8') as stream:
                writer = csv.writer(stream)
                writer.writerow(['device', 'mode', 'condition', 'run_id', 'estimated_us', 'reference_us', 'reference_uncertainty_us'])
                for i in range(count):
                    writer.writerow(['synthetic-test-only', 'fixture', ['normal', 'congested', 'long', 'frame-gap'][i % 4],
                                     'same' if duplicate else str(i), 1_000_000 + error, 1_000_000, uncertainty])
            result = subprocess.run([sys.executable, str(SCRIPT), '--input', str(source), '--output', str(output)], capture_output=True, text=True)
            return result, json.loads(output.read_text(encoding='utf-8')) if output.exists() else None

    def test_reference_uncertainty_cannot_push_bound_above_target(self):
        result, report = self.report(error=10000, uncertainty=1)
        self.assertEqual(result.returncode, 0)
        group = report['measured_groups'][0]
        self.assertFalse(group['passes_10ms_target_for_measured_batch'])
        self.assertEqual(group['absolute_error_bound_max_us'], 10001)

    def test_boundary_includes_reference_uncertainty(self):
        result, report = self.report()
        self.assertEqual(result.returncode, 0)
        group = report['measured_groups'][0]
        self.assertTrue(group['passes_10ms_target_for_measured_batch'])
        self.assertFalse(group['competition_certified'])

    def test_insufficient_samples_do_not_pass(self):
        _, report = self.report(count=99)
        self.assertFalse(report['measured_groups'][0]['passes_10ms_target_for_measured_batch'])

    def test_excessive_reference_uncertainty_does_not_pass(self):
        _, report = self.report(error=0, uncertainty=1001)
        self.assertFalse(report['measured_groups'][0]['passes_10ms_target_for_measured_batch'])

    def test_duplicate_reference_trials_are_rejected(self):
        result, report = self.report(duplicate=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertIsNone(report)

    def test_empty_input_is_not_a_successful_measurement(self):
        result, report = self.report(count=0)
        self.assertNotEqual(result.returncode, 0)
        self.assertIsNone(report)


class CameraProfileReportTests(unittest.TestCase):
    def report(self, error):
        with tempfile.TemporaryDirectory() as folder:
            source, output = Path(folder) / 'profile.json', Path(folder) / 'report.json'
            source.write_text(json.dumps(dict(realMeasurements=True, reviewedBy='TEST ONLY', referenceDescription='synthetic fixture',
                measurements=[dict(id=str(i), condition=['normal', 'congested', 'long', 'frame-gap'][i % 4],
                    estimatedUs=1_000_000 + error, referenceUs=1_000_000, referenceUncertaintyUs=1000, evidence='TEST ONLY')
                    for i in range(100)])), encoding='utf-8')
            result = subprocess.run([sys.executable, str(SCRIPT.with_name('report-camera-validation.py')), str(source), '--output', str(output)], capture_output=True, text=True)
            return result, json.loads(output.read_text(encoding='utf-8'))

    def test_profile_report_uses_the_same_total_error_budget(self):
        result, report = self.report(10000)
        self.assertNotEqual(result.returncode, 0)
        self.assertFalse(report['numericThresholdPassed'])
        self.assertEqual(report['maxAbsoluteErrorBoundUs'], 11000)

    def test_profile_report_accepts_the_numeric_boundary_only(self):
        result, report = self.report(9000)
        self.assertEqual(result.returncode, 0)
        self.assertTrue(report['numericThresholdPassed'])


if __name__ == '__main__':
    unittest.main()
