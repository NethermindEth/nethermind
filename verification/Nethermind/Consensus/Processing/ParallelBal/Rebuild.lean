-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Execution.Proofs.Blocks.AccessListRebuild

/-!
# The state the parallel path writes is EthLib's state after the block

The parallel path never keeps a worker's output: it lays the suggested block access list over the
parent state (`ApplyBal`), so each balance, nonce, code hash and storage word takes its last change
in the list, or keeps its value before the block. EthLib's `balanceAfter`, `nonceAfter`,
`codeHashAfter` and `storageAfter` read a list that way.

For a block that EthLib's `stateTransition` (`Execution/Blocks/Transition`) accepts, laying the list
that its body builds over the state before the block gives `stateTransition`'s state after it. It is
EthLib's `stateTransition_rebuild`, with the list named by a hypothesis, and with the same
assumptions on the calls of the body.

`Model.lean` is not instantiated with EthLib's steps, so this file does not compose with it: the
hypothesis that the suggested list equals the one the body builds is what the model's acceptance
gives under its per-step `Records` assumption, which is not proved of EthLib's steps.
-/

namespace BalParallelProof

open EthLib.Base
open EthLib.Execution.Evm
open EthLib.Execution.State (BlockState EMPTY_ACCOUNT State TransactionState)
open EthLib.Execution.Transactions
open EthLib.Execution.Blocks

/-- **The state `ApplyBal` writes is the state after the block.** From Glamsterdam, take a block
that EthLib's transition accepts, and a suggested list `bal` equal to the list its body builds.
Each field of each account after the block is the
field before it with `bal` laid over it.

The hypotheses on the calls of the body and on the wipes are those of `stateTransition_rebuild`. -/
theorem applyBal_eq_stateTransition {fork : Fork} {chain : BlockChain}
    {block : Block fork Transaction} {checkSeal : Bool} {post : State}
    {P : BlockState → Prop} {W : Address → Prop} {bal : BlockAccessList}
    (hFork : .glamsterdam ≤ fork)
    (hkeep : ∀ hashes, recentHashes chain.recent = .ok hashes →
      KeepsFollowable (blockEnvironment chain.config hashes block.header) P W)
    (hstart : P ⟨chain.state, ∅, ∅, ∅, ∅⟩) (hlength : block.transactions.length < 2 ^ 32 - 1)
    (hwipes : ∀ hashes output, recentHashes chain.recent = .ok hashes →
      applyBody chain.config (blockEnvironment chain.config hashes block.header) block
        ⟨chain.state, ∅, ∅, ∅, ∅⟩ = .ok output →
      ∀ address ∈ output.block.storageClears, W address)
    -- The suggested list is the one the body builds.
    (hbal : ∀ hashes output, recentHashes chain.recent = .ok hashes →
      applyBody chain.config (blockEnvironment chain.config hashes block.header) block
        ⟨chain.state, ∅, ∅, ∅, ∅⟩ = .ok output →
      output.body.builder.build = bal)
    (h : stateTransition chain block checkSeal = .ok post) :
    ∀ address,
      ((post.getAccountOptional address).getD EMPTY_ACCOUNT).balance =
        bal.balanceAfter address
          ((chain.state.getAccountOptional address).getD EMPTY_ACCOUNT).balance ∧
      UInt64.ofNat ((post.getAccountOptional address).getD EMPTY_ACCOUNT).nonce =
        bal.nonceAfter address
          (UInt64.ofNat ((chain.state.getAccountOptional address).getD EMPTY_ACCOUNT).nonce) ∧
      ((post.getAccountOptional address).getD EMPTY_ACCOUNT).codeHash =
        bal.codeHashAfter address
          ((chain.state.getAccountOptional address).getD EMPTY_ACCOUNT).codeHash ∧
      ∀ key, post.getStorage address key =
        bal.storageAfter address key (chain.state.getStorage address key) := by
  obtain ⟨hashes, output, hHashes, hOutput, -, hpost⟩ :=
    stateTransition_rebuild hFork hkeep hstart hlength hwipes h
  rw [← hbal hashes output hHashes hOutput]
  exact hpost

end BalParallelProof
