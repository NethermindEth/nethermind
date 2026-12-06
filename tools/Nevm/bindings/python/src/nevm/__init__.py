# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

"""The Nethermind EVM: runs Ethereum transactions over an in-memory state or a state served by Python callbacks.

Addresses are 20-byte and hashes 32-byte ``bytes``; balances, values, fees and storage keys and values are ``int``.
libnevm is loaded on first use from this package's directory, or from ``NEVM_LIB_DIR`` when it is set.
"""

from ._engine import (
    DEFAULT_GAS_LIMIT,
    EMPTY_CODE_HASH,
    Account,
    Block,
    BlockHashFn,
    Engine,
    ExecStatus,
    Log,
    NevmError,
    Result,
    State,
    Status,
    Tx,
    abi_version,
    keccak256,
)
from ._native import ABI_VERSION, MAX_CODE_CACHE_SIZE

__all__ = [
    "ABI_VERSION",
    "DEFAULT_GAS_LIMIT",
    "EMPTY_CODE_HASH",
    "MAX_CODE_CACHE_SIZE",
    "Account",
    "Block",
    "BlockHashFn",
    "Engine",
    "ExecStatus",
    "Log",
    "NevmError",
    "Result",
    "State",
    "Status",
    "Tx",
    "abi_version",
    "keccak256",
]
