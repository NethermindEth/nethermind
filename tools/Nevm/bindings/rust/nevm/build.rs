// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

//! Gives the test binaries of this crate the libnevm directory (NEVM_LIB_DIR, forwarded by nevm-sys) as an rpath,
//! so they run without a library search path.

fn main() {
    println!("cargo:rerun-if-env-changed=DEP_NEVM_LIB_DIR");
    let Ok(dir) = std::env::var("DEP_NEVM_LIB_DIR") else { return };
    if std::env::var("CARGO_CFG_TARGET_OS").is_ok_and(|os| os != "windows") {
        println!("cargo:rustc-link-arg-tests=-Wl,-rpath,{dir}");
    }
}
