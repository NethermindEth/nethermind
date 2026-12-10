module

public import EthLib.Execution.Evm.Environment
public import EthLib.Execution.Transactions.BlobGas
public import EthLib.Execution.State.Tracker
public import EthLib.Execution.Transactions.Validity

/-!
# `Transactions.Settlement`

What a transaction pays for its gas, before it runs and after, and what its block counts.

Source: section 6.2 of the Yellow Paper, Berlin version, in [`Paper.tex` at `beacfbd`][yp-berlin].

The prices `p` and `f` and the cap of a fifth are in the [Shanghai version][yp-shanghai].

The step comments write the equations of the paper in ASCII.

The EIPs that change them:

- [EIP-1559][eip1559], the price per gas, the priority fee and the burn
- [EIP-3529][eip3529], the refund of at most a fifth
- [EIP-4844][eip4844], the fee of the blobs
- [EIP-7623][eip7623], the call data floor

The EIPs of Glamsterdam that change them:

- [EIP-7778][eip7778], the gas of a block before the refund
- [EIP-8037][eip8037], the state gas, its reservoir and the two counts of a block

[yp-berlin]: https://github.com/ethereum/yellowpaper/blob/beacfbd29ccc04dfd790f2282d4c4b1c0afc9b5a/Paper.tex
[yp-shanghai]: https://github.com/ethereum/yellowpaper/blob/efc5f9a1f356cba376c978eedb63cb0363c2aa85/Paper.tex
[eip1559]: https://eips.ethereum.org/EIPS/eip-1559#specification
[eip3529]: https://eips.ethereum.org/EIPS/eip-3529#specification
[eip4844]: https://eips.ethereum.org/EIPS/eip-4844#gas-accounting
[eip7623]: https://eips.ethereum.org/EIPS/eip-7623#specification
[eip7778]: https://eips.ethereum.org/EIPS/eip-7778#specification
[eip8037]: https://eips.ethereum.org/EIPS/eip-8037#multidimensional-metering-for-state-creation-costs
-/

@[expose] public section

namespace EthLib.Execution.Transactions

open EthLib.Base
open EthLib.Execution.Evm (BlockEnvironment)
open EthLib.Execution.Evm.GasCosts (TX_MAX_GAS_LIMIT)
open EthLib.Execution.State (StateError TransactionState)
open EthLib.Execution.Fees.BlobBaseFee

/-! ## The prices that the block sets -/

/-- The base fee per gas of a block at `fork`, or 0 before London, which has none. -/
def baseFeeOf {fork : Fork} (env : BlockEnvironment fork) : Nat :=
  -- `H_f` from London; before it, a price of 0 gives the beneficiary the whole price.
  if h : .london ≤ fork then env.baseFeePerGas h else 0

/-- The base fee per blob gas of a block at `fork`, or 0 before Dencun, which has no blobs. -/
def blobGasPriceOf {fork : Fork} (env : BlockEnvironment fork) : Nat :=
  if h : .dencun ≤ fork then env.blobBaseFee h else 0

/-! ## The price per gas -/

/-- The most wei per gas that a transaction pays: its gas price, or its maximum fee. -/
def Transaction.maxFeePerGas : Transaction → Nat
  | .legacy tx => tx.gasPrice.toNat
  | .accessList tx => tx.gasPrice.toNat
  | .feeMarket tx => tx.maxFeePerGas.toNat
  | .blob tx => tx.maxFeePerGas.toNat
  | .setCode tx => tx.maxFeePerGas.toNat

/-- The price per gas that a transaction pays, at a base fee per gas of `baseFee`.

[EIP-1559](https://eips.ethereum.org/EIPS/eip-1559#specification) defines it. -/
def effectiveGasPrice (baseFee : Nat) : Transaction → Nat
  -- `p = T_p` if `T_x` is 0 or 1: a transaction with a gas price pays that price.
  | .legacy tx => tx.gasPrice.toNat
  | .accessList tx => tx.gasPrice.toNat
  -- `p = f + H_f` if `T_x = 2`.
  --
  -- A transaction with a maximum fee pays the base fee plus its priority fee.
  --
  -- That priority fee is capped, so the price stays within a maximum fee that covers the base fee.
  --
  -- Blob and set code transactions, of EIP-4844 and EIP-7702, price like `T_x = 2`.
  | .feeMarket tx => feeMarket tx.maxPriorityFeePerGas.toNat tx.maxFeePerGas.toNat
  | .blob tx => feeMarket tx.maxPriorityFeePerGas.toNat tx.maxFeePerGas.toNat
  | .setCode tx => feeMarket tx.maxPriorityFeePerGas.toNat tx.maxFeePerGas.toNat
where
  /-- The base fee plus the priority fee, capped so that the sum stays within the maximum fee. -/
  feeMarket (maxPriorityFee maxFee : Nat) : Nat :=
    -- `p = f + H_f`, with `f = min(T_f, T_m - H_f)`.
    --
    -- A maximum fee below the base fee makes `T_m - H_f` stop at 0 here.
    --
    -- The price is then the base fee, and the checks of the block reject the transaction.
    min maxPriorityFee (maxFee - baseFee) + baseFee

/-- The base fee per gas at which a transaction pays for its gas, in a block at `fork`.

It is the base fee of the block.

A simulation can lower it to 0 for a transaction with a maximum fee per gas of 0. -/
def paidBaseFee {fork : Fork} (env : BlockEnvironment fork) (tx : Transaction)
    (lifted : LiftedRules := {}) : Nat :=
  if lifted.zeroFee && tx.maxFeePerGas == 0 then 0 else baseFeeOf env

/-! ## The gas of the run -/

/-- The gas that a transaction gives to its first frame. -/
structure GasAllocation where
  /-- The execution gas of the frame. -/
  execution : Nat
  /-- The state gas reservoir of the frame, empty before Glamsterdam. -/
  reservoir : Nat
  deriving DecidableEq, Repr

/-- Split the gas of a transaction past its intrinsic gas `intrinsic`, at `fork`.

[EIP-8037][eip8037] defines the split.

[eip8037]: https://eips.ethereum.org/EIPS/eip-8037#transaction-level-gas-accounting-reservoir-model -/
def allocateGas (fork : Fork) (tx : Transaction) (intrinsic : Nat) (lifted : LiftedRules := {}) :
    GasAllocation :=
  -- The gas past the intrinsic gas, the Yellow Paper's `g = T_g - g_0`.
  let evmGas := tx.gas.toNat - intrinsic
  if fork ≥ .glamsterdam then
    -- A simulation can lift the cap of `2^24`: all of `g` is then execution gas.
    if lifted.gasCap then ⟨evmGas, 0⟩
    else
      -- The execution gas is the least of `g` and `2^24` minus the intrinsic gas.
      --
      -- So the execution gas and the intrinsic gas together stay within `2^24`.
      let execution := min (TX_MAX_GAS_LIMIT - intrinsic) evmGas
      -- The rest of `g` fills the state gas reservoir, which comes back to the sender unused.
      ⟨execution, evmGas - execution⟩
  -- Before Glamsterdam, all of `g` is execution gas, with no reservoir.
  else ⟨evmGas, 0⟩

/-! ## The gas used -/

/-- The quotient that caps the refund: 2, and 5 from London.

[EIP-3529](https://eips.ethereum.org/EIPS/eip-3529#specification) raises it. -/
def maxRefundQuotient (fork : Fork) : Nat :=
  (Evm.gasSchedule fork).MAX_REFUND_QUOTIENT

/-- How the refund counter compares with its cap, with the gas that comes back. -/
inductive Refund where
  /-- The counter is 0. -/
  | none
  /-- The counter, below the cap. -/
  | belowCap (amount : Nat)
  /-- The counter, equal to the cap. -/
  | atCap (amount : Nat)
  /-- The cap, below the counter. -/
  | capped (amount : Nat)
  deriving DecidableEq, Repr

/-- The gas that comes back, before the call data floor applies. -/
def Refund.amount : Refund → Nat
  | .none => 0
  | .belowCap amount | .atCap amount | .capped amount => amount

/-- Compare the refund counter with its cap, for `used` gas used before the refund. -/
def refundOf (fork : Fork) (used refundCounter : Nat) : Refund :=
  -- The cap is `floor((T_g - g') / 5)`; before London the divisor is 2.
  let cap := used / maxRefundQuotient fork
  if refundCounter = 0 then .none
  else if refundCounter < cap then .belowCap refundCounter
  else if refundCounter = cap then .atCap refundCounter
  else .capped cap

/-- The gas that comes back from the refund counter, for `used` gas used before the refund.

It is the counter, at most the gas used divided by the quotient of the fork. -/
def gasRefund (fork : Fork) (used refundCounter : Nat) : Nat :=
  -- It is `min(floor((T_g - g') / 5), A_r)`; before London, divisor 2 and counter `A'_r`.
  (refundOf fork used refundCounter).amount

/-- The gas that a transaction uses at `fork`, from the gas left and the refund counter.

From Pectra, it is at least the call data floor of [EIP-7623][eip7623].

From Glamsterdam, the gas left holds the execution gas left and the state gas reservoir left.

[eip7623]: https://eips.ethereum.org/EIPS/eip-7623#specification -/
def gasUsed (fork : Fork) (sender : Address) (tx : Transaction) (gasLeft refundCounter : Nat) :
    Nat :=
  -- The gas used before the refund, the Yellow Paper's `T_g - g'`.
  --
  -- From Glamsterdam the gas left also holds the state gas left in the reservoir.
  let used := tx.gas.toNat - gasLeft
  -- The gas used after the refund, `T_g - g*`.
  let afterRefund := used - gasRefund fork used refundCounter
  -- From Pectra, the floor of EIP-7623 applies.
  --
  -- The gas used is then at least the call data floor.
  if fork ≥ .pectra then max afterRefund (calldataFloor fork sender tx) else afterRefund

/-! ## The payments -/

/-- Where the wei of the gas limit of a transaction go, once it has run. -/
structure Settlement where
  /-- The gas that the transaction used. -/
  gasUsed : Nat
  /-- The wei that the sender gets back, for the gas that it did not use. -/
  senderRefund : Nat
  /-- The wei that the beneficiary of the block gets, for the priority fee. -/
  priorityFee : Nat
  /-- The wei that are burned, for the base fee. -/
  burned : Nat
  deriving DecidableEq, Repr

/-- The priority fee of a transaction that used `used` gas, at the base fee `baseFee`, in wei.

It is the gas used times the price per gas above the base fee. -/
def priorityFeeOf (baseFee used : Nat) (tx : Transaction) : Nat :=
  -- The priority fee per gas is the price per gas minus the base fee.
  --
  -- The fee is the gas used after the refund times that priority fee per gas.
  --
  -- That is the Shanghai paper's `(T_g - g*) f`.
  used * (effectiveGasPrice baseFee tx - baseFee)

/-- Where the wei of a transaction from `sender` go at `fork` and at a base fee of `baseFee`. -/
def settlement (fork : Fork) (baseFee : Nat) (sender : Address) (tx : Transaction)
    (gasLeft refundCounter : Nat) : Settlement :=
  let used := gasUsed fork sender tx gasLeft refundCounter
  let price := effectiveGasPrice baseFee tx
  { gasUsed := used
    -- The gas left after the refund, times the price per gas: the Shanghai paper's `g* p`.
    senderRefund := (tx.gas.toNat - used) * price
    priorityFee := priorityFeeOf baseFee used tx
    -- The base fee of the gas used, which the paper credits to no account.
    burned := used * baseFee }

/-! ## The gas of the block -/

/-- The gas that a block counts, for some of its transactions or for one.

From Glamsterdam, it counts execution gas and state gas apart, by [EIP-8037][eip8037].

[eip8037]: https://eips.ethereum.org/EIPS/eip-8037#multidimensional-metering-for-state-creation-costs
-/
structure BlockGas where
  /-- The gas of the transactions, which from Glamsterdam is their execution gas. -/
  execution : Nat
  /-- The state gas of the transactions, 0 before Glamsterdam. -/
  state : Nat
  /-- The blob gas of the transactions. -/
  blob : Nat
  deriving DecidableEq, Repr

namespace BlockGas

/-- The counts of a block before its first transaction. -/
def zero : BlockGas := ⟨0, 0, 0⟩

/-- The counts of two parts of a block together. -/
def add (a b : BlockGas) : BlockGas :=
  ⟨a.execution + b.execution, a.state + b.state, a.blob + b.blob⟩

/-- The counts of some parts of a block together. -/
def sum (parts : List BlockGas) : BlockGas :=
  parts.foldr add zero

/-- The gas used in the header of a block: the larger of the execution gas and the state gas.

Before Glamsterdam the state gas is 0, so it is the gas of the transactions.

[EIP-8037][eip8037] defines it.

[eip8037]: https://eips.ethereum.org/EIPS/eip-8037#block-level-gas-accounting -/
def gasUsed (counts : BlockGas) : Nat :=
  -- EIP-8037 sets the gas used of the header to the larger of the two counts.
  max counts.execution counts.state

end BlockGas

/-- The gas that a transaction from `sender` adds to the counts of its block at `fork`.

The run hands back the gas left `gasLeft`, the refund counter and the net state gas used.

[EIP-7778][eip7778] stops the refund from lowering the gas of a block.

[EIP-8037][eip8037] splits that gas into the two counts.

[eip7778]: https://eips.ethereum.org/EIPS/eip-7778#specification
[eip8037]: https://eips.ethereum.org/EIPS/eip-8037#integration-with-eip-7778 -/
def transactionBlockGas (fork : Fork) (sender : Address) (tx : Transaction)
    (gasLeft refundCounter : Nat) (stateGasUsed : Int) : BlockGas :=
  if fork ≥ .glamsterdam then
    -- The state gas used, where a negative amount counts as 0.
    let state := stateGasUsed.toNat
    -- The gas used before the refund minus that state gas, at least the call data floor.
    --
    -- The block counts the execution gas before the refund.
    --
    -- The gas left here already holds the state gas left in the reservoir.
    ⟨max (tx.gas.toNat - gasLeft - state) (calldataFloor fork sender tx), state,
      -- The blob gas of the transaction.
      calculateTotalBlobGas tx⟩
  -- Before Glamsterdam, the block counts the gas that the transaction uses, then the blob gas.
  --
  -- That is the gas used after the refund.
  else ⟨gasUsed fork sender tx gasLeft refundCounter, 0, calculateTotalBlobGas tx⟩

/-! ## The changes to the state -/

/-- Add `amount` wei to the balance of an address, which must stay below 2^256. -/
def creditEther (fork : Fork) (state : TransactionState) (address : Address) (amount : Nat) :
    Except StateError TransactionState :=
  if amount < 2 ^ 256 then state.createEther fork address (BitVec.ofNat 256 amount)
  else .error (.balanceOverflow address)

/-- Buy the gas of a transaction at `fork`: add one to the nonce of the sender, and take the fee.

This is only the deduction: the checks of the block ask for the balance at the maximum fees.

From Dencun, the fee includes the fee of the blobs of [EIP-4844][eip4844].

[eip4844]: https://eips.ethereum.org/EIPS/eip-4844#gas-accounting -/
def buyGas {fork : Fork} (env : BlockEnvironment fork) (state : TransactionState)
    (sender : Address) (tx : Transaction) (lifted : LiftedRules := {}) :
    Except StateError TransactionState := do
  -- The fee is the whole gas limit times the price per gas, plus the fee of the blobs.
  --
  -- The fee of the blobs is their blob gas times the base fee per blob gas, 0 without blobs.
  --
  -- A simulation can charge a maximum fee per gas of 0 at a base fee of 0.
  let fee := tx.gas.toNat * effectiveGasPrice (paidBaseFee env tx lifted) tx +
    calculateTotalBlobGas tx * blobGasPriceOf env
  -- The nonce of the sender grows by one.
  let state ← state.incrementNonce fork sender
  -- The balance of the sender loses the fee.
  --
  -- The checks of the block make this hold; a short balance is an error here.
  --
  -- So it fails if the sender does not hold the fee.
  state.modifyState fork sender fun account =>
    if fee ≤ account.balance.toNat then
      .ok { account with balance := BitVec.ofNat 256 (account.balance.toNat - fee) }
    else .error (.insufficientBalance sender)

/-- Pay the priority fee `fee` to the beneficiary `coinbase` at `fork`.

From Spurious Dragon to Paris, a fee of 0 to a beneficiary with balance 0 still touches it.

[EIP-161](https://eips.ethereum.org/EIPS/eip-161#specification) gives this example of a touch.

From Paris, a change that leaves an account empty deletes it anyway. -/
def payBeneficiary (fork : Fork) (state : TransactionState) (coinbase : Address) (fee : Nat) :
    Except StateError TransactionState :=
  -- From Spurious Dragon until Paris, a balance of 0 after the fee credits nothing.
  --
  -- So a fee of 0 to a beneficiary with balance 0 creates no account.
  --
  -- That fee still touches the beneficiary.
  --
  -- So the beneficiary is then deleted if its account exists and is empty.
  --
  -- Otherwise, the beneficiary gets the fee.
  if fork ≥ .spuriousDragon ∧ fork < .paris ∧ (state.getAccount coinbase).balance.toNat + fee = 0
  then
    .ok (if state.accountExistsAndIsEmpty coinbase then state.destroyAccount coinbase else state)
  else creditEther fork state coinbase fee

/-- Settle the gas of a transaction at `fork`, once it has run.

It returns the state and the gas used. -/
def settleGas {fork : Fork} (env : BlockEnvironment fork) (state : TransactionState)
    (sender : Address) (tx : Transaction) (gasLeft refundCounter : Nat)
    (lifted : LiftedRules := {}) : Except StateError (TransactionState × Nat) := do
  -- A simulation can charge a maximum fee per gas of 0 at a base fee of 0.
  let s := settlement fork (paidBaseFee env tx lifted) sender tx gasLeft refundCounter
  -- First, the sender gets back the wei of its refund.
  --
  -- From Glamsterdam the gas left includes the state gas reservoir left.
  --
  -- So the sender gets that reservoir back.
  let state ← creditEther fork state sender s.senderRefund
  -- Then the beneficiary gets the priority fee.
  let state ← payBeneficiary fork state env.coinbase s.priorityFee
  -- The result is the gas used after the refund, which the sender pays and the receipts count.
  return (state, s.gasUsed)

end EthLib.Execution.Transactions
