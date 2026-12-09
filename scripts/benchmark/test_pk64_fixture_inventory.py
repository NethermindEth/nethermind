#!/usr/bin/env python3
# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only
import hashlib
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

spec = importlib.util.spec_from_file_location("inventory", Path(__file__).with_name("pk64-fixture-inventory.py"))
assert spec is not None and spec.loader is not None
inventory = importlib.util.module_from_spec(spec)
spec.loader.exec_module(inventory)


class InventoryTests(unittest.TestCase):
    def test_scalar_paths_and_conflicts(self):
        self.assertEqual(inventory.config_paths("  payloads: 'blocks.txt'\n fcus: calls.txt\n")['payloads'], 'blocks.txt')
        with self.assertRaises(ValueError):
            inventory.config_paths("payloads: a\npayloads: b\n")

    def test_bounded_payload_prefix_and_exact_digest(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "blocks.txt"
            line = json.dumps({"method": "engine_newPayloadV3", "params": [{
                "blockNumber": "0xa", "blockHash": "hash", "parentHash": "parent",
                "gasUsed": "0x15", "gasLimit": "0x30", "transactions": ["tx"]}]}) + "\n"
            path.write_text(line * 2)
            result = inventory.scan(path, 1, True)
            self.assertEqual(result['scannedLines'], 1)
            self.assertFalse(result['reachedEOF'])
            self.assertEqual(result['prefixSHA256'], hashlib.sha256(line.encode()).hexdigest())
            self.assertEqual(result['rows'][0]['number'], 10)
            self.assertEqual(result['rows'][0]['transactions'], 1)
            self.assertTrue(inventory.scan(path, 2, True)['reachedEOF'])

    def test_forkchoice_and_malformed_record(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "fcus.txt"
            path.write_text(json.dumps({"method": "engine_forkchoiceUpdatedV3", "params": [{
                "headBlockHash": "head", "safeBlockHash": "safe", "finalizedBlockHash": "final"}]}) + "\n")
            self.assertEqual(inventory.scan(path, 1, False)['rows'][0]['finalizedBlockHash'], 'final')
            path.write_text('{"params": []}\n')
            with self.assertRaises(ValueError):
                inventory.scan(path, 1, True)


if __name__ == '__main__':
    unittest.main()
