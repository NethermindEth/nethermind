import hashlib
import json
import os
import re
import shutil
import subprocess
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path


WORKFLOW = 'Nethermind/Ethereum tests'
PREFIX = 'master-red-fix/'
LATEST_GREEN = '&status=success&per_page=1'
INFRA = re.compile(r'runner (?:has )?(?:lost|disconnected)|lost communication|\bcancell?ed\b|'
                   r'no space left|connection (?:reset|refused|timed out)|could not resolve host|'
                   r'(?:network |download|http request|nuget).*(?:timed? out|timeout)|error NU1301', re.I)
TEST = re.compile(r'^failed (?!to |with )([\w.]+(?:\(.*\))?)$', re.I)
ERROR = re.compile(r'\berror (?:[A-Z]+\d+|WHITESPACE|END_OF_LINE):|\.cs\(\d+,\d+\): error ', re.I)
FORMAT = re.compile(r'\berror (?:WHITESPACE|END_OF_LINE)\b', re.I)
ESCAPE = re.compile(r'\x1b\[[0-9;?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)|\x1b[@-Z\\-_]')
RUNNER = re.compile(r'\((ubuntu|windows|macos)([\w.-]*)\)\s*$', re.I)
CHUNK = re.compile(r'(?:\s*\([^()]*\))+$')


def diagnostics(log, step):
    log = re.sub(r'^\S+T[\d:.]+Z +', '', ESCAPE.sub('', log), flags=re.M)
    annotations = '\n'.join(line for line in log.splitlines() if line.startswith('##['))
    if re.search(r'download|checkout|check out|set up|upload|restore|submodule', step, re.I) or INFRA.search(annotations):
        return []
    lines = []
    for line in log.splitlines():
        line = re.sub(r' [(\[]<?\d[\d. msµ:]+[)\]]$', '', line.strip())
        if match := TEST.match(line):
            lines.append('failed ' + match[1])
        elif ERROR.search(line) or (re.search('format|lint', step, re.I) and '.cs' in line and 'error' in line.lower()):
            lines.append(line)
    return lines


def job_key(name):
    return CHUNK.sub('', name)


def signature(failures):
    keys = sorted({job_key(job) for job in failures})
    first = min(failures, key=lambda job: (job_key(job), job))
    return hashlib.sha256(json.dumps([WORKFLOW, keys, failures[first][0]]).encode()).hexdigest()


def verifiable(job, lines):
    runner = RUNNER.search(job)
    if runner and (runner[1].lower() != 'ubuntu' or runner[2].lower() != '-latest'):
        return False
    return any(not FORMAT.search(line) for line in lines)


def failed_tests(failures):
    for lines in failures.values():
        for line in lines:
            if match := TEST.match(line):
                yield match[1].split('(')[0].split('.')[-1]


def decide(failures, previous, flaky=False, pulls=(), branches=()):
    if flaky:
        return 'flaky: passed on the same commit'
    if not failures or not all(failures.values()):
        return 'infrastructure failure or no recognized code diagnostic'
    if not any(verifiable(job, lines) for job, lines in failures.items()):
        return 'no failing job that the verification job can recheck on ubuntu-latest'
    if previous is not None and (failures.keys() != previous.keys() or any(
            set(lines) != set(previous[job]) for job, lines in failures.items())):
        return 'the same failure did not repeat'
    marker = f'<!-- master-red-fix: {signature(failures)} -->'
    titles = list(branches)
    for pr in pulls:
        if pr['head']['ref'].startswith(PREFIX) and marker in (pr['body'] or ''):
            return 'open PR with the same failure signature'
        titles.append(pr['title'])
    for test in failed_tests(failures):
        if any(t.startswith('fix: stabilize ') and re.search(rf'\b{re.escape(test)}\b', t) for t in titles):
            return 'the flaky test bot already has a PR or branch for this test'
    return 'proceed'


def gh(*args):
    return subprocess.check_output(['gh', *args], text=True, errors='replace')


def api(path, *args):
    return json.loads(gh('api', f"repos/{os.environ['GITHUB_REPOSITORY']}/{path}", *args))


def job_log(job_id):
    api_url = os.environ.get('GITHUB_API_URL', 'https://api.github.com')
    url = f"{api_url}/repos/{os.environ['GITHUB_REPOSITORY']}/actions/jobs/{job_id}/logs"
    token = os.getenv('GH_TOKEN') or os.getenv('GITHUB_TOKEN')
    try:
        return fetch(url, token)
    except (urllib.error.URLError, OSError, ValueError):
        return ''


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def fetch(url, token=None, depth=3):
    headers = {'User-Agent': 'nethermind-master-red-fix'}
    if token:
        headers |= {'Authorization': f'Bearer {token}', 'Accept': 'application/vnd.github+json',
                    'X-GitHub-Api-Version': '2022-11-28'}
    request = urllib.request.Request(url, headers=headers)
    try:
        with urllib.request.build_opener(NoRedirect).open(request, timeout=120) as response:
            return response.read().decode('utf-8', 'replace')
    except urllib.error.HTTPError as error:
        location = error.headers.get('Location') if error.code in (301, 302, 303, 307, 308) else None
        if not location or depth <= 0:
            raise
        return fetch(urllib.parse.urljoin(url, location), depth=depth - 1)


def pages(path, key=None):
    for page in api(path, '--paginate', '--slurp'):
        yield from page[key] if key else page


def jobs(run, attempt):
    return pages(f'actions/runs/{run}/attempts/{attempt}/jobs?per_page=100', 'jobs')


def test_projects(job, log):
    if match := re.match(r'Run (Nethermind\.[\w.]+\.Test)(?: |$)', job):
        return [match[1]]
    failed = re.findall(r'##\[error\]Failed: (.+)', log)
    if failed:
        names = failed[-1].split()
        if all(re.fullmatch(r'Nethermind\.[\w.]+\.Test', name) for name in names):
            return names
    return []


def failed_jobs(run, attempt, evidence, projects):
    failures = {}
    for job in jobs(run, attempt):
        name = job['name']
        if job['conclusion'] in ('cancelled', 'timed_out'):
            failures[name] = []
        if job['conclusion'] != 'failure' or name == 'Tests summary':
            continue
        steps = [s['name'] for s in job['steps'] if s['conclusion'] == 'failure']
        if not steps:
            failures[name] = []
            continue
        log = job_log(job['id'])
        failures[name] = diagnostics(log, ' '.join(steps))
        if name.startswith('Run ') or any(TEST.match(line) for line in failures[name]):
            names = test_projects(name, log)
            if not names:
                failures[name] = []
            projects.update(names)
        evidence.append(f'Attempt {attempt}, {name}, {steps}\n{log[-50000:]}')
    return failures


def passed_elsewhere(workflow, run, failures):
    for other in api(workflow + '&head_sha=' + run['head_sha'])['workflow_runs']:
        last = other['run_attempt']
        if other['id'] == run['id']:
            last -= 2
        for attempt in range(1, last + 1):
            if any(j['name'] in failures and j['conclusion'] == 'success' for j in jobs(other['id'], attempt)):
                return True
    return False


def check(workflow, run, failures, previous=None, *, wait_for_flaky=False):
    reason = decide(failures, previous)
    if reason != 'proceed':
        return reason
    titles = []
    if any(failed_tests(failures)):
        if wait_for_flaky:
            if reason := wait_for_flaky_bot(workflow, run):
                return reason
        if passed_elsewhere(workflow, run, failures):
            return decide(failures, previous, flaky=True)
        for ref in api('git/matching-refs/heads/test/flaky-'):
            branch = api(f"compare/master...{ref['object']['sha']}")
            titles.extend(c['commit']['message'].splitlines()[0] for c in branch['commits'])
    pulls = pages('pulls?state=open&per_page=100')
    return decide(failures, previous, pulls=pulls, branches=titles)


def summarize(message):
    print(f'Master CI: {message}', flush=True)
    with open(os.environ['GITHUB_STEP_SUMMARY'], 'a') as summary:
        print(f'Master CI: {message}', file=summary)


def flaky_bot_busy(since):
    path = f'actions/workflows/flaky-test-fix.yml/runs?event=workflow_run&created=%3E%3D{since}&per_page=100'
    return any(r['status'] != 'completed' for r in pages(path, 'workflow_runs'))


def wait_for_flaky_bot(workflow, run):
    deadline = time.monotonic() + 240 * 60
    waited = False
    while flaky_bot_busy(run['created_at']):
        if time.monotonic() >= deadline:
            return 'the flaky test bot is still processing a possible competing fix'
        time.sleep(30)
        waited = True
    if not waited:
        return None
    latest = api(f"actions/runs/{run['id']}")
    if latest['run_attempt'] != run['run_attempt'] or latest['conclusion'] != 'failure':
        return 'another attempt has run'
    return check_master(workflow, run)


def check_master(workflow, run):
    history = api(workflow + LATEST_GREEN)['workflow_runs']
    if not history:
        return 'no last green master run found'
    if history[0]['run_number'] <= run['run_number']:
        return None
    if os.getenv('DRY_RUN') == 'true':
        summarize('dry run: master has since passed, continuing')
        return None
    return 'master has since passed this workflow'


def main():
    repo = os.environ['GITHUB_REPOSITORY']
    run_id = os.environ['RUN_ID']
    if not re.fullmatch('[0-9]+', run_id):
        return 'invalid run ID'
    path = f'actions/runs/{run_id}'
    run = api(path)
    if (run['path'] != '.github/workflows/nethermind-tests.yml' or run['name'] != WORKFLOW or
            run['event'] != 'push' or run['head_branch'] != 'master' or run['head_repository']['full_name'] != repo):
        return 'not a master push of the test workflow in this repository'
    if run['conclusion'] != 'failure':
        return 'latest attempt is not a failure'
    dry_first = run['run_attempt'] == 1 and os.getenv('DRY_RUN') == 'true'
    if dry_first:
        summarize('dry run: rerun skipped')
    workflow = f"actions/workflows/{run['workflow_id']}/runs?branch=master&event=push"
    if reason := check_master(workflow, run):
        return reason
    data = Path(os.environ['RUNNER_TEMP']) / 'evidence'
    if os.getenv('RECHECK'):
        proof = json.loads((data / 'failures.json').read_text())
        if proof['attempt'] != run['run_attempt']:
            return 'another attempt has run'
        return check(workflow, run, proof['failures'], wait_for_flaky=True)
    evidence = []
    projects = set()
    if dry_first:
        previous = None
    elif run['run_attempt'] == 1:
        previous = failed_jobs(run_id, 1, evidence, projects)
        reason = check(workflow, run, previous, wait_for_flaky=True)
        if reason != 'proceed':
            return reason
        gh('run', 'rerun', run_id, '--failed', '-R', repo)
        deadline = time.monotonic() + 80 * 60
        while run['run_attempt'] == 1 or run['status'] != 'completed':
            if time.monotonic() >= deadline:
                return 'rerun did not finish in time'
            time.sleep(30)
            run = api(path)
        if run['conclusion'] == 'success':
            return 'flaky: failed jobs passed on rerun'
        if run['conclusion'] != 'failure':
            return 'rerun cancelled or inconclusive'
        if reason := check_master(workflow, run):
            return reason
    else:
        previous = failed_jobs(run_id, run['run_attempt'] - 1, evidence, projects)
    failures = failed_jobs(run_id, run['run_attempt'], evidence, projects)
    reason = check(workflow, run, failures, previous)
    if reason != 'proceed':
        return reason
    base_runs = api(workflow + LATEST_GREEN + '&created=%3C' + run['created_at'])['workflow_runs']
    if not base_runs:
        return 'no last green master run found before the failure'
    base, head = base_runs[0]['head_sha'], run['head_sha']
    commits = api(f'compare/{base}...{head}')['commits']
    evidence.append('\n'.join(c['sha'] + ' ' + c['commit']['message'].splitlines()[0] for c in commits))
    data.mkdir()
    shutil.copy(Path(__file__).with_name('flaky-test.txt'), data)
    (data / 'failed-projects.txt').write_text(''.join(f'{name}\n' for name in sorted(projects)))
    (data / 'logs.txt').write_text('\n\n'.join(evidence))
    (data / 'failures.json').write_text(json.dumps({'attempt': run['run_attempt'], 'failures': failures}))
    with open(os.environ['GITHUB_OUTPUT'], 'a') as output:
        print(f'sha={head}\nbase={base}\nsignature={signature(failures)}', file=output)
    return reason


if __name__ == '__main__':
    decision = main()
    summarize(decision)
    if decision == 'proceed':
        with open(os.environ['GITHUB_OUTPUT'], 'a') as output:
            print('proceed=true', file=output)
