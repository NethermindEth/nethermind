#!/usr/bin/env python3
# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only
import importlib.util
import io
import json
from pathlib import Path
import tempfile
import unittest
from unittest import mock

spec = importlib.util.spec_from_file_location("finality", Path(__file__).with_name("pk64-finality-config.py"))
assert spec is not None and spec.loader is not None
finality = importlib.util.module_from_spec(spec)
spec.loader.exec_module(finality)


class FinalityTests(unittest.TestCase):
    def fixture(self, root, count=10):
        blocks, choices = root / "blocks", root / "choices"
        payloads, fcus = [], []
        for number in range(1, count + 1):
            payloads.append(json.dumps({"params": [{"blockNumber": hex(number), "blockHash": str(number),
                "parentHash": str(number - 1), "gasUsed": hex(number), "transactions": []}]}) + "\n")
            fcus.append(json.dumps({"params": [{"headBlockHash": str(number), "safeBlockHash": "0", "finalizedBlockHash": "0"}]}) + "\n")
        blocks.write_text(''.join(payloads))
        choices.write_text(''.join(fcus))
        return blocks, choices

    def test_cadence_lag_and_source_immutability(self):
        for step, lag, expected in [(2, 2, ['2', '2', '2', '4', '4', '6']),
                                    (2, 0, ['2', '4', '4', '6', '6', '8'])]:
            with self.subTest(step=step, lag=lag), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                blocks, choices = self.fixture(root)
                before = blocks.read_bytes(), choices.read_bytes()
                out = root / "model"
                proof = finality.rewrite(blocks, choices, out, 0, 2, 6, step, lag)
                values = [json.loads(line)['params'][0]['finalizedBlockHash'] for line in out.read_text().splitlines()]
                self.assertEqual(values[:2], ['0', '0'])
                self.assertEqual(values[2:], expected)
                self.assertEqual((blocks.read_bytes(), choices.read_bytes()), before)
                self.assertEqual(proof['anchorNumber'], 2)
                self.assertFalse(proof['forcedFinalHead'])

    def test_apply_is_opt_in_and_changes_only_temporary_config(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            blocks, choices = self.fixture(root)
            config = root / 'temporary.yaml'
            original = {'paths': {'work': str(root / 'work')}, 'scenarios': {'test': {'payloads': str(blocks), 'fcus': str(choices), 'warmup': 2, 'amount': 6, 'snapshot_source': str(root / 'snapshot')}}}
            (root / 'snapshot').mkdir()
            (root / 'snapshot' / 'data').write_bytes(b'unchanged source')
            config.write_text('original temporary YAML')
            with mock.patch('sys.stdout', new=io.StringIO()):
                self.assertFalse(finality.apply(config, root / 'unused-yq', '', root / 'untouched'))
            self.assertEqual(config.read_text(), 'original temporary YAML')
            with mock.patch.object(finality.subprocess, 'check_output', return_value=json.dumps(original)), \
                    mock.patch.object(finality.shutil, 'disk_usage', return_value=mock.Mock(free=2 ** 60)), \
                    mock.patch('sys.stdout', new=io.StringIO()), mock.patch.dict(finality.os.environ, {}, clear=True):
                self.assertTrue(finality.apply(config, root / 'yq', 'EXPB_PK64_FINALITY_STEP=2,EXPB_PK64_SNAPSHOT_BACKEND=copy,EXPB_PK64_ENABLE_OTS=1,EXPB_PK64_DISABLE_EXPORTS=1', root / 'model'))
            rewritten = json.loads(config.read_text())
            self.assertEqual(rewritten['scenarios']['test']['fcus'], str(root / 'model/fcus.jsonl'))
            proof = json.loads((root / 'model/proof.json').read_text())
            self.assertEqual(proof['amount'], 6)
            self.assertEqual(proof['measuredGasUsed'], sum(range(3, 9)))
            self.assertTrue(proof['externalExportsDisabled'])
            self.assertIsNone(rewritten['export'])
            self.assertEqual(proof['lag'], 2)
            self.assertEqual(proof['snapshotBackend'], 'copy')
            self.assertEqual(rewritten['scenarios']['test']['snapshot_backend'], 'copy')
            self.assertTrue(proof['otsModuleRequested'])
            self.assertFalse(any(flag.startswith('--JsonRpc.EnabledModules=') for flag in rewritten['scenarios']['test']['extra_flags']))
            self.assertEqual((root / 'snapshot' / 'data').read_bytes(), b'unchanged source')
            with mock.patch.object(finality.subprocess, 'check_output', return_value=json.dumps(original)), \
                    mock.patch.object(finality.shutil, 'disk_usage', return_value=mock.Mock(free=1)):
                with self.assertRaisesRegex(ValueError, 'Insufficient copy snapshot space'):
                    finality.apply(config, root / 'yq', 'EXPB_PK64_FINALITY_STEP=2,EXPB_PK64_SNAPSHOT_BACKEND=copy', root / 'refused')

    def test_overlay_override_requires_nonvolatile_policy_and_space(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            blocks, choices = self.fixture(root)
            original = {"paths": {"work": str(root)}, "scenarios": {"test": {
                "payloads": str(blocks), "fcus": str(choices), "warmup": 2, "amount": 6,
                "snapshot_source": str(root)}}}
            config = root / "temporary.yaml"
            config.write_text("owned temporary config")
            with mock.patch.object(finality.subprocess, "check_output", return_value=json.dumps(original)), \
                    mock.patch.object(finality.shutil, "disk_usage", return_value=mock.Mock(free=2 ** 60)), \
                    mock.patch("sys.stdout", new=io.StringIO()):
                with self.assertRaisesRegex(ValueError, "requires EXPB_OVERLAY_VOLATILE=0"):
                    finality.apply(config, root / "yq", "EXPB_PK64_FINALITY_STEP=2,EXPB_PK64_SNAPSHOT_BACKEND=overlay", root / "refused")
                self.assertTrue(finality.apply(config, root / "yq", "EXPB_PK64_FINALITY_STEP=2,EXPB_PK64_SNAPSHOT_BACKEND=overlay,EXPB_OVERLAY_VOLATILE=0", root / "model"))
            proof = json.loads((root / "model/proof.json").read_text())
            self.assertEqual(proof["snapshotBackend"], "overlay")
            self.assertFalse(proof["overlayVolatileRequested"])

    def test_refuses_source_overwrite_and_short_input(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            blocks, choices = self.fixture(root, 3)
            with self.assertRaises(ValueError):
                finality.rewrite(blocks, choices, choices, 0, 1, 2, 2, 1)
            with self.assertRaises(ValueError):
                finality.rewrite(blocks, choices, root / 'short', 0, 1, 4, 2, 1)

    def test_rejects_broken_hash_chain_and_bad_tuning(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            blocks, choices = self.fixture(root, 3)
            data = blocks.read_text().replace('"parentHash": "1"', '"parentHash": "bad"')
            blocks.write_text(data)
            with self.assertRaises(ValueError):
                finality.rewrite(blocks, choices, root / 'broken', 0, 1, 2, 2, 1)
        with self.assertRaises(ValueError):
            finality.tuning('EXPB_PK64_FINALITY_STEP=128,EXPB_PK64_FINALITY_STEP=32')


if __name__ == '__main__':
    unittest.main()
