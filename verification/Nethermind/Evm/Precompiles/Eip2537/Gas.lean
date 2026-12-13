-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Execution.Evm.Precompiles.Bls12381
import EthLib.Execution.Proofs.Evm.Precompiles.Bls12381.Gas

/-!
# EIP-2537 sizes and gas

The sizes the seven BLS12-381 precompiles read, and transcriptions of their `BaseGasCost`,
`DataGasCost` and `ValidateInputLength`, with `Eip2537.DiscountForG1`, `DiscountForG2` and
`_discountTable`, proved equal to EthLib's `Execution/Evm/Precompiles/Bls12381` prices and length
rules for every input length.
-/

namespace Eip2537Proof
open EthLib.Execution.Evm.Precompiles.Bls12381

/-! ## Sizes -/

/-- `Eip2537.LenFpPad`: the zero bytes in front of a field element. -/
macro "blsFpPadBytes" : term => `(16)

theorem blsFpPadBytes_eq : (blsFpPadBytes : Nat) = PAD_BYTES := rfl

/-- `Eip2537.LenFpTrimmed`: the big-endian bytes of a field element. -/
macro "blsFpTrimmedBytes" : term => `(48)

theorem blsFpTrimmedBytes_eq : (blsFpTrimmedBytes : Nat) = FP_BYTES := rfl

/-- `Eip2537.LenFp`: a padded field element. -/
macro "blsFpBytes" : term => `(64)

theorem blsFpBytes_eq : (blsFpBytes : Nat) = PAD_BYTES + FP_BYTES := rfl

/-- `Eip2537.LenG1`: a G1 point, `x` then `y`. -/
macro "blsG1Bytes" : term => `(128)

theorem blsG1Bytes_eq : (blsG1Bytes : Nat) = G1_BYTES := rfl

theorem blsG1Bytes_fp : (blsG1Bytes : Nat) = 2 * blsFpBytes := rfl

/-- `Eip2537.LenG2`: a G2 point, `x.c0`, `x.c1`, `y.c0`, `y.c1`. -/
macro "blsG2Bytes" : term => `(256)

theorem blsG2Bytes_eq : (blsG2Bytes : Nat) = G2_BYTES := rfl

theorem blsG2Bytes_fp : (blsG2Bytes : Nat) = 4 * blsFpBytes := rfl

/-- The 32-byte scalar of an MSM item. -/
macro "blsScalarBytes" : term => `(32)

/-- `Bls12381G1MsmPrecompile.ItemSize`: a G1 point, then a scalar. -/
macro "blsG1ItemBytes" : term => `(160)

theorem blsG1ItemBytes_eq : (blsG1ItemBytes : Nat) = LENGTH_PER_PAIR_G1 := rfl

theorem blsG1ItemBytes_parts : (blsG1ItemBytes : Nat) = blsG1Bytes + blsScalarBytes := rfl

/-- `Bls12381G2MsmPrecompile.ItemSize`: a G2 point, then a scalar. -/
macro "blsG2ItemBytes" : term => `(288)

theorem blsG2ItemBytes_eq : (blsG2ItemBytes : Nat) = LENGTH_PER_PAIR_G2 := rfl

theorem blsG2ItemBytes_parts : (blsG2ItemBytes : Nat) = blsG2Bytes + blsScalarBytes := rfl

/-- `Bls12381PairingCheckPrecompile.PairSize`: a G1 point, then a G2 point. -/
macro "blsPairBytes" : term => `(384)

theorem blsPairBytes_eq : (blsPairBytes : Nat) = LENGTH_PER_PAIRING_PAIR := rfl

theorem blsPairBytes_parts : (blsPairBytes : Nat) = blsG1Bytes + blsG2Bytes := rfl

/-! ## Length rules (`ValidateInputLength`) -/

/-- `Bls12381G1AddPrecompile.ValidateInputLength`: two G1 points. -/
def g1AddLengthValid (length : Nat) : Bool := length == 2 * blsG1Bytes

/-- `Bls12381G2AddPrecompile.ValidateInputLength`: two G2 points. -/
def g2AddLengthValid (length : Nat) : Bool := length == 2 * blsG2Bytes

/-- `Bls12381FpToG1Precompile.ValidateInputLength`: one field element. -/
def mapFpLengthValid (length : Nat) : Bool := length == blsFpBytes

/-- `Bls12381Fp2ToG2Precompile.ValidateInputLength`: two field elements. -/
def mapFp2LengthValid (length : Nat) : Bool := length == 2 * blsFpBytes

/-- `ValidateInputLength` of the MSMs and the pairing check: a positive number of whole items. -/
def itemsLengthValid (itemBytes length : Nat) : Bool := length != 0 && length % itemBytes == 0

theorem g1AddLengthValid_iff (length : Nat) : g1AddLengthValid length = true ↔ length = 256 := by
  simp [g1AddLengthValid]

theorem g2AddLengthValid_iff (length : Nat) : g2AddLengthValid length = true ↔ length = 512 := by
  simp [g2AddLengthValid]

theorem mapFpLengthValid_iff (length : Nat) : mapFpLengthValid length = true ↔ length = 64 := by
  simp [mapFpLengthValid]

theorem mapFp2LengthValid_iff (length : Nat) : mapFp2LengthValid length = true ↔ length = 128 := by
  simp [mapFp2LengthValid]

/-- The MSM and pairing rule is EthLib's: `length = 0 ∨ length % size ≠ 0` is rejected. -/
theorem itemsLengthValid_iff (itemBytes length : Nat) :
    itemsLengthValid itemBytes length = true ↔ ¬(length = 0 ∨ length % itemBytes ≠ 0) := by
  simp [itemsLengthValid]

/-! ## Gas -/

/-- `Eip2537._discountTable`: row `k`, for `k` up to 128 pairs, holds the G1 and G2 discounts in
    thousandths. Row 0 is never priced: a call of 0 pairs is rejected. -/
def discountTable : List (Nat × Nat) := [
  (0, 0), (1000, 1000), (949, 1000), (848, 923), (797, 884), (764, 855), (750, 832), (738, 812),
  (728, 796), (719, 782), (712, 770), (705, 759), (698, 749), (692, 740), (687, 732), (682, 724),
  (677, 717), (673, 711), (669, 704), (665, 699), (661, 693), (658, 688), (654, 683), (651, 679),
  (648, 674), (645, 670), (642, 666), (640, 663), (637, 659), (635, 655), (632, 652), (630, 649),
  (627, 646), (625, 643), (623, 640), (621, 637), (619, 634), (617, 632), (615, 629), (613, 627),
  (611, 624), (609, 622), (608, 620), (606, 618), (604, 615), (603, 613), (601, 611), (599, 609),
  (598, 607), (596, 606), (595, 604), (593, 602), (592, 600), (591, 598), (589, 597), (588, 595),
  (586, 593), (585, 592), (584, 590), (582, 589), (581, 587), (580, 586), (579, 584), (577, 583),
  (576, 582), (575, 580), (574, 579), (573, 578), (572, 576), (570, 575), (569, 574), (568, 573),
  (567, 571), (566, 570), (565, 569), (564, 568), (563, 567), (562, 566), (561, 565), (560, 563),
  (559, 562), (558, 561), (557, 560), (556, 559), (555, 558), (554, 557), (553, 556), (552, 555),
  (551, 554), (550, 553), (549, 552), (548, 552), (547, 551), (547, 550), (546, 549), (545, 548),
  (544, 547), (543, 546), (542, 545), (541, 545), (540, 544), (540, 543), (539, 542), (538, 541),
  (537, 541), (536, 540), (536, 539), (535, 538), (534, 537), (533, 537), (532, 536), (532, 535),
  (531, 535), (530, 534), (529, 533), (528, 532), (528, 532), (527, 531), (526, 530), (525, 530),
  (525, 529), (524, 528), (523, 528), (522, 527), (522, 526), (521, 526), (520, 525), (520, 524),
  (519, 524)]

/-- `Eip2537.DiscountForG1`: the last row's 519 from 128 pairs on (`_maxDiscountG1`). -/
def discountForG1 (k : Nat) : Nat := if k ≥ 128 then 519 else (discountTable.getD k (0, 0)).1

/-- `Eip2537.DiscountForG2`: the last row's 524 from 128 pairs on (`_maxDiscountG2`). -/
def discountForG2 (k : Nat) : Nat := if k ≥ 128 then 524 else (discountTable.getD k (0, 0)).2

/-- The table, rows 1 to 128, is EthLib's `G1_K_DISCOUNT`. -/
theorem discountForG1_table : ∀ k, k < 129 → 0 < k → discountForG1 k = discountG1 k := by
  decide +kernel

/-- The table, rows 1 to 128, is EthLib's `G2_K_DISCOUNT`. -/
theorem discountForG2_table : ∀ k, k < 129 → 0 < k → discountForG2 k = discountG2 k := by
  decide +kernel

theorem discountForG1_eq {k : Nat} (pos : 0 < k) : discountForG1 k = discountG1 k := by
  by_cases small : k < 129
  · exact discountForG1_table k small pos
  · have big : 128 < k := by omega
    have top : discountG1 k = 519 := msmDiscount_of_lt G1_K_DISCOUNT G1_MAX_DISCOUNT big
    rw [top]
    unfold discountForG1
    rw [ite_eq_left (by omega)]

theorem discountForG2_eq {k : Nat} (pos : 0 < k) : discountForG2 k = discountG2 k := by
  by_cases small : k < 129
  · exact discountForG2_table k small pos
  · have big : 128 < k := by omega
    have top : discountG2 k = 524 := msmDiscount_of_lt G2_K_DISCOUNT G2_MAX_DISCOUNT big
    rw [top]
    unfold discountForG2
    rw [ite_eq_left (by omega)]

/-- Every row of the table is at most 1000 thousandths. -/
theorem discountTable_le : ∀ k, k < 129 →
    (discountTable.getD k (0, 0)).1 ≤ 1000 ∧ (discountTable.getD k (0, 0)).2 ≤ 1000 := by
  decide +kernel

theorem discountForG1_le (k : Nat) : discountForG1 k ≤ 1000 := by
  unfold discountForG1
  split
  · decide
  · exact (discountTable_le k (by omega)).1

theorem discountForG2_le (k : Nat) : discountForG2 k ≤ 1000 := by
  unfold discountForG2
  split
  · decide
  · exact (discountTable_le k (by omega)).2

/-- `Bls12381G1AddPrecompile.BaseGasCost`; its `DataGasCost` is 0. -/
def g1AddGas : Nat := 375

/-- `Bls12381G2AddPrecompile.BaseGasCost`; its `DataGasCost` is 0. -/
def g2AddGas : Nat := 600

/-- `Bls12381FpToG1Precompile.BaseGasCost`; its `DataGasCost` is 0. -/
def mapFpToG1Gas : Nat := 5500

/-- `Bls12381Fp2ToG2Precompile.BaseGasCost`; its `DataGasCost` is 0. -/
def mapFp2ToG2Gas : Nat := 23800

theorem g1AddGas_eq : g1AddGas = GAS_G1ADD := rfl

theorem g2AddGas_eq : g2AddGas = GAS_G2ADD := rfl

theorem mapFpToG1Gas_eq : mapFpToG1Gas = GAS_G1MAP := rfl

theorem mapFp2ToG2Gas_eq : mapFp2ToG2Gas = GAS_G2MAP := rfl

/-- `Bls12381G1MsmPrecompile.DataGasCost` for `k = length / ItemSize` items, in `ulong`:
    `12000 * k * DiscountForG1(k) / 1000`. Its `BaseGasCost` is 0. -/
def g1MsmGas (k : Nat) : Nat := 12000 * k * discountForG1 k / 1000

/-- `Bls12381G2MsmPrecompile.DataGasCost` for `k` items: `22500 * k * DiscountForG2(k) / 1000`. -/
def g2MsmGas (k : Nat) : Nat := 22500 * k * discountForG2 k / 1000

/-- `Bls12381PairingCheckPrecompile.BaseGasCost`. -/
def pairingBaseGas : Nat := 37700

/-- `Bls12381PairingCheckPrecompile.DataGasCost` on `length` bytes: a price per whole pair. -/
def pairingDataGas (length : Nat) : Nat := 32600 * (length / blsPairBytes)

/-- The G1 MSM price is EthLib's for every number of items, 0 included. -/
theorem g1MsmGas_eq (k : Nat) : g1MsmGas k = bls12G1MsmGas k := by
  rcases Nat.eq_zero_or_pos k with zero | pos
  · subst zero
    decide
  · show 12000 * k * discountForG1 k / 1000 = k * 12000 * discountG1 k / 1000
    rw [discountForG1_eq pos, Nat.mul_comm 12000 k]

theorem g2MsmGas_eq (k : Nat) : g2MsmGas k = bls12G2MsmGas k := by
  rcases Nat.eq_zero_or_pos k with zero | pos
  · subst zero
    decide
  · show 22500 * k * discountForG2 k / 1000 = k * 22500 * discountG2 k / 1000
    rw [discountForG2_eq pos, Nat.mul_comm 22500 k]

/-- The pairing check's base and data gas are EthLib's price. -/
theorem pairingGas_eq (length : Nat) :
    pairingBaseGas + pairingDataGas length = bls12PairingGas (length / LENGTH_PER_PAIRING_PAIR) := by
  show 37700 + 32600 * (length / 384) = 32600 * (length / 384) + 37700
  omega

/-- The C# computes the G1 MSM price in `ulong` from the `int` length: no product wraps. -/
theorem g1MsmGas_fits (length : Nat) (small : length < 2 ^ 31) :
    12000 * (length / blsG1ItemBytes) * discountForG1 (length / blsG1ItemBytes) < 2 ^ 64 := by
  have bound : length < 2147483648 := small
  have step := Nat.mul_le_mul_left (12000 * (length / blsG1ItemBytes))
    (discountForG1_le (length / blsG1ItemBytes))
  show _ < 18446744073709551616
  omega

/-- The C# computes the G2 MSM price in `ulong` from the `int` length: no product wraps. -/
theorem g2MsmGas_fits (length : Nat) (small : length < 2 ^ 31) :
    22500 * (length / blsG2ItemBytes) * discountForG2 (length / blsG2ItemBytes) < 2 ^ 64 := by
  have bound : length < 2147483648 := small
  have step := Nat.mul_le_mul_left (22500 * (length / blsG2ItemBytes))
    (discountForG2_le (length / blsG2ItemBytes))
  show _ < 18446744073709551616
  omega

/-- The pairing check's data gas in `ulong` does not wrap. -/
theorem pairingDataGas_fits (length : Nat) (small : length < 2 ^ 31) :
    pairingDataGas length < 2 ^ 64 := by
  have bound : length < 2147483648 := small
  show 32600 * (length / 384) < 18446744073709551616
  omega

#print axioms discountForG1_eq
#print axioms discountForG2_eq
#print axioms g1MsmGas_eq
#print axioms g2MsmGas_eq
#print axioms pairingGas_eq
#print axioms g1MsmGas_fits
#print axioms g2MsmGas_fits
#print axioms pairingDataGas_fits

end Eip2537Proof
