// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

//! Gives the bench binaries the libnevm directory (NEVM_LIB_DIR) as an rpath.

fn main() {
    println!("cargo:rerun-if-env-changed=NEVM_LIB_DIR");
    let Some(dir) = std::env::var_os("NEVM_LIB_DIR") else { return };
    if std::env::var("CARGO_CFG_TARGET_OS").is_ok_and(|os| os != "windows") {
        println!("cargo:rustc-link-arg-benches=-Wl,-rpath,{}", dir.to_str().expect("NEVM_LIB_DIR is not UTF-8"));
    }
}
