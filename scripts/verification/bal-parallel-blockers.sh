#!/usr/bin/env bash
# Temporary survey: leancil blockers on the parallel BAL validation path (removed before review).
set -uo pipefail
leancil=$1; bin=$2; out=$3
mkdir -p "$out"
survey() { # assembly pattern [typeArg]
  local asm=$1 pattern=$2 targ=${3:-}
  local dll="$bin/$asm/release/$asm.dll"
  [[ -f "$out/$asm.list" ]] || "$leancil" list "$dll" > "$out/$asm.list" 2>&1 || true
  local found=0
  while IFS= read -r sig; do
    found=1
    sig=$(sed -E 's/^[[:space:]]+//' <<< "$sig")
    local name; name=$(md5sum <<< "$asm$sig$targ" | cut -c1-8)
    local dir="$out/$name"; mkdir -p "$dir"
    local refs; refs=$(cd "$bin/$asm/release" && ls Nethermind.*.dll | grep -v "^$asm.dll$" | jq -R . | jq -s -c 'map("'"$bin/$asm/release/"'" + .)')
    jq -n --arg s "$sig" --arg t "$targ" --argjson r "$refs" \
      '{initializedTypes: [], references: $r, entries: [({signature: $s, profile: "scalar"} + (if $t == "" then {} else {typeArguments: [$t]} end))]}' > "$dir/manifest.json"
    echo "=== [$asm] $sig ${targ:+<$targ>}"
    "$leancil" blockers "$dll" --manifest "$dir/manifest.json" --output "$dir/blockers.json" 2>&1 | tail -40
  done < <(grep -F -- "$pattern" "$out/$asm.list")
  ((found)) || echo "=== [$asm] NOT LISTED: $pattern"
}
C=Nethermind.Core; S=Nethermind.State; K=Nethermind.Consensus
survey $K "BlockAccessListManager::ValidateBlockAccessList("
survey $K "BlockAccessListManager::IncrementalValidation("
survey $K "BlockAccessListManager::TryFastPath("
survey $K "BlockAccessListManager::SlowPathFromColumnIndex("
survey $K "BlockAccessListManager::SlowPathFromGeneratedBlockAccessList("
survey $K "BlockAccessListManager::ValidateStructuralEquivalence("
survey $K "BlockAccessListManager::ValidateGeneratedStructuralEquivalence("
survey $K "BlockAccessListManager::PrepareBlockAccessList("
survey $K "BlockAccessListManager::ThrowIfStorageReadBudgetExceeded("
survey $K "BlockAccessListManager::IsToleratedGeneratedOnlyAccount("
survey $K "BlockAccessListManager::HasRequiredReadAccountMissing("
survey $K "BlockAccessListManager::HasStateChanges("
survey $K "BlockAccessListManager::IsSystemUserReadAt0("
survey $K "BlockAccessListManager::IsSystemContract("
survey $K "BlockAccessListManager::RegisterGeneratedSlice("
survey $K "BlockAccessListManager::CheckPerTxInclusion("
survey $K "BlockAccessListValidationIndex::ChangesEqual("
survey $K "BlockAccessListValidationIndex::FindStructuralMismatch("
survey $K "ChangesAtRowEqualForOrdinal("
survey $C "ReadOnlyAccountChanges::TryGetLastBalanceChangeBefore("
survey $C "ReadOnlyAccountChanges::TryGetLastNonceChangeBefore("
survey $C "ReadOnlyAccountChanges::TryGetLastCodeChangeBefore("
survey $C "ReadOnlyAccountChanges::TryGetLastBefore" "Nethermind.Core.BlockAccessLists.BalanceChange, Nethermind.Core"
survey $C "ReadOnlyAccountChanges::HasNoChangesAtIndex("
survey $C "ReadOnlySlotChanges::TryGetLastBefore("
survey $C "GeneratedAccountChanges::ChangesAtIndexEqual("
survey $C "GeneratedAccountChanges::HasNoChangesAtIndex("
survey $S "BlockAccessListBasedWorldState::GetBalance("
survey $S "BlockAccessListBasedWorldState::GetNonce("
survey $S "BlockAccessListBasedWorldState::GetCodeHash("
survey $S "BlockAccessListBasedWorldState::Get(Nethermind.Core.StorageCell&,"
