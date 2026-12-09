import CIL
import Nethermind.Evm.Precompiles.Bls12381.Encoding

/-! Contracts for the `Bls12381Affine` methods that the LeanCIL pin cannot extract yet, stated
    against their intended extraction so that a gate can prove them once it can. -/

namespace Bls12381Proof
open CIL.Safety
open CIL (W32 W64)
open EthLib.Cryptography.Bls (Fp)

/-- The integer of six little-endian 64-bit words held as `W64`, an `Fp` as blst stores it. -/
def fieldValue (words : List W64) : Nat := wordsValue (words.map fun word => ⟨word⟩)

/-- `TryInvertPlain(Fp* value, Fp* inverse, int maxBatches)`, for a reduced value and a cap of
    1 to `MaxBatches = 18` batches, so that the cap alone ends the loop: it writes only
    the 48 bytes at `inverse` and returns `false` for zero; when it returns `true`, `inverse`
    holds the inverse of `value` modulo `p`, as integers. `Divsteps.correct` is this
    contract's arithmetic. -/
def tryInvertPlainContract : MethodContract (Reference × Reference × List W64 × W32) W32 where
  args input := [.reference (.address input.1), .reference (.address input.2.1),
    .scalar (.i32 input.2.2.2)]
  results returned := [.scalar (.i32 returned)]
  pre input memory := memory.WellFormed ∧ form memory input.1 = .ok input.1 ∧
    form memory input.2.1 = .ok input.2.1 ∧ input.2.2.1.length = 6 ∧
    Contents memory input.1 8 input.2.2.1 ∧ Writable memory input.2.1 8 0 6 ∧
    fieldValue input.2.2.1 < Fp.modulus ∧ 0 < input.2.2.2.toInt ∧ input.2.2.2.toInt ≤ 18
  footprint input := [(input.2.1, 8 * 6)]
  post input _ final returned :=
    (fieldValue input.2.2.1 = 0 → returned = 0) ∧
    (returned ≠ 0 → ∃ inverse : List W64, inverse.length = 6 ∧
      Contents final input.2.1 8 inverse ∧ fieldValue inverse < Fp.modulus ∧
      fieldValue inverse * fieldValue input.2.2.1 % Fp.modulus = 1)

end Bls12381Proof
