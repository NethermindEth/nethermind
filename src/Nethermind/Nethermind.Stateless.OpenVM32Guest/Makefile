# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

MAKEFILE_DIR := $(patsubst %/,%,$(dir $(abspath $(lastword $(MAKEFILE_LIST)))))
ARTIFACTS_DIR := $(abspath $(MAKEFILE_DIR)/../artifacts/bin)
GUEST_DIR := $(MAKEFILE_DIR)
BIN_DIR := /nethermind/bin
SRC_DIR := /nethermind/src

# OpenVM's RV32 line (`main`). The runtime package carries this platform and
# its bindings beside the RV64 ones; --libc openvm32 selects them.
GUEST_LIBC := openvm32
GUEST_ARCH := riscv32
# The order of the moduli and curves in the package is part of the ABI: a guest
# and a VM that disagree compute in the wrong field and do not fail to load.
# The package must agree with SdkVmConfig::standard() of runner32/; check both
# again whenever the pin of Nethermind.OpenVM.Runtime or OPENVM_IMAGE moves.
GUEST_PACKAGE := Nethermind.OpenVM.Runtime

ifneq ($(filter -O0 --no-optimization,$(OPT_FLAGS) $(BFLAT_EXTRA_FLAGS)),)
$(error OpenVM RV32 mul.S requires the optimized handler calling convention. Remove -O0 and --no-optimization from OPT_FLAGS and BFLAT_EXTRA_FLAGS)
endif

# MUL on the bigint extension without the frame a call from managed code takes.
GUEST_OBJECTS := mul.o
GUEST_ASFLAGS := --target=riscv32-unknown-elf -march=rv32im -mabi=ilp32
# The bflat image with the riscv32 target, as for the Airbender guest.
BFLAT_IMAGE := nethermindeth/bflat-riscv64-11-riscv32:3e6703196d4a350e61344168b1332b77ed3e8092@sha256:4882cdff7be52c6ace87b1ee711e9d9da92f78245326bb1bf452521eb928597f

# WriteOutput is the RV64 guest's: both publish the Keccak-256 of the result.
OPENVM_GUEST_DIR := $(abspath $(MAKEFILE_DIR)/../Nethermind.Stateless.OpenVMGuest)
BFLAT_DOCKER_ARGS = --mount type=bind,source="$(OPENVM_GUEST_DIR)/Program.cs",target=/nethermind/openvm/Program.cs,readonly

# BIN_DIR must be set before the include - BFLAT_REFS expands it.
include $(MAKEFILE_DIR)/../Nethermind.Stateless.Guest/build.mk

GUEST_SOURCES := $(SHARED_SRC_DIR)/Program.cs $(SHARED_SRC_DIR)/Input.$(GUEST_INPUT).cs /nethermind/openvm/Program.cs

# Execution harness: runner32/ of NethermindEth/bflat-openvm, the RV32
# counterpart of the RV64 guest's runner, on SdkVmConfig::standard().
# OPENVM_RUNNER overrides it with a host binary of the same harness.
OPENVM_IMAGE ?= ghcr.io/nethermindeth/openvm-runner:bb81be6d3f3d01052901b1edbe7f58b1303e7d73-rv32@sha256:746bd528f54c9dd0c504adf7b84291c5f14bf064ca7d74eb52c25b5d6d6fc109
OPENVM_RUNNER ?=
OPENVM_ARGS ?=

run:
	@$(REQUIRE_INPUT)
	@$(MAKE) --no-print-directory $(GUEST_DIR)/bin/$(INPUT).raw
ifeq ($(strip $(OPENVM_RUNNER)),)
	docker run --rm -e RUST_BACKTRACE=full \
		--mount type=bind,source="$(GUEST_DIR)/bin",target=/n \
		$(OPENVM_IMAGE) \
		$(OPENVM_ARGS) /n/$(GUEST_NAME) /n/$(INPUT).raw
else
	$(OPENVM_RUNNER) $(OPENVM_ARGS) $(GUEST_DIR)/bin/$(GUEST_NAME) $(GUEST_DIR)/bin/$(INPUT).raw
endif
