import email
import io
import json
import os
import tempfile
import unittest
import urllib.error
from pathlib import Path
from unittest.mock import patch

import master_red as bot
from apply_master_fix import projects


class DecisionTests(unittest.TestCase):
    failure = {'Run Nethermind.Core.Test': ['failed Parses(1)']}

    def test_flaky_classifier_skips(self):
        self.assertIn('flaky', bot.decide(self.failure, self.failure, flaky=True))

    def test_infrastructure_skips_even_with_a_diagnostic(self):
        for step, log in [('Download test binaries', 'timeout'), ('Test', '##[error]runner lost communication'),
                          ('Test', '##[error]network timeout'), ('Test', '##[error]The job was cancelled'),
                          ('Test', '')]:
            with self.subTest(step=step, log=log):
                lines = bot.diagnostics(log + '\nfailed Parses(1)' if log else '', step)
                self.assertIn('infrastructure', bot.decide({'Test': lines}, self.failure))

    def test_repeated_test_proceeds(self):
        log = '2026-12-19T23:27:16.5267871Z \x1b[31mfailed Parses(1) (15ms)\x1b[m'
        current = {'Run Nethermind.Core.Test': bot.diagnostics(log, 'Nethermind.Core.Test')}
        self.assertEqual('proceed', bot.decide(current, self.failure))
        self.assertNotEqual('proceed', bot.decide(current, {'Run Nethermind.Core.Test': ['failed Other']}))

    def test_duplicate_open_pr_skips_regardless_of_job_order(self):
        jobs = {**self.failure, 'Build': bot.diagnostics('Foo.cs(4,5): error CS0103: unknown', 'Build')}
        marker = f'<!-- master-red-fix: {bot.signature(jobs)} -->'
        pr = {'head': {'ref': 'master-red-fix/42'}, 'body': marker, 'title': 'fix(master): build'}
        self.assertIn('signature', bot.decide(dict(reversed(jobs.items())), jobs, pulls=[pr]))
        pr['head']['ref'] = 'another-branch'
        self.assertEqual('proceed', bot.decide(jobs, jobs, pulls=[pr]))

    def test_flaky_bot_branch_skips(self):
        self.assertIn('branch', bot.decide(self.failure, self.failure, branches=['fix: stabilize Parses']))

    def test_test_output_mentioning_infrastructure_still_proceeds(self):
        log = 'Connection refused (127.0.0.1:30303)\nThe operation was cancelled.\nfailed Parses(1)'
        failure = {'Run Nethermind.Network.Test': bot.diagnostics(log, 'Nethermind.Network.Test')}
        self.assertEqual('proceed', bot.decide(failure, failure))

    def test_format_only_failure_skips_as_unverifiable(self):
        failure = {'Format': bot.diagnostics('Foo.cs(2,1): error WHITESPACE: Fix whitespace.', 'Format')}
        self.assertEqual(['Foo.cs(2,1): error WHITESPACE: Fix whitespace.'], failure['Format'])
        self.assertIn('recheck', bot.decide(failure, failure))

    def test_failure_only_on_another_runner_skips(self):
        other = {'Run Nethermind.Evm.Test (windows-11-arm)': ['failed Parses(1)']}
        self.assertIn('recheck', bot.decide(other, other))
        both = {**other, 'Run Nethermind.Evm.Test (ubuntu-latest)': ['failed Parses(1)']}
        self.assertEqual('proceed', bot.decide(both, both))

    def test_signature_ignores_runner_and_chunk_suffixes(self):
        chunked = {'Run Nethermind.Evm.Test (1of2) (ubuntu-latest)': ['failed Parses(1)']}
        other_runner = {'Run Nethermind.Evm.Test (ubuntu-24.04-arm)': ['failed Parses(1)']}
        self.assertEqual(bot.signature(chunked), bot.signature(other_runner))
        self.assertNotEqual(bot.signature(chunked), bot.signature(self.failure))


class LogTests(unittest.TestCase):
    log = ('2026-12-19T23:27:16.5267871Z \x1b[0K\x1b[1;31mBuilder.cs(12,5): error CS1002: ; expected\x1b[0m\n'
           '2026-12-19T23:27:16.5267871Z \x1b]0;title\x07\x1b[36mBuild FAILED.\x1b[0m\n')

    def test_a_log_with_escape_sequences_yields_a_diagnostic(self):
        self.assertEqual(['Builder.cs(12,5): error CS1002: ; expected'], bot.diagnostics(self.log, 'Build'))

    def test_the_log_fetch_follows_the_redirect_without_the_token(self):
        requests = []

        class Opener:
            def open(self, request, timeout=None):
                requests.append(request)
                if len(requests) == 1:
                    headers = email.message_from_string('Location: https://blob.example/log?sig=1')
                    raise urllib.error.HTTPError(request.full_url, 302, 'Found', headers, None)
                return io.BytesIO(LogTests.log.encode())

        with (patch.dict(os.environ, GITHUB_REPOSITORY='repo', GH_TOKEN='secret'),
              patch.object(bot.urllib.request, 'build_opener', return_value=Opener())):
            log = bot.job_log(17)
        self.assertEqual(['Builder.cs(12,5): error CS1002: ; expected'], bot.diagnostics(log, 'Build'))
        self.assertEqual('https://api.github.com/repos/repo/actions/jobs/17/logs', requests[0].full_url)
        self.assertEqual('Bearer secret', requests[0].get_header('Authorization'))
        self.assertEqual('https://blob.example/log?sig=1', requests[1].full_url)
        self.assertIsNone(requests[1].get_header('Authorization'))

    def test_a_failed_log_fetch_is_not_fatal(self):
        with (patch.dict(os.environ, GITHUB_REPOSITORY='repo'),
              patch.object(bot.urllib.request, 'build_opener',
                           side_effect=urllib.error.URLError('no route'))):
            self.assertEqual('', bot.job_log(17))


class RunTests(unittest.TestCase):
    red = dict(id=42, path='.github/workflows/nethermind-tests.yml', name=bot.WORKFLOW, event='push',
               head_branch='master', head_repository={'full_name': 'repo'}, head_sha='bad', workflow_id=7,
               status='completed', conclusion='failure', run_number=12, run_attempt=1,
               created_at='2026-12-18T00:00:00Z')
    green = {'workflow_runs': [dict(run_number=11, head_sha='good')]}

    def inspect(self, *responses):
        with (tempfile.TemporaryDirectory() as temp,
              patch.dict(os.environ, GITHUB_REPOSITORY='repo', RUN_ID='42', RUNNER_TEMP=temp, GITHUB_OUTPUT=os.devnull),
              patch.object(bot, 'api', side_effect=responses), patch.object(bot.time, 'sleep'),
              patch.object(bot, 'pages', return_value=[]), patch.object(bot, 'gh') as gh,
              patch.object(bot, 'failed_jobs', return_value={'Build': ['error CS0103: unknown']})):
            return bot.main(), gh

    def test_dry_run_uses_first_attempt_without_rerunning(self):
        job = dict(id=17, name='Run Nethermind.Evm.Test (ubuntu-latest)', conclusion='failure',
                   steps=[dict(name='Nethermind.Evm.Test', conclusion='failure')])
        with (tempfile.TemporaryDirectory() as temp,
              patch.dict(os.environ, GITHUB_REPOSITORY='repo', RUN_ID='42', RUNNER_TEMP=temp, DRY_RUN='true',
                         GITHUB_OUTPUT=os.devnull, GITHUB_STEP_SUMMARY=f'{temp}/summary'),
              patch.object(bot, 'api', side_effect=[self.red, self.green, self.green, {'commits': []}]),
              patch.object(bot, 'jobs', return_value=[job]) as jobs,
              patch.object(bot, 'pages', return_value=[]),
              patch.object(bot, 'job_log', return_value='Foo.cs(4,5): error CS0117: unknown') as log,
              patch.object(bot, 'gh') as gh):
            self.assertEqual('proceed', bot.main())
            jobs.assert_called_once_with('42', 1)
            log.assert_called_once_with(17)
            gh.assert_not_called()
            self.assertIn('dry run: rerun skipped', Path(temp, 'summary').read_text())
            self.assertEqual('Nethermind.Evm.Test\n', Path(temp, 'evidence/failed-projects.txt').read_text())

    def test_dry_run_continues_past_since_passed_using_base_before_failure(self):
        red = dict(self.red, run_number=20, created_at='2026-12-18T00:00:00Z')
        newer_green = {'workflow_runs': [dict(run_number=21, head_sha='too-new')]}
        base_green = {'workflow_runs': [dict(run_number=19, head_sha='good-old')]}
        with (tempfile.TemporaryDirectory() as temp,
              patch.dict(os.environ, GITHUB_REPOSITORY='repo', RUN_ID='42', RUNNER_TEMP=temp, DRY_RUN='true',
                         GITHUB_OUTPUT=f'{temp}/output', GITHUB_STEP_SUMMARY=f'{temp}/summary'),
              patch.object(bot, 'api', side_effect=[red, newer_green, base_green, {'commits': []}]),
              patch.object(bot, 'failed_jobs', return_value={'Build': ['error CS0103: unknown']}),
              patch.object(bot, 'pages', return_value=[])):
            self.assertEqual('proceed', bot.main())
            summary = Path(temp, 'summary').read_text()
            self.assertIn('dry run: master has since passed, continuing', summary)
            output = Path(temp, 'output').read_text()
            self.assertIn('base=good-old', output)
            self.assertNotIn('too-new', output)

    def test_packed_and_chunked_test_projects(self):
        group = 'Run Nethermind tests 6 (ubuntu-latest)'
        self.assertEqual(['Nethermind.Core.Test', 'Nethermind.Evm.Test'],
                         bot.test_projects(group, '##[error]Failed: Nethermind.Core.Test Nethermind.Evm.Test'))
        self.assertEqual(['Nethermind.Runner.Test'], bot.test_projects('Run Nethermind.Runner.Test (1of2) (windows-latest)', ''))
        self.assertEqual([], bot.test_projects(group, '##[error]Failed: Nethermind.X/../../Y.Test'))

    def inspect_test_failure(self, *responses, recheck=False):
        run = dict(self.red, run_attempt=2 if recheck else 1)
        with (tempfile.TemporaryDirectory() as temp,
              patch.dict(os.environ, GITHUB_REPOSITORY='repo', RUN_ID='42', RUNNER_TEMP=temp, GITHUB_OUTPUT=os.devnull,
                         RECHECK='true' if recheck else ''),
              patch.object(bot, 'api', side_effect=[run, self.green, *responses]),
              patch.object(bot, 'failed_jobs', return_value=DecisionTests.failure),
              patch.object(bot.time, 'sleep') as sleep, patch.object(bot, 'gh') as gh):
            if recheck:
                data = Path(temp, 'evidence')
                data.mkdir()
                (data / 'failures.json').write_text(json.dumps({'attempt': 2, 'failures': DecisionTests.failure}))
            return bot.main(), gh, sleep

    queued = [{'workflow_runs': [{'status': 'queued'}]}]
    busy = [{'workflow_runs': [{'status': 'in_progress'}]}]
    done = [{'workflow_runs': [{'status': 'completed'}]}]
    no_duplicates = [{'workflow_runs': []}, [], [[]]]

    def test_rerun_waits_for_flaky_bot_then_proceeds(self):
        rerun = dict(self.red, run_attempt=2)
        with patch.object(bot.time, 'monotonic', side_effect=[0, 0, 30, 60, 60]):
            result, gh, sleep = self.inspect_test_failure(
                self.queued, self.busy, self.done, self.red, self.green, *self.no_duplicates,
                rerun, self.green, *self.no_duplicates, self.green, {'commits': []})
        self.assertEqual('proceed', result)
        self.assertEqual(3, sleep.call_count)
        gh.assert_called_once_with('run', 'rerun', '42', '--failed', '-R', 'repo')

    def test_publication_proceeds_after_flaky_bot_finishes(self):
        with patch.object(bot.time, 'monotonic', return_value=0):
            result, gh, sleep = self.inspect_test_failure(
                self.busy, self.done, dict(self.red, run_attempt=2), self.green, *self.no_duplicates, recheck=True)
        self.assertEqual('proceed', result)
        sleep.assert_called_once_with(30)
        gh.assert_not_called()

    def test_newer_green_during_flaky_bot_wait_stops_rerun(self):
        with patch.object(bot.time, 'monotonic', return_value=0):
            result, gh, _ = self.inspect_test_failure(
                self.busy, self.done, self.red, {'workflow_runs': [dict(run_number=13)]})
        self.assertIn('since passed', result)
        gh.assert_not_called()

    def test_flaky_bot_timeout_stops_rerun_and_publication(self):
        for recheck in (False, True):
            with self.subTest(recheck=recheck), patch.object(bot.time, 'monotonic', side_effect=[0, 0, 240 * 60]):
                result, gh, sleep = self.inspect_test_failure(self.queued, self.busy, recheck=recheck)
                self.assertIn('still processing', result)
                sleep.assert_called_once_with(30)
                gh.assert_not_called()

    def test_flaky_pr_opened_during_wait_stops_rerun_and_publication(self):
        pr = {'head': {'ref': 'test/flaky-1'}, 'title': 'fix: stabilize Parses'}
        for recheck in (False, True):
            run = dict(self.red, run_attempt=2 if recheck else 1)
            with self.subTest(recheck=recheck), patch.object(bot.time, 'monotonic', return_value=0):
                result, gh, sleep = self.inspect_test_failure(
                    self.busy, self.done, run, self.green, {'workflow_runs': []}, [], [[pr]], recheck=recheck)
                self.assertIn('PR or branch', result)
                sleep.assert_called_once_with(30)
                gh.assert_not_called()

    def test_unfinished_rerun_stops(self):
        with patch.object(bot.time, 'monotonic', side_effect=[0, 4800]):
            result, gh = self.inspect(self.red, self.green)
        gh.assert_called_once()
        self.assertEqual('rerun did not finish in time', result)

    def test_waits_for_new_attempt_and_skips_success(self):
        result, gh = self.inspect(self.red, self.green, self.red, dict(self.red, run_attempt=2, conclusion='success'))
        gh.assert_called_once_with('run', 'rerun', '42', '--failed', '-R', 'repo')
        self.assertIn('flaky', result)

    def test_green_during_rerun_skips(self):
        result, gh = self.inspect(self.red, self.green, dict(self.red, run_attempt=2),
                                  {'workflow_runs': [dict(run_number=13)]})
        gh.assert_called_once()
        self.assertIn('since passed', result)

    def test_existing_attempt_is_not_rerun(self):
        result, gh = self.inspect(dict(self.red, run_attempt=2), self.green, self.green, {'commits': []})
        gh.assert_not_called()
        self.assertEqual('proceed', result)

    def test_newer_green_skips(self):
        result, gh = self.inspect(self.red, {'workflow_runs': [dict(run_number=13)]})
        gh.assert_not_called()
        self.assertIn('since passed', result)


class PathTests(unittest.TestCase):
    def test_only_regular_source_and_tests(self):
        entry = ':100644 100644 abc def M\t'
        source = 'src/Nethermind/Nethermind.Core.Test/ParserTests.cs'
        self.assertEqual(['Nethermind.Core.Test'], projects(entry + source))
        for path in ['.github/workflows/build.yml', 'src/Nethermind/Nethermind.Core/Directory.Build.props',
                     'src/Nethermind/Nethermind.Analyzers/Foo.cs', 'scripts/ci/test.cs']:
            with self.subTest(path=path), self.assertRaises(ValueError):
                projects(entry + source + '\n' + entry + path)
        with self.assertRaises(ValueError):
            projects(':000000 120000 abc def A\t' + source)


if __name__ == '__main__':
    unittest.main()
