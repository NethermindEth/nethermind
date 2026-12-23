# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

    .option norvc
    .text
    .balign 4
    .global nethermind_sha256_merkle_pair
    .type nethermind_sha256_merkle_pair, @function
nethermind_sha256_merkle_pair:
    # ZisK 1.4 syscall_sha256_f reads its second operand from the following add.
    # The encoding mirrors syscall_sha256_f in Nethermind.ZiskOS.Runtime; recheck it when that pin moves.
    csrrs zero, 0x805, a0
    add   zero, a1, zero
    csrrs zero, 0x805, a0
    add   zero, a2, zero
    ret
    .size nethermind_sha256_merkle_pair, .-nethermind_sha256_merkle_pair
