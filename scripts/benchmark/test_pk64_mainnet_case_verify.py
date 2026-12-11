import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import zipfile

spec = importlib.util.spec_from_file_location('case_verify', Path(__file__).with_name('pk64-mainnet-case-verify.py'))
assert spec and spec.loader
verify = importlib.util.module_from_spec(spec)
spec.loader.exec_module(verify)
SHA = 'a' * 40


def archive(files):
    output = io.BytesIO()
    with zipfile.ZipFile(output, 'w', zipfile.ZIP_DEFLATED) as target:
        for name, value in files.items():
            target.writestr(name, value)
    return output.getvalue()


def fixture(log_override=None):
    log = '\n'.join([
        '--TraceStore.AddressIndexEnabled=true',
        '[payload-server] client_metric block_number=1 processing_ms=1.2',
        '[payload-server] client_metric block_number=2 processing_ms=2.4',
        'checks_failed......: 0.00% 0 out of 8',
        'http_req_failed{kind:forkchoiceUpdated}',
        'http_req_failed....: 0.00% 0 out of 6',
        'PK64 coordinator stopped: outcome=complete-proven-suffix, remainingCertifiedBlocks=0, FinalizedNotPackedCanonicalBlocks = 0,',
        'Nethermind is shut down',
        'event="Cleanup completed"',
        'event="Snapshot deleted successfully"',
    ])
    if log_override:
        log = log_override(log)
    row = dict(containerID='b' * 64, imageID='sha256:' + 'c' * 64, pid=100, processStartTicks='101', hostBootID='boot', statusBytes=dict(VmHWM=1000), hostMemoryBytes=dict(MemAvailable=20 * 1024**3), cgroupEvents=dict(oom_kill=0))
    payloads = {
        'expb-single-logs-fusaka-run1': archive({'combined.clean.log': log, 'metadata.txt': 'fixture only'}),
        'pk64-process-memory-123': archive({'pk64-memory-123/process.jsonl': json.dumps(row) + '\n', 'pk64-memory-sampler.log': ''}),
        'pk64-finality-fusaka-run1': archive({'proof.json': json.dumps(dict(firstMeasured=1, lastMeasured=2, amount=2))}),
    }
    artifacts = []
    responses = {
        'actions/runs/123': json.dumps(dict(conclusion='success', head_sha=SHA, run_attempt=2)).encode(),
        'actions/runs/123/attempts/2': json.dumps(dict(conclusion='success', head_sha=SHA, run_started_at='2026-12-11T10:00:00Z')).encode(),
    }
    for number, (name, raw) in enumerate(payloads.items(), 1):
        artifacts.append(dict(id=number, name=name, size_in_bytes=len(raw), created_at='2026-12-11T11:00:00Z', digest='sha256:' + hashlib.sha256(raw).hexdigest()))
        responses[f'actions/artifacts/{number}/zip'] = raw
    # An earlier failed attempt's artifact must never be selected.
    artifacts.append(dict(id=0, name='expb-single-logs-fusaka-run1', size_in_bytes=1, created_at='2026-12-11T09:00:00Z', digest='invalid'))
    responses['actions/runs/123/artifacts'] = json.dumps(dict(artifacts=artifacts)).encode()
    return responses


class VerifyTests(unittest.TestCase):
    def test_hosted_only_and_pins_fail_before_artifact_download(self):
        for environment in ({}, {'GITHUB_ACTIONS': 'true', 'RUNNER_ENVIRONMENT': 'self-hosted'}):
            with self.subTest(environment=environment), patch.dict(os.environ, environment, clear=True), patch.object(verify, 'api') as api:
                with self.assertRaises(AssertionError):
                    verify.collect(123, SHA, 2)
                api.assert_not_called()
        responses = fixture()
        for sha, attempt in [('d' * 40, 2), (SHA, 1)]:
            with self.subTest(sha=sha, attempt=attempt), patch.dict(os.environ, {'GITHUB_ACTIONS': 'true', 'RUNNER_ENVIRONMENT': 'github-hosted'}), patch.object(verify, 'api', side_effect=lambda p: responses[p]):
                with self.assertRaises(AssertionError):
                    verify.collect(123, sha, attempt)

    def test_only_log_budget_is_larger(self):
        self.assertEqual(verify.uncompressed_bound('expb-single-logs-fusaka-run1'), 512 * 1024**2)
        for name in ('pk64-process-memory-123', 'pk64-finality-fusaka-run1', 'anything-else'):
            self.assertEqual(verify.uncompressed_bound(name), 64 * 1024**2)

    def test_complete_capture_and_earlier_attempt_filter(self):
        responses = fixture()
        with tempfile.TemporaryDirectory() as temp, patch.object(verify, 'ROOT', Path(temp)), patch.dict(os.environ, {'GITHUB_ACTIONS': 'true', 'RUNNER_ENVIRONMENT': 'github-hosted'}), patch.object(verify, 'api', side_effect=lambda p: responses[p]):
            result = verify.collect(123, SHA, 2)
            self.assertEqual(result['sse']['blocks'], 2)
            self.assertEqual(result['runAttempt'], 2)
            self.assertEqual(len(result['artifacts']), 3)
            self.assertTrue((Path(temp) / 'CASE-VERIFIED.json').exists())

    def test_partial_or_failed_runtime_is_not_qualified(self):
        variants = {
            'debt': lambda s: s.replace('remainingCertifiedBlocks=0,', 'remainingCertifiedBlocks=832,'),
            'timeout': lambda s: s.replace('complete-proven-suffix', 'timeout'),
            'exception': lambda s: s + '\nException: runtime failed',
            'missing_metric': lambda s: s.replace('[payload-server] client_metric block_number=2 processing_ms=2.4', ''),
            'k6_failure': lambda s: s.replace('0.00% 0 out of 8', '12.50% 1 out of 8'),
            'http_failure': lambda s: s.replace('0.00% 0 out of 6', '16.67% 1 out of 6'),
            'no_shutdown': lambda s: s.replace('Nethermind is shut down', ''),
        }
        for name, transform in variants.items():
            responses = fixture(transform)
            with self.subTest(name=name), tempfile.TemporaryDirectory() as temp, patch.object(verify, 'ROOT', Path(temp)), patch.dict(os.environ, {'GITHUB_ACTIONS': 'true', 'RUNNER_ENVIRONMENT': 'github-hosted'}), patch.object(verify, 'api', side_effect=lambda p: responses[p]):
                with self.assertRaises(AssertionError):
                    verify.collect(123, SHA, 2)
                self.assertFalse((Path(temp) / 'CASE-VERIFIED.json').exists())

    def test_failed_capture_diagnostics_never_create_qualified_output(self):
        responses = fixture(lambda text: text + '\nException: fixture failure')
        for key in ('actions/runs/123', 'actions/runs/123/attempts/2'):
            status = json.loads(responses[key])
            status['conclusion'] = 'failure'
            responses[key] = json.dumps(status).encode()
        with tempfile.TemporaryDirectory() as temp, patch.object(verify, 'ROOT', Path(temp)), patch.dict(os.environ, {'GITHUB_ACTIONS': 'true', 'RUNNER_ENVIRONMENT': 'github-hosted'}), patch.object(verify, 'api', side_effect=lambda p: responses[p]):
            with self.assertRaises(AssertionError):
                verify.collect(123, SHA, 2)
            result = verify.collect(123, SHA, 2, diagnose_failed=True)
            self.assertFalse(result['qualified'])
            self.assertEqual(result['observedSSEBlocks'], 2)
            self.assertEqual(result['logMatches']['Exception'], ['Exception: fixture failure'])
            self.assertNotIn('sse', result)
            self.assertFalse((Path(temp) / 'CASE-VERIFIED.json').exists())

    def test_digest_and_traversal_are_refused(self):
        for traversal in (False, True):
            responses = fixture()
            meta = json.loads(responses['actions/runs/123/artifacts'])
            if traversal:
                raw = archive({'../escape': 'bad'})
                responses['actions/artifacts/1/zip'] = raw
                meta['artifacts'][0].update(digest='sha256:' + hashlib.sha256(raw).hexdigest(), size_in_bytes=len(raw))
            else:
                meta['artifacts'][0]['digest'] = 'sha256:' + '0' * 64
            responses['actions/runs/123/artifacts'] = json.dumps(meta).encode()
            with self.subTest(traversal=traversal), tempfile.TemporaryDirectory() as temp, patch.object(verify, 'ROOT', Path(temp)), patch.dict(os.environ, {'GITHUB_ACTIONS': 'true', 'RUNNER_ENVIRONMENT': 'github-hosted'}), patch.object(verify, 'api', side_effect=lambda p: responses[p]):
                with self.assertRaises(AssertionError):
                    verify.collect(123, SHA, 2)


if __name__ == '__main__':
    unittest.main(verbosity=2)
