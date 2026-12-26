# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

# The bytes of the guest profile's known codes, which the generator writes to known-codes.bin: too large for a C#
# literal, so the guest links them from here. KnownCodeTable takes their address from nethermind_known_codes.
    .section .rodata.nethermind_known_codes, "a", @progbits
    .balign 8
nethermind_known_codes_data:
    .incbin "known-codes.bin"

    .option norvc
    .text
    .balign 4
    .global nethermind_known_codes
    .type nethermind_known_codes, @function
nethermind_known_codes:
    lla a0, nethermind_known_codes_data
    ret
    .size nethermind_known_codes, .-nethermind_known_codes
