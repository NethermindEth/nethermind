//! What each failure tells the host, through the C ABI it calls: a block that does not decode is invalid, a build
//! skips only the candidates Arkiv refuses and ends on any other failure, and an execution whose state was not sealed
//! is a local failure, never a block that changed nothing.

use super::*;
use alloy_consensus::{SignableTransaction, Transaction as _, TxEip1559};
use alloy_eips::eip2718::Encodable2718;
use alloy_rlp::{Encodable, Header};

const RABDI_GENESIS: &str = include_str!("../../../Nethermind/Chains/rabdi.json");

/// Rabdi blocks 1-700 with their senders, from the plugin tests' fixture (raw RLP, gzipped).
fn rabdi_blocks() -> Vec<(Block, Vec<Address>)> {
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

/// The first Rabdi block with a user transaction after the purge, and the blocks before it.
fn first_block_with_a_transfer(blocks: &[(Block, Vec<Address>)]) -> (&[(Block, Vec<Address>)], &(Block, Vec<Address>)) {
    let at = blocks.iter().position(|(block, _)| block.body.transactions.len() > 1).expect("a block with a user transaction");
    (&blocks[..at], &blocks[at])
}

fn sender_bytes(senders: &[Address]) -> Vec<u8> {
    senders.iter().flat_map(|sender| sender.into_array()).collect()
}

/// Calls into the library as the host does: the status, and the buffer it handed out (copied, then freed).
fn ffi(call: impl FnOnce(*mut *mut u8, *mut usize) -> i32) -> (i32, Vec<u8>) {
    let mut ptr: *mut u8 = std::ptr::null_mut();
    let mut len = 0usize;
    let status = call(&raw mut ptr, &raw mut len);
    // SAFETY: `ptr`/`len` are the buffer the call handed out.
    let out = unsafe { slice(ptr, len) }.to_vec();
    unsafe { arkiv_free(ptr, len) };
    (status, out)
}

fn open() -> u64 {
    let (status, out) = ffi(|p, l| unsafe { arkiv_open(RABDI_GENESIS.as_ptr(), RABDI_GENESIS.len(), std::ptr::null(), 0, p, l) });
    assert_eq!(status, Status::Ok as i32, "{}", String::from_utf8_lossy(&out));
    u64::from_le_bytes(out[..8].try_into().unwrap())
}

fn execute(handle: u64, block: &[u8], senders: &[u8], apply: i32) -> (i32, String) {
    let (status, out) = ffi(|p, l| unsafe { arkiv_execute_block(handle, block.as_ptr(), block.len(), senders.as_ptr(), senders.len(), apply, p, l) });
    (status, String::from_utf8_lossy(&out).into_owned())
}

fn commit_all(handle: u64, blocks: &[(Block, Vec<Address>)]) {
    for (block, senders) in blocks {
        let (status, message) = execute(handle, &alloy_rlp::encode(block), &sender_bytes(senders), 1);
        assert_eq!(status, Status::Ok as i32, "block {}: {message}", block.header.number);
    }
}

fn build_begin(handle: u64, header: &alloy_consensus::Header) -> u64 {
    let rlp = alloy_rlp::encode(header);
    let (status, out) = ffi(|p, l| unsafe { arkiv_build_begin(handle, rlp.as_ptr(), rlp.len(), p, l) });
    assert_eq!(status, Status::Ok as i32, "{}", String::from_utf8_lossy(&out));
    u64::from_le_bytes(out[..8].try_into().unwrap())
}

fn build_apply(session: u64, tx: &TransactionSigned, sender: Address) -> (i32, String) {
    build_apply_raw(session, &tx.encoded_2718(), sender.as_slice().as_ptr())
}

/// Hands a build the bytes `tx` and the sender pointer `sender` (20 bytes, or null) as they are.
fn build_apply_raw(session: u64, tx: &[u8], sender: *const u8) -> (i32, String) {
    let (status, out) = ffi(|p, l| unsafe { arkiv_build_apply(session, tx.as_ptr(), tx.len(), sender, p, l) });
    (status, String::from_utf8_lossy(&out).into_owned())
}

fn build_finish(session: u64) -> (i32, Vec<u8>) {
    ffi(|p, l| unsafe { arkiv_build_finish(session, p, l) })
}

fn build_report_accounts(session: u64) -> (i32, String) {
    let (status, out) = ffi(|p, l| unsafe { arkiv_build_report_accounts(session, p, l) });
    (status, String::from_utf8_lossy(&out).into_owned())
}

/// A transfer whose gas limit is `gas_limit`. Builds and executions take senders as given, so its signature is a
/// placeholder.
fn transfer(chain_id: u64, gas_limit: u64) -> TransactionSigned {
    let tx = TxEip1559 {
        chain_id,
        nonce: 0,
        gas_limit,
        max_fee_per_gas: 1 << 40,
        max_priority_fee_per_gas: 0,
        to: TxKind::Call(Address::repeat_byte(0x11)),
        value: U256::ZERO,
        access_list: Default::default(),
        input: Bytes::new(),
    };
    tx.into_signed(alloy_primitives::Signature::new(U256::from(1), U256::from(1), false)).into()
}

/// An EIP-1559 transaction as wire bytes, its fee cap `max_fee`, which may be wider than the 128 bits Arkiv's
/// executor (alloy) holds it in.
fn raw_eip1559(chain_id: u64, max_fee: U256) -> Vec<u8> {
    let mut fields = Vec::new();
    chain_id.encode(&mut fields);
    0u64.encode(&mut fields); // nonce
    0u64.encode(&mut fields); // max priority fee
    max_fee.encode(&mut fields);
    21_000u64.encode(&mut fields);
    Address::repeat_byte(0x11).encode(&mut fields);
    U256::ZERO.encode(&mut fields); // value
    Bytes::new().encode(&mut fields); // input
    Header { list: true, payload_length: 0 }.encode(&mut fields); // access list
    0u8.encode(&mut fields); // y parity
    U256::from(1).encode(&mut fields); // r
    U256::from(1).encode(&mut fields); // s
    let mut raw = vec![2];
    Header { list: true, payload_length: fields.len() }.encode(&mut raw);
    raw.extend_from_slice(&fields);
    raw
}

/// `block`'s RLP with `extra` (EIP-2718 envelopes) after its own transactions, encoded field by field, as a block
/// carrying a transaction the executor cannot hold arrives.
fn with_raw_transactions(block: &Block, extra: &[&[u8]]) -> Vec<u8> {
    let mut txs = Vec::new();
    for tx in &block.body.transactions {
        tx.encode(&mut txs);
    }
    for raw in extra {
        Header { list: false, payload_length: raw.len() }.encode(&mut txs);
        txs.extend_from_slice(raw);
    }
    let mut payload = Vec::new();
    block.header.encode(&mut payload);
    Header { list: true, payload_length: txs.len() }.encode(&mut payload);
    payload.extend_from_slice(&txs);
    block.body.ommers.encode(&mut payload);
    if let Some(withdrawals) = &block.body.withdrawals {
        withdrawals.encode(&mut payload);
    }
    let mut out = Vec::new();
    Header { list: true, payload_length: payload.len() }.encode(&mut out);
    out.extend_from_slice(&payload);
    out
}

/// arkiv-reth cannot decode such a block either and refuses it as invalid, so it is [`Status::InvalidBlock`], which
/// the host reports as an invalid block. [`Status::BadInput`] stays for the host's own mistakes.
#[test]
fn a_block_that_does_not_decode_is_invalid() {
    let handle = open();
    let (block, senders) = rabdi_blocks().into_iter().next().unwrap();
    let chain_id = block.body.transactions[0].chain_id().unwrap();
    let rlp = alloy_rlp::encode(&block);
    assert_eq!(with_raw_transactions(&block, &[]), rlp, "the field-by-field encoding is the block's");
    let mut one_more = senders.clone();
    one_more.push(Address::repeat_byte(0x22));
    let (senders, one_more) = (sender_bytes(&senders), sender_bytes(&one_more));

    // A fee cap of 2^128 does not fit the executor's field; 2^128 - 1 does, and gets as far as execution.
    let wide = with_raw_transactions(&block, &[&raw_eip1559(chain_id, U256::from(1) << 128)]);
    let fits = with_raw_transactions(&block, &[&raw_eip1559(chain_id, U256::from(u128::MAX))]);
    for (what, bytes, senders) in [
        ("a fee cap above 2^128 - 1", &wide[..], &one_more[..]),
        ("truncated", &rlp[..rlp.len() - 1], &senders[..]),
        ("not RLP", &[0xff, 0x00][..], &senders[..]),
        ("empty", &[][..], &senders[..]),
    ] {
        for apply in 0..3 {
            let (status, message) = execute(handle, bytes, senders, apply);
            assert_eq!(status, Status::InvalidBlock as i32, "{what}, apply {apply}: {message}");
            assert!(message.starts_with("block rlp"), "{what}, apply {apply}: {message}");
        }
    }
    let (_, message) = execute(handle, &fits, &one_more, 0);
    assert!(!message.starts_with("block rlp"), "a fee cap of 2^128 - 1 decodes: {message}");

    // The host's own mistakes.
    assert_eq!(execute(handle, &rlp, &senders[..senders.len() - 1], 1).0, Status::BadInput as i32, "senders not 20 bytes each");
    assert_eq!(execute(handle, &rlp, &senders, 3).0, Status::BadInput as i32, "an unknown apply mode");
    assert_eq!(execute(handle, &rlp, &one_more, 1).0, Status::BadInput as i32, "a sender too many");
    // None of it touched the chain: the block still applies, at the genesis head.
    assert_eq!(execute(handle, &rlp, &senders, 1).0, Status::Ok as i32);
    arkiv_close(handle);
    assert_eq!(execute(handle, &rlp, &senders, 1).0, Status::BadInput as i32, "a closed handle");
}

/// A candidate Arkiv refuses, or one over the block's remaining gas, is skipped ([`Status::InvalidBlock`]), as reth's
/// payload builder skips them, and leaves no trace in the block.
#[test]
fn a_build_skips_refused_candidates_and_goes_on() {
    let handle = open();
    let blocks = rabdi_blocks();
    let (before, (target, senders)) = first_block_with_a_transfer(&blocks);
    commit_all(handle, before);
    let chain_id = target.body.transactions[0].chain_id().unwrap();

    let reference = build_begin(handle, &target.header);
    for (tx, sender) in target.body.transactions.iter().zip(senders) {
        assert_eq!(build_apply(reference, tx, *sender).0, Status::Ok as i32);
    }
    let reference = build_finish(reference);
    assert_eq!(reference.0, Status::Ok as i32);

    let session = build_begin(handle, &target.header);
    let (status, message) = build_apply(session, &target.body.transactions[0], Address::repeat_byte(0x11));
    assert_eq!(status, Status::InvalidBlock as i32, "the purge from anyone else: {message}");
    assert!(message.contains("protocol-only"), "{message}");
    for (tx, sender) in target.body.transactions.iter().zip(senders) {
        assert_eq!(build_apply(session, tx, *sender).0, Status::Ok as i32);
        // The block's whole gas limit, more than is left once anything ran.
        let (status, message) = build_apply(session, &transfer(chain_id, target.header.gas_limit), senders[1]);
        assert_eq!(status, Status::InvalidBlock as i32, "over the remaining gas: {message}");
        assert!(message.contains("more than blocks available gas"), "{message}");
    }
    assert_eq!(build_finish(session), reference, "the refused candidates left nothing in the block");
}

/// A candidate that does not decode is refused ([`Status::InvalidBlock`]) and skipped, as one the executor refuses. A
/// missing sender is the host's own mistake ([`Status::BadInput`]), reported before the build sees the candidate.
/// Either way the build goes on and seals the block without them.
#[test]
fn a_build_skips_a_candidate_that_does_not_decode() {
    let handle = open();
    let blocks = rabdi_blocks();
    let (before, (target, senders)) = first_block_with_a_transfer(&blocks);
    commit_all(handle, before);
    let chain_id = target.body.transactions[0].chain_id().unwrap();

    let reference = build_begin(handle, &target.header);
    for (tx, sender) in target.body.transactions.iter().zip(senders) {
        assert_eq!(build_apply(reference, tx, *sender).0, Status::Ok as i32);
    }
    let reference = build_finish(reference);
    assert_eq!(reference.0, Status::Ok as i32);

    let session = build_begin(handle, &target.header);
    let purge = target.body.transactions[0].encoded_2718();
    let wide = raw_eip1559(chain_id, U256::from(1) << 128);
    for (what, bytes) in [("empty", &[][..]), ("truncated", &purge[..purge.len() - 1]), ("a fee cap above 2^128 - 1", &wide[..])] {
        let (status, message) = build_apply_raw(session, bytes, senders[0].as_slice().as_ptr());
        assert_eq!(status, Status::InvalidBlock as i32, "{what}: {message}");
        assert!(message.starts_with("transaction"), "{what}: {message}");
    }
    let (status, message) = build_apply_raw(session, &purge, std::ptr::null());
    assert_eq!(status, Status::BadInput as i32, "no sender: {message}");
    for (tx, sender) in target.body.transactions.iter().zip(senders) {
        assert_eq!(build_apply(session, tx, *sender).0, Status::Ok as i32);
    }
    assert_eq!(build_finish(session), reference, "the refused candidates left nothing in the block");
}

/// Any other failure is the node's, not the candidate's. A build whose base is no longer the store's head (a block
/// committed under it) cannot go on, so the failure is [`Status::Internal`] and the build is over; skipping the
/// candidate would refuse every later one alike and seal an empty block.
#[test]
fn a_build_whose_base_moved_fails_and_ends() {
    let handle = open();
    let blocks = rabdi_blocks();
    let (before, (target, senders)) = first_block_with_a_transfer(&blocks);
    commit_all(handle, before);

    let session = build_begin(handle, &target.header);
    commit_all(handle, std::slice::from_ref(&(target.clone(), senders.clone())));
    let (status, message) = build_apply(session, &target.body.transactions[0], senders[0]);
    assert_eq!(status, Status::Internal as i32, "{message}");
    assert!(message.contains("no longer the store head"), "{message}");
    let (status, message) = build_apply(session, &target.body.transactions[1], senders[1]);
    assert_eq!(status, Status::Internal as i32, "the build is over: {message}");
    assert_eq!(build_finish(session).0, Status::Internal as i32, "and cannot finish");
}

fn with_seals_failing<T>(run: impl FnOnce() -> T) -> T {
    sealed::fail_seals(true);
    let out = run();
    sealed::fail_seals(false);
    out
}

/// arkiv-reth's executor logs a seal that failed and goes on, so a block that executed transactions can come back
/// with no sealed state. It is a local failure ([`Status::Internal`]): taking the header's root, as for a block
/// that charged nothing, would accept the block without its state, and holding it would let its adoption move the
/// head without committing anything. Nothing is kept, and the block executes once the fault is gone.
#[test]
fn a_block_whose_state_was_not_sealed_is_a_local_failure() {
    let node = Node::open(RABDI_GENESIS, None).unwrap();
    let blocks = rabdi_blocks();
    let genesis = node.head().unwrap();
    // Block 1 carries the protocol purge alone, which Arkiv charges as any transaction: it seals state.
    let (block, senders) = &blocks[0];
    assert_eq!(block.body.transactions.len(), 1);
    for apply in [Apply::DryRun, Apply::Hold, Apply::Commit] {
        let (status, message) = with_seals_failing(|| node.execute_block(block.clone(), senders.clone(), apply)).unwrap_err();
        assert_eq!(status, Status::Internal, "{apply:?}: {message}");
        assert!(message.contains("sealed no state"), "{apply:?}: {message}");
        assert_eq!(node.head().unwrap(), genesis, "{apply:?}: nothing is committed");
        assert_eq!(node.adopt(block.header.hash_slow()).unwrap_err().0, Status::NotOnHead, "{apply:?}: nothing is held");
    }
    node.execute_block(block.clone(), senders.clone(), Apply::Hold).unwrap();
    node.adopt(block.header.hash_slow()).unwrap();
    assert_eq!(node.head().unwrap().2, block.header.state_root);

    // A block with user transfers, the same.
    let (before, (target, target_senders)) = first_block_with_a_transfer(&blocks);
    for (block, senders) in before.iter().skip(1) {
        node.execute_block(block.clone(), senders.clone(), Apply::Commit).unwrap();
    }
    let head = node.head().unwrap();
    let (status, message) = with_seals_failing(|| node.execute_block(target.clone(), target_senders.clone(), Apply::Commit)).unwrap_err();
    assert_eq!(status, Status::Internal, "{message}");
    assert_eq!(node.head().unwrap(), head);
    node.execute_block(target.clone(), target_senders.clone(), Apply::Commit).unwrap();
    assert_eq!(node.head().unwrap().1, target.header.hash_slow());
}

/// A failed seal is not answered by another execution's. A sibling held at the same height with the same
/// senders and nonces has the same execution key in the node's registry, and its branch must not stand in for the
/// state of a block that sealed none.
#[test]
fn a_failed_seal_does_not_borrow_a_held_siblings_state() {
    let node = Node::open(RABDI_GENESIS, None).unwrap();
    let blocks = rabdi_blocks();
    let genesis = node.head().unwrap();
    let (block, senders) = &blocks[0];
    let mut sibling = block.clone();
    sibling.header.extra_data = Bytes::from_static(b"a sibling");
    assert_ne!(sibling.header.hash_slow(), block.header.hash_slow());

    node.execute_block(block.clone(), senders.clone(), Apply::Hold).unwrap();
    for apply in [Apply::DryRun, Apply::Hold, Apply::Commit] {
        let (status, message) = with_seals_failing(|| node.execute_block(sibling.clone(), senders.clone(), apply)).unwrap_err();
        assert_eq!(status, Status::Internal, "{apply:?}: {message}");
        assert_eq!(node.head().unwrap(), genesis, "{apply:?}: nothing is committed");
    }
    assert_eq!(node.adopt(sibling.header.hash_slow()).unwrap_err().0, Status::NotOnHead, "the sibling is not held");
    node.adopt(block.header.hash_slow()).unwrap();
    assert_eq!(node.head().unwrap().1, block.header.hash_slow());
}

/// The control for the two above: a block without transactions seals nothing by design (Arkiv charges nothing) and
/// keeps the header's root, seals failing or not.
#[test]
fn a_block_without_transactions_needs_no_seal() {
    let node = Node::open(RABDI_GENESIS, None).unwrap();
    let blocks = rabdi_blocks();
    for (block, senders) in blocks.iter().take(3) {
        node.execute_block(block.clone(), senders.clone(), Apply::Commit).unwrap();
    }
    let (_, _, root) = node.head().unwrap();
    let parent = &blocks[2].0.header;
    let mut header = parent.clone();
    header.parent_hash = parent.hash_slow();
    header.number += 1;
    header.timestamp += 2;
    header.gas_used = 0;
    header.state_root = root;
    let empty = Block { header, body: reth_ethereum::BlockBody { transactions: vec![], ommers: vec![], withdrawals: Some(Default::default()) } };
    for apply in [Apply::DryRun, Apply::Hold] {
        assert_eq!(with_seals_failing(|| node.execute_block(empty.clone(), vec![], apply)).unwrap().state_root, root, "{apply:?}");
    }
    node.adopt(empty.header.hash_slow()).unwrap();
    let (_, tag, head_root) = node.head().unwrap();
    assert_eq!((tag, head_root), (empty.header.hash_slow(), root));
}

/// Asking a build for the accounts its block wrote answers nothing but [`Status::Ok`] for an open build, and
/// [`Status::BadInput`] for one that is over.
#[test]
fn asking_a_build_for_its_accounts_needs_an_open_build() {
    let handle = open();
    let blocks = rabdi_blocks();
    let session = build_begin(handle, &blocks[0].0.header);
    assert_eq!(build_report_accounts(session), (Status::Ok as i32, String::new()));
    arkiv_build_abort(session);
    let (status, message) = build_report_accounts(session);
    assert_eq!(status, Status::BadInput as i32);
    assert!(message.contains("unknown or closed handle"), "{message}");
}

/// The library says which ABI it implements, so a host built for another refuses it at startup.
#[test]
fn the_library_reports_its_abi_version() {
    assert_eq!(arkiv_abi_version(), ABI_VERSION);
    assert_eq!(ABI_VERSION, 3, "a build reports the accounts its block wrote when asked");
}
