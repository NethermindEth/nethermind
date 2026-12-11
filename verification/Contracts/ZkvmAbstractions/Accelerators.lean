-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-FileCopyrightText: 2026 leanEthereum
-- SPDX-License-Identifier: LGPL-3.0-only AND (MIT OR Apache-2.0)

-- `keccakRC` to `keccakF1600` are leanVM's (https://github.com/leanEthereum/leanVM,
-- `formal/Statement/Keccak.lean` at 7ae421fbc928e4e561daef4afee31d809a3e180d), used under its
-- MIT or Apache-2.0 licence: see `verification/Specs/LeanVm/LICENSE-MIT` and `LICENSE-APACHE`.

import CIL.Safety.MethodContract
import CIL.Safety.Calling
import CIL.Safety.BufferContents

/-! The contract `Accelerators.KeccakF(ref ulong)` is trusted to meet: the zkVM's Keccak-f[1600]
    accelerator, which no proof covers. Callers import it as an assumed contract.

    A published interface checks with only its own sources and LeanCIL, so it cannot import the
    vendored leanVM statement (`Specs/LeanVm/Keccak.lean`). `keccakF1600` below copies leanVM's
    definition verbatim under this namespace; callers prove it equal to leanVM's by `rfl`. -/

namespace Nethermind.Zkvm.Abstractions.Accelerators
open CIL.Safety

/-- leanVM's round constants (`LeanVM.Parameters.keccakRC`). -/
def keccakRC : List UInt64 := [
  0x0000000000000001, 0x0000000000008082, 0x800000000000808A, 0x8000000080008000,
  0x000000000000808B, 0x0000000080000001, 0x8000000080008081, 0x8000000000008009,
  0x000000000000008A, 0x0000000000000088, 0x0000000080008009, 0x000000008000000A,
  0x000000008000808B, 0x800000000000008B, 0x8000000000008089, 0x8000000000008003,
  0x8000000000008002, 0x8000000000000080, 0x000000000000800A, 0x800000008000000A,
  0x8000000080008081, 0x8000000000008080, 0x0000000080000001, 0x8000000080008008]

/-- leanVM's lane rotations (`LeanVM.Parameters.keccakRho`). -/
def keccakRho : List Nat :=
  [0, 1, 62, 28, 27, 36, 44, 6, 55, 20, 3, 10, 43, 25, 39, 41, 45, 15, 21, 8, 18, 2, 61, 56, 14]

/-- leanVM's lane permutation (`LeanVM.Parameters.keccakPi`). -/
def keccakPi (i : Nat) : Nat := i / 5 + 5 * ((2 * (i % 5) + 3 * (i / 5)) % 5)

/-- leanVM's `Keccak.lane`. -/
def lane (a : Vector UInt64 25) (i : Nat) : UInt64 := a.toArray.getD i 0

/-- leanVM's `Keccak.rot`. -/
def rot (x : UInt64) (n : Nat) : UInt64 :=
  if n = 0 then x else (x <<< n.toUInt64) ||| (x >>> (64 - n).toUInt64)

/-- leanVM's `Keccak.linear`: θ, then ρ and π. -/
def linear (a : Vector UInt64 25) : Vector UInt64 25 :=
  let c : Vector UInt64 5 := Vector.ofFn fun x ↦
    lane a x ^^^ lane a (x + 5) ^^^ lane a (x + 10) ^^^ lane a (x + 15) ^^^ lane a (x + 20)
  let cAt := fun x ↦ c.toArray.getD x 0
  let a : Vector UInt64 25 := Vector.ofFn fun i ↦
    lane a i ^^^ cAt ((i.val + 4) % 5) ^^^ rot (cAt ((i.val + 1) % 5)) 1
  (List.range 25).foldl
    (fun b i ↦ b.setIfInBounds (keccakPi i) (rot (lane a i) (keccakRho.getD i 0)))
    (Vector.replicate 25 0)

/-- leanVM's `Keccak.round`: the linear part, then χ and ι. -/
def round (a : Vector UInt64 25) (rc : UInt64) : Vector UInt64 25 :=
  let b := linear a
  let a : Vector UInt64 25 := Vector.ofFn fun i ↦
    lane b i ^^^ (~~~ lane b (i.val - i.val % 5 + (i.val + 1) % 5) &&&
      lane b (i.val - i.val % 5 + (i.val + 2) % 5))
  a.setIfInBounds 0 (lane a 0 ^^^ rc)

/-- leanVM's `keccakF1600`: the 24 rounds of Keccak-f[1600] on lanes `x + 5y`. -/
def keccakF1600 (a : Vector UInt64 25) : Vector UInt64 25 := keccakRC.foldl round a

/-- `KeccakF(ref state)`, given a reference to 200 writable bytes holding 25 little-endian lanes
    `a`, returns without fault, writes nothing outside those bytes (the footprint), and leaves
    `keccakF1600 a` there. -/
def keccakF : MethodContract (Reference × Vector UInt64 25) Unit where
  args input := [.reference (.address input.1)]
  results _ := []
  pre input m := ValidCall m [⟨input.1, 200⟩] [⟨input.1, 200⟩] ∧
    Contents m input.1 8 (input.2.map UInt64.toBitVec).toList
  footprint input := [(input.1, 200)]
  post input _ final _ := Contents final input.1 8 ((keccakF1600 input.2).map UInt64.toBitVec).toList

end Nethermind.Zkvm.Abstractions.Accelerators
