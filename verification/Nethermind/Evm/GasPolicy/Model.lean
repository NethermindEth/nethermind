/-!
# `EthereumGasPolicy`, as words

The EIP-8037 state-gas methods of `Nethermind.Evm.GasPolicy.EthereumGasPolicy`, written over the
words of its fields with the wrapping arithmetic of `ulong` and `long`. Each gate proves that the
compiled method computes the function of the same name here; `Refinement.lean` relates these
functions to EthLib's `StateGasMeter`.
-/

namespace GasPolicyProof

/-- The eight-byte fields of `EthereumGasPolicy`, in layout order (offsets 0 to 40). -/
structure Gas where
  /-- `Value`: the execution gas left, a `ulong`. -/
  value : BitVec 64
  /-- `StateReservoir`, a `long`. -/
  reservoir : BitVec 64
  /-- `StateGasUsed`, a `long`. -/
  used : BitVec 64
  /-- `StateGasSpill`, a `long`. -/
  spill : BitVec 64
  /-- `StateGasSpillRefunded`, a `long`. -/
  spillRefunded : BitVec 64
  /-- `UnspentGasBeforeHalt`, a `ulong`. -/
  unspent : BitVec 64
  deriving DecidableEq, Repr

/-- `Math.Min(long, long)`. -/
def smin (a b : BitVec 64) : BitVec 64 := BitVec.ofInt 64 (min a.toInt b.toInt)

/-- `Math.Max(long, long)`. -/
def smax (a b : BitVec 64) : BitVec 64 := BitVec.ofInt 64 (max a.toInt b.toInt)

namespace Gas

/-- `GetUnrefundedStateGasSpill`: the spill not yet credited back, at least 0. -/
def netSpill (g : Gas) : BitVec 64 := smax 0 (g.spill - g.spillRefunded)

/-- `CalculateStateGasSpill`: the part of a state charge that the reservoir does not cover. -/
def stateGasSpill (g : Gas) (cost : BitVec 64) : BitVec 64 :=
  if cost.toInt ≤ 0 then 0
  else if g.reservoir.toInt ≤ 0 then cost
  else if g.reservoir.toInt < cost.toInt then cost - g.reservoir
  else 0

/-- `TryConsumeStateGas` for a frame without an independent state pool: whether the charge
    succeeds, and the fields after it. A failed charge changes nothing. -/
def consumeStateGas (g : Gas) (cost : BitVec 64) : Bool × Gas :=
  if cost.toInt ≤ g.reservoir.toInt then
    (true, { g with reservoir := g.reservoir - cost, used := g.used + cost })
  else
    let spill := g.stateGasSpill cost
    if g.value < spill then (false, g)
    else (true, { g with
      value := g.value - spill
      reservoir := smin 0 g.reservoir
      used := g.used + cost
      spill := g.spill + spill })

/-- `RepayStateGasSpill`: the reservoir pays back the net spill to the execution gas. -/
def repay (g : Gas) : Gas :=
  let repayment := smin g.reservoir g.netSpill
  if repayment.toInt ≤ 0 then g
  else { g with
    value := g.value + repayment
    reservoir := g.reservoir - repayment
    spillRefunded := g.spillRefunded + repayment }

/-- `Refund`: the merge of a child that succeeds, field by field. -/
def refund (parent child : Gas) : Gas :=
  { parent with
    value := parent.value + child.value
    reservoir := parent.reservoir + child.reservoir
    used := parent.used + child.used
    spill := parent.spill + child.spill
    spillRefunded := parent.spillRefunded + child.spillRefunded }

/-- `RestoreChildStateGas`: the merge of a child that reverts. The caller returns the child's
    `Value` separately. -/
def restoreChild (parent child : Gas) : Gas :=
  { parent with
    value := parent.value + child.netSpill
    reservoir := parent.reservoir + (child.reservoir + child.used - child.netSpill) }

/-- `RestoreChildStateGasOnHalt`: the merge of a child that halts. -/
def restoreChildOnHalt (parent child : Gas) : Gas :=
  { parent with reservoir := parent.reservoir + (child.reservoir + child.used - child.netSpill) }

/-- `RefundStateGas(gas, amount, floor, trackSpillRefund)`: a refill of at most the state gas used
    above `floor`, to the execution gas first when the spill is tracked. -/
def refundStateGas (g : Gas) (amount floor : BitVec 64) (track : Bool) : Gas :=
  let applied := smin amount (smax 0 (g.used - floor))
  let toGasLeft := if track then smin applied g.netSpill else 0
  { g with
    value := g.value + toGasLeft
    reservoir := g.reservoir + (applied - toGasLeft)
    used := g.used - applied
    spillRefunded := if track then g.spillRefunded + toGasLeft else g.spillRefunded }

/-- `AddStateGasRefundToReservoir`: a refill of state gas that an ancestor frame paid for, to the
    execution gas first when the spill is tracked. -/
def addRefundToReservoir (g : Gas) (amount : BitVec 64) (track : Bool) : Gas :=
  let toGasLeft := if track then smin amount g.netSpill else 0
  { g with
    value := g.value + toGasLeft
    reservoir := g.reservoir + (amount - toGasLeft)
    spillRefunded := if track then g.spillRefunded + toGasLeft else g.spillRefunded }

/-- `RemoveStateGasRefundFromReservoir`: takes back an advanced refill, from the reservoir, then
    from the state gas used, then below the reservoir. -/
def removeRefundFromReservoir (g : Gas) (amount : BitVec 64) : Gas :=
  let fromReservoir := BitVec.ofInt 64 (max 0 (min g.reservoir.toInt amount.toInt))
  let g := { g with reservoir := g.reservoir - fromReservoir }
  let rest := amount - fromReservoir
  if rest.toInt ≤ 0 then g
  else
    let fromUsed := smin rest g.used
    { g with used := g.used - fromUsed, reservoir := g.reservoir - (rest - fromUsed) }

/-- `DiscardStateGas`: lowers the state gas used above `floor` by at most `amount`; the second
    component is what it could not lower. -/
def discardStateGas (g : Gas) (amount floor : BitVec 64) : Gas × BitVec 64 :=
  let applied := smin amount (smax 0 (g.used - floor))
  ({ g with used := g.used - applied }, amount - applied)

/-- `CreateChildFrameGas`: the caller after passing on its reservoir, and the child's fields. -/
def createChild (parent : Gas) (gas : BitVec 64) : Gas × Gas :=
  ({ parent with reservoir := 0 }, ⟨gas, parent.reservoir, 0, 0, 0, 0⟩)

end Gas

/-- `CombineBlockGas`: the gas used of a block from its two counts. -/
def combineBlockGas (execution state : BitVec 64) : BitVec 64 :=
  BitVec.ofNat 64 (max execution.toNat state.toNat)

/-- `Eip8037BlockGasInclusionCheck.CalculateBlockExecutionGas`. -/
def blockExecutionGas (gasUsed blockStateGas calldataFloor : BitVec 64) : BitVec 64 :=
  BitVec.ofNat 64 (max (gasUsed.toNat - blockStateGas.toNat) calldataFloor.toNat)

/-- The outcomes of `Eip8037BlockGasInclusionCheck.Validate`, as the `Outcome` enum's values. -/
def inclusionOutcome (limit execution state executionReservation stateReservation : BitVec 64) :
    BitVec 32 :=
  if limit < execution then 1
  else if limit < state then 2
  else if limit - execution < executionReservation then 1
  else if limit - state < stateReservation then 2
  else 0

end GasPolicyProof
