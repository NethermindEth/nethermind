//! Building a block, as `arkiv-reth`'s payload builder does (`arkiv-reth-payload-builder`): the protocol purge first,
//! then candidate transactions one at a time, each either taken or refused by Arkiv's executor, and the branch sealed
//! for its root without being committed — the block is committed when it comes back for import, like any other.
//!
//! The session lives on its own thread: reth's block executor borrows its state for the whole block, and the host
//! applies transactions across separate calls.

use std::sync::{Arc, mpsc};
use std::thread;

use alloy_primitives::{Address, B256};
use arkiv_bindings::{MAX_PURGE_KEYS, PURGE_GAS_LIMIT};
use arkiv_interfaces::gas::{OpCost, purge_cost};
use arkiv_interfaces::entity::AttributeType;
use arkiv_interfaces::query::{AnnotKey, AnnotVal, BuiltIn, Direction, OrderBy, Query, ValueRange};
use arkiv_interfaces::store::Sort;
use arkiv_reth_executor::ArkivEvmFactory;
use arkiv_reth_rpc::store_reads;
use arkiv_reth_statemanager::{BlockSeals, ExecutionKey};
use reth_ethereum::evm::EthEvmConfig;
use reth_ethereum::evm::revm::State;
use reth_ethereum::primitives::{Recovered, SealedBlock};
use reth_ethereum::{Block, TransactionSigned};
use reth_evm::ConfigureEvm;
use reth_evm::execute::{BlockExecutionError, BlockExecutor, BlockValidationError};

use crate::{Node, Status, wire};

impl Node {
    /// The keys the purge of block `block` names: entities expired by then (`expiresAt ≤ block`), oldest expiry
    /// first and by key within one expiry, at most `MAX_PURGE_KEYS`, stopping before their purge cost would pass
    /// `PURGE_GAS_LIMIT` — the order and bounds of `arkiv-reth`'s chain pruning map. Read from GolemDB's own index at
    /// the head, which must be the block's parent.
    ///
    /// A sorted query reads the sort cell of every entity it matches, so the backlog is never sorted as a whole. The
    /// expiry at which the keys run out (or `block`) is found by counting, which reads no entity, only the index's bitmap
    /// of each expiry counted. That bounds the rest: the fewer than `MAX_PURGE_KEYS` entities that expire before it are
    /// read, and of those that expire at it one key each.
    pub fn purge_keys(&self, block: u64) -> Result<Vec<B256>, (Status, String)> {
        const CAP: u64 = MAX_PURGE_KEYS as u64;
        let at = self.store_head();
        let failed = |e| (Status::Internal, format!("expired entities: {e}"));
        let expiring = |first, last| Query::Between {
            key: AnnotKey::BuiltIn(BuiltIn::ExpiresAt),
            bounds: ValueRange::new(AnnotVal::U64(first), AnnotVal::U64(last)).expect("two bounds of one type"),
        };
        let count = |first, last| store_reads::count(&*self.store, at, &expiring(first, last)).map_err(failed);
        let read = |first, last, order: Option<&Sort>| {
            store_reads::query(&*self.store, at, &expiring(first, last), order, 0, CAP, false).map(|page| page.entities).map_err(failed)
        };

        let (mut first, mut last, mut earlier) = (0, block, 0);
        while first < last {
            let middle = first + (last - first) / 2;
            let expiring = count(first, middle)?;
            if earlier + expiring >= CAP {
                last = middle;
            } else {
                earlier += expiring;
                first = middle + 1;
            }
        }
        let by_key = Sort::from(&OrderBy { key: AnnotKey::BuiltIn(BuiltIn::Key), attr_type: AttributeType::EntityKey, direction: Direction::Ascending });
        let mut candidates = read(last, last, Some(&by_key))?;
        if earlier > 0 {
            candidates.extend(read(0, last - 1, None)?);
        }
        candidates.sort_by_key(|entity| (entity.expires_at, B256::from(entity.key)));
        candidates.truncate(MAX_PURGE_KEYS);

        let mut keys = Vec::new();
        let mut gas = 0u64;
        for (key, indexed) in candidates.iter().map(|entity| (B256::from(entity.key), entity.indexed_attribute_count())) {
            let next = gas.saturating_add(purge_cost(indexed));
            if next > PURGE_GAS_LIMIT {
                break;
            }
            gas = next;
            keys.push(key);
        }
        Ok(keys)
    }

    /// Open a build of the block `header` describes (its parent must be the store's head). The header's own roots are
    /// ignored; its number, time, beneficiary, base fee, gas limit, randomness and beacon root set the block's
    /// environment.
    pub fn build_begin(&self, header: alloy_consensus::Header) -> Result<BuildSession, (Status, String)> {
        let (_, head_tag, head_root) = self.head().map_err(crate::internal)?;
        if head_tag != header.parent_hash {
            return Err((Status::NotOnHead, format!("block {} builds on {}, the store's head is {head_tag}", header.number, header.parent_hash)));
        }
        // The session seals into a registry of its own: discarding its branch must not touch another build's at the
        // same height (the node's registry drops every candidate at a height when one is adopted or discarded).
        let seals = Arc::new(BlockSeals::new());
        let evm_config =
            EthEvmConfig::new_with_evm_factory(self.spec.clone(), ArkivEvmFactory::new(self.store.clone(), seals.clone(), OpCost::FromStore));
        let genesis_db = self.genesis_db.clone();
        let (commands, inbox) = mpsc::channel::<Command>();
        let (ready_tx, ready_rx) = mpsc::channel::<Result<(), String>>();
        let worker = thread::Builder::new()
            .name("arkiv-build".into())
            .spawn(move || {
                let height = header.number;
                let block = SealedBlock::seal_slow(Block {
                    header,
                    body: reth_ethereum::BlockBody { transactions: vec![], ommers: vec![], withdrawals: Some(Default::default()) },
                });
                let mut state = State::builder().with_database(genesis_db).with_bundle_update().build();
                let mut executor = match evm_config.executor_for_block(&mut state, &block) {
                    Ok(executor) => executor,
                    Err(e) => return drop(ready_tx.send(Err(format!("{e}")))),
                };
                if let Err(e) = executor.apply_pre_execution_changes() {
                    return drop(ready_tx.send(Err(format!("{e}"))));
                }
                let _ = ready_tx.send(Ok(()));
                let mut taken: Vec<(Address, u64)> = Vec::new();
                while let Ok(command) = inbox.recv() {
                    match command {
                        Command::Apply(tx, sender, reply) => {
                            let nonce = alloy_consensus::Transaction::nonce(&tx);
                            let outcome = executor.execute_transaction(Recovered::new_unchecked(tx, sender));
                            let answer = match outcome {
                                Ok(_) => {
                                    taken.push((sender, nonce));
                                    Ok(wire::Receipt::from(executor.receipts().last().expect("a receipt per transaction")))
                                }
                                Err(e) => Err(apply_error(e)),
                            };
                            let fatal = matches!(answer, Err((status, _)) if status != Status::InvalidBlock);
                            let _ = reply.send(answer);
                            if fatal {
                                // Not the candidate's fault, so not a skip: the build is over, nothing of it is kept.
                                return;
                            }
                        }
                        Command::Finish(reply) => {
                            let answer = match executor.finish() {
                                Ok((evm, result)) => {
                                    // Seals the block's branch; nothing is committed.
                                    let _ = reth_ethereum::evm::primitives::Evm::finish(evm);
                                    let key = ExecutionKey::new(height, taken.iter().map(|(s, n)| (s.into_array(), *n)).collect());
                                    // Nothing charged leaves no seal and the parent's state as it was.
                                    match seals.root_of(&key).map(B256::from).or(taken.is_empty().then_some(head_root)) {
                                        Some(root) => Ok(wire::BlockResult {
                                            state_root: root,
                                            gas_used: result.gas_used,
                                            receipts: result.receipts.iter().map(wire::Receipt::from).collect(),
                                            requests_empty: result.requests.is_empty(),
                                            accounts: Vec::new(),
                                            entities: Vec::new(),
                                        }),
                                        None => Err((Status::Internal, "the built block's Arkiv state was not sealed".to_owned())),
                                    }
                                }
                                Err(e) => Err(crate::block_execution_error(e)),
                            };
                            // The session's registry, and the sealed branch in it, is dropped as the thread ends:
                            // nothing is committed.
                            let _ = reply.send(answer);
                            return;
                        }
                    }
                }
                // Dropped without finishing: the executor, its branch and the session's registry go with it.
            })
            .map_err(|e| (Status::Internal, format!("spawn the build thread: {e}")))?;
        match ready_rx.recv() {
            Ok(Ok(())) => Ok(BuildSession { commands, worker: Some(worker) }),
            Ok(Err(e)) => Err((Status::InvalidBlock, e)),
            Err(_) => Err((Status::Internal, "the build thread ended before starting".into())),
        }
    }
}

enum Command {
    Apply(TransactionSigned, Address, mpsc::Sender<Result<wire::Receipt, (Status, String)>>),
    Finish(mpsc::Sender<Result<wire::BlockResult, (Status, String)>>),
}

/// What an executor error on a candidate means for the build, as reth's payload builder reads it: a transaction the
/// executor refuses, or one over the block's remaining gas, is skipped ([`Status::InvalidBlock`]) and the build goes
/// on; any other error is a local failure ([`Status::Internal`]) that ends the build.
fn apply_error(error: BlockExecutionError) -> (Status, String) {
    let status = match &error {
        BlockExecutionError::Validation(BlockValidationError::InvalidTx { .. } | BlockValidationError::TransactionGasLimitMoreThanAvailableBlockGas { .. }) => {
            Status::InvalidBlock
        }
        _ => Status::Internal,
    };
    (status, error.to_string())
}

/// An open block build; see [`Node::build_begin`].
pub struct BuildSession {
    commands: mpsc::Sender<Command>,
    worker: Option<thread::JoinHandle<()>>,
}

impl BuildSession {
    /// Apply `tx` from `sender`: its receipt when Arkiv's executor takes it; [`Status::InvalidBlock`] and the reason
    /// when it refuses it, and the build goes on without it; any other status when the build failed and is over.
    pub fn apply(&self, tx: TransactionSigned, sender: Address) -> Result<wire::Receipt, (Status, String)> {
        let (reply, answer) = mpsc::channel();
        self.commands.send(Command::Apply(tx, sender, reply)).map_err(|_| ended("has ended"))?;
        answer.recv().map_err(|_| ended("thread ended"))?
    }

    /// Finish the block: post-execution changes, then the seal. The result carries the root the header must carry.
    pub fn finish(mut self) -> Result<wire::BlockResult, (Status, String)> {
        let (reply, answer) = mpsc::channel();
        self.commands.send(Command::Finish(reply)).map_err(|_| ended("has ended"))?;
        let result = answer.recv().map_err(|_| ended("thread ended"))?;
        if let Some(worker) = self.worker.take() {
            let _ = worker.join();
        }
        result
    }
}

impl Drop for BuildSession {
    fn drop(&mut self) {
        // Closing the channel ends the thread, which discards the unsealed branch.
        if let Some(worker) = self.worker.take() {
            let (closed, _) = mpsc::channel();
            self.commands = closed;
            let _ = worker.join();
        }
    }
}

fn ended(what: &str) -> (Status, String) {
    (Status::Internal, format!("the build {what}"))
}
