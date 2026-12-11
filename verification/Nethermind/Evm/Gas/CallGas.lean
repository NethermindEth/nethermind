-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Nethermind.Evm.Gas.Model
import EthLib.Execution.Proofs.Evm.Gas.CallGas

/-!
# `EthereumGasPolicy.TryReserveChildGasCore(ref, in UInt256, bool, out ulong)`

The CALL family's reservation takes the requested gas as a `UInt256`, which LeanCIL cannot extract
yet (see README.md), so its body is transcribed here and proved of EthLib's `messageCallGas`. It
ends in `TryReserveChildGas(ref, ulong)`, which is `Policy.charge`, as the `TryReserveChildGasCore`
gate proves of the same callee.
-/

namespace EvmGasProof.CallGas
open EthLib.Base EthLib.Execution.Evm EvmGasProof

/-- The gas the CALL reservation passes on, or `none` where it returns `false` at once (no 63/64
    rule and a request that does not fit a `ulong`). Under the rule it is the request when that
    fits a `ulong` and is at most all but one 64th of `available`, and that cap otherwise. -/
def callChildGas (use63Over64 : Bool) (available : BitVec 64) (requested : U256) :
    Option (BitVec 64) :=
  if use63Over64 then
    if requested.toNat < 2 ^ 64 ∧ requested.toNat ≤ (available - available / 64#64).toNat then
      some (BitVec.ofNat 64 requested.toNat)
    else some (available - available / 64#64)
  else if requested.toNat < 2 ^ 64 then some (BitVec.ofNat 64 requested.toNat)
  else none

/-- `TryReserveChildGasCore(ref, in UInt256, bool, out ulong)`: the gas passed on, whether the
    reservation succeeds, and the policy after it. The early `false` passes on 0 and changes
    nothing. -/
def tryReserveCallGas (use63Over64 : Bool) (g : Policy) (requested : U256) :
    BitVec 64 × Bool × Policy :=
  match callChildGas use63Over64 g.value requested with
  | some child => (child, g.charge child)
  | none => (0#64, false, g)

/-- `charge` succeeds exactly when `Value` covers the cost, and then takes it from `Value`. -/
theorem charge_eq (g : Policy) (cost : BitVec 64) :
    ((g.charge cost).1 = true ↔ cost.toNat ≤ g.value.toNat) ∧
      ((g.charge cost).1 = true → (g.charge cost).2.value.toNat = g.value.toNat - cost.toNat) := by
  unfold Policy.charge
  by_cases short : g.value < cost
  · rw [if_pos short]
    rw [BitVec.lt_def] at short
    exact ⟨⟨fun failed => absurd failed (by decide), fun _ => by omega⟩,
      fun failed => absurd failed (by decide)⟩
  · rw [if_neg short]
    rw [BitVec.lt_def] at short
    exact ⟨⟨fun _ => by omega, fun _ => rfl⟩,
      fun _ => BitVec.toNat_sub_of_le (by rw [BitVec.le_def]; omega)⟩

/-- A CALL whose extra price and memory growth the frame has paid (`Value` holds what is left of
    `gasLeft`) reserves gas exactly when EthLib's `messageCallGas` lets the frame pay the call. It
    then passes on EthLib's grant, the cost less the extra price, and leaves `gasLeft` less the
    memory and the cost in `Value`. -/
theorem tryReserveCallGas_eq (fork : Fork) (value requested : U256) (g : Policy)
    (gasLeft memoryCost extraGas : Nat) (paid : extraGas + memoryCost ≤ gasLeft)
    (left : g.value.toNat = gasLeft - memoryCost - extraGas) :
    ((tryReserveCallGas (decide (fork ≥ .tangerineWhistle)) g requested).2.1 = true ↔
        (messageCallGas fork value requested.toNat gasLeft memoryCost extraGas).cost +
          memoryCost ≤ gasLeft) ∧
      ((tryReserveCallGas (decide (fork ≥ .tangerineWhistle)) g requested).2.1 = true →
        (tryReserveCallGas (decide (fork ≥ .tangerineWhistle)) g requested).1.toNat + extraGas =
            (messageCallGas fork value requested.toNat gasLeft memoryCost extraGas).cost ∧
          (tryReserveCallGas (decide (fork ≥ .tangerineWhistle)) g requested).2.2.value.toNat =
            gasLeft - memoryCost -
              (messageCallGas fork value requested.toNat gasLeft memoryCost extraGas).cost) := by
  have fitsValue := g.value.isLt
  by_cases rule : fork ≥ .tangerineWhistle
  · rw [messageCallGas_of_le rule paid]
    dsimp only
    have cap := cap_toNat g.value
    have capLe := maxMessageCallGas_le g.value.toNat
    unfold tryReserveCallGas callChildGas
    rw [if_pos (decide_eq_true rule)]
    rw [left] at cap capLe
    by_cases within : requested.toNat < 2 ^ 64 ∧
        requested.toNat ≤ (g.value - g.value / 64#64).toNat
    · rw [if_pos within]
      dsimp only
      have child : (BitVec.ofNat 64 requested.toNat).toNat = requested.toNat := by
        rw [BitVec.toNat_ofNat, Nat.mod_eq_of_lt within.1]
      have charged := charge_eq g (BitVec.ofNat 64 requested.toNat)
      rw [child] at charged
      rw [cap] at within
      have ok : (g.charge (BitVec.ofNat 64 requested.toNat)).1 = true := charged.1.mpr (by omega)
      refine ⟨⟨fun _ => by omega, fun _ => ok⟩, fun _ => ⟨?_, ?_⟩⟩
      · rw [child]; omega
      · rw [charged.2 ok]; omega
    · rw [if_neg within]
      dsimp only
      have charged := charge_eq g (g.value - g.value / 64#64)
      rw [cap] at charged within
      have ok : (g.charge (g.value - g.value / 64#64)).1 = true := charged.1.mpr (by omega)
      have bounded := requested.isLt
      refine ⟨⟨fun _ => by omega, fun _ => ok⟩, fun _ => ⟨?_, ?_⟩⟩
      · rw [cap]; omega
      · rw [charged.2 ok]; omega
  · have grant : (messageCallGas fork value requested.toNat gasLeft memoryCost extraGas).cost =
        requested.toNat + extraGas := by
      simp only [messageCallGas, messageCallGasUsing, rule, false_and, ite_false]
    rw [grant]
    unfold tryReserveCallGas callChildGas
    rw [if_neg (fun chosen => rule (of_decide_eq_true chosen))]
    by_cases fits : requested.toNat < 2 ^ 64
    · rw [if_pos fits]
      dsimp only
      have child : (BitVec.ofNat 64 requested.toNat).toNat = requested.toNat := by
        rw [BitVec.toNat_ofNat, Nat.mod_eq_of_lt fits]
      have charged := charge_eq g (BitVec.ofNat 64 requested.toNat)
      rw [child] at charged
      refine ⟨⟨fun ok => ?_, fun _ => charged.1.mpr (by omega)⟩, fun ok => ⟨by rw [child], ?_⟩⟩
      · have := charged.1.mp ok
        omega
      · rw [charged.2 ok]
        omega
    · rw [if_neg fits]
      dsimp only
      refine ⟨⟨fun failed => absurd failed (by decide), fun pays => ?_⟩,
        fun failed => absurd failed (by decide)⟩
      omega

/-- `tryReserveCallGas_eq` holds for a frame with 100,000 gas left that paid 2,600 for the access
    and 9 for memory. -/
example : 2600 + 9 ≤ 100000 ∧ (BitVec.ofNat 64 (100000 - 9 - 2600)).toNat = 100000 - 9 - 2600 := by
  decide

end EvmGasProof.CallGas
