# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

"""Checks an installed nevm: imports it, loads libnevm and runs a transfer."""

import nevm

SENDER = bytes.fromhex("00000000000000000000000000000000000a11ce")
RECIPIENT = bytes.fromhex("0000000000000000000000000000000000000b0b")
ETHER = 10**18

with nevm.Engine(fork="Osaka") as engine:
    engine.set_account(SENDER, 10 * ETHER)
    with engine.transact(nevm.Tx(SENDER, RECIPIENT, value=ETHER, gas_limit=21_000)) as result:
        assert result.success and result.gas_used == 21_000, result
    assert engine.get_account(RECIPIENT) == nevm.Account(balance=ETHER)
print(f"nevm {nevm.abi_version()} from {nevm.__file__}: transfer gas 21000 ok")
