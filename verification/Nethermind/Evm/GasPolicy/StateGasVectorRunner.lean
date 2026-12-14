import EthLib.Execution.Evm.Gas.StateGas

/-! Runs a program of EthLib `StateGasMeter` operations over a stack of frames, for the vectors in
    `StateGasVectors.lean`. -/

namespace GasPolicyProof.Vectors
open EthLib.Execution.Evm

/-- How a child frame ends. -/
inductive Exit where
  | ok
  | revert
  | halt

/-- One step of a vector program, on the frame at the top of the stack. -/
inductive Op where
  /-- Charge state gas. -/
  | state (amount : Nat)
  /-- Charge execution gas. -/
  | exec (amount : Nat)
  /-- Refill state gas for an undone state creation. -/
  | refill (amount : Nat)
  /-- Commit the state gas so far, as the top frame does after its delegations. -/
  | commit
  /-- Pay `gas` execution gas and enter a child frame with it and the whole reservoir. -/
  | enter (gas : Nat)
  /-- Pay `gas` and set up a child frame that never runs, then take both back. -/
  | cancel (gas : Nat)
  /-- End the top frame and merge it into its caller. -/
  | exit (how : Exit)
  /-- Repay the spill from the reservoir. -/
  | repay

/-- The stack after one step; the top frame is the head. -/
def step (stack : List StateGasMeter) : Op → Except EvmError (List StateGasMeter)
  | .state amount => match stack with
    | top :: rest => return (← top.chargeState amount) :: rest
    | [] => return []
  | .exec amount => match stack with
    | top :: rest => return (← top.charge amount) :: rest
    | [] => return []
  | .refill amount => match stack with
    | top :: rest => return top.refill amount :: rest
    | [] => return []
  | .commit => match stack with
    | top :: rest => return top.commit :: rest
    | [] => return []
  | .enter gas => match stack with
    | top :: rest => do
      let (caller, child) := (← top.charge gas).enter gas
      return child :: caller :: rest
    | [] => return []
  | .cancel gas => match stack with
    | top :: rest => do
      let (caller, child) := (← top.charge gas).enter gas
      return StateGasMeter.cancel caller child :: rest
    | [] => return []
  | .exit how => match stack with
    | child :: caller :: rest =>
      let ended := match how with
        | .ok => child
        | .revert => child.restore
        | .halt => child.halt
      return StateGasMeter.absorb caller ended (how matches .ok) :: rest
    | other => return other
  | .repay => match stack with
    | top :: rest => return top.repay :: rest
    | [] => return []

/-- Run `ops` from one frame with meter `start`: the frames from the bottom up, and the state gas
    that the bottom frame has used. -/
def runVector (start : StateGasMeter) (ops : List Op) :
    Except EvmError (List StateGasMeter × Int) := do
  let stack ← ops.foldlM step [start]
  return (stack.reverse, (stack.getLast?.getD start).stateGasUsed)

/-- Whether a run gives `expected`: the frames and the state gas used, or `none` for out of gas. -/
def agrees : Except EvmError (List StateGasMeter × Int) → Option (List StateGasMeter × Int) → Bool
  | .ok result, some expected => result == expected
  | .error .outOfGas, none => true
  | _, _ => false

end GasPolicyProof.Vectors
