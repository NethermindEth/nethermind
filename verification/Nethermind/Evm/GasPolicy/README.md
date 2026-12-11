# EIP-8037 state gas

Proofs about the EIP-8037 state-gas accounting of `Nethermind.Evm.GasPolicy.EthereumGasPolicy`
and `Eip8037BlockGasInclusionCheck`, against EthLib's `Execution/Evm/Gas/StateGas` and
`Execution/Transactions/Settlement`, from the pinned EthLib dependency.

The proof has three layers:

- `Model.lean` writes each method as a function over the words of the policy's fields, with the
  wrapping arithmetic of `ulong` and `long`.
- Each gate proves that the compiled method computes its function in `Model.lean`.
- `Refinement.lean` relates those functions to EthLib's `StateGasMeter`.

## What is proved

| Gate | Method | Model |
| --- | --- | --- |
| `TryConsumeStateGas-scalar` | `EthereumGasPolicy::TryConsumeStateGas(ref, long)` | `Gas.consumeStateGas` |
| `RepayStateGasSpill-scalar` | `EthereumGasPolicy::RepayStateGasSpill(ref)` | `Gas.repay` |
| `Refund-scalar` | `EthereumGasPolicy::Refund(ref, in)` | `Gas.refund` |
| `RestoreChildStateGas-scalar` | `EthereumGasPolicy::RestoreChildStateGas(ref, in)` | `Gas.restoreChild` |
| `RestoreChildStateGasOnHalt-scalar` | `EthereumGasPolicy::RestoreChildStateGasOnHalt(ref, in)` | `Gas.restoreChildOnHalt` |
| `RefundStateGas-scalar` | `EthereumGasPolicy::RefundStateGas(ref, long, long, bool)` | `Gas.refundStateGas` |
| `AddStateGasRefundToReservoir-scalar` | `EthereumGasPolicy::AddStateGasRefundToReservoir(ref, long, bool)` | `Gas.addRefundToReservoir` |
| `CombineBlockGas-scalar` | `EthereumGasPolicy::CombineBlockGas(ulong, ulong)` | `combineBlockGas` |
| `Eip8037BlockGasInclusionCheckValidate-scalar` | `Eip8037BlockGasInclusionCheck::Validate(ulong ×5)` | `inclusionOutcome` |

Each gate's theorem is `GasPolicyProof.<Gate>.correctness`. Given a valid call with the policy in a
`policyBytes` (56-byte) buffer, the method:

- returns without fault;
- writes nothing outside the policy it takes by `ref`;
- leaves the six counters of that policy, and its return value, as the model says.

The two flag bytes, `OutOfGas` and `IndependentStatePool`, are not in the postconditions.

Callees are covered by their own contracts in the same gate, with no assumed behaviour:

- `CalculateStateGasSpill`
- `TryConsume`
- `ConsumeRaw`
- `GetUnrefundedStateGasSpill`
- `TrackStateGasSpillRefund`

Axioms: `propext`, `Classical.choice`, `Quot.sound`. `CombineBlockGas` needs only `propext` and
`Quot.sound`.

`Refinement.lean` defines two relations:

- `Rel g m advance`: a policy `g` holds an EthLib meter `m`.
- `Small g`: no field of `g` reaches 2^60.

Under `Rel`, and `Small` where an addition could otherwise wrap, it proves the following:

- `consume_ok`, `consume_fail`: `Gas.consumeStateGas` charges as `StateGasMeter.chargeState`. It
  fails when, and only when, EthLib runs out of gas, and leaves the policy unchanged when it does.
- `repay_rel`: `Gas.repay` is `StateGasMeter.repay`.
- `enter_rel`: `Gas.createChild` gives the caller and child meters of `StateGasMeter.enter`.
- `absorb_ok_rel`, `absorb_revert_rel`, `absorb_halt_rel`: on success, revert and halt, merging a
  child is `StateGasMeter.absorb`. On success the merge is `Refund` then `RepayStateGasSpill`.
- `refill_rel`: `RefundStateGas` followed by `AddStateGasRefundToReservoir` is
  `StateGasMeter.refill`.
- `combineBlockGas_eq`: `combineBlockGas` is `BlockGas.gasUsed`.
- `blockExecutionGas_eq`: from Glamsterdam, `blockExecutionGas` is the execution count of
  `transactionBlockGas`.
- `inclusionOutcome_eq_checkBlockGas`: from Glamsterdam, `Validate` returns 0 exactly when
  `checkBlockGas` admits the transaction, given that the blob check passes. `Validate` does not
  check blob gas.

## Assumptions

- **Shared state pool.** `TryConsumeStateGas` is proved with `IndependentStatePool` clear (byte
  `independentStatePoolOffset`, 49, of the policy is 0). The independent-pool branch sets `OutOfGas` and is not modelled.
- **Disjoint policies.** `Refund`, `RestoreChildStateGas` and `RestoreChildStateGasOnHalt` take two
  policies. They assume the two do not overlap (`Disjoint56`). The interpreter's parent and child
  frames are distinct.
- **`Small`.** The refinement lemmas assume no field reaches 2^60. EIP-8037 caps a transaction's
  whole gas limit at `TX_MAX_TOTAL_GAS_LIMIT` (2^32 - 1). The gates make no such assumption: they hold
  for every input word, wrapping included.
- **Merges.** The merge lemmas take a child frame that has made no commit and whose state gas
  carries no refill advance (`mc.committed = 0`, child advance 0). The interpreter handles advances
  outside these methods (`RemoveAdvancedStateGasRefund`), which is out of scope.

Each hypothesis has a concrete witness: `sharedPool_satisfiable` and `disjoint_satisfiable` in
`Fields.lean`, applied to the gates' preconditions, and an `example` after each lemma of
`Refinement.lean`.

## Spec comparison

EthLib is the pinned Lake dependency described in `../../../README.md`:
[ethereum/EthLib](https://github.com/ethereum/EthLib) (CC0) at
`c30c67f837a0c6f3d042b68d432ff3afec8b9efd`, plus the `Ord ByteArray` instance in
`EthLib/Execution/Trie/Root.lean` that Lean 4.36 core has and LeanCIL's 4.35.0 lacks.

EthLib's meter was checked against two references:

- **execution-specs** (`ethereum/forks/amsterdam`) at
  `16898000911c1e3caa57be08509536c10ae92d3e`.
- **EIP-8037** at EIPs `4ac82a77852173b097bffda13645e7a58d8be3a6` (status Last Call).

`StateGasVectors.py` runs 400 random programs of meter operations on execution-specs' `GasMeter`
with seed 8037. Each program covers:

- state and execution charges
- refills and commits
- child entry, with exit by success, revert or halt
- repayment

It emits `StateGasVectors.lean`. In that file a `#guard` runs the same program on EthLib's
`StateGasMeter` and expects the same meters, or out of gas at the same step. All 400 agree. Two
negative controls at the end of the file alter one expected value of the first passing vector and
must not agree.

EthLib's own CI at `c30c67f` has no unit test of `StateGasMeter`: its suites reach it only through
whole transactions, in the weekly parity run of the EIP-8037 state and blockchain tests and in the
gas-coverage fixtures. These vectors are the only check of the meter on its own, including
out-of-gas and spill sequences that those tests may not reach, so they are all kept.

No divergence between EthLib, execution-specs and the EIP was found. One difference does not
change the result: when both of a block's inclusion checks fail, `Validate` can name a different
failing dimension from the first check EthLib fails. Both reject the block.

## Not covered

| Method | Why |
| --- | --- |
| `CreateChildFrameGas` | `cil_contract_steps` cannot step past `initobj` into an aggregate local, which leaves a write-access side goal open. The model (`Gas.createChild`) and its refinement (`enter_rel`) are proved. |
| `TryCreateAvailableFromIntrinsic`, `TryCreateSystemTransactionAvailableGas`, `GetTxGasLimitCap` (the `tx.gas` cap) | These call `IReleaseSpec` and load `Eip7825Constants.DefaultTxGasLimitCap`, a `static readonly` field of `Nethermind.Core`. The gate schema cannot initialize types of another assembly. |
| `Eip8037BlockGasInclusionCheck.Validate(4)`, `WorstCaseExecution` | These load a static field of `Nethermind.Core`, which has the same limit. |
| `Eip8037BlockGasInclusionCheck.CalculateBlockExecutionGas` | This calls `Nethermind.Core`'s `SaturatingSub`, and a gate has no field for referenced assemblies. Its model (`blockExecutionGas`) is related to EthLib by `blockExecutionGas_eq`. |

## Cost

With LeanCIL's library cached, on a 12-core, 32 GB Mac:

| Gate | Wall time | Peak RSS |
| --- | --- | --- |
| `TryConsumeStateGas-scalar` | 39 s | 2.0 GB |
| `RepayStateGasSpill-scalar` | 33 s | 1.8 GB |
| `RefundStateGas-scalar` | 33 s | 2.2 GB |
| `AddStateGasRefundToReservoir-scalar` | 24 s | 2.0 GB |
| `Refund-scalar` | 20 s | 1.7 GB |
| `RestoreChildStateGasOnHalt-scalar` | 19 s | 1.8 GB |
| `CombineBlockGas-scalar` | 18 s | 1.5 GB |
| `Eip8037BlockGasInclusionCheckValidate-scalar` | 17 s | 1.6 GB |
| `RestoreChildStateGas-scalar` | 16 s | 1.9 GB |

All nine run in under 4 minutes in total.

`lake build` builds `Model`, `Arith`, `Words`, `Fields` and `Refinement`, the vectors and the
EthLib modules they import.
