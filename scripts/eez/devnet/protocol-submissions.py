import re
import sys


TX_HASH = r"0x[0-9a-fA-F]{64}"
REFUSAL = re.compile(
    r"ERROR: submission refused \((reconciliation|quote_busy|stale_context|l[12]_tip_underfunded)\) "
    rf"chain=([0-9]+) nonce=([0-9]+) hash=({TX_HASH}): ERROR: eth_sendRawTransaction failed"
)
SUBMITTED = re.compile(rf"submitted tx: ({TX_HASH})")
REQUOTE = "Retrying with a fresh composer quote in 2s (same intent and nonce; original deadline)"


def submissions(lines):
    pending = []
    awaiting_requote = False
    for line in lines:
        line = line.rstrip("\n")
        if line.startswith("ERROR:"):
            match = REFUSAL.fullmatch(line)
            if not match or awaiting_requote:
                raise ValueError("unexpected submission error")
            reason, chain, nonce, tx_hash = match.groups()
            if pending and (chain, nonce) != pending[0][:2]:
                raise ValueError("repricing changed chain or nonce")
            if reason.endswith("_tip_underfunded"):
                pending.append((chain, nonce, tx_hash))
                awaiting_requote = True
            else:
                yield chain, nonce, tx_hash
        elif line == REQUOTE and awaiting_requote:
            awaiting_requote = False
        elif pending:
            match = SUBMITTED.fullmatch(line)
            if match:
                replacement = match[1]
                if awaiting_requote or any(replacement == rejected for _, _, rejected in pending):
                    raise ValueError("missing replacement after a fee refusal")
                for chain, nonce, rejected in pending:
                    yield chain, nonce, replacement, rejected
                pending.clear()
            elif line.startswith("======"):
                raise ValueError("fee refusal crossed a scenario phase")
    if pending:
        raise ValueError("fee refusal has no replacement")


if __name__ == "__main__":
    with open(sys.argv[1]) as log:
        for submission in submissions(log):
            print(*submission)
