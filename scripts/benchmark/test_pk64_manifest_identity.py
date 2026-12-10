import copy
import hashlib
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

spec = importlib.util.spec_from_file_location('manifest_identity', Path(__file__).with_name('pk64-manifest-identity.py'))
assert spec is not None and spec.loader is not None
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)


class ManifestIdentityTests(unittest.TestCase):
    def test_full_manifest_identity_and_invalid_inputs(self):
        row = dict(Shape='Mixed', BalEnabled=False, number=1, transactions=1,
                   hash='0x' + 'a' * 64, state='0x' + 'b' * 64, receipts='0x' + 'c' * 64,
                   blockSha256='d' * 64, balSha256=None, receiptSha256=['e' * 64],
                   membership=[dict(address='0x' + '1' * 40, positions=[0])])
        cases = [('valid', None), ('incomplete', None), ('order', lambda x: x.update(number=2)),
                 ('receipt-count', lambda x: x.update(receiptSha256=[])),
                 ('duplicate-position', lambda x: x['membership'][0].update(positions=[0, 0])),
                 ('position-bound', lambda x: x['membership'][0].update(positions=[1])),
                 ('duplicate-address', lambda x: x['membership'].append(copy.deepcopy(x['membership'][0]))),
                 ('bad-hash', lambda x: x.update(hash='bad')), ('truncated-row', None), ('missing-manifest', None)]
        for name, mutate in cases:
            with self.subTest(name=name), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                (root / 'proof.json').write_text(json.dumps(dict(blocks=2 if name == 'incomplete' else 1,
                                                                candidate='revision', fixtureSha256='source-code-sha')))
                value = copy.deepcopy(row)
                if mutate:
                    mutate(value)
                raw = (json.dumps(value) + ('' if name == 'truncated-row' else '\n')).encode()
                if name != 'missing-manifest':
                    (root / 'manifest.jsonl').write_bytes(raw)
                if name == 'valid':
                    result = module.inspect(root)
                    self.assertEqual(result['manifestSHA256'], hashlib.sha256(raw).hexdigest())
                    self.assertEqual(result['benchmarkSourceSHA256'], 'source-code-sha')
                    self.assertEqual(result['transactions'], 1)
                else:
                    with self.assertRaises(ValueError):
                        module.inspect(root)


if __name__ == '__main__':
    unittest.main()
