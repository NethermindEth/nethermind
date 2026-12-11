import Nethermind.Core.Crypto.Keccak.Gates.SpongeZkevm.Short

open CIL.Safety
open CIL (W32 W64)

namespace KeccakProof.SpongeZkevm.Gate

private theorem bind_ite {α β : Type} (c : Prop) [Decidable c] (a b : ExecutionResult α)
    (f : α → ExecutionResult β) : (if c then a else b) >>= f = if c then a >>= f else b >>= f := by
  split <;> rfl

/-- Subtracting a signed 32-bit byte offset from a reference keeps the reference checks. -/
theorem step_sub_reference_i32_eq (body : CIL.Method) (pc : Nat) (args : List Value)
    (frame : Frame) (memory : Memory) (offset : W32) (reference : ManagedReference)
    (rest : List Value) :
    step body .sub pc args frame (.scalar (.i32 offset) :: .reference reference :: rest) memory = do
      let address ← referenceAt reference
      let result ← checkedAt reference 0
        (add memory address 1 (BitVec.ofInt 64 (-offset.toInt)))
      return .next (pc + 1) (.reference (.address result) :: rest) frame memory := by
  simp only [step, referenceSubtractCall, referenceSubtract, displaceReference, observerCount,
    unspecifiedOperands, List.take, List.any, CIL.Safety.Value.hasUnspecified,
    CIL.Value.hasUnspecified, Bool.or_false, Bool.false_eq_true, ite_false, ite_true,
    CIL.offsetValue, cil_guard, bind_ite, bind_assoc, pure_bind]
  all_goals (repeat' split) <;>
    (try simp only [*, Bool.false_eq_true, ite_false, ite_true, bind_assoc, pure_bind]) <;> rfl

/-- Subtracting the int32 byte offset `8` from a pointer moves it back by eight bytes. -/
theorem step_sub_eight {body : CIL.Method} {pc : Nat} {args : List Value} {frame : Frame}
    {memory : Memory} {r r' : Reference}
    (back : add memory r 1 (0xFFFFFFFFFFFFFFF8#64) = .ok r') (rest : List Value) :
    step body CIL.Instruction.sub pc args frame
        (Value.scalar (CIL.Value.i32 (8 : W32)) :: Value.reference (ManagedReference.address r) :: rest)
        memory =
      .ok (FrameAction.next (pc + 1) (Value.reference (ManagedReference.address r') :: rest) frame
        memory) := by
  have shift : BitVec.ofInt 64 (-(8 : W32).toInt) = 0xFFFFFFFFFFFFFFF8#64 := by decide
  rw [step_sub_reference_i32_eq, referenceAt_address, shift]
  simp only [checkedAt, back, Bind.bind, Except.bind, Except.mapError, Pure.pure, Except.pure]

end KeccakProof.SpongeZkevm.Gate
