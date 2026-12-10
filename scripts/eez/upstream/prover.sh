#!/usr/bin/env bash
# Map the upstream proof signer contract to the Nethermind attester.
set -euo pipefail
umask 077
: "${EEZ_PROOF_SIGNER_KEY:?}" "${EEZ_ATTESTER_ADDRESS:?}"
export EEZ_KEYSTORE_DIRECTORY=/data/keystore EEZ_KEYSTORE_PASSWORD_FILE=/data/password EEZ_SKIP_CONSENSUS_LAYER_CALLS=true
export EEZ_L2_BLOCK_TIME_SECS="${EEZ_L2_BLOCK_TIME_SECS:-2}"
mkdir -p "$EEZ_KEYSTORE_DIRECTORY"
[[ -f "$EEZ_KEYSTORE_PASSWORD_FILE" ]] || printf '%s\n' ci-only-public-devnet-key > "$EEZ_KEYSTORE_PASSWORD_FILE"
# A restarted container keeps /data; the attester checks the stored key when it unlocks it.
shopt -s nocaseglob nullglob
stored=("$EEZ_KEYSTORE_DIRECTORY"/*"${EEZ_ATTESTER_ADDRESS#0x}"*)
if (( ${#stored[@]} == 0 )); then
    imported="$(printf '%s' "$EEZ_PROOF_SIGNER_KEY" | /attester/nethermind-eez-attester keystore-import \
        --keystore-directory "$EEZ_KEYSTORE_DIRECTORY" --password-file "$EEZ_KEYSTORE_PASSWORD_FILE" | tail -n 1)"
    [[ "${imported,,}" == "${EEZ_ATTESTER_ADDRESS,,}" ]] || { echo "imported key does not match EEZ_ATTESTER_ADDRESS" >&2; exit 1; }
fi
unset EEZ_PROOF_SIGNER_KEY
exec /attester/nethermind-eez-attester "$@"
