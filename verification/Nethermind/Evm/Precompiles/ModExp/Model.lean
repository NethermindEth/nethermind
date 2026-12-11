/-!
# `ModExpPrecompile`, as words

The managed helpers of `Nethermind.Evm.Precompiles.ModExpPrecompile`, written over the words they
compute with, in the wrapping arithmetic of `uint` and `ulong`. Each gate proves that the compiled
method computes the function of the same name here; `Refinement.lean` relates these functions to
EthLib's `Modexp` spec.
-/

namespace ModExpProof

/-- `MultComplexity(uint, uint, bool)`: the EIP-2565 multiplication complexity, or the EIP-7883
    one when the flag is set. -/
def multComplexity (baseLength modulusLength : BitVec 32) (eip7883 : Bool) : BitVec 64 :=
  let maxLength := if modulusLength < baseLength then baseLength else modulusLength
  let words := (maxLength.setWidth 64 + 7) >>> 3
  let square := words * words
  if eip7883 then (if 32 < maxLength then square <<< 1 else 16) else square

end ModExpProof
