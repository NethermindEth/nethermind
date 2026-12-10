#!/usr/bin/env bash
# Temporary survey: leancil blockers on every BAL entry point (removed before review).
set -uo pipefail
leancil=$1; bin=$2; out=$3
mkdir -p "$out"
survey() { # assembly pattern [typeArg]
  local asm=$1 pattern=$2 targ=${3:-}
  local dll="$bin/$asm/release/$asm.dll"
  "$leancil" list "$dll" > "$out/$asm.list" 2>&1 || true
  grep -F -- "$pattern" "$out/$asm.list" | while IFS= read -r sig; do
    sig=$(sed -E 's/^[[:space:]]+//' <<< "$sig")
    local name; name=$(md5sum <<< "$asm$sig$targ" | cut -c1-8)
    local dir="$out/$name"; mkdir -p "$dir"
    local refs; refs=$(cd "$bin/$asm/release" && ls Nethermind.*.dll | grep -v "^$asm.dll$" | jq -R . | jq -s -c 'map("'"$bin/$asm/release/"'" + .)')
    jq -n --arg s "$sig" --arg t "$targ" --argjson r "$refs" \
      '{initializedTypes: [], references: $r, entries: [({signature: $s, profile: "scalar"} + (if $t == "" then {} else {typeArguments: [$t]} end))]}' > "$dir/manifest.json"
    echo "=== [$asm] $sig ${targ:+<$targ>}"
    "$leancil" blockers "$dll" --manifest "$dir/manifest.json" --output "$dir/blockers.json" 2>&1 | tail -40
  done
}
C=Nethermind.Core; R=Nethermind.Serialization.Rlp; K=Nethermind.Consensus
survey $C "Eip7928Constants::ExceedsItemLimit"
survey $C "Address::CompareTo(Nethermind.Core.Address)"
survey $C "ReadOnlyBlockAccessList::.ctor"
survey $C "BalanceChange::get_Index"
survey $R "BlockAccessListDecoder::Validate("
survey $R "BlockAccessListDecoder::ValidateAccountsAndCountItems"
survey $R "BlockAccessListDecoder::DecodeCommitted"
survey $R "BlockAccessListDecoder::CountItems"
survey $R "AccountChangesDecoder::Validate("
survey $R "AccountChangesDecoder::ContainsStorageChange"
survey $R "AccountChangesDecoder::ValidateSortedByIndex" "Nethermind.Core.BlockAccessLists.BalanceChange, Nethermind.Core"
survey $R "AccountChangesDecoder::Decode" "Nethermind.Serialization.FluentRlp.OnFlag, Nethermind.Serialization.FluentRlp"
survey $R "SlotChangesDecoder::Validate("
survey $R "SlotChangesDecoder::Decode" "Nethermind.Serialization.FluentRlp.OnFlag, Nethermind.Serialization.FluentRlp"
survey $R "BalanceChangeDecoder::"
survey $K "BlockValidator::ItemLimitError"
survey $K "BlockValidator::ValidateBlockLevelAccessList"
