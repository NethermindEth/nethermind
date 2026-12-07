# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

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
