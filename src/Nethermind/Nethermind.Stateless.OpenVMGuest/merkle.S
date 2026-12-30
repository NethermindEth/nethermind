# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

    .option norvc
    .text
    .balign 4
    .global nethermind_sha256_merkle_pair
    .type nethermind_sha256_merkle_pair, @function
nethermind_sha256_merkle_pair:
    # zkvm_sha256_compress writes rd from the state at rs1 and the block at rs2.
    # The encoding mirrors zkvm_sha256_compress in Nethermind.OpenVM.Runtime; recheck it when that pin moves.
    .insn r 0x0b, 0b100, 2, a0, a0, a1
    .insn r 0x0b, 0b100, 2, a0, a0, a2
    ret
    .size nethermind_sha256_merkle_pair, .-nethermind_sha256_merkle_pair
