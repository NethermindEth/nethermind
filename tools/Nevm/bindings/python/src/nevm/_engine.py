# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

from __future__ import annotations

import ctypes
import weakref
from collections.abc import Callable
from dataclasses import dataclass
from enum import IntEnum
from types import TracebackType
from typing import Any, Protocol

from . import _native

ZERO_HASH = bytes(32)
ZERO_ADDRESS = bytes(20)
EMPTY_CODE_HASH = bytes.fromhex("c5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470")
"""Keccak-256 of empty input, the code hash of an account without code."""

DEFAULT_GAS_LIMIT = 16_777_216

# Returned by a callback whose Python code raised; any value the callback contract does not define is an error.
_CALLBACK_ERROR = -1


class Status(IntEnum):
    """Status of a library call (nevm_status). Later library versions may add values."""

    OK = 0
    INVALID_ARGUMENT = 1
    INVALID_HANDLE = 2
    BUSY = 3
    CALLBACK = 4
    INTERNAL = 5
    NATIVE_LIBRARY = 6
    """A native library the precompiles need cannot be loaded; ship the files published next to libnevm with it."""


class ExecStatus(IntEnum):
    """How an executed transaction ended (nevm_exec_status). Later library versions may add values, which
    :attr:`Result.status` returns as plain ints; anything but SUCCESS is a failure."""

    SUCCESS = 0
    REVERT = 1
    HALT = 2
    INVALID = 3


class NevmError(Exception):
    """A library call failed. ``code`` is a :class:`Status`, or a plain int for a status this package does not know;
    ``message`` is what the library reported for the failure.

    When a state or block hash callback raised, the exception it raised is the ``__cause__``.
    """

    def __init__(self, code: int, message: str) -> None:
        super().__init__(code, message)
        self.code = code
        self.message = message

    def __str__(self) -> str:
        name = self.code.name if isinstance(self.code, Status) else str(self.code)
        return f"{self.message} ({name})" if self.message else name


def abi_version() -> int:
    """The ABI version libnevm was built with."""
    return int(_native.lib().nevm_abi_version())


def keccak256(data: bytes) -> bytes:
    """The Keccak-256 of data, as code hashes are computed (hashlib has SHA3-256 only, a different hash)."""
    hash_ = (ctypes.c_uint8 * 32)()
    _check(_native.lib().nevm_keccak256(bytes(data), len(data), hash_))
    return bytes(hash_)


@dataclass(frozen=True, slots=True)
class Account:
    nonce: int = 0
    balance: int = 0
    code_hash: bytes = EMPTY_CODE_HASH
    """Keccak-256 of the code; :data:`EMPTY_CODE_HASH` (as the engine reports it) or all zeros means no code."""


@dataclass(frozen=True, slots=True)
class Block:
    """A block environment. The defaults are those of a new engine."""

    number: int = 1
    timestamp: int = 1
    gas_limit: int = 60_000_000
    slot_number: int = 0
    base_fee: int = 0
    prev_randao: bytes = ZERO_HASH
    blob_base_fee: int = 1
    coinbase: bytes = ZERO_ADDRESS


@dataclass(frozen=True, slots=True)
class Tx:
    """An unsigned transaction; the signature is not checked and the sender is taken as given.

    ``to`` None makes a contract creation with ``data`` as the init code. Setting ``max_fee_per_gas`` makes an
    EIP-1559 transaction whose ``gas_price`` is the max priority fee per gas; otherwise it is a legacy transaction.
    """

    sender: bytes
    to: bytes | None = None
    data: bytes = b""
    value: int = 0
    nonce: int = 0
    gas_limit: int = DEFAULT_GAS_LIMIT
    gas_price: int = 0
    max_fee_per_gas: int | None = None


@dataclass(frozen=True, slots=True)
class Log:
    address: bytes
    topics: tuple[bytes, ...]
    data: bytes


class State(Protocol):
    """A host database the engine reads through callbacks. The engine never writes to it: transactions and the
    engine's setters write to an overlay inside the engine, which later reads see first. Only code is cached across
    calls, by its hash.

    An exception raised here abandons the transaction: the engine call raises :class:`NevmError` with
    :attr:`Status.CALLBACK` and the exception as its ``__cause__``, and changes nothing.
    """

    def get_account(self, address: bytes) -> Account | None:
        """The account at a 20-byte address, or None if it does not exist."""
        ...

    def get_storage(self, address: bytes, key: int) -> int:
        """The value of a storage slot, 0 when unset."""
        ...

    def get_code(self, code_hash: bytes) -> bytes:
        """The code whose Keccak-256 is code_hash (see :func:`keccak256`). The engine asks only for the code of an
        account, so it must be known: empty code is reported as a callback error."""
        ...


BlockHashFn = Callable[[int], "bytes | None"]
"""Returns the 32-byte hash of a block number, or None when it is unknown (BLOCKHASH then reads zero)."""


def _fixed(value: bytes, size: int, name: str) -> bytes:
    if len(value) != size:
        raise ValueError(f"{name} must be {size} bytes, got {len(value)}")
    return bytes(value)


def _word(value: int) -> bytes:
    return value.to_bytes(32, "big")


def _int(word: bytes) -> int:
    return int.from_bytes(word, "big")


def _enum(enum: type[IntEnum], value: int) -> int:
    """The member of enum for value, or value itself when the library returned one this package does not know."""
    try:
        return enum(value)
    except ValueError:
        return value


def _error(status: int) -> NevmError:
    message = _native.lib().nevm_last_error()
    return NevmError(_enum(Status, status), message.decode("utf-8", "replace") if message else "")


def _check(status: int) -> None:
    if status != Status.OK:
        raise _error(status)


class _Host:
    """The callback objects of an engine and the Python state behind them.

    It must not reference its engine: the engine's finalizer keeps it alive until the native engine is destroyed,
    so the function pointers the library holds stay valid.
    """

    def __init__(self, state: State | None, block_hash: BlockHashFn | None) -> None:
        self.error: BaseException | None = None
        # The code of the last get_code reply, alive until the library has copied it.
        self.code: bytes | None = None
        self.callbacks = self._state_callbacks(state) if state is not None else None
        self.block_hash_fn = self._block_hash_callback(block_hash) if block_hash is not None else None

    def take_error(self) -> BaseException | None:
        error, self.error, self.code = self.error, None, None
        return error

    def _fail(self, error: BaseException) -> int:
        if self.error is None:
            self.error = error
        return _CALLBACK_ERROR

    def _state_callbacks(self, state: State) -> _native.NativeStateCallbacks:
        def get_account(_ctx: Any, address: int, out: Any) -> int:
            try:
                account = state.get_account(ctypes.string_at(address, 20))
                if account is None:
                    return 0
                native = out.contents
                native.nonce = account.nonce
                native.balance[:] = _word(account.balance)
                native.code_hash[:] = _fixed(account.code_hash, 32, "code_hash")
                return 1
            except BaseException as error:
                return self._fail(error)

        def get_storage(_ctx: Any, address: int, key: int, value: int) -> int:
            try:
                slot = state.get_storage(ctypes.string_at(address, 20), _int(ctypes.string_at(key, 32)))
                if slot:
                    ctypes.memmove(value, _word(slot), 32)
                return 0
            except BaseException as error:
                return self._fail(error)

        def get_code(_ctx: Any, code_hash: int, code: Any, code_len: Any) -> int:
            try:
                reply = state.get_code(ctypes.string_at(code_hash, 32))
                if reply:
                    self.code = bytes(reply)
                    code[0] = ctypes.cast(ctypes.c_char_p(self.code), ctypes.c_void_p).value
                    code_len[0] = len(self.code)
                return 0
            except BaseException as error:
                return self._fail(error)

        # The structure keeps the function objects alive with it.
        return _native.NativeStateCallbacks(
            None, _native.GetAccountFn(get_account), _native.GetStorageFn(get_storage), _native.GetCodeFn(get_code)
        )

    def _block_hash_callback(self, block_hash: BlockHashFn) -> Any:
        def callback(_ctx: Any, number: int, out: int) -> int:
            try:
                hash_ = block_hash(number)
                if hash_ is None:
                    return 0
                ctypes.memmove(out, _fixed(hash_, 32, "block hash"), 32)
                return 1
            except BaseException as error:
                return self._fail(error)

        return _native.BlockHashFn(callback)


def _destroy(handle: int, host: _Host | None) -> None:
    # host is an argument only to keep the callbacks alive until the engine is gone.
    _native.lib().nevm_destroy(handle)


def _free(handle: int) -> None:
    _native.lib().nevm_free(handle)


class Result:
    """The outcome of a transaction, owning a native result. Release it with :meth:`close` or a ``with`` block;
    otherwise it is freed when garbage collected. Reading a closed result raises :class:`NevmError`."""

    __slots__ = ("__weakref__", "_finalizer", "_handle")

    def __init__(self, handle: int) -> None:
        """Takes ownership of a native result handle; results come from :meth:`Engine.call` and
        :meth:`Engine.transact`."""
        self._handle = handle
        self._finalizer = weakref.finalize(self, _free, handle)

    def _info(self) -> _native.NativeResultInfo:
        info = _native.NativeResultInfo()
        _check(_native.lib().nevm_result_get(self._handle, ctypes.byref(info)))
        return info

    @property
    def status(self) -> int:
        """An :class:`ExecStatus`, or a plain int for a value this package does not know."""
        return _enum(ExecStatus, self._info().status)

    @property
    def success(self) -> bool:
        return bool(self._info().status == ExecStatus.SUCCESS)

    @property
    def output(self) -> bytes:
        """Return data, revert data, or the deployed code of a successful creation."""
        info = self._info()
        return ctypes.string_at(info.output, info.output_len) if info.output_len else b""

    @property
    def error(self) -> str | None:
        """Why the transaction did not succeed; None when it did."""
        error = self._info().error
        return error.decode("utf-8", "replace") if error is not None else None

    @property
    def gas_used(self) -> int:
        """Gas charged to the sender after refunds and the EIP-7623 floor, as a receipt reports it."""
        return int(self._info().gas_used)

    @property
    def gas_refunded(self) -> int:
        return int(self._info().gas_refunded)

    @property
    def created_address(self) -> bytes | None:
        """The address of the contract a successful creation deployed."""
        info = self._info()
        return bytes(info.created_address) if info.has_created_address else None

    @property
    def logs(self) -> tuple[Log, ...]:
        """Logs emitted; empty unless the transaction succeeded."""
        lib = _native.lib()
        logs = []
        for index in range(self._info().log_count):
            log = _native.NativeLog()
            _check(lib.nevm_result_log(self._handle, index, ctypes.byref(log)))
            topics = ctypes.string_at(log.topics, 32 * log.topic_count) if log.topic_count else b""
            logs.append(
                Log(
                    bytes(log.address),
                    tuple(topics[i : i + 32] for i in range(0, len(topics), 32)),
                    ctypes.string_at(log.data, log.data_len) if log.data_len else b"",
                )
            )
        return tuple(logs)

    @property
    def closed(self) -> bool:
        return not self._finalizer.alive

    def close(self) -> None:
        """Frees the native result; a no-op when it is already closed."""
        self._finalizer()

    def __enter__(self) -> Result:
        return self

    def __exit__(
        self, exc_type: type[BaseException] | None, exc: BaseException | None, traceback: TracebackType | None
    ) -> None:
        self.close()

    def __repr__(self) -> str:
        if self.closed:
            return "Result(closed)"
        info = self._info()
        status = _enum(ExecStatus, info.status)
        return f"Result(status={getattr(status, 'name', status)}, gas_used={info.gas_used})"


class Engine:
    """Runs transactions with the Nethermind transaction processor, one call at a time.

    With ``state`` None the engine starts with an empty in-memory state; otherwise it reads ``state`` through
    callbacks and keeps its own writes in an overlay. ``block_hash`` serves BLOCKHASH (every hash reads zero
    without it). ``fork`` None selects the latest fork active on Ethereum mainnet. ``code_cache_size`` is the number
    of analysed contracts kept by code hash, 0 for the default of 1024, at most :data:`MAX_CODE_CACHE_SIZE`.

    :meth:`transact` first applies the stateless rules a node applies to a transaction (chain id, a priority fee
    above the fee cap, the EIP-7825 gas limit cap, intrinsic gas and the like); ``validate_transactions`` False skips
    them. The block rules (nonce, balance, fee caps against the base fee, gas limit) always apply.

    Release the engine with :meth:`close` or a ``with`` block; otherwise it is destroyed when garbage collected.
    The engine keeps ``state`` and ``block_hash`` alive until then. Results it returned stay valid after it is
    closed. Calling a closed engine raises :class:`NevmError`.
    """

    def __init__(
        self,
        *,
        fork: str | None = None,
        chain_id: int = 1,
        code_cache_size: int = 0,
        state: State | None = None,
        block_hash: BlockHashFn | None = None,
        validate_transactions: bool = True,
    ) -> None:
        lib = _native.lib()
        host = _Host(state, block_hash) if state is not None or block_hash is not None else None
        options = _native.NativeOptions(fork.encode() if fork is not None else None, chain_id, code_cache_size)
        if host is not None and host.block_hash_fn is not None:
            options.block_hash = host.block_hash_fn
        if not validate_transactions:
            options.flags = _native.OPTION_SKIP_TX_VALIDATION
        callbacks = host.callbacks if host is not None else None
        handle = ctypes.c_void_p()
        _check(
            lib.nevm_create(
                ctypes.byref(options), ctypes.byref(callbacks) if callbacks is not None else None, ctypes.byref(handle)
            )
        )
        assert handle.value is not None
        self._handle: int = handle.value
        self._host = host
        self._finalizer = weakref.finalize(self, _destroy, handle.value, host)

    def _check(self, status: int) -> None:
        error = self._host.take_error() if self._host is not None else None
        if status == Status.OK:
            return
        if error is not None and not isinstance(error, Exception):
            raise error  # KeyboardInterrupt, SystemExit and the like propagate as they are
        raise _error(status) from error

    def set_block(self, block: Block) -> None:
        """Sets the block environment of the following transactions."""
        native = _native.NativeBlock(
            block.number,
            block.timestamp,
            block.gas_limit,
            block.slot_number,
            _native.Word.from_buffer_copy(_word(block.base_fee)),
            _native.Word.from_buffer_copy(_fixed(block.prev_randao, 32, "prev_randao")),
            _native.Word.from_buffer_copy(_word(block.blob_base_fee)),
            _native.Address.from_buffer_copy(_fixed(block.coinbase, 20, "coinbase")),
        )
        self._check(_native.lib().nevm_set_block(self._handle, ctypes.byref(native)))

    def set_account(self, address: bytes, balance: int, nonce: int = 0) -> None:
        """Sets the balance and nonce of an account, creating it if it does not exist."""
        self._check(_native.lib().nevm_set_account(self._handle, _fixed(address, 20, "address"), _word(balance), nonce))

    def set_code(self, address: bytes, code: bytes) -> None:
        """Sets the code of an account, creating it if it does not exist."""
        self._check(_native.lib().nevm_set_code(self._handle, _fixed(address, 20, "address"), bytes(code), len(code)))

    def set_storage(self, address: bytes, key: int, value: int) -> None:
        """Sets a storage slot, creating the account if it does not exist; 0 clears the slot."""
        self._check(
            _native.lib().nevm_set_storage(self._handle, _fixed(address, 20, "address"), _word(key), _word(value))
        )

    def get_account(self, address: bytes) -> Account | None:
        """The account as the engine sees it (the overlay, then the state), or None if it does not exist."""
        native = _native.NativeAccount()
        exists = ctypes.c_int32()
        self._check(
            _native.lib().nevm_get_account(
                self._handle, _fixed(address, 20, "address"), ctypes.byref(native), ctypes.byref(exists)
            )
        )
        if not exists.value:
            return None
        return Account(int(native.nonce), _int(bytes(native.balance)), bytes(native.code_hash))

    def get_storage(self, address: bytes, key: int) -> int:
        """The value of a storage slot as the engine sees it, 0 when unset."""
        value = (ctypes.c_uint8 * 32)()
        self._check(_native.lib().nevm_get_storage(self._handle, _fixed(address, 20, "address"), _word(key), value))
        return _int(bytes(value))

    def call(self, tx: Tx) -> Result:
        """Runs a transaction and discards its state changes, as eth_call does: the nonce is not checked, and a
        transaction whose fees are all zero pays no gas. A rejected transaction is a result too."""
        return self._execute(_native.lib().nevm_call, tx)

    def transact(self, tx: Tx) -> Result:
        """Runs a transaction validated as in a block (nonce, balance, fee caps, gas limit) and writes its state
        changes, fees included."""
        return self._execute(_native.lib().nevm_transact, tx)

    def _execute(self, function: Any, tx: Tx) -> Result:
        flags = 0
        if tx.to is None:
            flags |= _native.TX_CREATE
        if tx.max_fee_per_gas is not None:
            flags |= _native.TX_EIP1559
        data = bytes(tx.data)
        native = _native.NativeTx(
            data,
            len(data),
            tx.nonce,
            tx.gas_limit,
            _native.Address.from_buffer_copy(_fixed(tx.sender, 20, "sender")),
            _native.Address.from_buffer_copy(_fixed(tx.to, 20, "to") if tx.to is not None else ZERO_ADDRESS),
            _native.Word.from_buffer_copy(_word(tx.value)),
            _native.Word.from_buffer_copy(_word(tx.gas_price)),
            _native.Word.from_buffer_copy(_word(tx.max_fee_per_gas or 0)),
            flags,
        )
        handle = ctypes.c_void_p()
        self._check(function(self._handle, ctypes.byref(native), ctypes.byref(handle)))
        assert handle.value is not None
        return Result(handle.value)

    @property
    def closed(self) -> bool:
        return not self._finalizer.alive

    def close(self) -> None:
        """Destroys the native engine; a no-op when it is already closed. Raises :class:`NevmError` with
        :attr:`Status.BUSY`, destroying nothing, while a call is running on it."""
        if not self._finalizer.alive:
            return
        self._check(_native.lib().nevm_destroy(self._handle))
        self._finalizer.detach()

    def __enter__(self) -> Engine:
        return self

    def __exit__(
        self, exc_type: type[BaseException] | None, exc: BaseException | None, traceback: TracebackType | None
    ) -> None:
        self.close()
