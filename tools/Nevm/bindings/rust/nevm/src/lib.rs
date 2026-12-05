// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

//! The Nethermind EVM from Rust: a safe API over libnevm (`nevm-sys`).
//!
//! An [`Engine`] runs transactions with the Nethermind transaction processor, either over an in-memory state
//! ([`Engine::new`]) or over a state the host serves through the [`Database`] trait ([`Engine::with_database`]).
//! Writes ([`Engine::transact`], [`Engine::set_account`], ...) stay inside the engine; nothing is written back to the
//! database. Results are owned copies ([`ExecResult`]).
//!
//! ```no_run
//! use nevm::{Address, Engine, Options, Tx, U256};
//!
//! let sender = Address([0xaa; 20]);
//! let mut engine = Engine::new(&Options { fork: Some("Osaka".into()), ..Options::default() })?;
//! engine.set_account(sender, U256::from(10u64.pow(18)), 0)?;
//! let tx = Tx { sender, to: Some(Address([0xbb; 20])), gas_limit: 21_000, value: U256::from(1u64), ..Tx::default() };
//! let result = engine.transact(&tx)?;
//! assert!(result.is_success());
//! assert_eq!(result.gas_used, 21_000);
//! # Ok::<(), nevm::Error>(())
//! ```
//!
//! libnevm is linked dynamically; see `nevm-sys` for where it is looked up.
//!
//! # Threads
//!
//! An engine runs one call at a time; every method that reaches the library takes `&mut self`, so a call cannot
//! overlap another one on the same engine, and a [`Database`] callback cannot re-enter its engine. An engine is
//! [`Send`] when its database is, and [`Sync`] when its database is (`&Engine` only reads the database). Different
//! engines are independent.
//!
//! ```compile_fail,E0382
//! let engine = nevm::Engine::new(&nevm::Options::default()).unwrap();
//! drop(engine);
//! engine.as_raw(); // use after drop
//! ```
//!
//! ```compile_fail,E0277
//! fn send<T: Send>() {}
//! send::<nevm::Engine<std::rc::Rc<()>>>(); // the database is not Send, so neither is the engine
//! ```
//!
//! ```compile_fail,E0277
//! fn sync<T: Sync>() {}
//! sync::<nevm::Engine<std::cell::Cell<u8>>>(); // the database is not Sync, so neither is the engine
//! ```
//!
//! ```compile_fail,E0502
//! # use std::borrow::Cow;
//! # use nevm::*;
//! # struct Db;
//! # impl Database for Db {
//! #     type Error = std::convert::Infallible;
//! #     fn basic(&mut self, _: Address) -> Result<Option<AccountInfo>, Self::Error> { Ok(None) }
//! #     fn code_by_hash(&mut self, _: B256) -> Result<Cow<'_, [u8]>, Self::Error> { Ok(Cow::Borrowed(&[])) }
//! #     fn storage(&mut self, _: Address, _: U256) -> Result<U256, Self::Error> { Ok(U256::ZERO) }
//! #     fn block_hash(&mut self, _: u64) -> Result<Option<B256>, Self::Error> { Ok(None) }
//! # }
//! let mut engine = Engine::with_database(&Options::default(), Db).unwrap();
//! let db = engine.database();
//! engine.call(&Tx::default()).unwrap(); // the database is borrowed
//! let _ = db;
//! ```

use std::any::Any;
use std::borrow::Cow;
use std::ffi::{CStr, CString, c_char, c_void};
use std::marker::PhantomData;
use std::panic::{AssertUnwindSafe, catch_unwind, resume_unwind};
use std::ptr::{self, NonNull};
use std::{fmt, mem, slice};

pub use nevm_sys as sys;

/// Writes `bytes` as 0x-prefixed lowercase hex.
fn hex(f: &mut fmt::Formatter<'_>, bytes: &[u8]) -> fmt::Result {
    f.write_str("0x")?;
    bytes.iter().try_for_each(|b| write!(f, "{b:02x}"))
}

/// A 20-byte account address.
#[derive(Clone, Copy, Default, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub struct Address(pub [u8; 20]);

/// A 32-byte hash.
#[derive(Clone, Copy, Default, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub struct B256(pub [u8; 32]);

/// A 256-bit unsigned integer as 32 big-endian bytes (balances, values, fees, storage keys and values).
#[derive(Clone, Copy, Default, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub struct U256(pub [u8; 32]);

impl U256 {
    pub const ZERO: Self = Self([0; 32]);
}

impl From<u64> for U256 {
    fn from(value: u64) -> Self {
        Self::from(u128::from(value))
    }
}

impl From<u128> for U256 {
    fn from(value: u128) -> Self {
        let mut word = [0; 32];
        word[16..].copy_from_slice(&value.to_be_bytes());
        Self(word)
    }
}

macro_rules! hex_debug {
    ($($ty:ty),*) => {$(
        impl fmt::Debug for $ty {
            fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
                hex(f, &self.0)
            }
        }
    )*};
}
hex_debug!(Address, B256, U256);

/// The kind of an [`Error`], from its status code.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[non_exhaustive]
pub enum ErrorKind {
    /// A NULL or out-of-range argument, an unknown fork name or flag, or a malformed callback reply.
    InvalidArgument,
    /// An engine or result handle the library does not know.
    InvalidHandle,
    /// The engine is already running a call.
    Busy,
    /// A [`Database`] method returned an error (see [`Error::source`]) or a reply the library rejected.
    Callback,
    /// An unexpected failure inside the library.
    Internal,
    /// A native library that the precompiles need cannot be loaded; the message names it. Ship the files published
    /// next to libnevm with it.
    NativeLibrary,
    /// A status code this crate does not know; see [`Error::code`].
    Other,
}

/// A failed library call: its status code and the library's description of the failure.
pub struct Error {
    code: sys::nevm_status,
    message: String,
    source: Option<Box<dyn std::error::Error + Send + Sync>>,
}

pub type Result<T, E = Error> = std::result::Result<T, E>;

impl Error {
    /// The error of a call that just returned `status`, with `nevm_last_error`, which the next library call on this
    /// thread overwrites.
    fn last(status: sys::nevm_status) -> Self {
        // SAFETY: nevm_last_error has no preconditions; the string stays valid until the next call on this thread.
        let message = unsafe { c_string(sys::nevm_last_error()) }.unwrap_or_default();
        Self { code: status, message, source: None }
    }

    /// An error this crate detects itself, before or after a library call.
    fn new(status: sys::nevm_status, message: impl Into<String>) -> Self {
        Self { code: status, message: message.into(), source: None }
    }

    /// The `nevm_status` code.
    pub fn code(&self) -> sys::nevm_status {
        self.code
    }

    pub fn kind(&self) -> ErrorKind {
        match self.code {
            sys::NEVM_ERROR_INVALID_ARGUMENT => ErrorKind::InvalidArgument,
            sys::NEVM_ERROR_INVALID_HANDLE => ErrorKind::InvalidHandle,
            sys::NEVM_ERROR_BUSY => ErrorKind::Busy,
            sys::NEVM_ERROR_CALLBACK => ErrorKind::Callback,
            sys::NEVM_ERROR_INTERNAL => ErrorKind::Internal,
            sys::NEVM_ERROR_NATIVE_LIBRARY => ErrorKind::NativeLibrary,
            _ => ErrorKind::Other,
        }
    }

    /// What the library reported, as `nevm_last_error` returned it.
    pub fn message(&self) -> &str {
        &self.message
    }
}

impl fmt::Debug for Error {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("Error")
            .field("kind", &self.kind())
            .field("code", &self.code)
            .field("message", &self.message)
            .field("source", &self.source)
            .finish()
    }
}

impl fmt::Display for Error {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "nevm error {} ({:?}): {}", self.code, self.kind(), self.message)
    }
}

impl std::error::Error for Error {
    fn source(&self) -> Option<&(dyn std::error::Error + 'static)> {
        self.source.as_deref().map(|e| e as _)
    }
}

/// Maps a status to `Ok` or to the error the library reported.
fn check(status: sys::nevm_status) -> Result<()> {
    if status == sys::NEVM_OK { Ok(()) } else { Err(Error::last(status)) }
}

/// Copies a NUL-terminated UTF-8 string owned by the library; `None` for NULL.
///
/// # Safety
/// `s` is NULL or a valid NUL-terminated string.
unsafe fn c_string(s: *const c_char) -> Option<String> {
    // SAFETY: guaranteed by the caller.
    (!s.is_null()).then(|| unsafe { CStr::from_ptr(s) }.to_string_lossy().into_owned())
}

/// Copies `len` bytes owned by the library.
///
/// # Safety
/// `data` points to `len` readable bytes, or `len` is 0.
unsafe fn copy_bytes(data: *const u8, len: usize) -> Vec<u8> {
    if len == 0 {
        return Vec::new();
    }
    // SAFETY: guaranteed by the caller.
    unsafe { slice::from_raw_parts(data, len) }.to_vec()
}

/// The Keccak-256 of `data`, as code hashes are computed: what [`Database::code_by_hash`] is asked for.
pub fn keccak256(data: &[u8]) -> Result<B256> {
    let mut hash = B256::default();
    // SAFETY: `data` is readable for its length and `hash` is 32 writable bytes.
    check(unsafe { sys::nevm_keccak256(data.as_ptr(), data.len(), hash.0.as_mut_ptr()) })?;
    Ok(hash)
}

/// An account as the state holds it.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct AccountInfo {
    pub nonce: u64,
    pub balance: U256,
    /// Keccak-256 of the code. All zeros, or the hash of empty input, means no code.
    pub code_hash: B256,
}

/// Chain configuration, fixed for the life of an engine.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Options {
    /// A fork name such as "Cancun", "Prague" or "Osaka"; `None` for the latest fork active on Ethereum mainnet.
    pub fork: Option<String>,
    /// The chain id returned by CHAINID.
    pub chain_id: u64,
    /// Analysed contracts kept by code hash; 0 for the library default, at most [`Options::MAX_CODE_CACHE_SIZE`].
    pub code_cache_size: u64,
    /// Whether [`Engine::transact`] first applies the stateless rules a node applies to a transaction (chain id, a
    /// priority fee above the fee cap, the gas limit cap, intrinsic gas and the like). A transaction carries no
    /// signature here; it is taken to be for this chain.
    pub validate_transactions: bool,
}

impl Options {
    /// The largest accepted [`Options::code_cache_size`].
    pub const MAX_CODE_CACHE_SIZE: u64 = sys::NEVM_MAX_CODE_CACHE_SIZE;
}

impl Default for Options {
    /// Ethereum mainnet: chain id 1, latest fork, default code cache, transactions validated.
    fn default() -> Self {
        Self { fork: None, chain_id: 1, code_cache_size: 0, validate_transactions: true }
    }
}

/// The block environment of the following transactions. Every field is used as given.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Block {
    pub number: u64,
    /// Seconds since the Unix epoch.
    pub timestamp: u64,
    /// Caps the gas limit of a transaction.
    pub gas_limit: u64,
    /// The beacon chain slot returned by SLOTNUM (EIP-7843).
    pub slot_number: u64,
    /// EIP-1559 base fee per gas, in wei.
    pub base_fee: U256,
    /// PREVRANDAO (DIFFICULTY before the merge).
    pub prev_randao: B256,
    /// EIP-4844 base fee per blob gas, in wei.
    pub blob_base_fee: U256,
    pub coinbase: Address,
}

impl Default for Block {
    /// The block a new engine runs in: block 1 at timestamp 1, a gas limit of 60,000,000, a blob base fee of 1 and
    /// zeros elsewhere.
    fn default() -> Self {
        Self {
            number: 1,
            timestamp: 1,
            gas_limit: 60_000_000,
            slot_number: 0,
            base_fee: U256::ZERO,
            prev_randao: B256::default(),
            blob_base_fee: U256::from(1u64),
            coinbase: Address::default(),
        }
    }
}

/// An unsigned transaction. The signature is not checked; the sender is taken as given.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Tx {
    pub sender: Address,
    /// The recipient; `None` creates a contract with `data` as the init code.
    pub to: Option<Address>,
    /// Call data, or the init code of a creation.
    pub data: Vec<u8>,
    pub nonce: u64,
    pub gas_limit: u64,
    /// Wei transferred to the recipient.
    pub value: U256,
    /// The legacy gas price, or the EIP-1559 max priority fee per gas when `max_fee_per_gas` is set, in wei.
    pub gas_price: U256,
    /// `Some` makes an EIP-1559 transaction with this max fee per gas, in wei; `None` a legacy one.
    pub max_fee_per_gas: Option<U256>,
}

impl Tx {
    /// The C view of the transaction; borrows `data`.
    fn raw(&self) -> sys::nevm_tx {
        let mut flags = 0;
        if self.to.is_none() {
            flags |= sys::NEVM_TX_CREATE;
        }
        if self.max_fee_per_gas.is_some() {
            flags |= sys::NEVM_TX_EIP1559;
        }
        sys::nevm_tx {
            data: if self.data.is_empty() { ptr::null() } else { self.data.as_ptr() },
            data_len: self.data.len(),
            nonce: self.nonce,
            gas_limit: self.gas_limit,
            sender: self.sender.0,
            to: self.to.unwrap_or_default().0,
            value: self.value.0,
            gas_price: self.gas_price.0,
            max_fee_per_gas: self.max_fee_per_gas.unwrap_or_default().0,
            flags,
        }
    }
}

/// How an executed transaction ended.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ExecStatus {
    /// Ran to completion.
    Success,
    /// The top-level frame executed REVERT: state changes discarded, gas charged, output is the revert data.
    Revert,
    /// Halted exceptionally (out of gas, invalid opcode, ...): state changes discarded, all gas charged.
    Halt,
    /// Rejected before execution (wrong nonce, unaffordable fee, ...): nothing ran, nothing was charged.
    Invalid,
}

/// A log emitted by a transaction.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Log {
    pub address: Address,
    pub topics: Vec<B256>,
    pub data: Vec<u8>,
}

/// The outcome of a transaction, copied out of the library.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ExecResult {
    pub status: ExecStatus,
    /// Return data, revert data, or the deployed code of a successful creation.
    pub output: Vec<u8>,
    /// Why the transaction did not succeed; `None` when it did.
    pub error: Option<String>,
    /// Gas charged to the sender after refunds and the EIP-7623 floor, as a receipt reports it.
    pub gas_used: u64,
    /// The refund applied to `gas_used`.
    pub gas_refunded: u64,
    /// Logs emitted; empty unless the transaction succeeded.
    pub logs: Vec<Log>,
    /// The address of the contract a successful creation deployed.
    pub created_address: Option<Address>,
}

impl ExecResult {
    pub fn is_success(&self) -> bool {
        self.status == ExecStatus::Success
    }
}

/// Frees a result handle when dropped.
struct ResultHandle(NonNull<sys::nevm_result>);

impl Drop for ResultHandle {
    fn drop(&mut self) {
        // SAFETY: the handle came from nevm_call or nevm_transact and is freed only here.
        unsafe { sys::nevm_free(self.0.as_ptr()) };
    }
}

impl ResultHandle {
    fn read(&self) -> Result<ExecResult> {
        let result = self.0.as_ptr().cast_const();
        let mut info = sys::nevm_result_info::default();
        // SAFETY: a live result handle and a writable info.
        check(unsafe { sys::nevm_result_get(result, &mut info) })?;
        let status = match info.status {
            sys::NEVM_EXEC_SUCCESS => ExecStatus::Success,
            sys::NEVM_EXEC_REVERT => ExecStatus::Revert,
            sys::NEVM_EXEC_HALT => ExecStatus::Halt,
            sys::NEVM_EXEC_INVALID => ExecStatus::Invalid,
            s => return Err(Error::new(sys::NEVM_ERROR_INTERNAL, format!("unknown execution status {s}"))),
        };
        let logs = (0..info.log_count)
            .map(|index| {
                let mut log = sys::nevm_log::default();
                // SAFETY: a live result handle, an index below log_count and a writable log.
                check(unsafe { sys::nevm_result_log(result, index, &mut log) })?;
                // SAFETY: the result owns topic_count * 32 topic bytes and data_len data bytes until freed.
                let topics = unsafe { copy_bytes(log.topics, log.topic_count * 32) };
                Ok(Log {
                    address: Address(log.address),
                    topics: topics.chunks_exact(32).map(|t| B256(t.try_into().unwrap())).collect(),
                    data: unsafe { copy_bytes(log.data, log.data_len) },
                })
            })
            .collect::<Result<_>>()?;
        Ok(ExecResult {
            status,
            // SAFETY: the result owns output_len output bytes and the error string until freed.
            output: unsafe { copy_bytes(info.output, info.output_len) },
            error: unsafe { c_string(info.error) },
            gas_used: info.gas_used,
            gas_refunded: info.gas_refunded,
            logs,
            created_address: (info.has_created_address != 0).then_some(Address(info.created_address)),
        })
    }
}

/// The state an engine reads through callbacks, revm-style. Every method may be called during any engine method.
///
/// Returning an error, or panicking, abandons the engine call that triggered it: the call returns an
/// [`ErrorKind::Callback`] error whose [`source`](std::error::Error::source) is the database error, or resumes the
/// panic once the library has returned, and changes nothing.
pub trait Database {
    type Error: std::error::Error + Send + Sync + 'static;

    /// The account at `address`; `None` when it does not exist.
    fn basic(&mut self, address: Address) -> Result<Option<AccountInfo>, Self::Error>;

    /// The code whose Keccak-256 (see [`keccak256`]) is `code_hash`, at most 16 MiB. The engine asks only for code an
    /// account has, so it must be known: returning empty bytes fails the call with [`ErrorKind::Callback`]. The engine
    /// caches code by hash.
    fn code_by_hash(&mut self, code_hash: B256) -> Result<Cow<'_, [u8]>, Self::Error>;

    /// The value of a storage slot; zero when unset.
    fn storage(&mut self, address: Address, index: U256) -> Result<U256, Self::Error>;

    /// The hash of block `number`, one of the 256 before the current one; `None` when unknown (BLOCKHASH reads zero).
    fn block_hash(&mut self, number: u64) -> Result<Option<B256>, Self::Error>;
}

impl<T: Database + ?Sized> Database for &mut T {
    type Error = T::Error;

    fn basic(&mut self, address: Address) -> Result<Option<AccountInfo>, Self::Error> {
        (**self).basic(address)
    }

    fn code_by_hash(&mut self, code_hash: B256) -> Result<Cow<'_, [u8]>, Self::Error> {
        (**self).code_by_hash(code_hash)
    }

    fn storage(&mut self, address: Address, index: U256) -> Result<U256, Self::Error> {
        (**self).storage(address, index)
    }

    fn block_hash(&mut self, number: u64) -> Result<Option<B256>, Self::Error> {
        (**self).block_hash(number)
    }
}

/// Why the last callback failed; taken when the library call that ran it returns.
enum Failure {
    Database(Box<dyn std::error::Error + Send + Sync>),
    Panic(Box<dyn Any + Send>),
}

/// The callback context of a database engine. Lives behind a raw pointer (the callbacks' ctx) from creation to drop.
struct Bridge<DB> {
    db: DB,
    failure: Option<Failure>,
    /// Owned code returned by code_by_hash, kept until the callback has returned.
    code: Vec<u8>,
}

/// Callback status for a failure recorded in the bridge; every callback treats it as an error.
const CALLBACK_FAILED: i32 = -1;

/// # Safety
/// `ptr` points to `N` readable bytes.
unsafe fn array<const N: usize>(ptr: *const u8) -> [u8; N] {
    // SAFETY: guaranteed by the caller.
    unsafe { ptr.cast::<[u8; N]>().read() }
}

/// The callbacks of a database engine; `ctx` is the engine's `Bridge<DB>`. Pointer arguments are valid for the
/// call, as nevm.h guarantees.
struct Callbacks<DB>(PhantomData<DB>);

impl<DB: Database> Callbacks<DB> {
    /// # Safety
    /// `ctx` is the engine's bridge, not otherwise borrowed while the library runs a call.
    unsafe fn bridge<'a>(ctx: *mut c_void) -> &'a mut Bridge<DB> {
        // SAFETY: guaranteed by the caller.
        unsafe { &mut *ctx.cast::<Bridge<DB>>() }
    }

    /// Runs a callback body, turning an error or a panic into a recorded failure and [`CALLBACK_FAILED`]: nothing
    /// unwinds into the library.
    fn guard(failure: &mut Option<Failure>, body: impl FnOnce() -> Result<i32, DB::Error>) -> i32 {
        let recorded = match catch_unwind(AssertUnwindSafe(body)) {
            Ok(Ok(rc)) => return rc,
            Ok(Err(error)) => Failure::Database(Box::new(error)),
            Err(panic) => Failure::Panic(panic),
        };
        // Keep the first failure: it is what abandoned the call.
        failure.get_or_insert(recorded);
        CALLBACK_FAILED
    }
    unsafe extern "C" fn get_account(ctx: *mut c_void, address: *const u8, account: *mut sys::nevm_account) -> i32 {
        // SAFETY: the library passes the bridge as ctx, a 20-byte address and a writable account.
        let bridge = unsafe { Self::bridge(ctx) };
        let address = Address(unsafe { array(address) });
        Self::guard(&mut bridge.failure, || {
            Ok(match bridge.db.basic(address)? {
                Some(info) => {
                    let raw =
                        sys::nevm_account { nonce: info.nonce, balance: info.balance.0, code_hash: info.code_hash.0 };
                    unsafe { account.write(raw) };
                    1
                }
                None => 0,
            })
        })
    }

    unsafe extern "C" fn get_storage(ctx: *mut c_void, address: *const u8, key: *const u8, value: *mut u8) -> i32 {
        // SAFETY: the library passes the bridge as ctx, a 20-byte address, a 32-byte key and a writable 32-byte value.
        let bridge = unsafe { Self::bridge(ctx) };
        let (address, key) = (Address(unsafe { array(address) }), U256(unsafe { array(key) }));
        Self::guard(&mut bridge.failure, || {
            let word = bridge.db.storage(address, key)?;
            unsafe { value.cast::<[u8; 32]>().write(word.0) };
            Ok(0)
        })
    }

    unsafe extern "C" fn get_code(
        ctx: *mut c_void,
        code_hash: *const u8,
        code: *mut *const u8,
        len: *mut usize,
    ) -> i32 {
        // SAFETY: the library passes the bridge as ctx, a 32-byte hash and writable code and len.
        let Bridge { db, failure, code: kept } = unsafe { Self::bridge(ctx) };
        let hash = B256(unsafe { array(code_hash) });
        Self::guard(failure, || {
            let bytes: &[u8] = match db.code_by_hash(hash)? {
                Cow::Borrowed(bytes) => bytes,
                Cow::Owned(bytes) => {
                    *kept = bytes;
                    kept
                }
            };
            // The library copies the code before the callback returns; the database or `kept` holds it until then.
            unsafe {
                code.write(bytes.as_ptr());
                len.write(bytes.len());
            }
            Ok(0)
        })
    }

    unsafe extern "C" fn block_hash(ctx: *mut c_void, number: u64, hash: *mut u8) -> i32 {
        // SAFETY: the library passes the bridge as ctx and a writable 32-byte hash.
        let bridge = unsafe { Self::bridge(ctx) };
        Self::guard(&mut bridge.failure, || {
            Ok(match bridge.db.block_hash(number)? {
                Some(found) => {
                    unsafe { hash.cast::<[u8; 32]>().write(found.0) };
                    1
                }
                None => 0,
            })
        })
    }
}

/// An EVM engine (`nevm_engine`), destroyed when dropped. `DB` is the [`Database`] it reads, or `()` for an
/// in-memory engine.
pub struct Engine<DB = ()> {
    raw: NonNull<sys::nevm_engine>,
    /// From `Box::into_raw`; freed after the engine is destroyed. `None` for an in-memory engine.
    bridge: Option<NonNull<Bridge<DB>>>,
    _db: PhantomData<DB>,
}

// SAFETY: the library lets an engine be used from any thread, one call at a time, which `&mut self` ensures. The
// callbacks run on the calling thread and reach only the database, which moves with the engine.
unsafe impl<DB: Send> Send for Engine<DB> {}
// SAFETY: no `&self` method reaches the library; `&Engine` gives only `&DB`.
unsafe impl<DB: Sync> Sync for Engine<DB> {}

/// Creates an engine over `callbacks` (NULL for in-memory) with `block_hash` serving BLOCKHASH.
fn create(
    options: &Options,
    callbacks: Option<&sys::nevm_state_callbacks>,
    block_hash: sys::nevm_block_hash_fn,
    block_hash_ctx: *mut c_void,
) -> Result<NonNull<sys::nevm_engine>> {
    // SAFETY: nevm_abi_version has no preconditions.
    let version = unsafe { sys::nevm_abi_version() };
    if version != sys::NEVM_ABI_VERSION {
        return Err(Error::new(
            sys::NEVM_ERROR_INTERNAL,
            format!("libnevm has ABI version {version}, nevm-sys was built for {}", sys::NEVM_ABI_VERSION),
        ));
    }
    let fork = match &options.fork {
        Some(fork) => Some(
            CString::new(fork.as_str())
                .map_err(|_| Error::new(sys::NEVM_ERROR_INVALID_ARGUMENT, "the fork name contains a NUL byte"))?,
        ),
        None => None,
    };
    let raw_options = sys::nevm_options {
        fork: fork.as_ref().map_or(ptr::null(), |f| f.as_ptr()),
        chain_id: options.chain_id,
        code_cache_size: options.code_cache_size,
        block_hash,
        block_hash_ctx,
        flags: if options.validate_transactions { 0 } else { sys::NEVM_OPTION_SKIP_TX_VALIDATION },
        reserved: [0; 4],
    };
    let mut engine = ptr::null_mut();
    // SAFETY: valid options and callbacks, read during the call; the callback functions and ctx outlive the engine.
    check(unsafe { sys::nevm_create(&raw_options, callbacks.map_or(ptr::null(), ptr::from_ref), &mut engine) })?;
    NonNull::new(engine).ok_or_else(|| Error::new(sys::NEVM_ERROR_INTERNAL, "nevm_create returned no engine"))
}

impl Engine {
    /// An engine over an empty in-memory state. BLOCKHASH reads zero.
    pub fn new(options: &Options) -> Result<Self> {
        let raw = create(options, None, None, ptr::null_mut())?;
        Ok(Self { raw, bridge: None, _db: PhantomData })
    }
}

impl<DB: Database> Engine<DB> {
    /// An engine that reads accounts, code, storage and block hashes from `db`, and keeps its own writes.
    pub fn with_database(options: &Options, db: DB) -> Result<Self> {
        let bridge = Box::into_raw(Box::new(Bridge { db, failure: None, code: Vec::new() }));
        // SAFETY: Box::into_raw never returns NULL. The engine owns the box and frees it in Drop.
        let bridge = unsafe { NonNull::new_unchecked(bridge) };
        let ctx = bridge.as_ptr().cast::<c_void>();
        let callbacks = sys::nevm_state_callbacks {
            ctx,
            get_account: Some(Callbacks::<DB>::get_account),
            get_storage: Some(Callbacks::<DB>::get_storage),
            get_code: Some(Callbacks::<DB>::get_code),
        };
        match create(options, Some(&callbacks), Some(Callbacks::<DB>::block_hash), ctx) {
            Ok(raw) => Ok(Self { raw, bridge: Some(bridge), _db: PhantomData }),
            Err(error) => {
                // SAFETY: from Box::into_raw above; no engine holds it.
                drop(unsafe { Box::from_raw(bridge.as_ptr()) });
                Err(error)
            }
        }
    }

    /// The bridge, which every database engine has.
    fn bridge(&self) -> NonNull<Bridge<DB>> {
        self.bridge.expect("a database engine has a bridge")
    }

    pub fn database(&self) -> &DB {
        // SAFETY: a live bridge; the library uses it only during `&mut self` calls.
        unsafe { &self.bridge().as_ref().db }
    }

    pub fn database_mut(&mut self) -> &mut DB {
        // SAFETY: as in `database`, and `&mut self` excludes every other borrow.
        unsafe { &mut self.bridge().as_mut().db }
    }
}

impl<DB> Engine<DB> {
    /// The `nevm_engine` handle, for calls through [`sys`]. It stays owned by the engine.
    pub fn as_raw(&self) -> *mut sys::nevm_engine {
        self.raw.as_ptr()
    }

    /// Runs a library call on the engine and maps its status, attaching the failure of a database callback.
    fn invoke(&mut self, call: impl FnOnce(*mut sys::nevm_engine) -> sys::nevm_status) -> Result<()> {
        let status = call(self.raw.as_ptr());
        let result = check(status);
        let Some(bridge) = self.bridge else { return result };
        // SAFETY: the call has returned, so nothing else borrows the bridge.
        let bridge = unsafe { &mut *bridge.as_ptr() };
        drop(mem::take(&mut bridge.code));
        match (bridge.failure.take(), result) {
            (Some(Failure::Panic(panic)), _) => resume_unwind(panic),
            (Some(Failure::Database(source)), Err(mut error)) => {
                error.source = Some(source);
                Err(error)
            }
            (_, result) => result,
        }
    }

    /// Sets the block environment of the following transactions.
    pub fn set_block(&mut self, block: &Block) -> Result<()> {
        let raw = sys::nevm_block {
            number: block.number,
            timestamp: block.timestamp,
            gas_limit: block.gas_limit,
            slot_number: block.slot_number,
            base_fee: block.base_fee.0,
            prev_randao: block.prev_randao.0,
            blob_base_fee: block.blob_base_fee.0,
            coinbase: block.coinbase.0,
        };
        // SAFETY: a live engine and a valid block.
        self.invoke(|engine| unsafe { sys::nevm_set_block(engine, &raw) })
    }

    /// Sets the balance and nonce of an account, creating it if it does not exist.
    pub fn set_account(&mut self, address: Address, balance: U256, nonce: u64) -> Result<()> {
        // SAFETY: a live engine, a 20-byte address and a 32-byte balance.
        self.invoke(|engine| unsafe { sys::nevm_set_account(engine, address.0.as_ptr(), balance.0.as_ptr(), nonce) })
    }

    /// Sets the code of an account, creating it if it does not exist.
    pub fn set_code(&mut self, address: Address, code: &[u8]) -> Result<()> {
        // SAFETY: a live engine, a 20-byte address and code.len() readable bytes.
        self.invoke(|engine| unsafe { sys::nevm_set_code(engine, address.0.as_ptr(), code.as_ptr(), code.len()) })
    }

    /// Sets a storage slot, creating the account if it does not exist; a zero value clears the slot.
    pub fn set_storage(&mut self, address: Address, key: U256, value: U256) -> Result<()> {
        // SAFETY: a live engine, a 20-byte address and 32-byte key and value.
        self.invoke(|engine| unsafe {
            sys::nevm_set_storage(engine, address.0.as_ptr(), key.0.as_ptr(), value.0.as_ptr())
        })
    }

    /// The account as the engine sees it (its own writes, then the database); `None` when it does not exist.
    pub fn account(&mut self, address: Address) -> Result<Option<AccountInfo>> {
        let mut account = sys::nevm_account::default();
        let mut exists = 0;
        // SAFETY: a live engine, a 20-byte address and writable outputs.
        self.invoke(|engine| unsafe { sys::nevm_get_account(engine, address.0.as_ptr(), &mut account, &mut exists) })?;
        Ok((exists != 0).then_some(AccountInfo {
            nonce: account.nonce,
            balance: U256(account.balance),
            code_hash: B256(account.code_hash),
        }))
    }

    /// The value of a storage slot as the engine sees it; zero when unset.
    pub fn storage(&mut self, address: Address, key: U256) -> Result<U256> {
        let mut value = U256::ZERO;
        // SAFETY: a live engine, a 20-byte address, a 32-byte key and a writable 32-byte value.
        self.invoke(|engine| unsafe {
            sys::nevm_get_storage(engine, address.0.as_ptr(), key.0.as_ptr(), value.0.as_mut_ptr())
        })?;
        Ok(value)
    }

    /// Runs a transaction and discards its state changes, as eth_call does: the nonce is not checked, and a
    /// transaction whose fee fields are all zero pays no gas. A rejected transaction is an [`ExecStatus::Invalid`]
    /// result, not an error.
    pub fn call(&mut self, tx: &Tx) -> Result<ExecResult> {
        self.execute(tx, sys::nevm_call)
    }

    /// Runs a transaction validated as in a block (nonce, balance, fee caps, gas limit) and keeps its state changes,
    /// fees included, in the engine.
    pub fn transact(&mut self, tx: &Tx) -> Result<ExecResult> {
        self.execute(tx, sys::nevm_transact)
    }

    fn execute(
        &mut self,
        tx: &Tx,
        run: unsafe extern "C" fn(
            *mut sys::nevm_engine,
            *const sys::nevm_tx,
            *mut *mut sys::nevm_result,
        ) -> sys::nevm_status,
    ) -> Result<ExecResult> {
        let raw = tx.raw();
        let mut result = ptr::null_mut();
        // SAFETY: a live engine, a valid transaction whose data outlives the call, and a writable result.
        self.invoke(|engine| unsafe { run(engine, &raw, &mut result) })?;
        let handle = NonNull::new(result).ok_or_else(|| Error::new(sys::NEVM_ERROR_INTERNAL, "no result handle"))?;
        ResultHandle(handle).read()
    }
}

impl<DB> Drop for Engine<DB> {
    fn drop(&mut self) {
        // SAFETY: the handle came from nevm_create and is destroyed only here.
        let status = unsafe { sys::nevm_destroy(self.raw.as_ptr()) };
        // A failed destroy leaves the engine, and with it the callbacks' ctx, alive: leak the bridge then.
        if let (sys::NEVM_OK, Some(bridge)) = (status, self.bridge) {
            // SAFETY: from Box::into_raw in `with_database`; the engine that used it is gone.
            drop(unsafe { Box::from_raw(bridge.as_ptr()) });
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn u256_is_big_endian() {
        let word = U256::from(0x0102_u64);
        assert_eq!(word.0[30..], [1, 2]);
        assert!(word.0[..30].iter().all(|&b| b == 0));
        assert_eq!(U256::from(u128::MAX).0[..16], [0; 16]);
    }

    #[test]
    fn engines_with_send_databases_are_send_and_sync() {
        fn send_sync<T: Send + Sync>() {}
        send_sync::<Engine>();
        send_sync::<Engine<&mut ()>>();
    }
}
