//! The shim against the live chain's published facts: Rabdi's genesis block, as its public RPC reports it.

use super::*;
use reth_evm::execute::{BlockExecutionError, BlockValidationError};

pub(super) const RABDI_GENESIS: &str = include_str!("../../../Nethermind/Chains/rabdi.json");

/// `eth_getBlockByNumber(0)` on https://rpc.rabdi.db-chain.testnet.arkiv.network.
const RABDI_GENESIS_HASH: &str = "0xa65a2b9e25129f0e8ccdf494dfd66ec744bdf400c806b832b1da86b0b939cbce";
const RABDI_GENESIS_ROOT: &str = "0x18f6f20576ca53378a20d9bf891eae550cdfdbc1473b05fe104e48f61720a9ec";

#[test]
fn rabdi_genesis_is_the_live_chains() {
    let node = Node::open(RABDI_GENESIS, None).unwrap();
    assert_eq!(format!("{}", node.genesis_root), RABDI_GENESIS_ROOT);
    assert_eq!(format!("{}", node.genesis_hash), RABDI_GENESIS_HASH);
    let (commit, tag, root) = node.head().unwrap();
    assert_eq!(commit, CommitId::GENESIS.0 + 1, "genesis is the first commit");
    assert_eq!(tag, node.genesis_hash);
    assert_eq!(root, node.genesis_root);
}

#[test]
fn a_store_reopens_at_its_head() {
    let dir = std::env::temp_dir().join(format!("arkiv-ffi-reopen-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    let first = Node::open(RABDI_GENESIS, Some(&dir)).unwrap();
    let head = first.head().unwrap();
    drop(first);
    let again = Node::open(RABDI_GENESIS, Some(&dir)).unwrap();
    assert_eq!(again.head().unwrap(), head);
    std::fs::remove_dir_all(&dir).unwrap();
}

#[test]
fn a_block_off_the_head_is_refused() {
    let node = Node::open(RABDI_GENESIS, None).unwrap();
    let mut block = Block::default();
    block.header.number = 1;
    block.header.parent_hash = B256::repeat_byte(7);
    let (status, _) = node.execute_block(block, vec![], Apply::Commit).unwrap_err();
    assert_eq!(status, Status::NotOnHead);
}

#[test]
fn ffi_rejects_malformed_blocks_as_invalid_but_bad_handles_as_bad_input() {
    let handle = register(&NODES, Node::open(RABDI_GENESIS, None).unwrap());

    let malformed_block = [0xc0];
    let execute = |handle, senders: &[u8], apply: i32| {
        let mut output_ptr = std::ptr::null_mut();
        let mut output_len = 0;
        let status = unsafe {
            arkiv_execute_block(
                handle,
                malformed_block.as_ptr(),
                malformed_block.len(),
                senders.as_ptr(),
                senders.len(),
                apply,
                &mut output_ptr,
                &mut output_len,
            )
        };
        unsafe { arkiv_free(output_ptr, output_len) };
        status
    };

    let malformed_status = execute(handle, &[], 0);
    let sender_metadata_status = execute(handle, &[0], 0);
    let apply_status = execute(handle, &[], 3);
    let invalid_handle_status = execute(0, &[], 0);
    arkiv_close(handle);

    assert_eq!(malformed_status, Status::InvalidBlock as i32);
    assert_eq!(sender_metadata_status, Status::BadInput as i32);
    assert_eq!(apply_status, Status::BadInput as i32);
    assert_eq!(invalid_handle_status, Status::BadInput as i32);
}

#[test]
fn execution_errors_keep_validation_and_internal_statuses() {
    let (status, message) = super::block_execution_error(BlockExecutionError::Validation(BlockValidationError::msg("validation")));
    assert_eq!(status, Status::InvalidBlock);
    assert_eq!(message, "validation");

    let (status, message) = super::block_execution_error(BlockExecutionError::msg("internal"));
    assert_eq!(status, Status::Internal);
    assert_eq!(message, "internal");
}

#[test]
fn genesis_accounts_are_readable() {
    let node = Node::open(RABDI_GENESIS, None).unwrap();
    let genesis: serde_json::Value = serde_json::from_str(RABDI_GENESIS).unwrap();
    let (address, account) = genesis["alloc"].as_object().unwrap().iter().find(|(_, a)| a["balance"] != "0x0").unwrap();
    let address: Address = address.parse().unwrap();
    let expected: U256 = account["balance"].as_str().unwrap().parse().unwrap();
    assert_eq!(node.account(node.head().unwrap().0, address).unwrap().map(|a| a.0), Some(expected));
}

/// Rabdi blocks 1-700 with their senders, from the plugin tests' fixture (raw RLP, gzipped).
pub(super) fn rabdi_blocks() -> Vec<(Block, Vec<Address>)> {
    use alloy_consensus::transaction::SignerRecoverable;
    let path = concat!(env!("CARGO_MANIFEST_DIR"), "/../../Nethermind/Nethermind.Arkiv.Test/TestData/rabdi-blocks-1-700.rlp.hex.gz");
    let out = std::process::Command::new("gzip").args(["-dc", path]).output().expect("gzip");
    String::from_utf8(out.stdout)
        .unwrap()
        .lines()
        .map(|line| {
            let bytes = alloy_primitives::hex::decode(line).unwrap();
            let block = Block::decode(&mut &bytes[..]).unwrap();
            let senders = block.body.transactions.iter().map(|tx| tx.recover_signer().unwrap()).collect();
            (block, senders)
        })
        .collect()
}

/// Every account a block writes is reported, with GolemDB's values after the block: the account trie the host keeps
/// for historical eth_getBalance / eth_getTransactionCount is built from these.
#[test]
fn a_block_reports_the_accounts_it_wrote() {
    let node = Node::open(RABDI_GENESIS, None).unwrap();
    let mut transfers = 0;
    for (block, senders) in rabdi_blocks() {
        let user_txs = block.body.transactions.len() > 1;
        let result = node.execute_block(block, senders.clone(), Apply::Commit).unwrap();
        if user_txs {
            assert!(!result.accounts.is_empty(), "a block with a user transaction reported no account");
            for sender in &senders[1..] {
                let reported = result.accounts.iter().find(|a| a.address == *sender).expect("each user sender is reported");
                assert_eq!(Some((reported.balance, reported.nonce)), node.account(node.head().unwrap().0, *sender).unwrap());
            }
            transfers += 1;
        }
    }
    assert!(transfers >= 20, "{transfers} blocks with user transactions");
}

/// Building Rabdi's own blocks reproduces them: for every block with a non-empty purge in 1-700, the keys chosen for
/// it are the ones arkiv-reth's builder chose, and applying its transactions one by one through a build session seals
/// the root its header carries — without committing, so the block then imports as usual.
#[test]
fn building_rabdi_blocks_reproduces_their_purge_and_root() {
    use alloy_consensus::Transaction as _;
    use alloy_sol_types::SolCall;
    let node = Node::open(RABDI_GENESIS, None).unwrap();
    let mut checked = 0;
    for (block, senders) in rabdi_blocks() {
        let purge = &block.body.transactions[0];
        let named = arkiv_bindings::protocol::purgeExpiredCall::abi_decode(purge.input()).unwrap().entityKeys;
        if !named.is_empty() {
            assert_eq!(node.purge_keys(block.header.number).unwrap(), named, "purge keys of block {}", block.header.number);

            let session = node.build_begin(block.header.clone()).unwrap();
            for (tx, sender) in block.body.transactions.iter().zip(&senders) {
                session.apply(tx.clone(), *sender).unwrap();
            }
            let built = session.finish().unwrap();
            assert_eq!(built.state_root, block.header.state_root, "built root of block {}", block.header.number);
            assert_eq!(built.gas_used, block.header.gas_used);
            assert_eq!(node.head().unwrap().1, block.header.parent_hash, "a build commits nothing");
            checked += 1;
        }
        node.execute_block(block, senders, Apply::Commit).unwrap();
    }
    assert!(checked >= 3, "{checked} blocks with a non-empty purge");
}

/// `block` with a transaction of `sender` that creates one entity per expiry of `expiries`, in their order, and the root
/// that gives.
fn with_entities(node: &Node, (block, senders): &(Block, Vec<Address>), sender: Address, expiries: &[u64]) -> (Block, Vec<Address>) {
    use alloy_consensus::SignableTransaction as _;
    use arkiv_bindings::{IEntityRegistry::executeCall, Operation};
    let ops = expiries.iter().zip(0..).map(|(&expiry, salt)| Operation::create(salt, expiry, 0, 0, vec![])).collect();
    let create = alloy_consensus::TxEip1559 {
        chain_id: node.spec.chain().id(),
        nonce: node.account(node.store_head().0, sender).unwrap().unwrap().1,
        gas_limit: block.header.gas_limit / 2,
        max_fee_per_gas: 1 << 40,
        max_priority_fee_per_gas: 0,
        to: TxKind::Call(ARKIV_ADDRESS),
        value: U256::ZERO,
        access_list: Default::default(),
        input: executeCall { ops }.abi_encode().into(),
    };
    // Senders are taken as given, so the signature is a placeholder.
    let create = create.into_signed(alloy_primitives::Signature::new(U256::from(1), U256::from(1), false)).into();
    let (mut block, mut senders) = (block.clone(), senders.clone());
    block.body.transactions.push(create);
    senders.push(sender);
    let session = node.build_begin(block.header.clone()).unwrap();
    for (tx, sender) in block.body.transactions.iter().zip(&senders) {
        let receipt = session.apply(tx.clone(), *sender).unwrap();
        assert!(receipt.success, "the transaction of {sender} reverted");
    }
    block.header.state_root = session.finish().unwrap().state_root;
    (block, senders)
}

/// The purge takes the first `MAX_PURGE_KEYS` entities by expiry, then key, whatever the order they were created in and
/// however many of them share the expiry at which it stops.
#[test]
fn a_purge_names_the_oldest_expiries_and_the_lowest_keys_of_the_last_one() {
    use arkiv_bindings::MAX_PURGE_KEYS;
    use arkiv_interfaces::query::Query;
    let block = &rabdi_blocks()[0];
    let genesis: serde_json::Value = serde_json::from_str(RABDI_GENESIS).unwrap();
    let balance = |account: &serde_json::Value| account["balance"].as_str().unwrap().parse::<U256>().unwrap();
    let rich = genesis["alloc"].as_object().unwrap().iter().max_by_key(|(_, account)| balance(account)).unwrap().0.parse().unwrap();
    for groups in [&[(3_000, 3), (2_000, 25), (1_000, 4)][..], &[(2_000, 2), (1_000, 12)], &[(2_000, 5), (1_000, 10)], &[(2_000, 9)]] {
        let node = Node::open(RABDI_GENESIS, None).unwrap();
        let expiries: Vec<u64> = groups.iter().flat_map(|&(expiry, entities)| vec![expiry; entities]).collect();
        let (block, senders) = with_entities(&node, block, rich, &expiries);
        node.execute_block(block, senders, Apply::Commit).unwrap();

        let created = arkiv_reth_rpc::store_reads::query(&*node.store, node.store_head(), &Query::All, None, 0, 100, false).unwrap().entities;
        let created: Vec<(u64, B256)> = created.iter().map(|entity| (entity.expires_at, B256::from(entity.key))).collect();
        assert_eq!(created.iter().map(|entity| entity.0).collect::<Vec<_>>(), expiries, "read in the order of creation");
        assert!(created.windows(2).any(|pair| pair[0].0 == pair[1].0 && pair[0].1 > pair[1].1), "which is not the keys'");
        let mut ordered = created;
        ordered.sort();
        for block in [0, 999, 1_000, 1_999, 2_000, 2_999, 3_000, u64::MAX] {
            let expected: Vec<B256> = ordered.iter().filter(|entity| entity.0 <= block).take(MAX_PURGE_KEYS).map(|entity| entity.1).collect();
            assert_eq!(node.purge_keys(block).unwrap(), expected, "{groups:?}, block {block}");
        }
    }
}

/// A transaction Arkiv's executor refuses is skipped and leaves the build as it was.
#[test]
fn a_refused_transaction_leaves_the_build_untouched() {
    let node = Node::open(RABDI_GENESIS, None).unwrap();
    let blocks = rabdi_blocks();
    let (block, senders) = &blocks[0];
    let session = node.build_begin(block.header.clone()).unwrap();
    // The block's purge from any other sender is refused ("purgeExpired is protocol-only").
    let (status, refused) = session.apply(block.body.transactions[0].clone(), Address::repeat_byte(0x11)).unwrap_err();
    assert_eq!(status, Status::InvalidBlock);
    assert!(refused.contains("protocol-only"));
    session.apply(block.body.transactions[0].clone(), senders[0]).unwrap();
    assert_eq!(session.finish().unwrap().state_root, block.header.state_root);
}

/// Builds of one block run side by side (as overlapping payload builds do): finishing one leaves the others' sealed
/// branches alone, and each reaches the root the header carries.
#[test]
fn concurrent_builds_of_one_block_both_finish() {
    let node = Node::open(RABDI_GENESIS, None).unwrap();
    let blocks = rabdi_blocks();
    let (target, senders) = blocks.iter().find(|(block, _)| block.body.transactions.len() > 1).unwrap().clone();
    for (block, block_senders) in blocks.iter().take_while(|(block, _)| block.header.number < target.header.number) {
        node.execute_block(block.clone(), block_senders.clone(), Apply::Commit).unwrap();
    }

    // Finished at the same moment, many times over: with one registry shared, a session finishing could drop the
    // other's seal between that one sealing and reading its root.
    for _ in 0..50 {
        let sessions: Vec<_> = (0..4).map(|_| node.build_begin(target.header.clone()).unwrap()).collect();
        for session in &sessions {
            for (tx, sender) in target.body.transactions.iter().zip(&senders) {
                session.apply(tx.clone(), *sender).unwrap();
            }
        }
        let barrier = std::sync::Barrier::new(sessions.len());
        std::thread::scope(|scope| {
            for session in sessions {
                let barrier = &barrier;
                scope.spawn(move || {
                    barrier.wait();
                    assert_eq!(session.finish().unwrap().state_root, target.header.state_root);
                });
            }
        });
    }
}

/// A block with no transaction leaves no sealed state (Arkiv charges nothing for it). It is accepted with the
/// state unchanged, as arkiv-reth accepts it, and committed under its own hash, so the next block, empty or not,
/// finds its parent at the head.
#[test]
fn empty_blocks_are_accepted_and_the_chain_continues() {
    let node = Node::open(RABDI_GENESIS, None).unwrap();
    let blocks = rabdi_blocks();
    for (block, senders) in blocks.iter().take(10) {
        node.execute_block(block.clone(), senders.clone(), Apply::Commit).unwrap();
    }
    let (_, _, root) = node.head().unwrap();
    let tenth = blocks[9].0.header.hash_slow();
    assert_eq!(node.head_and_tag().unwrap().3, tenth);
    let empty_after = |parent: &alloy_consensus::Header| {
        let mut header = parent.clone();
        header.parent_hash = parent.hash_slow();
        header.number = parent.number + 1;
        header.timestamp = parent.timestamp + 2;
        header.gas_used = 0;
        header.state_root = root;
        Block { header, body: reth_ethereum::BlockBody { transactions: vec![], ommers: vec![], withdrawals: Some(Default::default()) } }
    };

    let first = empty_after(&blocks[9].0.header);
    assert_eq!(node.execute_block(first.clone(), vec![], Apply::DryRun).unwrap().state_root, root, "a dry run");
    assert_eq!(node.execute_block(first.clone(), vec![], Apply::Commit).unwrap().state_root, root);
    assert_eq!(node.head().unwrap().1, first.header.hash_slow());
    let second = empty_after(&first.header);
    node.execute_block(second.clone(), vec![], Apply::Commit).unwrap();
    let (_, tag, head_root) = node.head().unwrap();
    assert_eq!((tag, head_root), (second.header.hash_slow(), root), "the head names the latest block, its state unchanged");
    let (commit, latest, persisted_root, persisted) = node.head_and_tag().unwrap();
    assert_eq!((commit, latest, persisted_root), node.head().unwrap());
    assert_eq!(persisted, tenth, "the head commit, which a copy of the files reopens at, is still the last block that changed state");

    let session = node.build_begin(empty_after(&second.header).header).unwrap();
    assert_eq!(session.finish().unwrap().state_root, root, "a build with nothing applied keeps the parent's root");
}

/// Executions that do not commit (as block validation without import does) run side by side without dropping each
/// other's seal.
#[test]
fn concurrent_dry_runs_of_one_block_all_finish() {
    let node = Node::open(RABDI_GENESIS, None).unwrap();
    let blocks = rabdi_blocks();
    let (target, senders) = blocks.iter().find(|(block, _)| block.body.transactions.len() > 1).unwrap().clone();
    for (block, block_senders) in blocks.iter().take_while(|(block, _)| block.header.number < target.header.number) {
        node.execute_block(block.clone(), block_senders.clone(), Apply::Commit).unwrap();
    }
    for _ in 0..20 {
        let barrier = std::sync::Barrier::new(4);
        std::thread::scope(|scope| {
            for _ in 0..4 {
                let (node, barrier, target, senders) = (&node, &barrier, &target, &senders);
                scope.spawn(move || {
                    barrier.wait();
                    assert_eq!(node.execute_block(target.clone(), senders.clone(), Apply::DryRun).unwrap().state_root, target.header.state_root);
                });
            }
        });
    }
}

/// Blocks held rather than committed, each adopted once its child arrives (as the host does at the tip), end in
/// the same store, with the same results, as blocks committed one by one.
#[test]
fn held_blocks_adopted_by_their_children_match_committed_ones() {
    let blocks = rabdi_blocks();
    let committed = Node::open(RABDI_GENESIS, None).unwrap();
    let held = Node::open(RABDI_GENESIS, None).unwrap();
    for (block, senders) in &blocks {
        let expected = committed.execute_block(block.clone(), senders.clone(), Apply::Commit).unwrap();
        if block.header.number > 1 {
            held.adopt(block.header.parent_hash).unwrap();
        }
        let result = held.execute_block(block.clone(), senders.clone(), Apply::Hold).unwrap();
        assert_eq!(result.encode(), expected.encode(), "block {}", block.header.number);
    }
    let (_, tag, _) = held.head().unwrap();
    assert_eq!(tag, blocks[blocks.len() - 2].0.header.hash_slow(), "the last block is still held");
    held.adopt(blocks.last().unwrap().0.header.hash_slow()).unwrap();
    assert_eq!(held.head().unwrap(), committed.head().unwrap());
}

/// Two blocks at one height, as a late block and the one that replaces it: both execute over the same head while
/// held, and whichever is adopted commits while the other leaves no trace. No store copy is needed to switch.
#[test]
fn a_held_block_loses_to_its_sibling_at_no_cost() {
    let node = Node::open(RABDI_GENESIS, None).unwrap();
    let blocks = rabdi_blocks();
    let (target, senders) = blocks.iter().find(|(block, _)| block.body.transactions.len() > 1).unwrap().clone();
    for (block, block_senders) in blocks.iter().take_while(|(block, _)| block.header.number < target.header.number) {
        node.execute_block(block.clone(), block_senders.clone(), Apply::Commit).unwrap();
    }
    let parent = node.head().unwrap();

    // The sibling carries the protocol purge alone, its root the one a build of that reaches.
    let session = node.build_begin(target.header.clone()).unwrap();
    session.apply(target.body.transactions[0].clone(), senders[0]).unwrap();
    let mut sibling = target.clone();
    sibling.header.state_root = session.finish().unwrap().state_root;
    sibling.body.transactions.truncate(1);
    assert_ne!(sibling.header.state_root, target.header.state_root);

    node.execute_block(target.clone(), senders.clone(), Apply::Hold).unwrap();
    node.execute_block(sibling.clone(), senders[..1].to_vec(), Apply::Hold).unwrap();
    assert_eq!(node.head().unwrap(), parent, "nothing commits while held");

    node.adopt(sibling.header.hash_slow()).unwrap();
    let (_, tag, root) = node.head().unwrap();
    assert_eq!((tag, root), (sibling.header.hash_slow(), sibling.header.state_root));
    assert_eq!(node.adopt(target.header.hash_slow()).unwrap_err().0, Status::NotOnHead, "the loser went with the adoption");

    // The chain goes on from the sibling.
    let mut child = sibling.clone();
    child.header.parent_hash = sibling.header.hash_slow();
    child.header.number += 1;
    child.header.timestamp += 2;
    child.body.transactions.clear();
    node.execute_block(child.clone(), vec![], Apply::Commit).unwrap();
    assert_eq!(node.head().unwrap().1, child.header.hash_slow());
}

/// An empty block held at the tip loses to its sibling as a block with state does.
#[test]
fn a_held_empty_block_loses_to_its_sibling() {
    let node = Node::open(RABDI_GENESIS, None).unwrap();
    let blocks = rabdi_blocks();
    for (block, senders) in blocks.iter().take(10) {
        node.execute_block(block.clone(), senders.clone(), Apply::Commit).unwrap();
    }
    let parent = node.head().unwrap();
    let empty = |timestamp_step: u64| {
        let mut header = blocks[9].0.header.clone();
        header.parent_hash = blocks[9].0.header.hash_slow();
        header.number += 1;
        header.timestamp += timestamp_step;
        header.gas_used = 0;
        header.state_root = parent.2;
        Block { header, body: reth_ethereum::BlockBody { transactions: vec![], ommers: vec![], withdrawals: Some(Default::default()) } }
    };
    let (first, second) = (empty(2), empty(4));
    node.execute_block(first.clone(), vec![], Apply::Hold).unwrap();
    node.execute_block(second.clone(), vec![], Apply::Hold).unwrap();
    assert_eq!(node.head().unwrap(), parent);
    node.adopt(second.header.hash_slow()).unwrap();
    assert_eq!(node.head().unwrap().1, second.header.hash_slow());
    assert_eq!(node.adopt(first.header.hash_slow()).unwrap_err().0, Status::NotOnHead);
}

#[test]
fn a_call_accepts_only_the_live_held_block() {
    let node = Node::open(RABDI_GENESIS, None).unwrap();
    let (target, senders) = rabdi_blocks().into_iter().next().unwrap();
    let parent = node.head().unwrap();
    node.execute_block(target.clone(), senders, Apply::Hold).unwrap();

    let request = wire::CallRequest {
        from: Address::ZERO,
        to: Some(Address::repeat_byte(0x11)),
        data: vec![],
        value: U256::ZERO,
        gas: target.header.gas_limit,
        gas_price: 0,
        nonce: 0,
        // The block identity comes from the held hash; this is only the call's execution-environment number.
        block_number: target.header.number + 123_456,
        timestamp: target.header.timestamp,
        base_fee: target.header.base_fee_per_gas.unwrap_or_default(),
        block_gas_limit: target.header.gas_limit,
        beneficiary: target.header.beneficiary,
        held_block_hash: Some(target.header.hash_slow()),
    };

    assert!(node.call(parent.0, &request).is_ok(), "a live held child is a valid call target");
    assert_eq!(node.head().unwrap(), parent, "the call does not move the native head");

    node.adopt(target.header.hash_slow()).unwrap();
    for commit in [parent.0, parent.0 + 1] {
        assert_eq!(node.call(commit, &request).unwrap_err().0, Status::NotOnHead, "an adopted result is no longer a held proof");
    }
}

/// A call at a live held block runs under the block fields it carries: a simulated number (a block override) reads
/// the same state under its own number. An entity create resolves its expiry from the number,
/// `max(expiresAt, number + minLifetime)`, and buys storage from it: under the highest number it fails.
#[test]
fn a_held_call_runs_under_its_own_block_number() {
    use alloy_consensus::Transaction as _;
    let node = Node::open(RABDI_GENESIS, None).unwrap();
    let blocks = rabdi_blocks();
    let (target, senders) = blocks[0].clone();
    node.execute_block(target.clone(), senders, Apply::Hold).unwrap();
    // The fixture's first entity create, re-sent by a fresh caller, under the number it was mined at and the highest.
    let (mined, create) = blocks
        .iter()
        .find_map(|(block, _)| {
            let create = block.body.transactions.iter().find(|&tx| tx.to() == Some(ARKIV_ADDRESS) && tx.input().starts_with(&[0x49, 0x65, 0x00, 0x44]))?;
            Some((block.header.number, create.clone()))
        })
        .unwrap();
    let call_under = |number: u64| {
        node.call(node.head().unwrap().0, &wire::CallRequest {
            from: Address::repeat_byte(0x11),
            to: Some(ARKIV_ADDRESS),
            data: create.input().to_vec(),
            value: U256::ZERO,
            gas: target.header.gas_limit,
            gas_price: 0,
            nonce: 0,
            block_number: number,
            timestamp: target.header.timestamp,
            base_fee: target.header.base_fee_per_gas.unwrap_or_default(),
            block_gas_limit: target.header.gas_limit,
            beneficiary: target.header.beneficiary,
            held_block_hash: Some(target.header.hash_slow()),
        })
    };

    let at_mined = call_under(mined).unwrap();
    assert_eq!(at_mined.status, "success", "{:?}", at_mined.error);
    let at_highest = call_under(u64::MAX).unwrap();
    assert_eq!(at_highest.status, "revert");
    let reason = String::from_utf8_lossy(&at_highest.output);
    assert!(reason.contains(&format!("expiry overflow ({} + ", u64::MAX)), "the call ran under the number it carried: {reason}");
}

/// The parameters of an `arkiv_query` for all that is known of every entity.
pub(crate) fn every_entity() -> serde_json::Value {
    let fields = ["key", "owner", "creator", "createdAt", "updatedAt", "expiresAt", "creationFlags", "attributeSchema", "attributes", "count"];
    let select: serde_json::Map<_, _> = fields.map(|field| (field.to_owned(), true.into())).into_iter().collect();
    serde_json::json!(["*", { "select": select }])
}

/// Reads on other threads while blocks commit, as the host runs them outside its execution lock: each answers exactly
/// what its commit holds, or says that the head is another one.
#[test]
fn reads_beside_an_import_answer_from_their_commit_or_not_on_head() {
    use alloy_consensus::Transaction as _;
    use arkiv_bindings::IEntityRegistry::{entityNonceCall, executeCall};
    use std::sync::atomic::{AtomicBool, AtomicUsize};

    type Read<'a> = Box<dyn Fn(&Node, u64) -> Result<String, (Status, String)> + Sync + 'a>;
    let blocks = &rabdi_blocks();
    let (owner, create) = blocks
        .iter()
        .find_map(|(block, senders)| {
            let at = block.body.transactions.iter().position(|tx| tx.to() == Some(ARKIV_ADDRESS) && tx.input().starts_with(&executeCall::SELECTOR))?;
            Some((senders[at], block.body.transactions[at].input().to_vec()))
        })
        .expect("a block that creates an entity");
    // On Rabdi every block commits, so commit 1 is genesis and each commit's block is the one before its number.
    let rpc = |method: &'static str, params: serde_json::Value| -> Read<'_> {
        Box::new(move |node, commit| {
            let answer = node.rpc(commit, method, &params, commit - 1)?;
            assert!(answer.get("result").is_some(), "{method}: {answer}");
            Ok(answer.to_string())
        })
    };
    let call = |data: Vec<u8>| -> Read<'_> {
        Box::new(move |node, commit| {
            let header = &blocks[0].0.header;
            let request = wire::CallRequest {
                from: owner,
                to: Some(ARKIV_ADDRESS),
                data: data.clone(),
                value: U256::ZERO,
                gas: header.gas_limit,
                gas_price: 0,
                nonce: 0,
                block_number: commit,
                timestamp: header.timestamp,
                base_fee: header.base_fee_per_gas.unwrap_or_default(),
                block_gas_limit: header.gas_limit,
                beneficiary: header.beneficiary,
                held_block_hash: None,
            };
            node.call(commit, &request).map(|result| serde_json::to_string(&result).unwrap())
        })
    };
    let reads: [Read<'_>; 5] = [
        Box::new(|node, commit| node.account(commit, owner).map(|account| format!("{account:?}"))),
        rpc("arkiv_query", every_entity()),
        rpc("arkiv_getEntityCount", serde_json::json!([])),
        call(entityNonceCall { owner }.abi_encode()),
        call(create),
    ];

    let alone = Node::open(RABDI_GENESIS, None).unwrap();
    let answers_at = |commit| reads.iter().map(|read| read(&alone, commit).unwrap()).collect::<Vec<_>>();
    let mut expected = vec![Vec::new(), answers_at(1)];
    for (block, senders) in blocks {
        alone.execute_block(block.clone(), senders.clone(), Apply::Commit).unwrap();
        expected.push(answers_at(block.header.number + 1));
    }

    let dir = std::env::temp_dir().join(format!("arkiv-ffi-reads-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    let node = Node::open(RABDI_GENESIS, Some(&dir)).unwrap();
    let (done, answered, moved) = (AtomicBool::new(false), AtomicUsize::new(0), AtomicUsize::new(0));
    std::thread::scope(|scope| {
        for thread in 0..4 {
            let (node, reads, expected, done, answered, moved) = (&node, &reads, &expected, &done, &answered, &moved);
            scope.spawn(move || {
                for at in (0..reads.len()).cycle().skip(thread).take_while(|_| !done.load(Ordering::Relaxed)) {
                    let commit = node.store_head().0;
                    match reads[at](node, commit) {
                        Ok(answer) => {
                            assert_eq!(answer, expected[commit as usize][at], "read {at} at commit {commit}");
                            answered.fetch_add(1, Ordering::Relaxed);
                        }
                        Err((status, message)) => {
                            assert_eq!(status, Status::NotOnHead, "read {at} at commit {commit}: {message}");
                            moved.fetch_add(1, Ordering::Relaxed);
                        }
                    }
                }
            });
        }
        for (block, senders) in blocks {
            if block.header.number % 2 == 0 {
                node.execute_block(block.clone(), senders.clone(), Apply::Commit).unwrap();
            } else {
                node.execute_block(block.clone(), senders.clone(), Apply::Hold).unwrap();
                node.adopt(block.header.hash_slow()).unwrap();
            }
        }
        done.store(true, Ordering::Relaxed);
    });
    let (answered, moved) = (answered.into_inner(), moved.into_inner());
    println!("{answered} reads answered, {moved} not on head");
    assert!(answered > 0 && moved > 0, "{answered} reads answered, {moved} not on head");

    let head = node.store_head().0;
    for (at, read) in reads.iter().enumerate() {
        assert_eq!(read(&node, head).unwrap(), expected[head as usize][at], "read {at} at the head");
        for other in [head - 1, head + 1] {
            assert_eq!(read(&node, other).unwrap_err().0, Status::NotOnHead, "read {at} at commit {other}");
        }
    }
    drop(node);
    std::fs::remove_dir_all(&dir).unwrap();
}
