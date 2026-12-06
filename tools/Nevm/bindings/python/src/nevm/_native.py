# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

"""ctypes declarations of nevm.h and the loading of libnevm."""

from __future__ import annotations

import ctypes
import os
import sys
from ctypes import (
    CFUNCTYPE,
    POINTER,
    Structure,
    c_char_p,
    c_int32,
    c_size_t,
    c_uint8,
    c_uint32,
    c_uint64,
    c_void_p,
)
from pathlib import Path
from typing import Any

ABI_VERSION = 2
MAX_CODE_CACHE_SIZE = 134_217_728

Address = c_uint8 * 20
Word = c_uint8 * 32


class NativeAccount(Structure):
    _fields_ = (("nonce", c_uint64), ("balance", Word), ("code_hash", Word))


GetAccountFn = CFUNCTYPE(c_int32, c_void_p, c_void_p, POINTER(NativeAccount))
GetStorageFn = CFUNCTYPE(c_int32, c_void_p, c_void_p, c_void_p, c_void_p)
GetCodeFn = CFUNCTYPE(c_int32, c_void_p, c_void_p, POINTER(c_void_p), POINTER(c_size_t))
BlockHashFn = CFUNCTYPE(c_int32, c_void_p, c_uint64, c_void_p)


class NativeStateCallbacks(Structure):
    _fields_ = (
        ("ctx", c_void_p),
        ("get_account", GetAccountFn),
        ("get_storage", GetStorageFn),
        ("get_code", GetCodeFn),
    )


class NativeOptions(Structure):
    _fields_ = (
        ("fork", c_char_p),
        ("chain_id", c_uint64),
        ("code_cache_size", c_uint64),
        ("block_hash", BlockHashFn),
        ("block_hash_ctx", c_void_p),
        ("flags", c_uint64),
        ("reserved", c_uint64 * 4),
    )


OPTION_SKIP_TX_VALIDATION = 0x1


class NativeBlock(Structure):
    _fields_ = (
        ("number", c_uint64),
        ("timestamp", c_uint64),
        ("gas_limit", c_uint64),
        ("slot_number", c_uint64),
        ("base_fee", Word),
        ("prev_randao", Word),
        ("blob_base_fee", Word),
        ("coinbase", Address),
    )


TX_CREATE = 0x1
TX_EIP1559 = 0x2


class NativeTx(Structure):
    _fields_ = (
        ("data", c_char_p),
        ("data_len", c_size_t),
        ("nonce", c_uint64),
        ("gas_limit", c_uint64),
        ("sender", Address),
        ("to", Address),
        ("value", Word),
        ("gas_price", Word),
        ("max_fee_per_gas", Word),
        ("flags", c_uint32),
    )


class NativeResultInfo(Structure):
    _fields_ = (
        ("output", c_void_p),
        ("output_len", c_size_t),
        ("error", c_char_p),
        ("gas_used", c_uint64),
        ("gas_refunded", c_uint64),
        ("log_count", c_size_t),
        ("status", c_int32),
        ("has_created_address", c_int32),
        ("created_address", Address),
    )


class NativeLog(Structure):
    _fields_ = (
        ("topics", c_void_p),
        ("topic_count", c_size_t),
        ("data", c_void_p),
        ("data_len", c_size_t),
        ("address", Address),
    )


# Buffers the library reads are passed as bytes (c_char_p, no copy); buffers it writes as ctypes arrays (c_void_p).
_PROTOTYPES: dict[str, tuple[Any, tuple[Any, ...]]] = {
    "nevm_abi_version": (c_uint32, ()),
    "nevm_last_error": (c_char_p, ()),
    "nevm_create": (c_int32, (POINTER(NativeOptions), POINTER(NativeStateCallbacks), POINTER(c_void_p))),
    "nevm_destroy": (c_int32, (c_void_p,)),
    "nevm_set_block": (c_int32, (c_void_p, POINTER(NativeBlock))),
    "nevm_set_account": (c_int32, (c_void_p, c_char_p, c_char_p, c_uint64)),
    "nevm_set_code": (c_int32, (c_void_p, c_char_p, c_char_p, c_size_t)),
    "nevm_set_storage": (c_int32, (c_void_p, c_char_p, c_char_p, c_char_p)),
    "nevm_get_account": (c_int32, (c_void_p, c_char_p, POINTER(NativeAccount), POINTER(c_int32))),
    "nevm_get_storage": (c_int32, (c_void_p, c_char_p, c_char_p, c_void_p)),
    "nevm_call": (c_int32, (c_void_p, POINTER(NativeTx), POINTER(c_void_p))),
    "nevm_transact": (c_int32, (c_void_p, POINTER(NativeTx), POINTER(c_void_p))),
    "nevm_result_get": (c_int32, (c_void_p, POINTER(NativeResultInfo))),
    "nevm_result_log": (c_int32, (c_void_p, c_size_t, POINTER(NativeLog))),
    "nevm_free": (c_int32, (c_void_p,)),
    "nevm_keccak256": (c_int32, (c_char_p, c_size_t, c_void_p)),
}

_LIBRARY_NAMES = {"win32": "libnevm.dll", "darwin": "libnevm.dylib"}

_lib: ctypes.CDLL | None = None


def library_path() -> Path:
    """libnevm in NEVM_LIB_DIR when it is set, otherwise in this package's directory (the wheel layout).

    The native libraries of the precompiles and kzg_trusted_setup.txt must sit next to it; libnevm loads them from
    its own directory.
    """
    directory = os.environ.get("NEVM_LIB_DIR") or os.path.dirname(os.path.abspath(__file__))
    return Path(directory) / _LIBRARY_NAMES.get(sys.platform, "libnevm.so")


def lib() -> ctypes.CDLL:
    """Loads libnevm on first use and checks its ABI version."""
    global _lib
    if _lib is None:
        path = library_path()
        try:
            loaded = ctypes.CDLL(str(path))
        except OSError as error:
            raise OSError(
                f"cannot load {path}: {error}. Install a platform wheel of nevm, or set NEVM_LIB_DIR to the "
                "directory holding libnevm and the native libraries published next to it."
            ) from error
        for name, (restype, argtypes) in _PROTOTYPES.items():
            function = getattr(loaded, name)
            function.restype = restype
            function.argtypes = argtypes
        version = loaded.nevm_abi_version()
        if version != ABI_VERSION:
            raise OSError(f"{path} has ABI version {version}; this package needs {ABI_VERSION}.")
        _lib = loaded
    return _lib
