#!/usr/bin/env python3
"""Bounded read-only process/cgroup sampling for an exact owned diagnostic client."""
import argparse
import datetime as dt
import hashlib
import json
import os
from pathlib import Path
from typing import Any
import subprocess
import time


def fields(text):
    result = {}
    for line in text.splitlines():
        parts = line.replace(':', ' ').split()
        if len(parts) >= 2 and parts[1].isdigit():
            result[parts[0]] = int(parts[1]) * (1024 if len(parts) >= 3 and parts[2] == 'kB' else 1)
    return result


def sample(pid, proc=Path('/proc'), cgroups=Path('/sys/fs/cgroup')):
    base = proc / str(pid)
    identity = (base / 'stat').read_text().rsplit(')', 1)[1].split()[19]
    status_text = (base / 'status').read_text()
    status = fields(status_text)
    namespace_pids = next(([int(value) for value in line.split()[1:]] for line in status_text.splitlines() if line.startswith('NSpid:')), [])
    mappings = fields((base / 'smaps_rollup').read_text())
    info = fields((proc / 'meminfo').read_text())
    host_boot_id = (proc / 'sys/kernel/random/boot_id').read_text().strip()
    group = next(line.split(':', 2)[2] for line in (base / 'cgroup').read_text().splitlines() if line.startswith('0::'))
    path = (cgroups / group.lstrip('/')).resolve()
    assert path.is_relative_to(cgroups.resolve()), 'Invalid cgroup path'
    memory = fields((path / 'memory.stat').read_text())
    events = fields((path / 'memory.events').read_text())
    current = int((path / 'memory.current').read_text())
    limit = (path / 'memory.max').read_text().strip()
    assert identity == (base / 'stat').read_text().rsplit(')', 1)[1].split()[19], 'PID identity changed during sample'
    return {'utc': dt.datetime.now(dt.timezone.utc).isoformat(), 'monotonicSeconds': time.monotonic(), 'pid': pid,
            'processStartTicks': identity, 'namespacePids': namespace_pids, 'hostBootID': host_boot_id, 'statusBytes': {k: status[k] for k in ['VmRSS', 'VmHWM', 'VmSize', 'VmData', 'VmSwap'] if k in status},
            'smapsBytes': mappings, 'hostMemoryBytes': {k: info[k] for k in ['MemTotal', 'MemAvailable', 'SwapTotal', 'SwapFree'] if k in info},
            'cgroup': group, 'cgroupCurrentBytes': current, 'cgroupLimit': limit, 'cgroupMemory': memory, 'cgroupEvents': events,
            'scope': 'Process and cgroup observations; NOT managed live heap or an allocation profile'}


def qualify(container, name, image, marker):
    assert name.startswith('expb-executor-') and name.endswith('-nethermind')
    assert container['Name'].removeprefix('/') == name
    assert container['Image'] == image and image.startswith('sha256:') and len(image) == 71
    assert all(char in '0123456789abcdef' for char in image[7:])
    assert 'expb' in container['Config'].get('Labels', {})
    created = dt.datetime.fromisoformat(container['Created'].replace('Z', '+00:00'))
    assert created >= marker, 'Refusing stale container'
    return int(container['State']['Pid'])



def memory_pressure(value, max_rss, min_available):
    if value['statusBytes'].get('VmRSS', 0) >= max_rss:
        return 'owned client RSS safety ceiling'
    if value['hostMemoryBytes']['MemAvailable'] <= min_available:
        return 'host available-memory safety floor'
    return None


def write_smaps_snapshot(value, output, proc=Path('/proc'), limit=16 * 1024**2):
    base = proc / str(value['pid'])
    begin = dt.datetime.now(dt.timezone.utc).isoformat()
    ticks = lambda: (base / 'stat').read_text().rsplit(')', 1)[1].split()[19]
    assert ticks() == value['processStartTicks'], 'SMAPS target identity changed'
    with (base / 'smaps').open('rb') as source:
        raw = source.read(limit + 1)
    assert len(raw) <= limit, 'SMAPS snapshot exceeds bounded output'
    assert ticks() == value['processStartTicks'], 'SMAPS target identity changed during read'
    end = dt.datetime.now(dt.timezone.utc).isoformat()
    with (output / 'smaps-snapshot.txt').open('xb') as destination:
        destination.write(raw)
    with (output / 'SMAPS-SNAPSHOT.json').open('x') as destination:
        json.dump(dict(beginUTC=begin, endUTC=end, observation=value, bytes=len(raw), sha256=hashlib.sha256(raw).hexdigest(),
                       scope='Read-only NON-ATOMIC proc smaps snapshot. Identity pinned before/after. No suspension/inducedGC/permissionchanges; region residency needs separate time-bracketed attribution.'), destination)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--container', required=True)
    parser.add_argument('--image-id', required=True)
    parser.add_argument('--created-after', required=True)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--max-seconds', type=int, default=1800)
    parser.add_argument('--abort-file', type=Path)
    parser.add_argument('--max-rss-bytes', type=int, default=40 * 1024**3)
    parser.add_argument('--min-available-bytes', type=int, default=12 * 1024**3)
    args = parser.parse_args()
    assert 1 <= args.max_seconds <= 5400
    smaps_min_rss = int(os.environ.get('EXPB_PK64_SMAPS_MIN_RSS_BYTES', '0'))
    assert 0 <= smaps_min_rss < args.max_rss_bytes, 'SMAPS threshold must be below RSS ceiling'
    smaps_attempted = False
    marker = dt.datetime.fromisoformat(args.created_after.replace('Z', '+00:00'))
    start = time.monotonic()
    pinned = None
    args.output.parent.mkdir(parents=True, exist_ok=True)
    with args.output.open('x') as stream:
        while time.monotonic() - start < args.max_seconds:
            inspected = subprocess.run(['docker', 'inspect', args.container], capture_output=True, text=True, timeout=10)
            if inspected.returncode:
                if pinned is not None:
                    break
                assert time.monotonic() - start < 120, 'Owned client did not appear'
                time.sleep(1)
                continue
            container = json.loads(inspected.stdout)[0]
            pid = qualify(container, args.container, args.image_id, marker)
            if not container['State']['Running'] or pid <= 0:
                if pinned is not None:
                    break
                assert time.monotonic() - start < 120, 'Owned client did not become running'
                time.sleep(1)
                continue
            try:
                value: dict[str, Any] = sample(pid)
            except (FileNotFoundError, ProcessLookupError):
                break
            identity = (container['Id'], pid, value['processStartTicks'])
            assert pinned is None or pinned == identity, 'Refusing changed client/PID'
            pinned = identity
            value['containerID'] = container['Id']
            value['imageID'] = container['Image']
            stream.write(json.dumps(value) + '\n')
            stream.flush()
            reason = memory_pressure(value, args.max_rss_bytes, args.min_available_bytes)
            if reason and args.abort_file:
                args.abort_file.write_text(json.dumps({'reason': reason, 'observation': value}) + '\n')
                break
            if smaps_min_rss and not smaps_attempted and value['statusBytes'].get('VmRSS', 0) >= smaps_min_rss:
                smaps_attempted = True
                try:
                    write_smaps_snapshot(value, args.output.parent)
                except Exception as error:
                    (args.output.parent / 'SMAPS-FAILED.json').write_text(json.dumps({'error': str(error)[:4096], 'observation': value}))
            time.sleep(1)
    assert pinned is not None, 'No qualified memory samples collected'


if __name__ == '__main__':
    main()
