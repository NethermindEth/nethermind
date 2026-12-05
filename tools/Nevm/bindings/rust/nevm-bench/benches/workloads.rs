// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

//! nevm next to revm and evm2 in one process, on the smoke workloads (transfer, compute-loop, bn254-add), Osaka.
//! Each engine runs the transaction and discards its state changes (nevm: `Engine::call`). Before timing, every
//! engine must report the expected gas. The numbers are for internal comparison only.
//!
//!     NEVM_LIB_DIR=<Nevm.Native publish dir> cargo bench -p nevm-bench

use criterion::{Criterion, criterion_group, criterion_main};
use revm::ExecuteEvm;

const TRANSFER_GAS: u64 = 21_000;
const COMPUTE_LOOP_GAS: u64 = 13_021_003;
const BN254_ADD_GAS: u64 = 22_280;
const CALL_GAS_LIMIT: u64 = 16_000_000;
const ETHER: u128 = 1_000_000_000_000_000_000;

const fn address(last: [u8; 2]) -> [u8; 20] {
    let mut bytes = [0; 20];
    bytes[18] = last[0];
    bytes[19] = last[1];
    bytes
}

const SENDER: [u8; 20] = address([0x11, 0xce]);
const RECIPIENT: [u8; 20] = address([0x0b, 0x0b]);
const LOOP: [u8; 20] = address([0xc0, 0xde]);
const BN254_ADD: [u8; 20] = address([0, 0x06]);

/// 500k iterations of JUMPDEST PUSH1 1 SWAP1 SUB DUP1 PUSH1 4 JUMPI (26 gas each).
const LOOP_CODE: &[u8] = &[0x62, 0x07, 0xa1, 0x20, 0x5b, 0x60, 0x01, 0x90, 0x03, 0x80, 0x60, 0x04, 0x57, 0x00];

/// A legacy transaction with a zero gas price, the same for every engine.
struct Workload {
    name: &'static str,
    to: [u8; 20],
    data: Vec<u8>,
    gas_limit: u64,
    value: u128,
    gas: u64,
    output: Vec<u8>,
}

fn workloads() -> [Workload; 3] {
    [
        Workload {
            name: "transfer",
            to: RECIPIENT,
            data: Vec::new(),
            gas_limit: TRANSFER_GAS,
            value: ETHER,
            gas: TRANSFER_GAS,
            output: Vec::new(),
        },
        Workload {
            name: "compute-loop",
            to: LOOP,
            data: Vec::new(),
            gas_limit: CALL_GAS_LIMIT,
            value: 0,
            gas: COMPUTE_LOOP_GAS,
            output: Vec::new(),
        },
        Workload {
            name: "bn254-add",
            to: BN254_ADD,
            data: vec![0; 128],
            gas_limit: CALL_GAS_LIMIT,
            value: 0,
            gas: BN254_ADD_GAS,
            output: vec![0; 64],
        },
    ]
}

/// Block 1 at timestamp 12, 60M gas, zero base fee, coinbase and prevrandao.
const NUMBER: u64 = 1;
const TIMESTAMP: u64 = 12;
const BLOCK_GAS_LIMIT: u64 = 60_000_000;

/// (success, gas used, output) of one run.
type Outcome = (bool, u64, Vec<u8>);

fn check(engine: &str, workload: &Workload, (success, gas, output): Outcome) {
    assert!(success, "{engine} {}: did not succeed", workload.name);
    assert_eq!(gas, workload.gas, "{engine} {}: gas", workload.name);
    assert_eq!(output, workload.output, "{engine} {}: output", workload.name);
}

mod with_nevm {
    use super::*;
    use nevm::{Address, Block, Engine, ExecResult, Options, Tx, U256};

    pub fn setup(workload: &Workload) -> (Engine, Tx) {
        let mut engine = Engine::new(&Options { fork: Some("Osaka".into()), ..Options::default() }).unwrap();
        let block = Block { number: NUMBER, timestamp: TIMESTAMP, gas_limit: BLOCK_GAS_LIMIT, ..Block::default() };
        engine.set_block(&block).unwrap();
        engine.set_account(Address(SENDER), U256::from(10 * ETHER), 0).unwrap();
        engine.set_code(Address(LOOP), LOOP_CODE).unwrap();
        let tx = Tx {
            sender: Address(SENDER),
            to: Some(Address(workload.to)),
            data: workload.data.clone(),
            gas_limit: workload.gas_limit,
            value: U256::from(workload.value),
            ..Tx::default()
        };
        (engine, tx)
    }

    pub fn outcome(result: ExecResult) -> Outcome {
        (result.is_success(), result.gas_used, result.output)
    }
}

mod with_revm {
    use super::*;
    use revm::{
        Context, ExecuteEvm, MainBuilder, MainContext,
        context::{TxEnv, result::ExecutionResult},
        database::{CacheDB, EmptyDB},
        primitives::{Address, Bytes, TxKind, U256, hardfork::SpecId},
        state::{AccountInfo, Bytecode},
    };

    pub fn setup(
        workload: &Workload,
    ) -> (impl ExecuteEvm<Tx = TxEnv, ExecutionResult = ExecutionResult, Error = impl std::fmt::Debug>, TxEnv) {
        let mut db = CacheDB::<EmptyDB>::default();
        db.insert_account_info(Address::from(SENDER), AccountInfo::default().with_balance(U256::from(10 * ETHER)));
        db.insert_account_info(
            Address::from(LOOP),
            AccountInfo::default().with_code(Bytecode::new_raw(Bytes::from_static(LOOP_CODE))),
        );
        let evm = Context::mainnet()
            .with_db(db)
            .modify_cfg_chained(|cfg| cfg.set_spec_and_mainnet_gas_params(SpecId::OSAKA))
            .modify_block_chained(|block| {
                block.number = U256::from(NUMBER);
                block.timestamp = U256::from(TIMESTAMP);
                block.gas_limit = BLOCK_GAS_LIMIT;
                block.basefee = 0;
                block.prevrandao = Some(Default::default());
            })
            .build_mainnet();
        let tx = TxEnv::builder()
            .caller(Address::from(SENDER))
            .kind(TxKind::Call(Address::from(workload.to)))
            .gas_limit(workload.gas_limit)
            .gas_price(0)
            .value(U256::from(workload.value))
            .data(Bytes::from(workload.data.clone()))
            .chain_id(Some(1))
            .build()
            .unwrap();
        (evm, tx)
    }

    pub fn outcome(result: &ExecutionResult) -> Outcome {
        (result.is_success(), result.tx_gas_used(), result.output().map(|o| o.to_vec()).unwrap_or_default())
    }
}

mod with_evm2 {
    use super::*;
    use alloy_consensus::{TxLegacy, transaction::Recovered};
    use alloy_primitives::{Address, Bytes, TxKind, U256};
    use evm2::{
        AccountInfo, BaseEvmTypes, Evm, Precompiles, SpecId, TxResult,
        bytecode::Bytecode,
        env::BlockEnvExt,
        ethereum::{TxEnvelope, ethereum_tx_registry},
        evm::InMemoryDB,
    };

    pub fn setup(workload: &Workload) -> (Evm<'static, BaseEvmTypes>, Recovered<TxEnvelope>) {
        let mut db = InMemoryDB::default();
        db.insert_account_info(&Address::from(SENDER), AccountInfo::default().with_balance(U256::from(10 * ETHER)));
        db.insert_account_info(
            &Address::from(LOOP),
            AccountInfo::default().with_code(Bytecode::from_stored(Bytes::from_static(LOOP_CODE))),
        );
        let block = BlockEnvExt {
            number: U256::from(NUMBER),
            timestamp: U256::from(TIMESTAMP),
            gas_limit: U256::from(BLOCK_GAS_LIMIT),
            ..BlockEnvExt::default()
        };
        let spec = SpecId::OSAKA;
        let evm = Evm::<BaseEvmTypes>::new(spec, block, ethereum_tx_registry(spec), db, Precompiles::base(spec));
        let tx = Recovered::new_unchecked(
            TxEnvelope::Legacy(TxLegacy {
                chain_id: Some(1),
                nonce: 0,
                gas_price: 0,
                gas_limit: workload.gas_limit,
                to: TxKind::Call(Address::from(workload.to)),
                value: U256::from(workload.value),
                input: Bytes::from(workload.data.clone()),
            }),
            Address::from(SENDER),
        );
        (evm, tx)
    }

    pub fn outcome(result: &TxResult) -> Outcome {
        (result.is_success(), result.tx_gas_used(), result.output.to_vec())
    }
}

fn bench(c: &mut Criterion) {
    for workload in workloads() {
        let mut group = c.benchmark_group(workload.name);

        let (mut engine, tx) = with_nevm::setup(&workload);
        check("nevm", &workload, with_nevm::outcome(engine.call(&tx).unwrap()));
        group.bench_function("nevm", |b| b.iter(|| engine.call(&tx).unwrap()));

        let (mut evm, tx) = with_revm::setup(&workload);
        check("revm", &workload, with_revm::outcome(&evm.transact(tx.clone()).unwrap().result));
        group.bench_function("revm", |b| b.iter(|| evm.transact(tx.clone()).unwrap()));

        let (mut evm, tx) = with_evm2::setup(&workload);
        check("evm2", &workload, with_evm2::outcome(&evm.transact(&tx).unwrap().discard()));
        group.bench_function("evm2", |b| b.iter(|| evm.transact(&tx).unwrap().discard()));

        group.finish();
    }
}

criterion_group!(benches, bench);
criterion_main!(benches);
