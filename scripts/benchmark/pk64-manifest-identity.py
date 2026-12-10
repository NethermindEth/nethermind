#!/usr/bin/env python3
"""Validate and hash hosted PK64 workload manifests without loading them into memory."""
import argparse
import hashlib
import json
from pathlib import Path
import re


def inspect(root):
    manifests = list(root.rglob('manifest.jsonl'))
    if len(manifests) != 1:
        raise ValueError('Exactly one workload manifest is required')
    manifest = manifests[0]
    proof = json.loads(manifest.with_name('proof.json').read_text())
    expected = proof['blocks']
    if type(expected) is not int or not 1 <= expected <= 32768:
        raise ValueError('Unexpected block count')
    digest = hashlib.sha256()
    count = total = size = 0
    first = last = None
    shape = None

    def hex_value(value, digits, prefix=''):
        return isinstance(value, str) and re.fullmatch(prefix + '[0-9a-fA-F]{' + str(digits) + '}', value) is not None

    with manifest.open('rb') as stream:
        while line := stream.readline(16 * 1024 * 1024 + 1):
            if len(line) > 16 * 1024 * 1024 or not line.endswith(b'\n'):
                raise ValueError('Oversized or incomplete manifest row')
            row = json.loads(line)
            count += 1
            txs = row['transactions']
            current_shape = (row['Shape'], row['BalEnabled'])
            if count > expected or row['number'] != count or type(txs) is not int or not 0 <= txs <= 65536:
                raise ValueError('Invalid block order or transaction count')
            if shape is not None and current_shape != shape:
                raise ValueError('Workload shape changed within manifest')
            shape = current_shape
            for name in ('hash', 'state', 'receipts'):
                if not hex_value(row[name], 64, '0x'):
                    raise ValueError('Invalid block/root hash')
            if not hex_value(row['blockSha256'], 64) or (row['balSha256'] is not None and not hex_value(row['balSha256'], 64)):
                raise ValueError('Invalid encoded block/BAL digest')
            receipts = row['receiptSha256']
            if len(receipts) != txs or any(not hex_value(value, 64) for value in receipts):
                raise ValueError('Invalid receipt digests/count')
            addresses = set()
            for group in row['membership']:
                address, positions = group['address'], group['positions']
                if not hex_value(address, 40, '0x') or address.lower() in addresses or not positions:
                    raise ValueError('Invalid or duplicate membership address')
                addresses.add(address.lower())
                previous = -1
                for position in positions:
                    if type(position) is not int or not previous < position < txs:
                        raise ValueError('Invalid, unordered or duplicate position')
                    previous = position
            digest.update(line)
            size += len(line)
            total += txs
            first = first or row['hash']
            last = row['hash']
    if count != expected:
        raise ValueError('Incomplete workload manifest')
    return dict(manifestSHA256=digest.hexdigest(), manifestBytes=size, blocks=count, transactions=total,
                firstBlockHash=first, lastBlockHash=last, shape=shape, subjectRevision=proof['candidate'],
                benchmarkSourceSHA256=proof['fixtureSha256'],
                scope='Exact full workload manifest bytes, including block/receipt/membership identities. proof.fixtureSha256 is SOURCE code, NOT workload identity. Per-arm execution validation remains separate.')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('root', type=Path)
    parser.add_argument('output', type=Path)
    args = parser.parse_args()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    try:
        args.output.write_text(json.dumps(inspect(args.root), indent=2) + '\n')
    except Exception as error:
        args.output.with_name('MANIFEST-FAILED.json').write_text(json.dumps(dict(error=str(error))) + '\n')
        raise
