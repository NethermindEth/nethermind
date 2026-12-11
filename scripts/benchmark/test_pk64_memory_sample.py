import datetime as dt
import importlib.util
import json
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

SPEC = importlib.util.spec_from_file_location('memory_sample', Path(__file__).with_name('pk64-memory-sample.py'))
assert SPEC and SPEC.loader
SAMPLER = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(SAMPLER)


class MemorySampleTests(unittest.TestCase):
    def test_kernel_units_and_cgroup_counts_are_not_confused(self):
        self.assertEqual(SAMPLER.fields('VmRSS: 8 kB\noom_kill 2\nName: nethermind'), {'VmRSS': 8192, 'oom_kill': 2})

    def test_snapshot_pins_process_start_and_distinguishes_residency_and_cgroup(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            proc = root / 'proc'
            process = proc / '123'
            process.mkdir(parents=True)
            group = root / 'cgroups/owned'
            group.mkdir(parents=True)
            (process / 'stat').write_text('123 (name with spaces) ' + ' '.join(['0'] * 19 + ['987']))
            (process / 'status').write_text('VmRSS: 8 kB\nVmHWM: 10 kB\nVmSize: 100 kB\nNSpid: 123 1\n')
            (process / 'smaps_rollup').write_text('Rss: 8 kB\nPss_Anon: 6 kB\nPrivate_Dirty: 5 kB\n')
            (process / 'cgroup').write_text('0::/owned\n')
            (proc / 'meminfo').write_text('MemTotal: 1000 kB\nMemAvailable: 100 kB\n')
            (proc / 'sys/kernel/random').mkdir(parents=True)
            (proc / 'sys/kernel/random/boot_id').write_text('owned-host-boot\n')
            (group / 'memory.stat').write_text('anon 6144\nfile 2048\npgfault 7\n')
            (group / 'memory.events').write_text('oom 0\noom_kill 0\n')
            (group / 'memory.current').write_text('9000')
            (group / 'memory.max').write_text('max')
            value = SAMPLER.sample(123, proc, root / 'cgroups')
            self.assertEqual(value['processStartTicks'], '987')
            self.assertEqual(value['namespacePids'], [123, 1])
            self.assertEqual(value['hostBootID'], 'owned-host-boot')
            self.assertEqual(value['statusBytes']['VmRSS'], 8192)
            self.assertEqual(value['smapsBytes']['Pss_Anon'], 6144)
            self.assertEqual(value['cgroupMemory']['pgfault'], 7)
            self.assertEqual(value['cgroupCurrentBytes'], 9000)
            self.assertEqual(value['cgroupLimit'], 'max')
            (process / 'smaps').write_bytes(b'Rss: 8 kB\n')
            SAMPLER.write_smaps_snapshot(value, root, proc)
            self.assertEqual((root / 'smaps-snapshot.txt').read_bytes(), b'Rss: 8 kB\n')
            self.assertEqual(json.loads((root / 'SMAPS-SNAPSHOT.json').read_text())['bytes'], 10)
            with self.assertRaisesRegex(AssertionError, 'bounded output'):
                SAMPLER.write_smaps_snapshot(value, root, proc, limit=1)
            changed = dict(value, processStartTicks='988')
            with self.assertRaisesRegex(AssertionError, 'identity changed'):
                SAMPLER.write_smaps_snapshot(changed, root, proc)
            stat = '123 (name) ' + ' '.join(['0'] * 19 + ['987'])
            with patch.object(Path, 'read_text', side_effect=[stat, stat.replace('987', '988')]):
                with self.assertRaisesRegex(AssertionError, 'identity changed during read'):
                    SAMPLER.write_smaps_snapshot(value, root, proc)

    def test_memory_safety_uses_rss_and_actual_host_headroom(self):
        for rss, available, expected in [(9, 21, None), (10, 21, 'owned client RSS safety ceiling'), (9, 20, 'host available-memory safety floor')]:
            with self.subTest(rss=rss, available=available):
                value = {'statusBytes': {'VmRSS': rss}, 'hostMemoryBytes': {'MemAvailable': available}}
                self.assertEqual(SAMPLER.memory_pressure(value, 10, 20), expected)

    def test_process_exit_races_are_normal_only_after_a_qualified_sample(self):
        image = 'sha256:' + 'a' * 64
        name = 'expb-executor-owned-nethermind'
        container = {'Id': 'owned', 'Name': '/' + name, 'Image': image,
                     'Created': '2026-12-10T10:01:00Z', 'Config': {'Labels': {'expb': 'true'}},
                     'State': {'Pid': 123, 'Running': True}}
        observed = {'processStartTicks': '987', 'statusBytes': {'VmRSS': 1},
                    'hostMemoryBytes': {'MemAvailable': 100 * 1024**3}}
        for error, qualified in [(FileNotFoundError, True), (ProcessLookupError, True),
                                 (PermissionError, True), (ProcessLookupError, False)]:
            with self.subTest(error=error, qualified=qualified), tempfile.TemporaryDirectory() as temporary:
                output = Path(temporary) / 'memory.jsonl'
                args = ['sampler', '--container', name, '--image-id', image,
                        '--created-after', '2026-12-10T10:00:00Z', '--output', str(output), '--max-seconds', '10']
                effects = [dict(observed), error('process unavailable')] if qualified else [error('process unavailable')]
                with patch('sys.argv', args), patch.object(SAMPLER.subprocess, 'run', return_value=SimpleNamespace(
                        returncode=0, stdout=json.dumps([container]))), patch.object(SAMPLER, 'sample', side_effect=effects), \
                        patch.object(SAMPLER.time, 'sleep'):
                    if error is PermissionError:
                        with self.assertRaises(PermissionError):
                            SAMPLER.main()
                    elif not qualified:
                        with self.assertRaisesRegex(AssertionError, 'No qualified memory samples'):
                            SAMPLER.main()
                    else:
                        SAMPLER.main()
                self.assertEqual(len(output.read_text().splitlines()), int(qualified))

    def test_smaps_failure_does_not_disable_memory_safety(self):
        image = 'sha256:' + 'a' * 64
        name = 'expb-executor-owned-nethermind'
        container = {'Id': 'owned', 'Name': '/' + name, 'Image': image,
                     'Created': '2026-12-10T10:01:00Z', 'Config': {'Labels': {'expb': 'true'}},
                     'State': {'Pid': 123, 'Running': True}}
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            args = ['sampler', '--container', name, '--image-id', image, '--created-after', '2026-12-10T10:00:00Z',
                    '--output', str(root / 'process.jsonl'), '--abort-file', str(root / 'ABORT.json'), '--max-rss-bytes', '10']
            observations = [dict(pid=123, processStartTicks='987', statusBytes={'VmRSS': rss},
                                 hostMemoryBytes={'MemAvailable': 100 * 1024**3}) for rss in (6, 11)]
            with patch('sys.argv', args), patch.dict('os.environ', {'EXPB_PK64_SMAPS_MIN_RSS_BYTES': '5'}), \
                    patch.object(SAMPLER.subprocess, 'run', return_value=SimpleNamespace(returncode=0, stdout=json.dumps([container]))), \
                    patch.object(SAMPLER, 'sample', side_effect=observations), patch.object(SAMPLER.time, 'sleep'), \
                    patch.object(SAMPLER, 'write_smaps_snapshot', side_effect=PermissionError('fixture')) as snapshot:
                SAMPLER.main()
            snapshot.assert_called_once()
            self.assertTrue((root / 'SMAPS-FAILED.json').exists())
            self.assertEqual(json.loads((root / 'ABORT.json').read_text())['reason'], 'owned client RSS safety ceiling')

    def test_wrong_image_or_stale_container_is_refused(self):
        marker = dt.datetime.fromisoformat('2026-12-10T10:00:00+00:00')
        image = 'sha256:' + 'a' * 64
        container = {'Name': '/expb-executor-owned-nethermind', 'Image': image, 'Created': '2026-12-10T10:01:00.123456789Z', 'Config': {'Labels': {'expb': 'true'}}, 'State': {'Pid': 123}}
        self.assertEqual(SAMPLER.qualify(container, 'expb-executor-owned-nethermind', image, marker), 123)
        with self.assertRaises(AssertionError):
            SAMPLER.qualify(container, 'expb-executor-owned-nethermind', 'sha256:' + 'b' * 64, marker)
        container['Created'] = '2026-12-10T09:59:00Z'
        with self.assertRaises(AssertionError):
            SAMPLER.qualify(container, 'expb-executor-owned-nethermind', image, marker)


if __name__ == '__main__':
    unittest.main()
