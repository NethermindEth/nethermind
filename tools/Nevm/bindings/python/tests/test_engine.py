# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

from __future__ import annotations

import ctypes
import gc
import os
import shutil
import subprocess
import sys
import weakref
from collections.abc import Iterator
from pathlib import Path

import pytest

import nevm
from nevm import _native

TRANSFER_GAS = 21_000
COMPUTE_LOOP_GAS = 13_021_003
BN254_ADD_GAS = 22_280
CALL_GAS_LIMIT = 16_000_000
ETHER = 10**18


def address(value: int) -> bytes:
    return value.to_bytes(20, "big")


SENDER = address(0x0A11CE)
RECIPIENT = address(0x0B0B)
LOOP = address(0xC0DE)
LOGGER = address(0x1065)
SLOADER = address(0x5106)
HASHER = address(0xB10C)
BN254_ADD = address(0x06)

# 500k iterations of JUMPDEST PUSH1 1 SWAP1 SUB DUP1 PUSH1 4 JUMPI (26 gas each), as Nevm.Spike runs it.
LOOP_CODE = bytes.fromhex("6207a1205b600190038060045700")
# mstore(0, 42); log1(0, 32, 0xff); return(0, 32)
LOGGER_CODE = bytes.fromhex("602a60005260ff60206000a160206000f3")
# mstore(0, sload(0)); return(0, 32)
SLOADER_CODE = bytes.fromhex("60005460005260206000f3")
# mstore(0, blockhash(0)); return(0, 32)
HASHER_CODE = bytes.fromhex("60004060005260206000f3")
# Returns LOGGER_CODE: codecopy(0, 12, 17); return(0, 17), followed by the code.
DEPLOYER_CODE = bytes.fromhex("6011600c60003960116000f3") + LOGGER_CODE

BLOCK = nevm.Block(number=1, timestamp=12, gas_limit=60_000_000)


def call_tx(to: bytes, data: bytes = b"") -> nevm.Tx:
    return nevm.Tx(SENDER, to, data, gas_limit=CALL_GAS_LIMIT)


def transfer_tx(nonce: int = 0) -> nevm.Tx:
    return nevm.Tx(SENDER, RECIPIENT, value=ETHER, nonce=nonce, gas_limit=TRANSFER_GAS)


class HostState:
    """A host database: the sender, three contracts, and slot 0 of every account."""

    def __init__(self) -> None:
        self.accounts = {SENDER: nevm.Account(balance=10 * ETHER)}
        self.code: dict[bytes, bytes] = {}
        for contract, code in ((LOOP, LOOP_CODE), (SLOADER, SLOADER_CODE), (HASHER, HASHER_CODE)):
            hash_ = nevm.keccak256(code)
            self.accounts[contract] = nevm.Account(code_hash=hash_)
            self.code[hash_] = code
        self.slot0 = 7
        self.reads: list[str] = []

    def get_account(self, address: bytes) -> nevm.Account | None:
        self.reads.append("account")
        return self.accounts.get(address)

    def get_storage(self, address: bytes, key: int) -> int:
        self.reads.append("storage")
        return self.slot0 if key == 0 else 0

    def get_code(self, code_hash: bytes) -> bytes:
        self.reads.append("code")
        return self.code[code_hash]


def block_hash(number: int) -> bytes | None:
    return b"\x11" * 32 if number == 0 else None


def memory_engine() -> nevm.Engine:
    engine = nevm.Engine(fork="Osaka")
    engine.set_block(BLOCK)
    engine.set_account(SENDER, 10 * ETHER)
    engine.set_code(LOOP, LOOP_CODE)
    engine.set_code(LOGGER, LOGGER_CODE)
    engine.set_code(SLOADER, SLOADER_CODE)
    engine.set_storage(SLOADER, 0, 7)
    return engine


def callback_engine(state: HostState | None = None) -> nevm.Engine:
    engine = nevm.Engine(fork="Osaka", state=state or HostState(), block_hash=block_hash)
    engine.set_block(BLOCK)
    return engine


@pytest.fixture(params=["memory", "callbacks"])
def engine(request: pytest.FixtureRequest) -> Iterator[nevm.Engine]:
    with memory_engine() if request.param == "memory" else callback_engine() as engine:
        yield engine


def test_abi_version() -> None:
    assert nevm.abi_version() == nevm.ABI_VERSION


def test_options_layout_matches_the_header() -> None:
    assert ctypes.sizeof(_native.NativeOptions) == 80
    assert _native.NativeOptions.flags.offset == 40


def test_keccak256() -> None:
    assert nevm.keccak256(b"") == nevm.EMPTY_CODE_HASH
    assert nevm.keccak256(b"abc").hex() == "4e03657aea45a94fc7d47ba826c8d667c0d1e6e33a64a036ec44f58fa12d6c45"
    with nevm.Engine() as engine:
        engine.set_code(LOOP, LOOP_CODE)
        account = engine.get_account(LOOP)
        assert account is not None and account.code_hash == nevm.keccak256(LOOP_CODE)


def test_transfer(engine: nevm.Engine) -> None:
    with engine.transact(transfer_tx()) as result:
        assert result.status == nevm.ExecStatus.SUCCESS
        assert result.gas_used == TRANSFER_GAS
        assert result.error is None
        assert result.output == b""
        assert result.logs == ()
    recipient = engine.get_account(RECIPIENT)
    sender = engine.get_account(SENDER)
    assert recipient is not None and recipient.balance == ETHER
    assert sender is not None and sender.nonce == 1 and sender.balance == 9 * ETHER


def test_compute_loop(engine: nevm.Engine) -> None:
    with engine.call(call_tx(LOOP)) as result:
        assert result.success
        assert result.gas_used == COMPUTE_LOOP_GAS


def test_bn254_add(engine: nevm.Engine) -> None:
    with engine.call(call_tx(BN254_ADD, bytes(128))) as result:
        assert result.success
        assert result.gas_used == BN254_ADD_GAS
        assert result.output == bytes(64)


def test_sload(engine: nevm.Engine) -> None:
    assert engine.get_storage(SLOADER, 0) == 7
    with engine.call(call_tx(SLOADER)) as result:
        assert result.output == (7).to_bytes(32, "big")


def test_call_discards_state(engine: nevm.Engine) -> None:
    engine.call(transfer_tx()).close()
    assert engine.get_account(RECIPIENT) is None


def test_logs_and_output() -> None:
    with memory_engine() as engine, engine.call(call_tx(LOGGER)) as result:
        assert result.output == (42).to_bytes(32, "big")
        assert result.logs == (nevm.Log(LOGGER, ((0xFF).to_bytes(32, "big"),), (42).to_bytes(32, "big")),)


def test_create() -> None:
    with memory_engine() as engine:
        with engine.transact(nevm.Tx(SENDER, None, DEPLOYER_CODE, gas_limit=CALL_GAS_LIMIT)) as result:
            assert result.success, result.error
            assert result.output == LOGGER_CODE
            created = result.created_address
        assert created is not None
        with engine.call(call_tx(created)) as logged:
            assert logged.output == (42).to_bytes(32, "big")


def test_revert_halt_and_invalid() -> None:
    with memory_engine() as engine:
        engine.set_code(LOGGER, bytes.fromhex("60006000fd"))  # revert(0, 0)
        with engine.call(call_tx(LOGGER)) as reverted:
            assert reverted.status == nevm.ExecStatus.REVERT
        engine.set_code(LOGGER, b"\xfe")
        with engine.call(call_tx(LOGGER)) as halted:
            assert halted.status == nevm.ExecStatus.HALT
            assert halted.gas_used == CALL_GAS_LIMIT
            assert halted.error
        with engine.transact(transfer_tx(nonce=5)) as invalid:
            assert invalid.status == nevm.ExecStatus.INVALID
            assert invalid.gas_used == 0
            assert invalid.error


def test_eip1559_fees() -> None:
    with memory_engine() as engine:
        engine.set_block(nevm.Block(base_fee=7, timestamp=12))
        tx = nevm.Tx(SENDER, RECIPIENT, value=1, gas_limit=TRANSFER_GAS, gas_price=2, max_fee_per_gas=10)
        with engine.transact(tx) as result:
            assert result.gas_used == TRANSFER_GAS
        sender = engine.get_account(SENDER)
        assert sender is not None and sender.balance == 10 * ETHER - 1 - TRANSFER_GAS * 9


# A priority fee above the fee cap breaks a stateless rule, not a block rule.
TIP_ABOVE_CAP = nevm.Tx(SENDER, RECIPIENT, value=1, gas_limit=TRANSFER_GAS, gas_price=3, max_fee_per_gas=2)


def test_transact_validates_by_default() -> None:
    with memory_engine() as engine, engine.transact(TIP_ABOVE_CAP) as result:
        assert result.status == nevm.ExecStatus.INVALID
        assert result.error
        assert result.gas_used == 0
    with memory_engine() as engine:
        engine.transact(TIP_ABOVE_CAP).close()
        assert engine.get_account(RECIPIENT) is None


def test_transact_without_validation() -> None:
    with nevm.Engine(fork="Osaka", validate_transactions=False) as engine:
        engine.set_account(SENDER, 10 * ETHER)
        with engine.transact(TIP_ABOVE_CAP) as result:
            assert result.success, result.error
            assert result.gas_used == TRANSFER_GAS
        assert engine.get_account(RECIPIENT) == nevm.Account(balance=1)


def test_callbacks_never_write_to_the_host() -> None:
    state = HostState()
    with callback_engine(state) as engine:
        engine.transact(transfer_tx()).close()
        engine.call(call_tx(SLOADER)).close()
    assert state.accounts[SENDER] == nevm.Account(balance=10 * ETHER)
    assert RECIPIENT not in state.accounts
    assert {"account", "storage"} <= set(state.reads)


def test_block_hash_callback() -> None:
    with callback_engine() as engine, engine.call(call_tx(HASHER)) as result:
        assert result.output == b"\x11" * 32


# Error paths


def test_unknown_fork() -> None:
    with pytest.raises(nevm.NevmError) as raised:
        nevm.Engine(fork="Nonsense")
    assert raised.value.code == nevm.Status.INVALID_ARGUMENT
    assert raised.value.message
    assert "INVALID_ARGUMENT" in str(raised.value)


def test_code_cache_size_above_the_maximum() -> None:
    with pytest.raises(nevm.NevmError) as raised:
        nevm.Engine(code_cache_size=nevm.MAX_CODE_CACHE_SIZE + 1)
    assert raised.value.code == nevm.Status.INVALID_ARGUMENT


def test_missing_native_library(tmp_path: Path) -> None:
    # libnevm loads the precompile libraries from its own directory, resolving symbolic links: put it there alone.
    library = _native.library_path()
    try:
        os.link(library, tmp_path / library.name)
    except OSError:
        shutil.copy(library, tmp_path)
    script = (
        "import nevm\n"
        "try:\n"
        "    nevm.Engine(fork='Osaka')\n"
        "except nevm.NevmError as error:\n"
        "    print(repr(error.code), error.message)\n"
    )
    run = subprocess.run(
        [sys.executable, "-c", script],
        env={**os.environ, "NEVM_LIB_DIR": str(tmp_path), "PYTHONPATH": os.pathsep.join(sys.path)},
        capture_output=True,
        text=True,
        check=True,
    )
    assert run.stdout.startswith("<Status.NATIVE_LIBRARY: 6>"), run.stdout + run.stderr
    assert "GMP, for the MODEXP precompile" in run.stdout


def test_closed_engine_and_result() -> None:
    engine = memory_engine()
    result = engine.call(call_tx(LOOP))
    engine.close()
    assert engine.closed
    engine.close()
    # Results outlive their engine.
    assert result.gas_used == COMPUTE_LOOP_GAS
    result.close()
    assert result.closed
    result.close()
    with pytest.raises(nevm.NevmError) as raised:
        engine.call(call_tx(LOOP))
    assert raised.value.code == nevm.Status.INVALID_HANDLE
    with pytest.raises(nevm.NevmError) as raised:
        _ = result.output
    assert raised.value.code == nevm.Status.INVALID_HANDLE
    assert repr(result) == "Result(closed)"


def test_invalid_lengths_are_rejected_before_the_call() -> None:
    with nevm.Engine() as engine:
        with pytest.raises(ValueError, match="address must be 20 bytes"):
            engine.set_account(b"\x01" * 19, 1)
        with pytest.raises(ValueError, match="to must be 20 bytes"):
            engine.call(nevm.Tx(SENDER, b"\x01" * 21))
        with pytest.raises(OverflowError):
            engine.set_account(SENDER, -1)
        with pytest.raises(OverflowError):
            engine.set_storage(SENDER, 0, 2**256)


class Boom(Exception):
    pass


class FailingState(HostState):
    def __init__(self, fail: str) -> None:
        super().__init__()
        self.fail = fail

    def get_account(self, address: bytes) -> nevm.Account | None:
        if self.fail == "account":
            raise Boom("account")
        if self.fail == "code_hash length":
            return nevm.Account(code_hash=b"\x01")
        return super().get_account(address)

    def get_storage(self, address: bytes, key: int) -> int:
        if self.fail == "storage":
            raise Boom("storage")
        if self.fail == "storage overflow":
            return 2**256
        return super().get_storage(address, key)

    def get_code(self, code_hash: bytes) -> bytes:
        if self.fail == "code":
            raise Boom("code")
        if self.fail == "wrong code":
            return LOGGER_CODE
        if self.fail == "unknown code":
            return b""
        return super().get_code(code_hash)


@pytest.mark.parametrize(
    ("fail", "to", "cause"),
    [
        ("account", LOOP, Boom),
        ("code_hash length", LOOP, ValueError),
        ("storage", SLOADER, Boom),
        ("storage overflow", SLOADER, OverflowError),
        ("code", LOOP, Boom),
        ("wrong code", LOOP, None),
        ("unknown code", LOOP, None),
        ("block hash", HASHER, Boom),
    ],
    ids=lambda value: value if isinstance(value, str) else "",
)
def test_callback_failure(fail: str, to: bytes, cause: type[BaseException] | None) -> None:
    def failing_block_hash(number: int) -> bytes | None:
        raise Boom("block hash")

    state = FailingState(fail)
    engine = nevm.Engine(fork="Osaka", state=state, block_hash=failing_block_hash if fail == "block hash" else None)
    with engine:
        with pytest.raises(nevm.NevmError) as raised:
            engine.transact(call_tx(to))
        assert raised.value.code == nevm.Status.CALLBACK
        assert raised.value.message
        if cause is None:
            assert raised.value.__cause__ is None
        else:
            assert isinstance(raised.value.__cause__, cause)
        # The failure abandoned the transaction only: nothing changed and the engine runs the next one.
        state.fail = ""
        assert engine.get_account(SENDER) == nevm.Account(balance=10 * ETHER)
        with engine.call(call_tx(LOOP)) as result:
            assert result.gas_used == COMPUTE_LOOP_GAS


def test_base_exception_in_a_callback_propagates() -> None:
    class Interrupting(HostState):
        def get_storage(self, address: bytes, key: int) -> int:
            raise KeyboardInterrupt

    with nevm.Engine(state=Interrupting()) as engine, pytest.raises(KeyboardInterrupt):
        engine.call(call_tx(SLOADER))


def test_reentering_the_engine_from_a_callback_is_refused() -> None:
    class Reentering(HostState):
        engine: nevm.Engine

        def get_storage(self, address: bytes, key: int) -> int:
            self.engine.get_account(address)
            return 0

    state = Reentering()
    with nevm.Engine(state=state) as engine:
        state.engine = engine
        with pytest.raises(nevm.NevmError) as raised:
            engine.call(call_tx(SLOADER))
        assert raised.value.code == nevm.Status.CALLBACK
        inner = raised.value.__cause__
        assert isinstance(inner, nevm.NevmError) and inner.code == nevm.Status.BUSY


def test_closing_from_a_callback_is_refused() -> None:
    class Closing(HostState):
        engine: nevm.Engine

        def get_storage(self, address: bytes, key: int) -> int:
            self.engine.close()
            return 0

    state = Closing()
    with nevm.Engine(state=state) as engine:
        state.engine = engine
        with pytest.raises(nevm.NevmError) as raised:
            engine.call(call_tx(SLOADER))
        inner = raised.value.__cause__
        assert isinstance(inner, nevm.NevmError) and inner.code == nevm.Status.BUSY
        assert not engine.closed


# Lifetimes


def test_finalizer_destroys_an_unclosed_engine_and_releases_its_state() -> None:
    state = HostState()
    state_ref = weakref.ref(state)
    engine = nevm.Engine(state=state, block_hash=block_hash)
    handle = engine._handle
    del engine, state
    gc.collect()
    assert state_ref() is None
    assert _native.lib().nevm_destroy(handle) == nevm.Status.INVALID_HANDLE


def test_finalizer_frees_an_unclosed_result() -> None:
    with memory_engine() as engine:
        result = engine.call(call_tx(LOOP))
        handle = result._handle
        del result
        gc.collect()
        assert _native.lib().nevm_free(handle) == nevm.Status.INVALID_HANDLE


def test_callbacks_survive_collection_while_the_engine_lives() -> None:
    # The engine is the only owner of the state, the block hash function and the native callback objects.
    engine = nevm.Engine(fork="Osaka", state=HostState(), block_hash=lambda number: b"\x22" * 32)
    gc.collect()
    with engine:
        engine.set_block(BLOCK)
        with engine.call(call_tx(LOOP)) as result:
            assert result.gas_used == COMPUTE_LOOP_GAS
        with engine.call(call_tx(HASHER)) as hashed:
            assert hashed.output == b"\x22" * 32
