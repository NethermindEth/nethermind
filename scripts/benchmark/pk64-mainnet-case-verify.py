#!/usr/bin/env python3
"""Verify a source/attempt-pinned capture on hosted CI; export only its small summary."""
import hashlib
import io
import os
import json
import math
from pathlib import Path
import re
import statistics
import shutil
import subprocess
import sys
import zipfile

ROOT = Path(sys.argv[3]).resolve() if __name__ == "__main__" else Path(__file__).parent
REPO = 'NethermindEth/nethermind'


def api(path):
    return subprocess.check_output(['gh', 'api', f'repos/{REPO}/{path}'], timeout=90)


def uncompressed_bound(name):
    return (512 if name.startswith('expb-single-logs-') else 64) * 1024**2


def collect(run, expected_sha, expected_attempt, *, diagnose_failed=False):
    assert re.fullmatch(r"[0-9a-f]{40}", expected_sha) and expected_attempt >= 1
    assert os.environ.get("GITHUB_ACTIONS") == "true" and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted", "Large log verification is HOSTED ONLY"
    status = json.loads(api(f'actions/runs/{run}'))
    expected_conclusion = 'failure' if diagnose_failed else 'success'
    assert status['conclusion'] == expected_conclusion, 'Failed/pending runs cannot become qualified comparisons'
    assert status['head_sha'] == expected_sha and status['run_attempt'] == expected_attempt, 'Wrong source or run attempt'
    attempt = json.loads(api(f'actions/runs/{run}/attempts/{expected_attempt}'))
    assert attempt['conclusion'] == expected_conclusion and attempt['head_sha'] == expected_sha
    attempt_started = attempt['run_started_at']
    output = ROOT / 'ci' / str(run)
    output.mkdir(parents=True, exist_ok=True)
    metadata = json.loads(api(f'actions/runs/{run}/artifacts'))
    (output / 'artifact-metadata.json').write_text(json.dumps(metadata, indent=2) + '\n')
    receipts = []
    selected = {}
    for artifact in metadata['artifacts']:
        if artifact['created_at'] >= attempt_started:
            previous = selected.get(artifact['name'])
            if previous is None or artifact['id'] > previous['id']:
                selected[artifact['name']] = artifact
    for artifact in selected.values():
        if not artifact['name'].startswith(('pk64-process-memory-', 'expb-single-logs-', 'pk64-finality-')):
            continue
        assert artifact['size_in_bytes'] < 25 * 1024**2
        raw = api(f"actions/artifacts/{artifact['id']}/zip")
        digest = hashlib.sha256(raw).hexdigest()
        assert artifact['digest'] == 'sha256:' + digest
        archive = zipfile.ZipFile(io.BytesIO(raw))
        bound = uncompressed_bound(artifact['name'])
        assert sum(member.file_size for member in archive.infolist()) <= bound
        assert shutil.disk_usage(output).free >= sum(member.file_size for member in archive.infolist()) + 1024**3, 'Hosted disk reserve'
        assert archive.testzip() is None
        destination = output / artifact['name']
        destination.mkdir(exist_ok=True)
        for member in archive.infolist():
            target = destination / member.filename
            assert target.resolve().is_relative_to(destination.resolve())
            target.parent.mkdir(parents=True, exist_ok=True)
            with archive.open(member) as source, target.open('xb') as sink:
                shutil.copyfileobj(source, sink, 1024**2)
        receipts.append(dict(name=artifact['name'], artifactID=artifact['id'], sha256=digest, digestCRC='PASS'))
    assert sum(x['name'].startswith('expb-single-logs-') for x in receipts) == 1, 'Expected one log artifact from this attempt'
    assert sum(x['name'].startswith('pk64-process-memory-') for x in receipts) == 1
    assert sum(x['name'].startswith('pk64-finality-') for x in receipts) == 1
    log = next(output.glob('expb-single-logs*/combined.clean.log')).read_text()
    rows = [json.loads(line) for line in next(output.glob('pk64-process-memory-*/pk64-memory-*/process.jsonl')).read_text().splitlines()]
    if diagnose_failed:
        return dict(qualified=False, runID=run, runAttempt=expected_attempt, source=expected_sha, artifacts=receipts,
                    scope='Failed/partial capture diagnostics ONLY; no valid completed-workload timings or retained/native attribution.',
                    processHWM=max(row['statusBytes'].get('VmHWM', 0) for row in rows),
                    safetyAborts=[json.loads(path.read_text()) for path in output.glob('pk64-process-memory-*/**/SAFETY-ABORT.json')],
                    observedSSEBlocks=len(set(re.findall(r'client_metric block_number=(\d+)', log))),
                    logMatches={key: [line[:512] for line in log.splitlines() if key in line][:100]
                                for key in ('Exception', 'Invalid Block', 'Invalid Blocks', 'Unhandled', 'Fatal', 'ERROR')},
                    clientFooter=[line[:4096] for line in log.splitlines() if 'PK64 coordinator stopped:' in line][-8:],
                    normalShutdown='Nethermind is shut down' in log,
                    cleanupCompleted='event="Cleanup completed"' in log,
                    snapshotDeleted='event="Snapshot deleted successfully"' in log)
    assert rows and not next(output.glob('pk64-process-memory-*/pk64-memory-sampler.log')).read_text().strip()
    assert not list(output.glob('pk64-process-memory-*/**/SAFETY-ABORT.json'))
    identity = {(row['containerID'], row['imageID'], row['pid'], row['processStartTicks']) for row in rows}
    assert len(identity) == 1, 'Client identity changed'
    boots = {row.get('hostBootID') for row in rows}
    assert len(boots) == 1, 'Host boot identity changed'
    matches = {key: [line for line in log.splitlines() if key in line]
               for key in ('Exception', 'Invalid Block', 'Invalid Blocks', 'Unhandled', 'Fatal', 'ERROR')}
    assert not any(matches.values()), matches
    failure_counters = []
    for line in log.splitlines():
        if 'checks_failed' not in line and 'http_req_failed' not in line:
            continue
        counter = re.search(r'(?:checks_failed|http_req_failed)[ .]*:\s*([0-9.]+)%\s+(\d+) out of ', line)
        if counter:
            assert float(counter[1]) == 0 and int(counter[2]) == 0, line
            failure_counters.append(line.strip())
        else:
            assert re.fullmatch(r'\s*http_req_failed\{kind:[^}]+\}\s*', line), line
    assert failure_counters, 'Missing K6 failure counters'
    assert 'Nethermind is shut down' in log and 'event="Cleanup completed"' in log
    assert 'event="Snapshot deleted successfully"' in log
    proof = json.loads(next(output.glob('pk64-finality*/proof.json')).read_text())
    footers = [line for line in log.splitlines() if 'PK64 coordinator stopped:' in line]
    if '--TraceStore.AddressIndexEnabled=true' in log:
        assert len(footers) == 1, 'Indexed case lacks exactly one coordinator completion footer'
    for footer in footers:
        assert 'outcome=complete-proven-suffix' in footer and 'remainingCertifiedBlocks=0,' in footer
        assert 'FinalizedNotPackedCanonicalBlocks = 0,' in footer, 'Finalized publication debt remains'
    metrics = {}
    for block, value in re.findall(r'\[payload-server\] client_metric block_number=(\d+) processing_ms=([0-9.]+)', log):
        number = int(block)
        if proof['firstMeasured'] <= number <= proof['lastMeasured']:
            value = float(value)
            assert number not in metrics or metrics[number] == value
            metrics[number] = value
    for block, value in re.findall(r'event="PK64 final SSE metric flushed" block_number=(\d+) processing_ms=([0-9.]+)', log):
        if int(block) not in metrics:
            metrics[int(block)] = float(value)
    assert set(metrics) == set(range(proof['firstMeasured'], proof['lastMeasured'] + 1))
    values = sorted(metrics.values())
    result = dict(runID=run, runAttempt=expected_attempt, workflow='SUCCESS', source=status['head_sha'], artifacts=receipts, finalityProof=proof,
                  identity=list(next(iter(identity))), hostBootID=next(iter(boots)), processSamples=len(rows),
                  processHWM=max(row['statusBytes'].get('VmHWM', 0) for row in rows),
                  minHostAvailableBytes=min(row['hostMemoryBytes']['MemAvailable'] for row in rows),
                  maxCgroupOomKills=max(row['cgroupEvents'].get('oom_kill', 0) for row in rows),
                  logMatches=matches, k6FailureCounters=failure_counters, normalShutdown=True, snapshotDeleted=True, cleanupCompleted=True,
                  clientFooter=footers,
                  resourceProof=[line for line in log.splitlines() if 'event="PK64 client resources before stop"' in line],
                  imageMetadata=next(output.glob('expb-single-logs*/metadata.txt')).read_text(),
                  sse=dict(blocks=len(values), meanMs=statistics.mean(values), medianMs=statistics.median(values),
                           p95NearestRankMs=values[math.ceil(.95 * len(values)) - 1], minMs=min(values), maxMs=max(values)),
                  scope='Actual mainnet capture; caller must verify profiling mode separately. Input/FCU/image/host/cpuset/profile identities must match before comparison; ONE capture per arm is not statistical or 30GiB-fix proof. RSS/GC/native are distinct.')
    assert result['maxCgroupOomKills'] == 0
    (ROOT / 'CASE-VERIFIED.json').write_text(json.dumps(result, indent=2) + '\n')
    return result


if __name__ == '__main__':
    assert len(sys.argv) == 5, 'Usage: script RUN_ID EXPECTED_SHA OUTPUT EXPECTED_ATTEMPT'
    try:
        result = collect(int(sys.argv[1]), sys.argv[2], int(sys.argv[4]))
    except Exception as error:
        ROOT.mkdir(parents=True, exist_ok=True)
        failure: dict[str, object] = dict(qualified=False, errorType=type(error).__name__, details=str(error)[:16000], originalRun=sys.argv[1])
        try:
            failure['diagnostic'] = collect(int(sys.argv[1]), sys.argv[2], int(sys.argv[4]), diagnose_failed=True)
        except Exception as diagnostic_error:
            failure['diagnosticError'] = str(diagnostic_error)[:16000]
        (ROOT / 'VERIFICATION-FAILED.json').write_text(json.dumps(failure) + '\n')
        raise
    print(json.dumps({key: result[key] for key in ('runID', 'processHWM', 'processSamples', 'sse', 'clientFooter')}, indent=2))
