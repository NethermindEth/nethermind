import EthLib.Execution.Evm.Precompiles.Modexp.Core
import EthLib.Base.Hex

/-!
# Running EthLib's MODEXP on hex inputs

`ModExpVectors.lean` checks EthLib's spec with these two functions. A malformed hex string gives
`none`, which no vector expects.
-/

namespace ModExpProof.Vectors

open EthLib.Base
open EthLib.Execution.Evm.Precompiles.Modexp

/-- The price EthLib charges for the input, or `none` when the call fails before it is charged. -/
def gas (fork : Fork) (input : String) : Option Nat := do
  match chargedGas fork (← hexBytes? input.toList) with
  | .ok cost => some cost
  | .error _ => none

/-- The output of a call given exactly its price, as hex without the `0x` marker. -/
def output (fork : Fork) (input : String) : Option String := do
  let data ← hexBytes? input.toList
  let cost ← gas fork input
  match modexp fork data cost with
  | .ok out => some ((hexString out.toList).drop 2).toString
  | .error _ => none

end ModExpProof.Vectors
