import datetime as dt
import importlib.util
import hashlib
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

    def test_native_marker_pins_exact_identity_and_raw_command_hash(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            process = root / 'proc/123'
            process.mkdir(parents=True)
            stat = '123 (name with spaces) ' + ' '.join(['0'] * 19 + ['987'])
            (process / 'stat').write_text(stat)
            command = b'/nethermind/Nethermind.Runner\x00--config\x00owned\x00'
            (process / 'cmdline').write_bytes(command)
            container_id = 'b' * 64
            name = 'expb-executor-owned-nethermind'
            image = 'sha256:' + 'a' * 64
            created_after = '2026-12-10T10:00:00Z'
            container = {'Id': container_id, 'Name': '/' + name, 'Image': image,
                         'Created': '2026-12-10T10:01:00Z', 'Config': {'Labels': {'expb': 'true'}},
                         'State': {'Pid': 123, 'Running': True}}
            value = {'processStartTicks': '987', 'statusBytes': {'VmRSS': 8192}}
            pinned = (container_id, 123, '987')
            marker = root / 'NATIVE-READY.json'
            SAMPLER.write_native_ready(marker, container, name, image, created_after, pinned, value, root / 'proc')
            actual = json.loads(marker.read_text())
            utc = actual.pop('utc')
            self.assertIsNotNone(dt.datetime.fromisoformat(utc).tzinfo)
            self.assertEqual(actual, {'processID': 123, 'processStartTicks': '987', 'containerID': container_id,
                                     'containerName': name, 'imageID': image, 'createdAfter': created_after,
                                     'commandSHA256': hashlib.sha256(command).hexdigest(), 'WorkingSet64': 8192,
                                     'nativeOnly': True})
            self.assertFalse(marker.with_name(marker.name + '.tmp').exists())
            marker.unlink()
            value['nativeTrigger'] = {'minimumQualifiedSeconds': 20, 'minimumRssBytes': 8000,
                                      'observedRssBytes': 8192, 'qualifiedSeconds': 25}
            SAMPLER.write_native_ready(marker, container, name, image, created_after, pinned, value, root / 'proc')
            self.assertEqual(json.loads(marker.read_text())['nativeTrigger'], value['nativeTrigger'])
            for changed in ['start', 'container', 'image', 'stopped']:
                with self.subTest(changed=changed):
                    changed_container = dict(container, State=dict(container['State']))
                    (process / 'stat').write_text(stat)
                    if changed == 'start':
                        (process / 'stat').write_text(stat.removesuffix('987') + '988')
                    elif changed == 'container':
                        changed_container['Id'] = 'c' * 64
                    elif changed == 'image':
                        changed_container['Image'] = 'sha256:' + 'c' * 64
                    else:
                        changed_container['State']['Running'] = False
                    refused = root / 'REFUSED.json'
                    with self.assertRaises(AssertionError):
                        SAMPLER.write_native_ready(refused, changed_container, name, image, created_after, pinned, value, root / 'proc')
                    self.assertFalse(refused.exists())

    def test_native_delay_bounds(self):
        for value in ['1', '20', '300']:
            self.assertEqual(SAMPLER.native_delay(value), int(value))
        for value in ['0', '-1', '301']:
            with self.subTest(value=value), self.assertRaises(SAMPLER.argparse.ArgumentTypeError):
                SAMPLER.native_delay(value)

    def test_native_ready_is_opt_in_delayed_and_emitted_once(self):
        name = 'expb-executor-owned-nethermind'
        image = 'sha256:' + 'a' * 64
        container = {'Id': 'b' * 64, 'Name': '/' + name, 'Image': image,
                     'Created': '2026-12-10T10:01:00Z', 'Config': {'Labels': {'expb': 'true'}},
                     'State': {'Pid': 123, 'Running': True}}
        observed = {'processStartTicks': '987', 'statusBytes': {'VmRSS': 1},
                    'hostMemoryBytes': {'MemAvailable': 100 * 1024**3}}
        for enabled, threshold in [(False, 0), (True, 0), (True, 5), (True, 50)]:
            with self.subTest(enabled=enabled, threshold=threshold), tempfile.TemporaryDirectory() as temporary:
                output = Path(temporary) / 'memory.jsonl'
                marker = Path(temporary) / 'NATIVE-READY.json'
                args = ['sampler', '--container', name, '--image-id', image,
                        '--created-after', '2026-12-10T10:00:00Z', '--output', str(output), '--max-seconds', '10']
                if enabled:
                    args += ['--native-ready-file', str(marker), '--native-after-seconds', '2',
                             '--native-min-rss-bytes', str(threshold)]
                clock = [0]
                def sleep(seconds):
                    clock[0] += seconds
                calls = []
                with patch('sys.argv', args), patch.object(SAMPLER.subprocess, 'run', return_value=SimpleNamespace(
                        returncode=0, stdout=json.dumps([container]))), patch.object(SAMPLER, 'sample',
                        side_effect=[dict(observed, statusBytes={'VmRSS': rss, 'VmHWM': 200}) for rss in [1, 2, 3, 10]]
                        + [ProcessLookupError('exited')]), \
                        patch.object(SAMPLER.time, 'monotonic', side_effect=lambda: clock[0]), \
                        patch.object(SAMPLER.time, 'sleep', side_effect=sleep), \
                        patch.object(SAMPLER, 'write_native_ready', side_effect=lambda *args: calls.append((clock[0], args))):
                    SAMPLER.main()
                self.assertEqual(len(output.read_text().splitlines()), 4)
                if enabled and threshold < 50:
                    self.assertEqual(len(calls), 1)
                    self.assertEqual(calls[0][0], 3 if threshold else 2)
                    self.assertEqual(calls[0][1][:6], (marker, container, name, image, '2026-12-10T10:00:00Z', (container['Id'], 123, '987')))
                    if threshold:
                        self.assertEqual(calls[0][1][6]['nativeTrigger'],
                                         {'minimumQualifiedSeconds': 2, 'minimumRssBytes': 5,
                                          'observedRssBytes': 10, 'qualifiedSeconds': 3})
                else:
                    self.assertEqual(calls, [])
                    self.assertFalse(marker.exists())

    def test_native_rss_threshold_requires_marker_and_stays_below_safety_ceiling(self):
        for threshold, enabled in [(-1, True), (10, True), (11, True), (1, False)]:
            with self.subTest(threshold=threshold, enabled=enabled), tempfile.TemporaryDirectory() as temporary:
                output = Path(temporary) / 'process.jsonl'
                args = ['sampler', '--container', 'expb-executor-owned-nethermind', '--image-id', 'sha256:' + 'a' * 64,
                        '--created-after', '2026-12-10T10:00:00Z', '--output', str(output),
                        '--max-rss-bytes', '10', '--native-min-rss-bytes', str(threshold)]
                if enabled:
                    args += ['--native-ready-file', str(Path(temporary) / 'NATIVE-READY.json')]
                with patch('sys.argv', args), patch.object(SAMPLER.subprocess, 'run') as inspect:
                    with self.assertRaises(AssertionError):
                        SAMPLER.main()
                    inspect.assert_not_called()
                self.assertFalse(output.exists())

    def test_native_rss_configuration_is_validated_before_any_workload_child_starts(self):
        workflow = (Path(__file__).parents[2] / '.github/workflows/run-expb-reproducible-benchmarks.yml').read_text()
        validation = workflow.index('native_ready_wait=150')
        fifo = workflow.index('fifo="${RUNNER_TEMP}/expb-pipe"')
        launch = workflow.index('"${runtime_prefix[@]}" expb execute-scenarios')
        self.assertLess(validation, fifo)
        self.assertLess(fifo, launch)
        self.assertIn('Native RSS trigger requires the owned native tool', workflow[validation:fifo])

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
