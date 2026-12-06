# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

"""Bundles libnevm into a platform wheel.

With NEVM_LIB_DIR set to a Nevm.Native publish directory, the wheel carries libnevm, the native libraries of the
precompiles and kzg_trusted_setup.txt inside the package, and is tagged for the build platform (override the tag
with NEVM_WHEEL_PLATFORM, e.g. manylinux_2_35_x86_64). Without it the wheel is pure Python and finds libnevm
through NEVM_LIB_DIR at run time.

    NEVM_LIB_DIR=src/Nethermind/artifacts/publish/Nevm.Native/release_linux-x64 python -m build --wheel
"""

from __future__ import annotations

import os
import sysconfig
from pathlib import Path
from typing import Any

from hatchling.builders.hooks.plugin.interface import BuildHookInterface

_NATIVE_SUFFIXES = {".so", ".dylib", ".dll"}
_DATA_FILES = {"kzg_trusted_setup.txt"}


class NativeLibraryHook(BuildHookInterface):  # type: ignore[type-arg]
    def initialize(self, version: str, build_data: dict[str, Any]) -> None:
        lib_dir = os.environ.get("NEVM_LIB_DIR")
        if self.target_name != "wheel" or version == "editable" or not lib_dir:
            return
        files = sorted(
            path
            for path in Path(lib_dir).iterdir()
            if path.is_file() and (path.suffix in _NATIVE_SUFFIXES or path.name in _DATA_FILES)
        )
        if not any(path.stem == "libnevm" for path in files):
            raise RuntimeError(f"NEVM_LIB_DIR={lib_dir} holds no libnevm")
        for path in files:
            build_data["force_include"][str(path)] = f"nevm/{path.name}"
        platform = os.environ.get("NEVM_WHEEL_PLATFORM") or sysconfig.get_platform().replace("-", "_").replace(".", "_")
        build_data["pure_python"] = False
        build_data["tag"] = f"py3-none-{platform}"
