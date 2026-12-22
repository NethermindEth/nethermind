//! C ABI over Arkiv's own block execution and GolemDB store, for the Nethermind Arkiv plugin.
//!
//! Nothing here re-implements Arkiv. A block is executed by reth's Ethereum block executor driven by
//! `arkiv_reth_executor::ArkivEvmFactory` — the exact executor the `arkiv-reth` node runs — over the same
//! GolemDB store, and committed through `BlockSeals::adopt`, which commits only a branch whose sealed root is
//! the root the block's header carries. The host (Nethermind) owns blocks, receipts, peers and the engine API;
//! this library owns Arkiv's state and its state root.
//!
//! # Memory
//!
//! Every buffer handed out is allocated here and must be returned through [`arkiv_free`]. Every function returns
//! an [`Status`]; on failure the output buffer carries a UTF-8 message instead of a result.
//!
//! # Threads
//!
//! Executions, adoptions and commits of one chain come from one thread at a time: the host's execution lock. The
//! reads [`arkiv_account`], [`arkiv_call`] and [`arkiv_rpc`] may run beside each other and beside all of those and the
//! builds. GolemDB gives every operation its own snapshot, so a read blocks no commit and no commit blocks a read; a
//! read whose commit is no longer the head ends as [`Status::NotOnHead`]. The locks a read shares with the writers (the
//! handle registry, the held and the unchanged blocks) are taken for a lookup and never while the store works. A read
//! seals nothing, so it touches neither the seal registry nor [`sealed`]'s record, which is per thread. A read in
//! progress keeps the pages of its snapshot from being reused, so the store's file can grow meanwhile.

use std::collections::HashMap;
use std::path::Path;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Condvar, LazyLock, Mutex};

use alloy_consensus::{BlockHeader as _, TxReceipt as _};
use alloy_primitives::{Address, B256, Bytes, TxKind, U256};
use alloy_rlp::Decodable;
use alloy_sol_types::SolCall;
use arkiv_golemdb_state::accounts::{CELL_BALANCE, CELL_NONCE, record_key};
use arkiv_interfaces::gas::OpCost;
use arkiv_interfaces::store::{CommitId, ReadTarget, Store, StoreExt};
use arkiv_reth_chainspec::{ArkivChainSpec, ArkivChainSpecParser};
use arkiv_reth_executor::{ARKIV_ADDRESS, ArkivEvmFactory};
use arkiv_reth_statemanager::{BlockSeals, GenesisAccount, HostStore, seed_genesis};
use arkiv_rpc_types::entity::{Projection, entity_data_from};
use reth_cli::chainspec::ChainSpecParser;
use reth_ethereum::chainspec::EthChainSpec;
use reth_ethereum::evm::EthEvmConfig;
use reth_ethereum::evm::revm::State;
use reth_ethereum::evm::revm::db::states::bundle_state::BundleRetention;
use reth_ethereum::evm::revm::db::{CacheDB, EmptyDB};
use reth_ethereum::evm::revm::state::{AccountInfo, Bytecode};
use reth_ethereum::primitives::{Recovered, SealedBlock};
use reth_ethereum::{Block, TransactionSigned};
use reth_evm::ConfigureEvm;
use reth_evm::execute::{BlockExecutionError, BlockExecutor};

pub mod build;
mod sealed;
pub mod snapshot;
mod rpc;
pub mod wire;

#[cfg(test)]
mod manifest_tests;
#[cfg(test)]
mod snapshot_tests;
#[cfg(test)]
mod status_tests;
#[cfg(test)]
mod tests;

/// Outcome of every exported call.
#[repr(i32)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Status {
    Ok = 0,
    /// The block executed, but to a state root other than the one its header carries. Nothing was committed;
    /// the buffer holds the root execution reached.
    StateRootMismatch = 1,
    /// The block is invalid: it does not decode as a block, a transaction was refused or execution failed. Nothing
    /// was committed.
    InvalidBlock = 2,
    /// The store's head is not the one asked for: a block's parent, which it runs on since GolemDB has no rewind, or
    /// the commit of a read.
    NotOnHead = 3,
    /// Bad input from the host.
    BadInput = 4,
    /// A store or internal failure.
    Internal = 5,
    /// The host stopped the work.
    Cancelled = 6,
}

/// What [`Node::execute_block`] does with a block that executes to its header's root.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Apply {
    /// Nothing: the store does not change.
    DryRun,
    /// Commit it: the block becomes the store's head.
    Commit,
    /// Hold it, sealed and uncommitted, until [`Node::adopt`] commits it. A block held at the tip can lose to a
    /// sibling at no cost: the sibling executes over the same head, and whichever block is adopted commits while the
    /// other leaves no trace. Committing first would leave a reorg nothing to do but restore the store from a copy,
    /// since GolemDB has no rewind.
    Hold,
}

/// A block executed with [`Apply::Hold`] and not yet adopted.
#[derive(Clone, Copy)]
struct Held {
    height: u64,
    hash: B256,
    parent: B256,
    root: B256,
    /// Whether its execution sealed a branch; one that changed nothing has none to commit.
    sealed: bool,
}

/// One opened chain: its spec, its store and the executor configuration over them.
pub struct Node {
    spec: Arc<ArkivChainSpec>,
    store: HostStore,
    seals: Arc<BlockSeals>,
    evm_config: EthEvmConfig<ArkivChainSpec, ArkivEvmFactory>,
    /// The genesis allocation as reth's database holds it. reth's own database is never written on an Arkiv node,
    /// so every block's system calls run over exactly this, and so do ours.
    genesis_db: CacheDB<EmptyDB>,
    genesis_hash: B256,
    genesis_root: B256,
    /// Blocks applied since the store's head commit that changed nothing (no transaction Arkiv charged for), in
    /// order. arkiv-reth commits nothing for them, and neither may this (any commit moves GolemDB's root), so they
    /// are held here: the latest is the head the next block builds on. Cleared by the next commit; not persisted, so
    /// after a restart the host re-applies them from the store's head block, which costs nothing.
    unchanged_blocks: Mutex<Vec<B256>>,
    /// Blocks executed over the head and held for [`Node::adopt`]; their sealed branches sit in `seals`.
    held: Mutex<Vec<Held>>,
    reads: ReadSlots,
}

impl Node {
    pub fn open(genesis_json: &str, directory: Option<&Path>) -> eyre::Result<Self> {
        let file_spec = ArkivChainSpecParser::parse(genesis_json)?;
        let config = golemdb_config(&file_spec)?;
        let accounts = || GenesisAccount::from_alloc(&file_spec.genesis().alloc);

        // Block 0 carries GolemDB's root over the genesis accounts, computed in memory exactly as arkiv-reth does
        // before any store opens, so the genesis hash is known before the store is tagged with it.
        let genesis_root = {
            let memory: HostStore = Arc::new(arkiv_golemdb::GolemDbStore::open_memory(&config)?);
            let commit = seed_genesis(&memory, [0; 32], accounts())
                .map_err(|e| eyre::eyre!("seed the in-memory genesis: {e:?}"))?
                .ok_or_else(|| eyre::eyre!("the in-memory store already had a genesis"))?;
            B256::from(memory.commit_hash(commit).map_err(|e| eyre::eyre!("genesis root: {e:?}"))?)
        };
        let spec = Arc::new(Arc::unwrap_or_clone(file_spec.clone()).with_genesis_state_root(genesis_root));
        let genesis_hash = spec.genesis_hash();

        let opened: HostStore = match directory {
            // Archive history cannot come from GolemDB v1.0.0, which reads at its head only; the host keeps it.
            Some(directory) => Arc::new(
                arkiv_golemdb::GolemDbStore::open(directory, &config, Some(arkiv_golemdb::PruningConfig::new(0)))
                    .map_err(|e| eyre::eyre!("open GolemDB at {}: {e}", directory.display()))?,
            ),
            None => Arc::new(arkiv_golemdb::GolemDbStore::open_memory(&config)?),
        };
        // Seen through `SealWatch`, so a held block's sealed branch can be read before it commits.
        let store: HostStore = Arc::new(sealed::SealWatch(opened));
        if store.head() == CommitId::GENESIS {
            seed_genesis(&store, genesis_hash.0, accounts()).map_err(|e| eyre::eyre!("seed genesis: {e:?}"))?;
        }
        let tagged = store
            .commit_by_tag(genesis_hash.0)
            .map_err(|e| eyre::eyre!("read the store's genesis: {e:?}"))?
            .ok_or_else(|| eyre::eyre!("the Arkiv store holds another chain (no commit is tagged {genesis_hash})"))?;
        let stored_root = store.commit_hash(tagged).map_err(|e| eyre::eyre!("genesis root: {e:?}"))?;
        eyre::ensure!(stored_root == genesis_root.0, "the store's genesis root is not this chain's");

        let seals = Arc::new(BlockSeals::new());
        let evm_config =
            EthEvmConfig::new_with_evm_factory(spec.clone(), ArkivEvmFactory::new(store.clone(), seals.clone(), OpCost::FromStore));
        let genesis_db = genesis_database(&spec);
        Ok(Self { spec, store, seals, evm_config, genesis_db, genesis_hash, genesis_root, unchanged_blocks: Mutex::default(), held: Mutex::default(), reads: ReadSlots::default() })
    }

    /// The head: the store's head commit number, the latest block applied (the block that commit is tagged with,
    /// or an unchanged block applied since) and the state root.
    pub fn head(&self) -> eyre::Result<(u64, B256, B256)> {
        let (commit, latest, root, _) = self.head_and_tag()?;
        Ok((commit, latest, root))
    }

    /// [`Node::head`], and the block the head commit itself is tagged with: what the store's files hold, and so what
    /// a copy of them reopens at. Unchanged blocks are kept in memory only, so after one this is older than the latest.
    pub fn head_and_tag(&self) -> eyre::Result<(u64, B256, B256, B256)> {
        let head = self.store.head();
        let tag = B256::from(self.store.tag_of(head).map_err(|e| eyre::eyre!("tag_of: {e:?}"))?.unwrap_or_default());
        let root = self.store.commit_hash(head).map_err(|e| eyre::eyre!("commit_hash: {e:?}"))?;
        let latest = self.unchanged_blocks.lock().expect("unchanged blocks poisoned").last().copied().unwrap_or(tag);
        Ok((head.0, latest, B256::from(root), tag))
    }

    /// Execute `block` on the store's head and, when the root it reaches is the header's, apply it as `apply` says.
    ///
    /// A block Arkiv charges nothing for (no transaction; Arkiv's own blocks always carry the protocol purge) leaves
    /// no sealed state. arkiv-reth then takes the header's root as it is and commits nothing; so does this, and the
    /// block becomes the head the next one builds on (see `unchanged_blocks`).
    ///
    /// The result reports the accounts and entities the block wrote as the block's own state holds them: its sealed
    /// branch, which is what commits, so a held block reports the same as a committed one.
    ///
    /// A dry run seals into a registry of its own, so several may run at once.
    pub fn execute_block(&self, block: Block, senders: Vec<Address>, apply: Apply) -> Result<wire::BlockResult, (Status, String)> {
        let header = &block.header;
        let (_, head_tag, _) = self.head().map_err(internal)?;
        if head_tag != header.parent_hash {
            return Err((
                Status::NotOnHead,
                format!("block {} builds on {}, the store's head is {head_tag}", header.number, header.parent_hash),
            ));
        }
        if senders.len() != block.body.transactions.len() {
            return Err((Status::BadInput, "one sender per transaction".into()));
        }
        let sealed = SealedBlock::seal_slow(block);
        let height = sealed.header().number();
        let expected_root = sealed.header().state_root();
        let recovered: Vec<Recovered<TransactionSigned>> =
            sealed.body().transactions.iter().zip(&senders).map(|(tx, sender)| Recovered::new_unchecked(tx.clone(), *sender)).collect();

        // A dry run seals into a registry of its own: its branch goes with it, and no other execution's seal does.
        let evm_config = if apply == Apply::DryRun {
            EthEvmConfig::new_with_evm_factory(self.spec.clone(), ArkivEvmFactory::new(self.store.clone(), Arc::new(BlockSeals::new()), OpCost::FromStore))
        } else {
            self.evm_config.clone()
        };
        sealed::clear_last_sealed();
        let mut state = State::builder().with_database(self.genesis_db.clone()).with_bundle_update().build();
        let execution = {
            let mut executor = match evm_config.executor_for_block(&mut state, &sealed) {
                Ok(executor) => executor,
                Err(error) => match error {},
            };
            let run = (|| {
                executor.apply_pre_execution_changes()?;
                for tx in &recovered {
                    executor.execute_transaction(tx.clone())?;
                }
                executor.finish()
            })();
            match run {
                Ok((evm, result)) => {
                    // `finish` is what seals the block's Arkiv branch, as reth's engine does after execution.
                    let _ = reth_ethereum::evm::primitives::Evm::finish(evm);
                    result
                }
                Err(error) => return Err(block_execution_error(error)),
            }
        };

        // The block's state is the branch this execution sealed, as this thread saw it seal (`sealed.rs`). The registry
        // is not asked: the executor logs a failed seal and goes on, and an earlier candidate with the same senders and
        // nonces at this height would still answer for the block's execution key. Arkiv charges every transaction it
        // executes, so only a block without one seals nothing; arkiv-reth then takes the header's root as it is.
        let fresh = sealed::last_sealed();
        if fresh.is_none() && !recovered.is_empty() {
            return Err((Status::Internal, format!("block {height}: its execution sealed no state")));
        }
        let sealed_root = fresh.map(|(_, root)| B256::from(root));
        let root = sealed_root.unwrap_or(expected_root);
        let mut result = wire::BlockResult {
            state_root: root,
            gas_used: execution.gas_used,
            receipts: execution.receipts.iter().map(wire::Receipt::from).collect(),
            requests_empty: execution.requests.is_empty(),
            accounts: Vec::new(),
            entities: Vec::new(),
        };
        // A branch sealed to another root is never adopted: the next adoption at this height or above drops it.
        if root != expected_root {
            return Err((Status::StateRootMismatch, wire::encode_mismatch(root)));
        }
        if apply == Apply::DryRun {
            return Ok(result);
        }

        // Where the block's state is read: its sealed branch, or the head it left unchanged.
        let target = match fresh {
            Some((branch, _)) => ReadTarget::Branch(branch),
            None => ReadTarget::Commit(self.store.head()),
        };
        result.accounts = written_accounts(&self.store, target, &mut state)?;
        for entity_key in touched_entities(&sealed, &execution.receipts) {
            let snapshot = arkiv_interfaces::entity_records::read::<_, arkiv_reth_rpc::store_reads::ReadError>(&*self.store, target, entity_key.0)
                .map_err(|e| (Status::Internal, format!("reading entity {entity_key} failed: {e}")))?
                .map(|entity| serde_json::to_vec(&entity_data_from(entity, &Projection::all())).expect("entity data serialises"));
            result.entities.push((entity_key, snapshot));
        }

        self.held.lock().expect("held blocks poisoned").push(Held {
            height,
            hash: sealed.hash(),
            parent: sealed.header().parent_hash,
            root,
            sealed: sealed_root.is_some(),
        });
        if apply == Apply::Commit {
            self.adopt(sealed.hash())?;
        }
        Ok(result)
    }

    /// Commit held block `hash`: it becomes the store's head, and every other block held at its height or below is
    /// dropped. [`Status::NotOnHead`] when the block is not held over the current head (never executed with
    /// [`Apply::Hold`], dropped by an earlier adoption, or held before a restart); the host then executes it again.
    pub fn adopt(&self, hash: B256) -> Result<(), (Status, String)> {
        let (_, head_tag, _) = self.head().map_err(internal)?;
        // Not held while the store commits: a call at a held block takes this lock too.
        let held = self.held.lock().expect("held blocks poisoned").iter().find(|b| b.hash == hash).copied();
        let Some(Held { height, root, parent, sealed, .. }) = held else {
            return Err((Status::NotOnHead, format!("block {hash} is not held")));
        };
        if parent != head_tag {
            return Err((Status::NotOnHead, format!("block {hash} is held over {parent}, the store's head is {head_tag}")));
        }
        let drop_held = || self.held.lock().expect("held blocks poisoned").retain(|b| b.height > height);
        if sealed {
            let committed = self
                .seals
                .adopt(&self.store, height, hash.0, root.0, &[])
                .map_err(|e| (Status::Internal, format!("commit block {height}: {e:?}")))?;
            self.seals.finish_adoption(hash.0);
            if committed.is_none() {
                drop_held();
                return Err((Status::NotOnHead, format!("block {hash}'s sealed state was dropped")));
            }
            self.unchanged_blocks.lock().expect("unchanged blocks poisoned").clear();
        } else {
            // Nothing to commit; still, the losers at this height go, as an adoption drops them. An adoption against a
            // root no candidate has drops every candidate at or below `height` and commits nothing.
            let _ = self.seals.adopt(&self.store, height, [0xff; 32], [0xff; 32], &[]);
            self.seals.finish_adoption(hash.0);
            self.unchanged_blocks.lock().expect("unchanged blocks poisoned").push(hash);
        }
        drop_held();
        Ok(())
    }

    /// The store's head commit.
    pub(crate) fn store_head(&self) -> CommitId {
        self.store.head()
    }

    /// Run `read` at `commit`, or fail with [`Status::NotOnHead`] when the store's head is another commit.
    ///
    /// The store reads at its head only, and a head that moves under a read surfaces in many shapes: an invalid
    /// handle, a refused branch, an error text of the executor. The head only ever advances, so a failure is the
    /// read's own exactly when `commit` is still the head after it.
    fn read_at<T, E>(&self, commit: u64, read: impl FnOnce(CommitId) -> Result<T, E>) -> Result<Result<T, E>, (Status, String)> {
        let commit = CommitId(commit);
        let _slot = self.reads.take();
        self.ensure_head(commit)?;
        let answer = read(commit);
        if answer.is_err() {
            self.ensure_head(commit)?;
        }
        Ok(answer)
    }

    fn ensure_head(&self, commit: CommitId) -> Result<(), (Status, String)> {
        match self.store.head() {
            head if head == commit => Ok(()),
            head => Err((Status::NotOnHead, format!("the read is of commit {}, the store's head is {}", commit.0, head.0))),
        }
    }

    /// An account at `commit`, as `eth_getBalance` / `eth_getTransactionCount` answer it.
    pub fn account(&self, commit: u64, address: Address) -> Result<Option<(U256, u64)>, (Status, String)> {
        self.read_at(commit, |at| read_account(&self.store, ReadTarget::Commit(at), address))?.map_err(internal)
    }

    /// An `arkiv_*` JSON-RPC method at `commit`, whose block is `head_number`: an object with `result` or `error`.
    pub fn rpc(&self, commit: u64, method: &str, params: &serde_json::Value, head_number: u64) -> Result<serde_json::Value, (Status, String)> {
        Ok(match self.read_at(commit, |at| rpc::dispatch(&self.store, at, method, params, head_number))? {
            Ok(result) => serde_json::json!({ "result": result }),
            Err(error) => serde_json::json!({ "error": error }),
        })
    }

    /// A call that commits nothing (`eth_call`, `eth_estimateGas`), executed by the Arkiv executor at `commit`. A
    /// request carrying a held hash is accepted only for that live held child over this head; the block fields the call
    /// runs under, its number included, are the request's own, which may simulate others (a block override).
    pub fn call(&self, commit: u64, request: &wire::CallRequest) -> Result<wire::CallResult, (Status, String)> {
        self.read_at(commit, |at| self.call_at(at, request))?
    }

    fn call_at(&self, at: CommitId, request: &wire::CallRequest) -> Result<wire::CallResult, (Status, String)> {
        use reth_ethereum::evm::primitives::Evm as _;
        use reth_ethereum::evm::revm::context::TxEnv;

        if let Some(held_hash) = request.held_block_hash {
            let (_, head_tag, _) = self.head().map_err(internal)?;
            let parent = self.held.lock().expect("held blocks poisoned").iter().find(|block| block.hash == held_hash).map(|block| block.parent);
            if parent != Some(head_tag) {
                return Err((Status::NotOnHead, format!("block {held_hash} is not held over {head_tag}")));
            }
        }

        let mut header = self.spec.genesis_header().clone();
        header.number = request.block_number;
        header.timestamp = request.timestamp;
        header.base_fee_per_gas = Some(request.base_fee);
        header.gas_limit = request.block_gas_limit;
        header.beneficiary = request.beneficiary;
        let mut env = self.evm_config.evm_env(&header).map_err(|e| (Status::Internal, format!("{e}")))?;
        // What reth sets for eth_call and eth_estimateGas: no base-fee check, no fee charging and no nonce check.
        env.cfg_env.disable_base_fee = true;
        env.cfg_env.disable_fee_charge = true;
        env.cfg_env.disable_nonce_check = true;
        let mut evm = self.evm_config.evm_with_env(State::builder().with_database(self.genesis_db.clone()).build(), env);
        // The executor binds itself to the head it finds as it is created, and refuses to run on any other.
        self.ensure_head(at)?;
        let tx = TxEnv::builder()
            .caller(request.from)
            .kind(request.to.map_or(TxKind::Create, TxKind::Call))
            .data(Bytes::from(request.data.clone()))
            .value(request.value)
            .gas_limit(request.gas)
            .gas_price(request.gas_price)
            .chain_id(Some(self.spec.chain().id()))
            .nonce(request.nonce)
            .build()
            .map_err(|e| (Status::BadInput, format!("{e:?}")))?;
        let outcome = evm.transact_raw(tx);
        match outcome {
            Ok(result) => Ok(wire::CallResult::from_execution(result.result)),
            // The executor refused the call itself (as arkiv-reth's eth_call answers with an error): bad input.
            Err(e) => Err((Status::BadInput, format!("{e}"))),
        }
    }
}

/// How many reads run at once; the others wait. Every store operation takes one of MDBX's reader slots, a little over 100
/// per environment, and an execution that finds none free fails.
const MAX_READS: usize = 64;

#[derive(Default)]
struct ReadSlots {
    taken: Mutex<usize>,
    freed: Condvar,
}

struct ReadSlot<'a>(&'a ReadSlots);

impl ReadSlots {
    fn take(&self) -> ReadSlot<'_> {
        let taken = self.taken.lock().expect("read slots poisoned");
        *self.freed.wait_while(taken, |taken| *taken == MAX_READS).expect("read slots poisoned") += 1;
        ReadSlot(self)
    }
}

impl Drop for ReadSlot<'_> {
    fn drop(&mut self) {
        *self.0.taken.lock().expect("read slots poisoned") -= 1;
        self.0.freed.notify_one();
    }
}

pub(crate) fn internal(e: eyre::Report) -> (Status, String) {
    (Status::Internal, format!("{e:#}"))
}

fn block_execution_error(error: BlockExecutionError) -> (Status, String) {
    let status = match &error {
        BlockExecutionError::Validation(_) => Status::InvalidBlock,
        BlockExecutionError::Internal(_) => Status::Internal,
    };
    (status, error.to_string())
}

/// Every account a block wrote to, with the values `target` (the block's own state) holds, in address order. The
/// executor mirrors each GolemDB balance and nonce write into reth's account diff, so the bundle names them; the values
/// are read from the block's state, which is the only authority on them.
fn written_accounts(store: &HostStore, target: ReadTarget, state: &mut State<CacheDB<EmptyDB>>) -> Result<Vec<wire::Account>, (Status, String)> {
    // Executed transactions sit in the state's transitions until merged; without this the bundle is empty and no
    // account would be reported (reth merges the same way after executing a block).
    state.merge_transitions(BundleRetention::PlainState);
    let bundle = state.take_bundle();
    let mut touched: Vec<Address> = bundle.state.keys().copied().collect();
    touched.sort();
    let mut accounts = Vec::new();
    for address in touched {
        let account = read_account(store, target, address).map_err(|e| (Status::Internal, format!("reading account {address} failed: {e}")))?;
        if let Some((balance, nonce)) = account {
            accounts.push(wire::Account { address, balance, nonce });
        }
    }
    Ok(accounts)
}

/// An account in `target`'s state: its balance and nonce, or `None` when there is no such Ethereum account.
fn read_account(store: &HostStore, target: ReadTarget, address: Address) -> eyre::Result<Option<(U256, u64)>> {
    let record = store.get(target, record_key(address.into_array()), None, None).map_err(|e| eyre::eyre!("{e:?}"))?.into_value();
    let Some(record) = record else { return Ok(None) };
    // As `GolemAccounts::account`: an account is a record with a balance or a nonce, either absent reading zero.
    let balance = record.cell(CELL_BALANCE).map(|c| <[u8; 32]>::try_from(c.value.as_slice())).transpose();
    let nonce = record.cell(CELL_NONCE).map(|c| <[u8; 8]>::try_from(c.value.as_slice())).transpose();
    let (Ok(balance), Ok(nonce)) = (balance, nonce) else { eyre::bail!("malformed account record") };
    if balance.is_none() && nonce.is_none() {
        return Ok(None);
    }
    Ok(Some((balance.map_or(U256::ZERO, U256::from_be_bytes), nonce.map_or(0, u64::from_be_bytes))))
}

/// The entity keys a block touched: the subject of every entity event the Arkiv address logged, and every key a
/// protocol purge named (a purge logs nothing).
fn touched_entities(block: &SealedBlock<Block>, receipts: &[reth_ethereum::Receipt]) -> Vec<B256> {
    let mut keys = Vec::new();
    for receipt in receipts {
        for log in receipt.logs() {
            if log.address == ARKIV_ADDRESS
                && let Some(key) = log.topics().get(1)
            {
                keys.push(*key);
            }
        }
    }
    for tx in &block.body().transactions {
        use alloy_consensus::Transaction as _;
        if tx.to() == Some(ARKIV_ADDRESS)
            && tx.input().starts_with(&arkiv_bindings::protocol::purgeExpiredCall::SELECTOR)
            && let Ok(call) = arkiv_bindings::protocol::purgeExpiredCall::abi_decode_raw(&tx.input()[4..])
        {
            keys.extend(call.entityKeys);
        }
    }
    keys.sort();
    keys.dedup();
    keys
}

/// reth's database on an Arkiv node: the genesis allocation, which it never writes after.
fn genesis_database(spec: &ArkivChainSpec) -> CacheDB<EmptyDB> {
    let mut db = CacheDB::new(EmptyDB::default());
    for (address, account) in &spec.genesis().alloc {
        let code = account.code.clone().map(Bytecode::new_raw);
        let info = AccountInfo {
            balance: account.balance,
            nonce: account.nonce.unwrap_or_default(),
            code_hash: code.as_ref().map_or(reth_ethereum::evm::revm::primitives::KECCAK_EMPTY, |c| c.hash_slow()),
            code,
            ..Default::default()
        };
        db.insert_account_info(*address, info);
        if let Some(storage) = &account.storage {
            for (slot, value) in storage {
                let _ = db.insert_account_storage(*address, U256::from_be_bytes(slot.0), U256::from_be_bytes(value.0));
            }
        }
    }
    db
}

/// GolemDB's settings for the chain, from its genesis file, with Arkiv's segments: `arkiv-reth`'s
/// `golemdb_config`, which is private to its binary. They are part of the state root, so they must be the same.
fn golemdb_config(spec: &ArkivChainSpec) -> eyre::Result<arkiv_golemdb::GolemDbConfig> {
    use arkiv_interfaces::constants::{MAX_ATTRIBUTE_NAME_BYTES, MAX_BYTES_VALUE_LEN, MAX_STR_BYTES};
    use arkiv_interfaces::entity_records::{MAX_RECORD_CELLS, MAX_RECORD_INDEXED_CELLS};
    let limit = |bytes: usize| u32::try_from(bytes).expect("Arkiv's limits fit in u32");
    let limits = arkiv_golemdb::CellLimits {
        max_cell_name_len: limit(MAX_ATTRIBUTE_NAME_BYTES),
        max_str_len: limit(MAX_STR_BYTES),
        max_bytes_len: limit(MAX_BYTES_VALUE_LEN),
    };
    let count = |cells: usize| u64::try_from(cells).expect("Arkiv's limits fit in u64");
    let record_limits =
        arkiv_golemdb::RecordLimits { max_cells: count(MAX_RECORD_CELLS), max_indexed_cells: count(MAX_RECORD_INDEXED_CELLS) };
    let genesis = spec.golemdb().ok_or_else(|| eyre::eyre!("the genesis file has no config.arkiv.golemdb"))?;
    eyre::ensure!(genesis.cell_limits == limits, "config.arkiv.golemdb.cell_limits must be Arkiv's limits, {limits:?}");
    eyre::ensure!(
        genesis.record_limits == record_limits,
        "config.arkiv.golemdb.record_limits must be Arkiv's limits, {record_limits:?}"
    );
    Ok(arkiv_golemdb::GolemDbConfig {
        genesis: genesis.clone(),
        host_schemas: vec![arkiv_reth_chainspec::host_metering_schema()],
        segments: arkiv_reth_statemanager::segments::ALL
            .iter()
            .map(|&(name, columns)| arkiv_golemdb::SegmentSpec { name: name.to_owned(), columns })
            .collect(),
    })
}

// ---------------------------------------------------------------------------------------------------------------
// C ABI
// ---------------------------------------------------------------------------------------------------------------

/// Hand `bytes` to the host. Freed with [`arkiv_free`].
fn give(bytes: Vec<u8>, out_ptr: *mut *mut u8, out_len: *mut usize) {
    let boxed = bytes.into_boxed_slice();
    let len = boxed.len();
    let ptr = Box::into_raw(boxed) as *mut u8;
    // SAFETY: the host passes valid out pointers on every call.
    unsafe {
        *out_ptr = ptr;
        *out_len = len;
    }
}

/// # Safety
/// `ptr`/`len` must name `len` readable bytes, or `len` must be zero.
unsafe fn slice<'a>(ptr: *const u8, len: usize) -> &'a [u8] {
    if len == 0 { &[] } else { unsafe { std::slice::from_raw_parts(ptr, len) } }
}

/// Open chains and builds, by the handle the host holds. A handle is a number, not a pointer: one that is unknown,
/// closed or closed twice is refused with [`Status::BadInput`] instead of being dereferenced, and a call in progress
/// keeps its chain alive through a concurrent close.
static NODES: LazyLock<Mutex<HashMap<u64, Arc<Node>>>> = LazyLock::new(Default::default);
static SESSIONS: LazyLock<Mutex<HashMap<u64, Arc<build::BuildSession>>>> = LazyLock::new(Default::default);
static NEXT_HANDLE: AtomicU64 = AtomicU64::new(1);

fn register<T>(registry: &Mutex<HashMap<u64, Arc<T>>>, value: T) -> u64 {
    let handle = NEXT_HANDLE.fetch_add(1, Ordering::Relaxed);
    registry.lock().expect("handle registry poisoned").insert(handle, Arc::new(value));
    handle
}

fn lookup<T>(registry: &Mutex<HashMap<u64, Arc<T>>>, handle: u64) -> Result<Arc<T>, (Status, String)> {
    registry.lock().expect("handle registry poisoned").get(&handle).cloned().ok_or_else(|| (Status::BadInput, format!("unknown or closed handle {handle}")))
}

fn remove<T>(registry: &Mutex<HashMap<u64, Arc<T>>>, handle: u64) -> Option<Arc<T>> {
    registry.lock().expect("handle registry poisoned").remove(&handle)
}

fn guarded(out_ptr: *mut *mut u8, out_len: *mut usize, f: impl FnOnce() -> Result<Vec<u8>, (Status, String)>) -> i32 {
    match std::panic::catch_unwind(std::panic::AssertUnwindSafe(f)) {
        Ok(Ok(bytes)) => {
            give(bytes, out_ptr, out_len);
            Status::Ok as i32
        }
        Ok(Err((status, message))) => {
            give(message.into_bytes(), out_ptr, out_len);
            status as i32
        }
        Err(panic) => {
            let message = panic
                .downcast_ref::<String>()
                .cloned()
                .or_else(|| panic.downcast_ref::<&str>().map(|s| (*s).to_owned()))
                .unwrap_or_else(|| "panic".to_owned());
            give(format!("panic: {message}").into_bytes(), out_ptr, out_len);
            Status::Internal as i32
        }
    }
}

/// The version of this library's C ABI and of the behaviour behind it: the exported calls, their arguments and wire
/// formats, and what each status means. The host refuses a library whose version is not the one it was built for, so
/// any change of these needs another number.
pub const ABI_VERSION: u32 = 4;

/// [`ABI_VERSION`].
#[unsafe(no_mangle)]
pub extern "C" fn arkiv_abi_version() -> u32 {
    ABI_VERSION
}

/// Open a chain from its genesis file (with `config.arkiv.golemdb`) over the GolemDB store in `dir` — created
/// and seeded with genesis when empty. An empty `dir` opens an in-memory store. On success `out_ptr` holds
/// `handle (8 bytes LE) ‖ genesis root (32) ‖ genesis hash (32)`.
///
/// # Safety
/// Pointers must be valid for their lengths.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn arkiv_open(
    genesis: *const u8,
    genesis_len: usize,
    dir: *const u8,
    dir_len: usize,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    let genesis = unsafe { slice(genesis, genesis_len) };
    let dir = unsafe { slice(dir, dir_len) };
    guarded(out_ptr, out_len, || {
        let genesis = std::str::from_utf8(genesis).map_err(|e| (Status::BadInput, format!("genesis: {e}")))?;
        let dir = std::str::from_utf8(dir).map_err(|e| (Status::BadInput, format!("dir: {e}")))?;
        let node = Node::open(genesis, (!dir.is_empty()).then(|| Path::new(dir))).map_err(internal)?;
        let mut out = Vec::with_capacity(72);
        out.extend_from_slice(&0u64.to_le_bytes());
        out.extend_from_slice(node.genesis_root.as_slice());
        out.extend_from_slice(node.genesis_hash.as_slice());
        let handle = register(&NODES, node);
        out[..8].copy_from_slice(&handle.to_le_bytes());
        Ok(out)
    })
}

/// Close a chain: its handle leaves the registry; an unknown or already closed handle is ignored. The close waits for
/// nothing. A call still running on the chain holds a reference of its own until it returns, and a build begun on it
/// one until the build is finished or aborted; the store closes once the last of them ends. Nethermind's `ArkivChain`
/// runs the calls of the builds it opens for block production under the lock it replaces and disposes the store under:
/// disposal aborts the builds it tracks before it closes the chain, and a replacement closes the old handle under that
/// lock and ends that handle's builds as the new store opens.
#[unsafe(no_mangle)]
pub extern "C" fn arkiv_close(handle: u64) {
    drop(remove(&NODES, handle));
}

/// # Safety
/// `ptr`/`len` must be a buffer this library handed out.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn arkiv_free(ptr: *mut u8, len: usize) {
    if !ptr.is_null() {
        drop(unsafe { Box::from_raw(std::ptr::slice_from_raw_parts_mut(ptr, len)) });
    }
}

/// The store's head: `commit (8 LE) ‖ latest block hash (32) ‖ root (32) ‖ the head commit's block hash tag (32)`
/// ([`Node::head_and_tag`]).
///
/// # Safety
/// Out pointers valid.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn arkiv_head(handle: u64, out_ptr: *mut *mut u8, out_len: *mut usize) -> i32 {
    guarded(out_ptr, out_len, || {
        let node = lookup(&NODES, handle)?;
        let (commit, latest, root, tag) = node.head_and_tag().map_err(internal)?;
        let mut out = Vec::with_capacity(8 + 3 * 32);
        out.extend_from_slice(&commit.to_le_bytes());
        out.extend_from_slice(latest.as_slice());
        out.extend_from_slice(root.as_slice());
        out.extend_from_slice(tag.as_slice());
        Ok(out)
    })
}

/// Execute an RLP block whose transactions were sent by `senders` (20 bytes each) and, when its state root matches,
/// apply it as `apply` says: 0 a dry run, 1 commit, 2 hold for [`arkiv_adopt`] ([`Apply`]). The output is
/// [`wire::BlockResult`]'s encoding, or for [`Status::StateRootMismatch`] the root reached. A block that does not
/// decode is [`Status::InvalidBlock`]; a bad handle, sender list or mode is [`Status::BadInput`].
///
/// # Safety
/// Pointers valid for their lengths.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn arkiv_execute_block(
    handle: u64,
    block_rlp: *const u8,
    block_len: usize,
    senders: *const u8,
    senders_len: usize,
    apply: i32,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    let block_rlp = unsafe { slice(block_rlp, block_len) };
    let senders = unsafe { slice(senders, senders_len) };
    guarded(out_ptr, out_len, || {
        let node = lookup(&NODES, handle)?;
        if senders.len() % 20 != 0 {
            return Err((Status::BadInput, "senders are 20 bytes each".into()));
        }
        let senders = senders.chunks_exact(20).map(Address::from_slice).collect();
        let apply = match apply {
            0 => Apply::DryRun,
            1 => Apply::Commit,
            2 => Apply::Hold,
            other => return Err((Status::BadInput, format!("apply {other}: 0, 1 or 2"))),
        };
        // A block Arkiv's executor cannot even decode (a field wider than its types, such as a fee cap above
        // 2^128 - 1) is one arkiv-reth refuses as invalid, so it is invalid here too, not the host's mistake.
        let block = Block::decode(&mut &block_rlp[..]).map_err(|e| (Status::InvalidBlock, format!("block rlp: {e}")))?;
        node.execute_block(block, senders, apply).map(|result| result.encode())
    })
}

/// Commit block `hash` (32 bytes), held by [`arkiv_execute_block`]: it becomes the store's head, and every other block
/// held at its height or below is dropped. [`Status::NotOnHead`] when it is not held over the store's head; the host
/// then executes it again. The output is empty.
///
/// # Safety
/// `hash` must be 32 readable bytes, or null.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn arkiv_adopt(handle: u64, hash: *const u8, out_ptr: *mut *mut u8, out_len: *mut usize) -> i32 {
    let hash = (!hash.is_null()).then(|| B256::from_slice(unsafe { slice(hash, 32) }));
    guarded(out_ptr, out_len, || {
        let node = lookup(&NODES, handle)?;
        let hash = hash.ok_or_else(|| (Status::BadInput, "null hash".into()))?;
        node.adopt(hash).map(|()| Vec::new())
    })
}

/// An account at `commit`, the store's head as the host saw it: `exists (1) ‖ balance (32 BE) ‖ nonce (8 LE)`.
/// [`Status::NotOnHead`] when the head is another commit by the time the read ends without an answer.
///
/// # Safety
/// `address` must be 20 readable bytes, or null.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn arkiv_account(handle: u64, commit: u64, address: *const u8, out_ptr: *mut *mut u8, out_len: *mut usize) -> i32 {
    let address = (!address.is_null()).then(|| Address::from_slice(unsafe { slice(address, 20) }));
    guarded(out_ptr, out_len, || {
        let node = lookup(&NODES, handle)?;
        let address = address.ok_or_else(|| (Status::BadInput, "no address".to_owned()))?;
        let account = node.account(commit, address)?;
        let mut out = vec![u8::from(account.is_some())];
        let (balance, nonce) = account.unwrap_or_default();
        out.extend_from_slice(&balance.to_be_bytes::<32>());
        out.extend_from_slice(&nonce.to_le_bytes());
        Ok(out)
    })
}

/// A non-committing call at `commit`, as [`arkiv_account`] reads; request and response are JSON (see
/// [`wire::CallRequest`]).
///
/// # Safety
/// Pointers valid for their lengths.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn arkiv_call(handle: u64, commit: u64, request: *const u8, request_len: usize, out_ptr: *mut *mut u8, out_len: *mut usize) -> i32 {
    let request = unsafe { slice(request, request_len) };
    guarded(out_ptr, out_len, || {
        let node = lookup(&NODES, handle)?;
        let request: wire::CallRequest = serde_json::from_slice(request).map_err(|e| (Status::BadInput, format!("{e}")))?;
        node.call(commit, &request).map(|r| serde_json::to_vec(&r).expect("call result serialises"))
    })
}

/// An `arkiv_*` JSON-RPC method at `commit`, as [`arkiv_account`] reads. `params` is the JSON params array,
/// `head_number` the number of that commit's block. The output is a JSON object with either `result` or `error`.
///
/// # Safety
/// Pointers valid for their lengths.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn arkiv_rpc(
    handle: u64,
    commit: u64,
    method: *const u8,
    method_len: usize,
    params: *const u8,
    params_len: usize,
    head_number: u64,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    let method = unsafe { slice(method, method_len) };
    let params = unsafe { slice(params, params_len) };
    guarded(out_ptr, out_len, || {
        let node = lookup(&NODES, handle)?;
        let method = std::str::from_utf8(method).map_err(|e| (Status::BadInput, format!("{e}")))?;
        let params: serde_json::Value =
            if params.is_empty() { serde_json::Value::Array(vec![]) } else { serde_json::from_slice(params).map_err(|e| (Status::BadInput, format!("{e}")))? };
        node.rpc(commit, method, &params, head_number).map(|answer| serde_json::to_vec(&answer).expect("json"))
    })
}

/// The purge keys for block `block` (see [`Node::purge_keys`]): 32 bytes each.
///
/// # Safety
/// Out pointers valid.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn arkiv_purge_keys(handle: u64, block: u64, out_ptr: *mut *mut u8, out_len: *mut usize) -> i32 {
    guarded(out_ptr, out_len, || Ok(lookup(&NODES, handle)?.purge_keys(block)?.into_iter().flat_map(|k| k.0).collect()))
}

/// Open a block build over the RLP header of the block to build (see [`Node::build_begin`]). Output: the session
/// handle (8 bytes LE), for [`arkiv_build_apply`], then [`arkiv_build_finish`] or [`arkiv_build_abort`].
///
/// # Safety
/// Pointers valid for their lengths.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn arkiv_build_begin(handle: u64, header_rlp: *const u8, header_len: usize, out_ptr: *mut *mut u8, out_len: *mut usize) -> i32 {
    let header_rlp = unsafe { slice(header_rlp, header_len) };
    guarded(out_ptr, out_len, || {
        let node = lookup(&NODES, handle)?;
        let header = alloy_consensus::Header::decode(&mut &header_rlp[..]).map_err(|e| (Status::BadInput, format!("header rlp: {e}")))?;
        let session = register(&SESSIONS, node.build_begin(header)?);
        Ok(session.to_le_bytes().to_vec())
    })
}

/// Apply one EIP-2718 transaction from `sender` (20 bytes) to an open build. Output: its receipt
/// ([`wire::Receipt::encode_into`]), or with [`Status::InvalidBlock`] the reason Arkiv's executor refused it (or could
/// not decode it) — the build goes on without it. An error in the arguments (an unknown session, no sender) is reported
/// before the request reaches any build; an open build stays open after a missing sender. Any other status from the
/// build itself is fatal: the build
/// is over (see [`build::BuildSession::apply`]). The host aborts the build on an error of its own.
///
/// # Safety
/// Pointers valid for their lengths.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn arkiv_build_apply(session: u64, tx: *const u8, tx_len: usize, sender: *const u8, out_ptr: *mut *mut u8, out_len: *mut usize) -> i32 {
    let tx = unsafe { slice(tx, tx_len) };
    let sender = (!sender.is_null()).then(|| Address::from_slice(unsafe { slice(sender, 20) }));
    guarded(out_ptr, out_len, || {
        let session = lookup(&SESSIONS, session)?;
        let sender = sender.ok_or_else(|| (Status::BadInput, "no sender".to_owned()))?;
        use alloy_eips::eip2718::Decodable2718;
        let tx = TransactionSigned::decode_2718(&mut &tx[..]).map_err(|e| (Status::InvalidBlock, format!("transaction: {e}")))?;
        let receipt = session.apply(tx, sender)?;
        let mut out = Vec::new();
        receipt.encode_into(&mut out);
        Ok(out)
    })
}

/// Finish and free a build. Output: [`wire::BlockResult`]'s encoding, whose root the block's header must carry; it lists
/// no accounts and no entities, which the block's execution reports.
///
/// # Safety
/// Out pointers valid.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn arkiv_build_finish(session: u64, out_ptr: *mut *mut u8, out_len: *mut usize) -> i32 {
    guarded(out_ptr, out_len, move || {
        let session = remove(&SESSIONS, session).ok_or_else(|| (Status::BadInput, format!("unknown or finished build {session}")))?;
        let session = Arc::try_unwrap(session).map_err(|_| (Status::BadInput, "the build is still applying a transaction".to_owned()))?;
        session.finish().map(|r| r.encode())
    })
}

/// Abandon a build; nothing it applied is kept. An unknown or finished build is ignored.
#[unsafe(no_mangle)]
pub extern "C" fn arkiv_build_abort(session: u64) {
    drop(remove(&SESSIONS, session));
}

/// Write the state of the GolemDB store in `dir` to the new file `file`, and sync it. `dir` holds a copy of
/// `mdbx.dat` that nothing else has open. A failure may leave an unfinished file. Output: `commit (8 LE) ‖ state root
/// (32) ‖ rows (8 LE) ‖ bytes (8 LE)`.
///
/// `control` is null, or two values both sides access atomically: the host sets the first to non-zero to stop the
/// work ([`Status::Cancelled`]), and reads the rows done so far from the second.
///
/// # Safety
/// Pointers must be valid for their lengths, and `control` for the whole call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn arkiv_export_state(
    dir: *const u8,
    dir_len: usize,
    file: *const u8,
    file_len: usize,
    control: *mut i64,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    let (dir, file) = unsafe { (slice(dir, dir_len), slice(file, file_len)) };
    let control = unsafe { snapshot::Control::from_ptr(control) };
    guarded(out_ptr, out_len, || snapshot::export(Path::new(text(dir)?), Path::new(text(file)?), control))
}

fn text(bytes: &[u8]) -> Result<&str, (Status, String)> {
    std::str::from_utf8(bytes).map_err(|e| (Status::Internal, format!("an argument is not UTF-8: {e}")))
}

/// Create in `dir`, which must be missing or empty, the store of `genesis` with the state in `file`, as the block
/// `hash` (32 bytes) left it. The state is accepted only when the root computed from it is `state_root` (32 bytes):
/// [`Status::BadInput`] means that the file is not that state. After any failure `dir` does not open as a store.
/// `control` is as for [`arkiv_export_state`], but a row counts each time it is read and each time it is written, which
/// is several times for most.
/// Output: `commit (8 LE)`, then every account as `address (20) ‖ balance (32 BE) ‖ nonce (8 LE)`.
///
/// # Safety
/// Pointers must be valid for their lengths, and `control` for the whole call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn arkiv_import_state(
    genesis: *const u8,
    genesis_len: usize,
    file: *const u8,
    file_len: usize,
    dir: *const u8,
    dir_len: usize,
    hash: *const u8,
    state_root: *const u8,
    control: *mut i64,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    let (genesis, file, dir) = unsafe { (slice(genesis, genesis_len), slice(file, file_len), slice(dir, dir_len)) };
    let (hash, state_root) = unsafe { (B256::from_slice(slice(hash, 32)), B256::from_slice(slice(state_root, 32))) };
    let control = unsafe { snapshot::Control::from_ptr(control) };
    guarded(out_ptr, out_len, || snapshot::import(text(genesis)?, Path::new(text(file)?), Path::new(text(dir)?), hash, state_root, control))
}
