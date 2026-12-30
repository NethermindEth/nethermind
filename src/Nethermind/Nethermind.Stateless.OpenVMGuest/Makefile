# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

MAKEFILE_DIR := $(patsubst %/,%,$(dir $(abspath $(lastword $(MAKEFILE_LIST)))))
ARTIFACTS_DIR := $(abspath $(MAKEFILE_DIR)/../artifacts/bin)
GUEST_DIR := $(MAKEFILE_DIR)
BIN_DIR := /nethermind/bin
SRC_DIR := /nethermind/src

GUEST_LIBC := openvm
# The order of the moduli and curves in the package is part of the ABI: a guest
# and a VM that disagree compute in the wrong field and do not fail to load.
# Package 2.1.0.92 agrees with SdkVmConfig::standard() of the runner and of the
# OpenVM that ere-server proves with (ERE_VERSION in release-zkvm-guests.yml);
# check both again whenever the pin of Nethermind.OpenVM.Runtime or ERE_VERSION
# moves.
GUEST_PACKAGE := Nethermind.OpenVM.Runtime

# MUL on the bigint extension without the frame a call from managed code takes.
GUEST_OBJECTS := mul.o
GUEST_OBJECTS += merkle.o

# ere-server runs the guest through rvr, which traps on an indirect jump to code it
# did not find statically; the script lists the code addresses NativeAOT can form,
# and checks them against the symbols in the linker's map of the stripped image.
GUEST_LINK_FLAGS = --ldflags=--Map=$(SRC_DIR)/Program.ld.map
GUEST_POST_LINK = cd "$(MAKEFILE_DIR)/../../.." && \
	dotnet run --file scripts/ci/add-openvm-jump-targets.cs -- "$(GUEST_DIR)/Program" "$(GUEST_DIR)/Program.ld.map" && \
	mv -f "$(GUEST_DIR)/Program.ld.map" "$(GUEST_DIR)/bin/link-$(GUEST_NAME).map"

# BIN_DIR must be set before the include - BFLAT_REFS expands it.
include $(MAKEFILE_DIR)/../Nethermind.Stateless.Guest/build.mk

# Fewer executed instructions for more compile time and code size (values in hex).
# Tracking every local is most of the gain: the default 0x400 leaves locals of the
# largest methods out of register allocation.
OPT_FLAGS += \
	--codegenopt JitMaxLocalsToTrack=10000 \
	--codegenopt JitCloneLoopsSizeLimit=1000 \
	--codegenopt JitLoopInversionSizeLimit=400 \
	--codegenopt 'JitOptRepeat=*' \
	--codegenopt JitOptRepeatCount=2 \
	--codegenopt JitEnableHeadTailMerge=0

# Execution harness. OpenVM publishes no image and `cargo openvm run` only takes
# a transpiled .vmexe, so this is our own: NethermindEth/bflat-openvm builds the
# SDK's develop-v2.x.0 rv64 line into a harness that transpiles the ELF and runs
# it. `main` is still rv32 and rejects a 64-bit ELF, so the line is not a version
# preference. OPENVM_RUNNER overrides it with a host binary. The VM configuration
# is SdkVmConfig::standard() of the SDK, as in ere, so the guest has no
# openvm.toml.
OPENVM_IMAGE ?= nethermindeth/openvm-runner:v2.x.0-rv64@sha256:d7683060be5f1a7ccb02b622c693fc06a52a06fa7ed34396528c0b292b751fab
OPENVM_RUNNER ?=

run:
	@$(REQUIRE_INPUT)
	@$(MAKE) --no-print-directory $(GUEST_DIR)/bin/$(INPUT).raw
ifeq ($(strip $(OPENVM_RUNNER)),)
	docker run --rm -e RUST_BACKTRACE=full \
		--mount type=bind,source="$(GUEST_DIR)/bin",target=/n \
		$(OPENVM_IMAGE) \
		/n/$(GUEST_NAME) /n/$(INPUT).raw
else
	$(OPENVM_RUNNER) $(GUEST_DIR)/bin/$(GUEST_NAME) $(GUEST_DIR)/bin/$(INPUT).raw
endif
