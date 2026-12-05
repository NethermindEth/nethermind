// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

//! The smoke workloads of tools/Nevm/bindings/c/smoke.c with exact gas, over an in-memory state and over a
//! `Database`, plus error paths and ownership.

use std::borrow::Cow;
use std::cell::Cell;
use std::collections::HashMap;
use std::fmt;
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::rc::Rc;

use nevm::{AccountInfo, Address, B256, Block, Database, Engine, ErrorKind, ExecStatus, Options, Tx, U256, sys};

const CALL_GAS_LIMIT: u64 = 16_000_000;
const TRANSFER_GAS: u64 = 21_000;
const COMPUTE_LOOP_GAS: u64 = 13_021_003;
const BN254_ADD_GAS: u64 = 22_280;
const ETHER: u128 = 1_000_000_000_000_000_000;

const fn address(last: [u8; 3]) -> Address {
    let mut bytes = [0; 20];
    bytes[17] = last[0];
    bytes[18] = last[1];
    bytes[19] = last[2];
    Address(bytes)
}

const SENDER: Address = address([0x0a, 0x11, 0xce]);
const RECIPIENT: Address = address([0, 0x0b, 0x0b]);
const LOOP: Address = address([0, 0xc0, 0xde]);
const LOGGER: Address = address([0, 0x10, 0x65]);
const SLOADER: Address = address([0, 0x51, 0x06]);
const HASHER: Address = address([0, 0xb1, 0x0c]);
const BN254_ADD: Address = address([0, 0, 0x06]);

/// 500k iterations of JUMPDEST PUSH1 1 SWAP1 SUB DUP1 PUSH1 4 JUMPI (26 gas each).
const LOOP_CODE: &[u8] = &[0x62, 0x07, 0xa1, 0x20, 0x5b, 0x60, 0x01, 0x90, 0x03, 0x80, 0x60, 0x04, 0x57, 0x00];
/// mstore(0, 42); log1(0, 32, 0xff); return(0, 32)
const LOGGER_CODE: &[u8] =
    &[0x60, 0x2a, 0x60, 0x00, 0x52, 0x60, 0xff, 0x60, 0x20, 0x60, 0x00, 0xa1, 0x60, 0x20, 0x60, 0x00, 0xf3];
/// mstore(0, sload(0)); return(0, 32)
const SLOADER_CODE: &[u8] = &[0x60, 0x00, 0x54, 0x60, 0x00, 0x52, 0x60, 0x20, 0x60, 0x00, 0xf3];
/// mstore(0, blockhash(0)); return(0, 32)
const HASHER_CODE: &[u8] = &[0x60, 0x00, 0x40, 0x60, 0x00, 0x52, 0x60, 0x20, 0x60, 0x00, 0xf3];
/// Init code deploying the one-byte runtime code 0x00: mstore8(0, 0); return(0, 1)
const DEPLOY_CODE: &[u8] = &[0x60, 0x00, 0x60, 0x00, 0x53, 0x60, 0x01, 0x60, 0x00, 0xf3];

fn osaka() -> Options {
    Options { fork: Some("Osaka".into()), ..Options::default() }
}

fn block() -> Block {
    Block { number: 1, timestamp: 12, gas_limit: 60_000_000, ..Block::default() }
}

fn call_tx(to: Address, data: &[u8]) -> Tx {
    Tx { sender: SENDER, to: Some(to), data: data.to_vec(), gas_limit: CALL_GAS_LIMIT, ..Tx::default() }
}

fn transfer_tx(nonce: u64) -> Tx {
    Tx { nonce, gas_limit: TRANSFER_GAS, value: U256::from(ETHER), ..call_tx(RECIPIENT, &[]) }
}

/// Runs tx and checks that it succeeded with `gas` (any when `None`).
fn run<DB>(engine: &mut Engine<DB>, tx: &Tx, commit: bool, gas: Option<u64>) -> nevm::ExecResult {
    let result = if commit { engine.transact(tx) } else { engine.call(tx) }.unwrap();
    assert_eq!(result.status, ExecStatus::Success, "{:?}", result.error);
    assert_eq!(result.error, None);
    if let Some(gas) = gas {
        assert_eq!(result.gas_used, gas);
    }
    result
}

/// Transfer, compute-loop and the BN254 ADD precompile, which loads a native library published next to libnevm.
fn run_workloads<DB>(engine: &mut Engine<DB>) {
    run(engine, &transfer_tx(0), true, Some(TRANSFER_GAS));
    let recipient = engine.account(RECIPIENT).unwrap().expect("recipient exists");
    assert_eq!(recipient.balance, U256::from(ETHER));
    let sender = engine.account(SENDER).unwrap().expect("sender exists");
    assert_eq!((sender.nonce, sender.balance), (1, U256::from(9 * ETHER)));

    run(engine, &call_tx(LOOP, &[]), false, Some(COMPUTE_LOOP_GAS));

    let add = run(engine, &call_tx(BN254_ADD, &[0; 128]), false, Some(BN254_ADD_GAS));
    assert_eq!(add.output, [0; 64]);
}

fn memory_engine() -> Engine {
    memory_engine_with(&osaka())
}

fn memory_engine_with(options: &Options) -> Engine {
    let mut engine = Engine::new(options).unwrap();
    engine.set_block(&block()).unwrap();
    engine.set_account(SENDER, U256::from(10 * ETHER), 0).unwrap();
    engine.set_code(LOOP, LOOP_CODE).unwrap();
    engine.set_code(LOGGER, LOGGER_CODE).unwrap();
    engine
}

#[test]
fn memory_workloads() {
    run_workloads(&mut memory_engine());
}

#[test]
fn memory_logs_storage_and_creation() {
    let mut engine = memory_engine();

    let logged = run(&mut engine, &call_tx(LOGGER, &[]), false, None);
    assert_eq!(logged.output, U256::from(42u64).0);
    assert_eq!(logged.logs.len(), 1);
    let log = &logged.logs[0];
    assert_eq!(log.address, LOGGER);
    assert_eq!(log.topics, [B256(U256::from(0xffu64).0)]);
    assert_eq!(log.data, U256::from(42u64).0);

    let (key, value) = (U256::ZERO, U256::from(7u64));
    engine.set_code(SLOADER, SLOADER_CODE).unwrap();
    engine.set_storage(SLOADER, key, value).unwrap();
    assert_eq!(engine.storage(SLOADER, key).unwrap(), value);
    assert_eq!(run(&mut engine, &call_tx(SLOADER, &[]), false, None).output, value.0);

    let create = Tx { to: None, data: DEPLOY_CODE.to_vec(), ..call_tx(LOOP, &[]) };
    let created = run(&mut engine, &create, true, None);
    assert_eq!(created.output, [0]);
    let deployed = engine.account(created.created_address.expect("created address")).unwrap().expect("deployed");
    assert_eq!(deployed.code_hash, nevm::keccak256(&[0]).unwrap());
    assert_eq!(engine.account(RECIPIENT).unwrap(), None);
}

#[test]
fn rejected_transaction_is_a_result() {
    let mut engine = memory_engine();
    let result = engine.transact(&transfer_tx(5)).unwrap();
    assert_eq!(result.status, ExecStatus::Invalid);
    assert!(result.error.is_some_and(|e| !e.is_empty()));
    assert_eq!(engine.account(SENDER).unwrap().unwrap().nonce, 0);
}

/// An EIP-1559 transfer whose priority fee (2 wei) is above its fee cap (1 wei), which no block may include.
fn tip_above_fee_cap() -> Tx {
    Tx { gas_price: U256::from(2u64), max_fee_per_gas: Some(U256::from(1u64)), ..transfer_tx(0) }
}

#[test]
fn transact_validates_transactions_by_default() {
    let mut engine = memory_engine();
    let result = engine.transact(&tip_above_fee_cap()).unwrap();
    assert_eq!(result.status, ExecStatus::Invalid);
    assert!(result.error.is_some_and(|e| !e.is_empty()));
    assert_eq!(result.gas_used, 0);
    assert_eq!(engine.account(SENDER).unwrap().unwrap().nonce, 0);
}

#[test]
fn transact_without_validation_runs_the_transaction() {
    let mut engine = memory_engine_with(&Options { validate_transactions: false, ..osaka() });
    run(&mut engine, &tip_above_fee_cap(), true, Some(TRANSFER_GAS));
    assert_eq!(engine.account(RECIPIENT).unwrap().unwrap().balance, U256::from(ETHER));
    assert_eq!(engine.account(SENDER).unwrap().unwrap().nonce, 1);
}

#[test]
fn keccak256_hashes_code_as_the_engine_does() {
    let empty = nevm::keccak256(&[]).unwrap();
    let expected = "c5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470";
    assert_eq!(empty.0.iter().map(|b| format!("{b:02x}")).collect::<String>(), expected);

    let mut engine = memory_engine();
    assert_eq!(engine.account(LOOP).unwrap().unwrap().code_hash, nevm::keccak256(LOOP_CODE).unwrap());
}

#[derive(Debug, PartialEq)]
struct DbError(&'static str);

impl fmt::Display for DbError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.0)
    }
}

impl std::error::Error for DbError {}

#[derive(Clone, Copy, Debug, PartialEq)]
enum Fault {
    Account,
    Storage,
    Code,
    BlockHash,
    Panic,
}

/// A host database: a few accounts with code, slot 0 of every account, and the hash of block 0.
#[derive(Default)]
struct TestDb {
    accounts: HashMap<Address, AccountInfo>,
    code: HashMap<B256, &'static [u8]>,
    slot0: U256,
    fault: Option<Fault>,
    /// Re-entrancy probe: `basic` calls into this engine handle and records the status.
    reenter: Option<*mut sys::nevm_engine>,
    reenter_status: Option<sys::nevm_status>,
    /// Held only to be dropped with the database.
    _drop_flag: Option<DropFlag>,
}

impl TestDb {
    fn new() -> Self {
        let mut db = Self { slot0: U256::from(7u64), ..Self::default() };
        db.accounts.insert(SENDER, AccountInfo { balance: U256::from(10 * ETHER), ..AccountInfo::default() });
        for (address, code) in [(LOOP, LOOP_CODE), (SLOADER, SLOADER_CODE), (HASHER, HASHER_CODE)] {
            let hash = nevm::keccak256(code).unwrap();
            db.accounts.insert(address, AccountInfo { code_hash: hash, ..AccountInfo::default() });
            db.code.insert(hash, code);
        }
        db
    }

    fn fail(&self, fault: Fault) -> Result<(), DbError> {
        match self.fault {
            Some(Fault::Panic) if fault == Fault::Account => panic!("database panic"),
            Some(f) if f == fault => Err(DbError("injected")),
            _ => Ok(()),
        }
    }
}

/// Sets its flag when dropped.
#[derive(Default)]
struct DropFlag(Rc<Cell<bool>>);

impl Drop for DropFlag {
    fn drop(&mut self) {
        self.0.set(true);
    }
}

impl Database for TestDb {
    type Error = DbError;

    fn basic(&mut self, address: Address) -> Result<Option<AccountInfo>, DbError> {
        self.fail(Fault::Account)?;
        if let Some(engine) = self.reenter.take() {
            let mut account = sys::nevm_account::default();
            let mut exists = 0;
            // SAFETY: a handle value, a 20-byte address and writable outputs; the library refuses the call.
            self.reenter_status =
                Some(unsafe { sys::nevm_get_account(engine, address.0.as_ptr(), &mut account, &mut exists) });
        }
        Ok(self.accounts.get(&address).copied())
    }

    fn code_by_hash(&mut self, code_hash: B256) -> Result<Cow<'_, [u8]>, DbError> {
        self.fail(Fault::Code)?;
        Ok(Cow::Borrowed(self.code.get(&code_hash).copied().unwrap_or_default()))
    }

    fn storage(&mut self, _address: Address, index: U256) -> Result<U256, DbError> {
        self.fail(Fault::Storage)?;
        Ok(if index == U256::ZERO { self.slot0 } else { U256::ZERO })
    }

    fn block_hash(&mut self, number: u64) -> Result<Option<B256>, DbError> {
        self.fail(Fault::BlockHash)?;
        Ok((number == 0).then_some(B256([0x11; 32])))
    }
}

fn db_engine<DB: Database>(db: DB) -> Engine<DB> {
    let mut engine = Engine::with_database(&osaka(), db).unwrap();
    engine.set_block(&block()).unwrap();
    engine
}

#[test]
fn database_workloads() {
    let mut engine = db_engine(TestDb::new());
    run_workloads(&mut engine);
    let db = engine.database();
    assert!(!db.accounts.contains_key(&RECIPIENT), "the transfer wrote to the database");
    assert_eq!(db.accounts[&SENDER].balance, U256::from(10 * ETHER));

    assert_eq!(run(&mut engine, &call_tx(SLOADER, &[]), false, None).output, U256::from(7u64).0);
    assert_eq!(run(&mut engine, &call_tx(HASHER, &[]), false, None).output, [0x11; 32]);
}

#[test]
fn borrowed_database_with_owned_code() {
    /// Serves code as owned copies, which the bridge keeps until the library has copied them.
    struct Owned<'a>(&'a mut TestDb);

    impl Database for Owned<'_> {
        type Error = DbError;
        fn basic(&mut self, address: Address) -> Result<Option<AccountInfo>, DbError> {
            self.0.basic(address)
        }
        fn code_by_hash(&mut self, code_hash: B256) -> Result<Cow<'_, [u8]>, DbError> {
            Ok(Cow::Owned(self.0.code_by_hash(code_hash)?.into_owned()))
        }
        fn storage(&mut self, address: Address, index: U256) -> Result<U256, DbError> {
            self.0.storage(address, index)
        }
        fn block_hash(&mut self, number: u64) -> Result<Option<B256>, DbError> {
            self.0.block_hash(number)
        }
    }

    let mut db = TestDb::new();
    run_workloads(&mut db_engine(Owned(&mut db)));
    run_workloads(&mut db_engine(&mut db));
}

#[test]
fn invalid_fork_is_an_error() {
    for fork in ["Nonsense", "Osaka\0"] {
        let error = Engine::new(&Options { fork: Some(fork.into()), ..Options::default() }).err().unwrap();
        assert_eq!(error.kind(), ErrorKind::InvalidArgument, "{error}");
        assert_eq!(error.code(), sys::NEVM_ERROR_INVALID_ARGUMENT);
        assert!(!error.message().is_empty());
    }
    let error = Engine::with_database(&Options { fork: Some("Nonsense".into()), ..osaka() }, TestDb::new());
    assert_eq!(error.err().unwrap().kind(), ErrorKind::InvalidArgument);
}

/// The failure abandons the transaction only: nothing changed, and the engine runs the next one as usual.
fn expect_recovery(engine: &mut Engine<TestDb>) {
    engine.database_mut().fault = None;
    let sender = engine.account(SENDER).unwrap().unwrap();
    assert_eq!((sender.nonce, sender.balance), (0, U256::from(10 * ETHER)));
    run(engine, &call_tx(LOOP, &[]), false, Some(COMPUTE_LOOP_GAS));
}

#[test]
fn database_errors_abandon_the_call() {
    let cases = [
        (Fault::Account, call_tx(LOOP, &[]), false),
        (Fault::Storage, call_tx(SLOADER, &[]), true),
        (Fault::Code, call_tx(LOOP, &[]), false),
        (Fault::BlockHash, call_tx(HASHER, &[]), true),
    ];
    for (fault, tx, commit) in cases {
        let mut engine = db_engine(TestDb::new());
        engine.database_mut().fault = Some(fault);
        let error = if commit { engine.transact(&tx) } else { engine.call(&tx) }.unwrap_err();
        assert_eq!(error.kind(), ErrorKind::Callback, "{fault:?}: {error}");
        let source = std::error::Error::source(&error).expect("the database error");
        assert_eq!(source.downcast_ref::<DbError>(), Some(&DbError("injected")), "{fault:?}");
        expect_recovery(&mut engine);
    }
}

#[test]
fn unknown_code_is_a_callback_error() {
    let mut db = TestDb::new();
    let missing = AccountInfo { code_hash: B256([0x22; 32]), ..AccountInfo::default() };
    db.accounts.insert(RECIPIENT, missing);
    let mut engine = db_engine(db);
    let error = engine.call(&call_tx(RECIPIENT, &[])).unwrap_err();
    assert_eq!(error.kind(), ErrorKind::Callback, "{error}");
    assert!(std::error::Error::source(&error).is_none(), "the database returned no error");
    assert!(!error.message().is_empty());
    expect_recovery(&mut engine);
}

#[test]
fn database_panics_resume_after_the_call() {
    let mut engine = db_engine(TestDb::new());
    engine.database_mut().fault = Some(Fault::Panic);
    let panic = catch_unwind(AssertUnwindSafe(|| engine.call(&call_tx(LOOP, &[])))).unwrap_err();
    assert_eq!(panic.downcast_ref::<&str>(), Some(&"database panic"));
    expect_recovery(&mut engine);
}

#[test]
fn reentrant_call_is_busy() {
    let mut engine = db_engine(TestDb::new());
    let raw = engine.as_raw();
    engine.database_mut().reenter = Some(raw);
    run(&mut engine, &call_tx(LOOP, &[]), false, Some(COMPUTE_LOOP_GAS));
    assert_eq!(engine.database().reenter_status, Some(sys::NEVM_ERROR_BUSY));
}

#[test]
fn drop_destroys_the_engine_and_the_database() {
    let dropped = Rc::new(Cell::new(false));
    let engine = db_engine(TestDb { _drop_flag: Some(DropFlag(dropped.clone())), ..TestDb::new() });
    let raw = engine.as_raw();
    drop(engine);
    assert!(dropped.get());
    // SAFETY: handles are values the library validates and never reuses, so a destroyed one is rejected.
    let status = unsafe { sys::nevm_set_block(raw, &sys::nevm_block::default()) };
    assert_eq!(status, sys::NEVM_ERROR_INVALID_HANDLE);

    let dropped = Rc::new(Cell::new(false));
    let db = TestDb { _drop_flag: Some(DropFlag(dropped.clone())), ..TestDb::new() };
    assert!(Engine::with_database(&Options { fork: Some("Nonsense".into()), ..osaka() }, db).is_err());
    assert!(dropped.get(), "a failed create drops the database");
}

#[test]
fn engines_move_across_threads() {
    let mut engine = memory_engine();
    run(&mut engine, &call_tx(LOOP, &[]), false, Some(COMPUTE_LOOP_GAS));
    let handles: Vec<_> = [engine, memory_engine()]
        .into_iter()
        .map(|mut engine| std::thread::spawn(move || run_workloads(&mut engine)))
        .collect();
    handles.into_iter().for_each(|h| h.join().unwrap());

    #[derive(Default)]
    struct SendDb(HashMap<Address, AccountInfo>);
    impl Database for SendDb {
        type Error = std::convert::Infallible;
        fn basic(&mut self, address: Address) -> Result<Option<AccountInfo>, Self::Error> {
            Ok(self.0.get(&address).copied())
        }
        fn code_by_hash(&mut self, _: B256) -> Result<Cow<'_, [u8]>, Self::Error> {
            Ok(Cow::Borrowed(&[]))
        }
        fn storage(&mut self, _: Address, _: U256) -> Result<U256, Self::Error> {
            Ok(U256::ZERO)
        }
        fn block_hash(&mut self, _: u64) -> Result<Option<B256>, Self::Error> {
            Ok(None)
        }
    }
    let mut db = SendDb::default();
    db.0.insert(SENDER, AccountInfo { balance: U256::from(10 * ETHER), ..AccountInfo::default() });
    let mut engine = db_engine(db);
    std::thread::spawn(move || run(&mut engine, &transfer_tx(0), true, Some(TRANSFER_GAS))).join().unwrap();
}
