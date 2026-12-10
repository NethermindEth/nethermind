#!/usr/bin/env python3
"""Bounded read-only process/cgroup sampling for an exact owned diagnostic client."""
import argparse
import datetime as dt
import json
from pathlib import Path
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
    group = next(line.split(':', 2)[2] for line in (base / 'cgroup').read_text().splitlines() if line.startswith('0::'))
    path = (cgroups / group.lstrip('/')).resolve()
    assert path.is_relative_to(cgroups.resolve()), 'Invalid cgroup path'
    memory = fields((path / 'memory.stat').read_text())
    events = fields((path / 'memory.events').read_text())
    current = int((path / 'memory.current').read_text())
    limit = (path / 'memory.max').read_text().strip()
    assert identity == (base / 'stat').read_text().rsplit(')', 1)[1].split()[19], 'PID identity changed during sample'
    return {'utc': dt.datetime.now(dt.timezone.utc).isoformat(), 'monotonicSeconds': time.monotonic(), 'pid': pid,
            'processStartTicks': identity, 'namespacePids': namespace_pids, 'statusBytes': {k: status[k] for k in ['VmRSS', 'VmHWM', 'VmSize', 'VmData', 'VmSwap'] if k in status},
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


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--container', required=True)
    parser.add_argument('--image-id', required=True)
    parser.add_argument('--created-after', required=True)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--max-seconds', type=int, default=1800)
    args = parser.parse_args()
    assert 1 <= args.max_seconds <= 5400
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
                value = sample(pid)
            except FileNotFoundError:
                break
            identity = (container['Id'], pid, value['processStartTicks'])
            assert pinned is None or pinned == identity, 'Refusing changed client/PID'
            pinned = identity
            value['containerID'] = container['Id']
            value['imageID'] = container['Image']
            stream.write(json.dumps(value) + '\n')
            stream.flush()
            time.sleep(1)
    assert pinned is not None, 'No qualified memory samples collected'


if __name__ == '__main__':
    main()
