import Nethermind.Evm.GasPolicy.Model
import Nethermind.Evm.GasPolicy.Arith
import EthLib.Execution.Evm.Gas.StateGas
import EthLib.Execution.Transactions.Settlement
import EthLib.Execution.Transactions.Inclusion

namespace GasPolicyProof
open EthLib.Execution.Evm

/-- `g` holds the meter `m` of a frame without a commit, where `advance` is the state gas that
    the frame refilled to its reservoir without lowering its `StateGasUsed`. -/
structure Rel (g : Gas) (m : StateGasMeter) (advance : Int) : Prop where
  value : g.value.toNat = m.gasLeft
  reservoir : g.reservoir.toInt = m.reservoir
  refundedNonneg : 0 ≤ g.spillRefunded.toInt
  refundedLe : g.spillRefunded.toInt ≤ g.spill.toInt
  spill : g.spill.toInt - g.spillRefunded.toInt = m.spill
  used : g.used.toInt - advance = m.stateGasUsed

/-- No field of `g` reaches `2^60`, so no method wraps. EIP-8037 caps a transaction's whole gas
    limit at `TX_MAX_TOTAL_GAS_LIMIT` (`2^32 - 1`), so a transaction keeps every field far below. -/
structure Small (g : Gas) : Prop where
  value : g.value.toNat < 2 ^ 60
  reservoir : g.reservoir.toInt < 2 ^ 60
  used : 0 ≤ g.used.toInt ∧ g.used.toInt < 2 ^ 60
  spill : g.spill.toInt < 2 ^ 60

/-- A frame with 1000 gas and a reservoir of 900, as a policy and as EthLib's meter. -/
def startGas : Gas := ⟨1000, 900, 0, 0, 0, 0⟩

/-- `Rel` and `Small` hold together, on a fresh frame. -/
theorem startRel : Rel startGas (StateGasMeter.start 1000 900) 0 :=
  ⟨by decide, by decide, by decide, by decide, by decide, by decide⟩
theorem startSmall : Small startGas := ⟨by decide, by decide, by decide, by decide⟩

theorem Rel.netSpill {g : Gas} {m : StateGasMeter} {a : Int} (rel : Rel g m a)
    (small : Small g) : g.netSpill.toInt = m.spill := by
  have := rel.spill; have := rel.refundedLe; have := small.spill; have := rel.refundedNonneg
  unfold Gas.netSpill smax
  rw [toInt_sub (by omega) (by omega), toInt_ofInt (by simp; omega) (by simp; omega)]
  simp; omega

/-- Brings the facts about `g`, `m` and `c` into scope for `omega`. -/
macro "facts" rel:term:max small:term:max : tactic => `(tactic| (
  have := ($rel).value; have := ($rel).reservoir; have := ($rel).refundedNonneg
  have := ($rel).refundedLe; have := ($rel).spill; have := ($rel).used
  have := ($small).value; have := ($small).reservoir; have := ($small).used
  have := ($small).spill
  simp only [StateGasMeter.stateGasUsed] at *))

/-- A state charge that EthLib makes, `TryConsumeStateGas` makes the same way. -/
theorem consume_ok {g : Gas} {m m' : StateGasMeter} {a : Int} {c : BitVec 64} (rel : Rel g m a)
    (small : Small g) (pos : 0 < c.toInt) (cSmall : c.toInt < 2 ^ 60)
    (charged : m.chargeState c.toInt.toNat = .ok m') :
    (g.consumeStateGas c).1 = true ∧ Rel (g.consumeStateGas c).2 m' a := by
  facts rel small
  have cb := toInt_bounds c
  have ct : (c.toInt.toNat : Int) = c.toInt := Int.toNat_of_nonneg (by omega)
  unfold StateGasMeter.chargeState at charged
  unfold Gas.consumeStateGas
  split at charged
  · cases charged
    rw [ite_eq_left (by omega)]
    refine ⟨rfl, ⟨rel.value, ?_, rel.refundedNonneg, rel.refundedLe, rel.spill, ?_⟩⟩
    · dsimp only; rw [toInt_sub (by omega) (by omega)]; omega
    · dsimp only [StateGasMeter.stateGasUsed]; rw [toInt_add (by omega) (by omega)]; omega
  · split at charged
    · cases charged
      have spillIs : (g.stateGasSpill c).toInt = c.toInt - g.reservoir.toInt := by
        unfold Gas.stateGasSpill
        rw [ite_eq_right (by omega)]
        split
        · omega
        · rw [ite_eq_left (by omega), toInt_sub (by omega) (by omega)]
      have spillNat : ((g.stateGasSpill c).toNat : Int) = c.toInt - g.reservoir.toInt := by
        rw [toNat_of_nonneg (by omega), spillIs]
      have rOk : (smin 0 g.reservoir).toInt = 0 := by
        unfold smin; rw [toInt_ofInt (by simp; omega) (by simp; omega)]; simp; omega
      rw [ite_eq_right (by omega), ite_eq_right (by rw [BitVec.lt_def]; omega)]
      refine ⟨rfl, ⟨?_, ?_, rel.refundedNonneg, ?_, ?_, ?_⟩⟩
      all_goals dsimp only [StateGasMeter.stateGasUsed]
      · rw [BitVec.toNat_sub_of_le (by rw [BitVec.le_def]; omega)]; omega
      · rw [rOk]; omega
      all_goals rw [toInt_add (by omega) (by omega)]
      all_goals omega
    · cases charged

/-- A state charge that EthLib finds out of gas, `TryConsumeStateGas` refuses, changing nothing. -/
theorem consume_fail {g : Gas} {m : StateGasMeter} {a : Int} {c : BitVec 64} (rel : Rel g m a)
    (small : Small g) (pos : 0 < c.toInt) (cSmall : c.toInt < 2 ^ 60)
    (failed : m.chargeState c.toInt.toNat = .error .outOfGas) :
    g.consumeStateGas c = (false, g) := by
  facts rel small
  have ct : (c.toInt.toNat : Int) = c.toInt := Int.toNat_of_nonneg (by omega)
  unfold StateGasMeter.chargeState at failed
  unfold Gas.consumeStateGas Gas.stateGasSpill
  split at failed
  · cases failed
  split at failed
  · cases failed
  have h1 : ¬ c.toInt ≤ g.reservoir.toInt := by omega
  have h2 : ¬ c.toInt ≤ 0 := by omega
  have cb := toInt_bounds c
  simp only [h1, h2, if_false]
  by_cases h3 : g.reservoir.toInt ≤ 0
  · have : g.value < c := by
      rw [BitVec.lt_def]; have := toNat_of_nonneg (x := c) (by omega); omega
    simp [h3, this]
  · have h4 : g.reservoir.toInt < c.toInt := by omega
    have : g.value < c - g.reservoir := by
      have sub := toInt_sub (a := c) (b := g.reservoir) (by omega) (by omega)
      rw [BitVec.lt_def]; have := toNat_of_nonneg (x := c - g.reservoir) (by omega); omega
    simp [h3, h4, this]

/-- The hypotheses of `consume_ok` and `consume_fail` hold together: a charge of 100 fits the
    reservoir, and one of 2000 spills 1100, more than the gas left. -/
example := consume_ok startRel startSmall (c := 100) (by decide) (by decide) rfl
example := consume_fail startRel startSmall (c := 2000) (by decide) (by decide) rfl

end GasPolicyProof

namespace GasPolicyProof
open EthLib.Execution.Evm

theorem Rel.netSpill' {g : Gas} {m : StateGasMeter} {a : Int} (rel : Rel g m a) :
    g.netSpill.toInt = m.spill := by
  have := rel.spill; have := rel.refundedLe; have := rel.refundedNonneg
  have := toInt_bounds g.spill
  unfold Gas.netSpill
  rw [smax_toInt, toInt_sub (by omega) (by omega)]
  simp; omega

/-- `RepayStateGasSpill` repays as EthLib's `repay` does. -/
theorem repay_rel {g : Gas} {m : StateGasMeter} {a : Int} (rel : Rel g m a) (small : Small g) :
    Rel g.repay m.repay a := by
  facts rel small
  have ns := rel.netSpill'
  unfold Gas.repay StateGasMeter.repay
  have rep : (smin g.reservoir g.netSpill).toInt = min m.reservoir m.spill := by
    rw [smin_toInt, ns]; omega
  dsimp only
  split
  · have : min m.reservoir m.spill = 0 := by omega
    refine ⟨?_, ?_, rel.refundedNonneg, rel.refundedLe, ?_, ?_⟩ <;>
      simp only [StateGasMeter.stateGasUsed, this] <;> omega
  · have rn := toNat_of_nonneg (x := smin g.reservoir g.netSpill) (by omega)
    refine ⟨?_, ?_, ?_, ?_, ?_, ?_⟩ <;> dsimp only [StateGasMeter.stateGasUsed]
    · rw [BitVec.toNat_add]; rw [Nat.mod_eq_of_lt (by omega)]; omega
    all_goals (try rw [toInt_sub (by omega) (by omega)])
    all_goals (try rw [toInt_add (by omega) (by omega)])
    all_goals omega

/-- `CreateChildFrameGas` enters a child as EthLib's `enter` does. The caller's state gas used
    now counts the reservoir it passed on, so its advance drops by that reservoir. -/
theorem enter_rel {g : Gas} {m : StateGasMeter} {a : Int} (rel : Rel g m a) (gas : BitVec 64) :
    Rel (g.createChild gas).1 (m.enter gas.toNat).1 (a - m.reservoir) ∧
      Rel (g.createChild gas).2 (m.enter gas.toNat).2 0 := by
  have := rel.used; have := rel.reservoir
  simp only [StateGasMeter.stateGasUsed] at *
  refine ⟨⟨rel.value, by simp [StateGasMeter.enter, StateGasMeter.drain, Gas.createChild],
    rel.refundedNonneg, rel.refundedLe, rel.spill, ?_⟩, ⟨rfl, ?_, ?_, ?_, ?_, ?_⟩⟩
  all_goals simp only [Gas.createChild, StateGasMeter.enter, StateGasMeter.drain,
    StateGasMeter.start, StateGasMeter.stateGasUsed]
  all_goals first | rfl | (have z : (0 : BitVec 64).toInt = 0 := rfl; omega)

/-- `Refund` then `RepayStateGasSpill` merge a child that succeeds as EthLib's `absorb` does. -/
theorem absorb_ok_rel {p c : Gas} {mp mc : StateGasMeter} {a b : Int} (relP : Rel p mp a)
    (relC : Rel c mc b) (noCommit : mc.committed = 0) (small : Small (Gas.refund p c))
    (smallP : Small p) (smallC : Small c) :
    Rel (Gas.refund p c).repay (StateGasMeter.absorb mp mc true) (a + b + mc.grant) := by
  have merged : Rel (Gas.refund p c)
      { mp with gasLeft := mp.gasLeft + mc.gasLeft, reservoir := mp.reservoir + mc.reservoir,
                spill := mp.spill + mc.spill } (a + b + mc.grant) := by
    facts relP smallP
    facts relC smallC
    have := small.value; have := small.reservoir; have := small.used; have := small.spill
    have := toInt_bounds p.spillRefunded; have := toInt_bounds c.spillRefunded
    refine ⟨?_, ?_, ?_, ?_, ?_, ?_⟩ <;> dsimp only [Gas.refund, StateGasMeter.stateGasUsed] at *
    · rw [BitVec.toNat_add, Nat.mod_eq_of_lt (by omega)]; omega
    all_goals (try rw [toInt_add (a := p.spillRefunded) (by omega) (by omega)])
    all_goals (try rw [toInt_add (a := p.spill) (by omega) (by omega)])
    all_goals (try rw [toInt_add (a := p.used) (by omega) (by omega)])
    all_goals (try rw [toInt_add (a := p.reservoir) (by omega) (by omega)])
    all_goals omega
  exact repay_rel merged small

/-- The hypotheses of `repay_rel`, `enter_rel` and the merges hold together, for a child that is a
    fresh frame (no commit, at its entry baseline). -/
example := repay_rel startRel startSmall
example := enter_rel startRel 100
example := absorb_ok_rel startRel startRel rfl ⟨by decide, by decide, by decide, by decide⟩ startSmall
  startSmall

theorem absorb_false (mp mc : StateGasMeter) : StateGasMeter.absorb mp mc false =
    { mp with gasLeft := mp.gasLeft + mc.gasLeft, reservoir := mp.reservoir + mc.reservoir,
              spill := mp.spill + mc.spill } := rfl

/-- `RestoreChildStateGas`, with the child's `Value` returned first, merges a child that reverts as
    EthLib's `absorb` of its `restore` does, for a child that refilled no state gas ahead. -/
theorem absorb_revert_rel {p c : Gas} {mp mc : StateGasMeter} {a : Int} (relP : Rel p mp a)
    (relC : Rel c mc 0) (noCommit : mc.committed = 0) (atEntry : mc.baseline = mc.grant)
    (smallP : Small p) (smallC : Small c)
    (room : p.value.toNat + c.value.toNat + mc.spill < 2 ^ 60) :
    Rel (Gas.restoreChild { p with value := p.value + c.value } c)
      (StateGasMeter.absorb mp mc.restore false) (a + mc.grant) := by
  rw [absorb_false]
  have ns := relC.netSpill'
  facts relP smallP
  facts relC smallC
  have := toInt_bounds c.reservoir; have := toInt_bounds c.used
  have rest : (c.reservoir + c.used - c.netSpill).toInt = mc.grant := by
    rw [toInt_sub (by rw [toInt_add (by omega) (by omega)]; omega)
      (by rw [toInt_add (by omega) (by omega)]; omega), toInt_add (by omega) (by omega)]
    omega
  have nn := toNat_of_nonneg (x := c.netSpill) (by omega)
  refine ⟨?_, ?_, relP.refundedNonneg, relP.refundedLe, relP.spill, ?_⟩ <;>
    dsimp only [Gas.restoreChild, StateGasMeter.absorb, StateGasMeter.restore,
      StateGasMeter.stateGasUsed] at *
  · rw [BitVec.toNat_add, BitVec.toNat_add, Nat.mod_eq_of_lt (by omega),
      Nat.mod_eq_of_lt (by omega)]
    omega
  · rw [toInt_add (by omega) (by omega), rest]; omega
  · omega

/-- `RestoreChildStateGasOnHalt` merges a child that halts as EthLib's `absorb` of its `halt`
    does, for a child that refilled no state gas ahead. -/
theorem absorb_halt_rel {p c : Gas} {mp mc : StateGasMeter} {a : Int} (relP : Rel p mp a)
    (relC : Rel c mc 0) (noCommit : mc.committed = 0) (atEntry : mc.baseline = mc.grant)
    (smallP : Small p) (smallC : Small c) :
    Rel (Gas.restoreChildOnHalt p c) (StateGasMeter.absorb mp mc.halt false) (a + mc.grant) := by
  rw [absorb_false]
  have ns := relC.netSpill'
  facts relP smallP
  facts relC smallC
  have := toInt_bounds c.reservoir; have := toInt_bounds c.used
  have rest : (c.reservoir + c.used - c.netSpill).toInt = mc.grant := by
    rw [toInt_sub (by rw [toInt_add (by omega) (by omega)]; omega)
      (by rw [toInt_add (by omega) (by omega)]; omega), toInt_add (by omega) (by omega)]
    omega
  refine ⟨?_, ?_, relP.refundedNonneg, relP.refundedLe, relP.spill, ?_⟩ <;>
    dsimp only [Gas.restoreChildOnHalt, StateGasMeter.absorb, StateGasMeter.halt,
      StateGasMeter.restore, StateGasMeter.stateGasUsed] at *
  · omega
  · rw [toInt_add (by omega) (by omega), rest]; omega
  · omega

example := absorb_revert_rel startRel startRel rfl rfl startSmall startSmall (by decide)
example := absorb_halt_rel startRel startRel rfl rfl startSmall startSmall

/-- The refill of `CreditStateGasRefund`: `RefundStateGas` up to the state gas used above the
    floor, then `AddStateGasRefundToReservoir` for the rest, which becomes an advance. -/
def refill (g : Gas) (amount floor : BitVec 64) : Gas × BitVec 64 :=
  let applied := smin amount (smax 0 (g.used - floor))
  ((g.refundStateGas amount floor true).addRefundToReservoir (amount - applied) true,
    amount - applied)

theorem refill_rel {g : Gas} {m : StateGasMeter} {a : Int} (rel : Rel g m a) (small : Small g)
    {amount floor : BitVec 64} (amountNonneg : 0 ≤ amount.toInt) (amountSmall : amount.toInt < 2 ^ 60)
    (floorNonneg : 0 ≤ floor.toInt) (floorSmall : floor.toInt < 2 ^ 60) :
    Rel (refill g amount floor).1 (m.refill amount.toInt.toNat) (a + (refill g amount floor).2.toInt) := by
  have ns := rel.netSpill'
  facts rel small
  have := toInt_bounds g.spillRefunded
  have at' : (amount.toInt.toNat : Int) = amount.toInt := Int.toNat_of_nonneg amountNonneg
  have uf : (g.used - floor).toInt = g.used.toInt - floor.toInt := toInt_sub (by omega) (by omega)
  have ap : (smin amount (smax 0 (g.used - floor))).toInt =
      min amount.toInt (max 0 (g.used.toInt - floor.toInt)) := by
    rw [smin_toInt, smax_toInt, uf]; simp
  unfold refill Gas.refundStateGas Gas.addRefundToReservoir
  simp only [↓reduceIte]
  generalize smin amount (smax 0 (g.used - floor)) = applied at ap ⊢
  have t1 : (smin applied g.netSpill).toInt = min applied.toInt m.spill := by rw [smin_toInt, ns]
  generalize smin applied g.netSpill = t at t1 ⊢
  have pend : (amount - applied).toInt = amount.toInt - applied.toInt :=
    toInt_sub (by omega) (by omega)
  have sr1 : (g.spillRefunded + t).toInt = g.spillRefunded.toInt + t.toInt :=
    toInt_add (by omega) (by omega)
  let g1 : Gas := ⟨g.value + t, g.reservoir + (applied - t), g.used - applied, g.spill,
    g.spillRefunded + t, g.unspent⟩
  have ns2 : g1.netSpill.toInt = m.spill - t.toInt := by
    show (smax 0 (g.spill - (g.spillRefunded + t))).toInt = _; rw [smax_toInt, toInt_sub (by omega) (by omega), sr1]; simp; omega
  have t2 : (smin (amount - applied) g1.netSpill).toInt =
      min (amount.toInt - applied.toInt) (m.spill - t.toInt) := by rw [smin_toInt, ns2, pend]
  change Rel ⟨g1.value + _, g1.reservoir + _, g1.used, g1.spill, g1.spillRefunded + _, g1.unspent⟩ _ _
  generalize smin (amount - applied) g1.netSpill = u at t2 ⊢
  have tn := toNat_of_nonneg (x := t) (by omega)
  have un := toNat_of_nonneg (x := u) (by omega)
  have at1 : (applied - t).toInt = applied.toInt - t.toInt := toInt_sub (by omega) (by omega)
  have r1 : (g.reservoir + (applied - t)).toInt = g.reservoir.toInt + applied.toInt - t.toInt := by
    rw [toInt_add (by omega) (by omega), at1]; omega
  have au : (amount - applied - u).toInt = amount.toInt - applied.toInt - u.toInt := by
    rw [toInt_sub (by omega) (by omega), pend]
  refine ⟨?_, ?_, ?_, ?_, ?_, ?_⟩ <;>
    dsimp only [g1, StateGasMeter.refill, StateGasMeter.stateGasUsed]
  · rw [BitVec.toNat_add, BitVec.toNat_add, Nat.mod_eq_of_lt (by omega),
      Nat.mod_eq_of_lt (by omega)]
    omega
  · rw [toInt_add (by omega) (by omega), r1, au]; omega
  · rw [toInt_add (by omega) (by omega), sr1]; omega
  · rw [toInt_add (by omega) (by omega), sr1]; omega
  · rw [toInt_add (by omega) (by omega), sr1]; omega
  · rw [toInt_sub (by omega) (by omega), pend]; omega

example := refill_rel startRel startSmall (amount := 10) (floor := 0) (by decide) (by decide)
  (by decide) (by decide)

end GasPolicyProof

namespace GasPolicyProof
open EthLib.Execution.Transactions
open EthLib.Execution.Evm (BlockEnvironment)

/-- `CombineBlockGas` is the gas used of EthLib's `BlockGas`. -/
theorem combineBlockGas_eq (execution state blob : BitVec 64) :
    (combineBlockGas execution state).toNat =
      BlockGas.gasUsed ⟨execution.toNat, state.toNat, blob.toNat⟩ := by
  unfold combineBlockGas BlockGas.gasUsed
  rw [BitVec.toNat_ofNat, Nat.mod_eq_of_lt (by have := execution.isLt; have := state.isLt; omega)]

theorem blockExecutionGas_toNat (gasUsed state floor : BitVec 64) :
    (blockExecutionGas gasUsed state floor).toNat = max (gasUsed.toNat - state.toNat) floor.toNat := by
  unfold blockExecutionGas
  rw [BitVec.toNat_ofNat, Nat.mod_eq_of_lt (by have := gasUsed.isLt; have := floor.isLt; omega)]

/-- From Glamsterdam, `CalculateBlockExecutionGas` is the execution count of EthLib's
    `transactionBlockGas`, given the gas used before the refund, the state gas and the call data
    floor of the transaction. -/
theorem blockExecutionGas_eq {fork : EthLib.Base.Fork} (glamsterdam : fork ≥ .glamsterdam)
    (sender : EthLib.Base.Address) (tx : Transaction) (gasLeft refundCounter : Nat)
    (stateGasUsed : Int) (gasUsed state floor : BitVec 64)
    (used : gasUsed.toNat = tx.gas.toNat - gasLeft) (charged : state.toNat = stateGasUsed.toNat)
    (floored : floor.toNat = calldataFloor fork sender tx) :
    (blockExecutionGas gasUsed state floor).toNat =
      (transactionBlockGas fork sender tx gasLeft refundCounter stateGasUsed).execution := by
  rw [blockExecutionGas_toNat]
  unfold transactionBlockGas
  simp only [glamsterdam, ite_true]
  omega

/-- `Validate` returns 0 exactly when both reservations fit in what the block has left. The
    reservations are positive, as a transaction's gas limit is at least its intrinsic gas. -/
theorem inclusionOutcome_ok_iff (limit execution state eRes sRes : BitVec 64)
    (ePos : 0 < eRes.toNat) (sPos : 0 < sRes.toNat) :
    inclusionOutcome limit execution state eRes sRes = 0 ↔
      ¬ limit.toNat - execution.toNat < eRes.toNat ∧ ¬ limit.toNat - state.toNat < sRes.toNat := by
  unfold inclusionOutcome
  simp only [BitVec.lt_def]
  by_cases h1 : limit.toNat < execution.toNat
  · simp only [h1, ite_true]
    exact ⟨fun h => absurd h (by decide), fun h => absurd h.1 (by omega)⟩
  by_cases h2 : limit.toNat < state.toNat
  · simp only [h1, h2, ite_true, ite_false]
    exact ⟨fun h => absurd h (by decide), fun h => absurd h.2 (by omega)⟩
  simp only [h1, h2, ite_false]
  rw [BitVec.toNat_sub_of_le (by rw [BitVec.le_def]; omega),
    BitVec.toNat_sub_of_le (by rw [BitVec.le_def]; omega)]
  split
  · exact ⟨fun h => absurd h (by decide), fun h => absurd h.1 (by omega)⟩
  split
  · exact ⟨fun h => absurd h (by decide), fun h => absurd h.2 (by omega)⟩
  exact ⟨fun _ => ⟨by omega, by omega⟩, fun _ => rfl⟩

/-- Positive reservations are satisfiable, with an outcome of either kind. -/
example : inclusionOutcome 100 10 10 5 5 = 0 :=
  (inclusionOutcome_ok_iff 100 10 10 5 5 (by decide) (by decide)).mpr (by decide)
example : inclusionOutcome 100 10 98 5 5 ≠ 0 := by decide

/-- The blob hypothesis of `inclusionOutcome_eq_checkBlockGas` holds in every block for any
    transaction without blobs. -/
example {fork : EthLib.Base.Fork} (env : BlockEnvironment fork) (used : BlockGas)
    (tx : FeeMarketTransaction) :
    ¬ maxBlobGasPerBlock env - used.blob <
      EthLib.Execution.Fees.BlobBaseFee.calculateTotalBlobGas (.feeMarket tx) := by
  simp [EthLib.Execution.Fees.BlobBaseFee.calculateTotalBlobGas]

/-- From Glamsterdam, `Validate` returns 0 exactly when EthLib's `checkBlockGas` admits the
    transaction, given the block's limit and use, the transaction's execution capacity and gas
    limit as reservations, and a blob check that passes (`Validate` does not check blob gas). -/
theorem inclusionOutcome_eq_checkBlockGas {fork : EthLib.Base.Fork}
    (glamsterdam : fork ≥ .glamsterdam) (env : BlockEnvironment fork) (used : BlockGas)
    (tx : Transaction) (lifted : LiftedRules) (limit execution state eRes sRes : BitVec 64)
    (limited : limit.toNat = env.gasLimit) (executed : execution.toNat = used.execution)
    (stated : state.toNat = used.state) (capacity : eRes.toNat = executionCapacity fork tx lifted)
    (gasLimit : sRes.toNat = tx.gas.toNat) (ePos : 0 < eRes.toNat) (sPos : 0 < sRes.toNat)
    (blob : ¬ maxBlobGasPerBlock env - used.blob <
      EthLib.Execution.Fees.BlobBaseFee.calculateTotalBlobGas tx) :
    inclusionOutcome limit execution state eRes sRes = 0 ↔
      checkBlockGas env used tx lifted = .ok () := by
  rw [inclusionOutcome_ok_iff limit execution state eRes sRes ePos sPos]
  unfold checkBlockGas failIf
  rw [← limited, ← executed, ← stated, ← capacity, ← gasLimit]
  by_cases a : limit.toNat - execution.toNat < eRes.toNat <;>
    by_cases b : limit.toNat - state.toNat < sRes.toNat <;>
    simp [a, b, blob, glamsterdam, bind, Except.bind]

end GasPolicyProof
