# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only
#
# Hashes one merkle pair with SP1's SHA-256 precompiles: extends the schedule in a0
# (64 slots; slots 16-63 are overwritten), compresses it into the state in a1 (8 slots,
# updated in place), then compresses the already-extended 64-slot padding schedule in a2,
# which is only read. All three are 8-byte aligned and do not overlap.

    .option norvc
    .text
    .balign 4
    .global nethermind_sp1_sha256_merkle_pair
    .type nethermind_sp1_sha256_merkle_pair, @function
nethermind_sp1_sha256_merkle_pair:
    mv      t1, a1
    li      a1, 0          # SHA_EXTEND takes the schedule in a0 and zero in a1.
    li      t0, 0x00300105
    ecall
    mv      a1, t1         # SHA_COMPRESS takes a schedule in a0 and state in a1.
    li      t0, 0x00010106
    ecall
    mv      a0, a2
    li      t0, 0x00010106
    ecall
    ret
    .size nethermind_sp1_sha256_merkle_pair, .-nethermind_sp1_sha256_merkle_pair
