import Extracted
import CIL.Verification
import CIL.Safety.SymbolicExecution
import CIL.Safety.MethodContract
import CIL.Safety.CallingFields
import CIL.Safety.CallingTransport
import CIL.Safety.LoopScaffold
import CIL.Safety.LocalSnapshotSteps
import CIL.Safety.BufferContents
import CIL.Safety.SpanSliceProgress
import CIL.Safety.SpanContents
import Nethermind.Evm.Precompiles.ModExp.LengthBytes
open CIL.Safety
open ModExpProof

namespace ModExpProof.HighLengthBytes

bind_entry entry (memory : Memory) (view : SpanView) (start : BitVec 32)
    (wellFormed : memory.WellFormed) (valid : view.validate memory = .ok ()) (width : view.width = 1)
    (readOnly : view.writable = false) := Extracted.method0
  with [.bufferSpan view, .scalar (.i32 start)] from memory allocating wellFormed
  simplifying [valid, width, readOnly]

/-- The view `HighLengthBytes` receives: the caller's bytes, read-only. -/
def view (base : Reference) (bytes : List (BitVec 8)) : SpanView :=
  ⟨.address base, bytes.length, 1, false⟩

def contract : MethodContract (Reference × List (BitVec 8) × BitVec 32) (BitVec 64) where
  args x := [.bufferSpan (view x.1 x.2.1), .scalar (.i32 x.2.2)]
  results r := [.scalar (.i64 r)]
  pre x memory := memory.WellFormed ∧ read memory x.1 x.2.1.length 1 = .ok x.2.1 ∧
    x.2.2.toNat + highLengthBytesCount ≤ x.2.1.length ∧ x.2.1.length < 2 ^ 31
  footprint _ := []
  post x _ _ r := r = highLengthBytes x.2.1 x.2.2.toNat

/-- `HighLengthBytes` returns `highLengthBytes`, which is zero exactly when the
    `highLengthBytesCount` bytes from `start` are (`highLengthBytes_eq_zero`). -/
theorem correctness : contract.Holds Extracted.program 0 := by
  rintro ⟨base, bytes, start⟩ memory ⟨wellFormed, loaded, inRange, small⟩
  dsimp only [contract, view] at loaded inRange small ⊢
  have valid : SpanView.validate ⟨.address base, bytes.length, 1, false⟩ memory = .ok () :=
    SpanView.validate_of_read wellFormed (by simpa using loaded) (by decide) small
  obtain ⟨entered, enter⟩ := entry.checked memory _ start wellFormed valid rfl rfl
  have frame := enter.frame []
  have old := SpanView.allocation_below valid wellFormed rfl
  have kept := enter.entryMemory.kept
  let sub : Reference := { base with offset := base.offset + start.toNat }
  have subRead : read memory sub highLengthBytesCount 1 = .ok ((bytes.drop start.toNat).take highLengthBytesCount) :=
    read_slice_bytes wellFormed loaded start.toNat highLengthBytesCount (by decide) inRange
  have subValid : SpanView.validate ⟨.address sub, highLengthBytesCount, 1, false⟩ memory = .ok () :=
    SpanView.validate_of_read wellFormed (by simpa using subRead) (by decide) (by decide)
  have validEntered : SpanView.validate ⟨.address base, bytes.length, 1, false⟩ entered = .ok () := by
    rw [kept.spanView_validate old]; exact valid
  have subValidEntered : SpanView.validate ⟨.address sub, highLengthBytesCount, 1, false⟩ entered = .ok () := by
    rw [kept.spanView_validate (base := sub) old]; exact subValid
  have bounds : (decide (start.toNat ≤ bytes.length) && decide (highLengthBytesCount ≤ bytes.length - start.toNat)) =
      true := by simp only [Bool.and_eq_true, decide_eq_true_eq]; omega
  have slicedHere : SpanView.slice ⟨.address base, bytes.length, 1, false⟩ entered start.toNat highLengthBytesCount =
      .ok ⟨.address sub, highLengthBytesCount, 1, false⟩ := by
    simp only [SpanView.slice, validEntered, bounds]
    simp [subValidEntered, sub, Bind.bind, Except.bind, Pure.pure, Except.pure]
  have subReadEntered : read entered sub highLengthBytesCount 1 = .ok ((bytes.drop start.toNat).take highLengthBytesCount) := by
    rw [kept.read sub old]; exact subRead
  have loadSpan := entry.load1 entered _ validEntered rfl rfl
  have slot : (entry.frame memory ⟨.address base, bytes.length, 1, false⟩).locals[1]? =
      some (.span 1 false (some ⟨.address base, bytes.length, 1, false⟩)) := rfl
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup, valid, inRange, small, slicedHere,
    bounds, slot, validEntered, loadSpan, subValidEntered, subReadEntered]
  all_goals exact ⟨.ofMemoryBelow kept (Nat.le_refl _) enter.entryMemory.grown, _, rfl, rfl⟩
#print axioms correctness

end ModExpProof.HighLengthBytes
