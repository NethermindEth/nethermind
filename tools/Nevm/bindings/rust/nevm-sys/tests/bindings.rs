// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#[test]
fn abi_version_matches_the_library() {
    // SAFETY: nevm_abi_version has no preconditions.
    assert_eq!(unsafe { nevm_sys::nevm_abi_version() }, nevm_sys::NEVM_ABI_VERSION);
}

/// The checked-in bindings match what bindgen generates from nevm.h. Runs with `--features bindgen`;
/// `NEVM_SYS_BLESS=1` rewrites src/bindings.rs instead of failing.
///
/// The checked-in copy is generated on 64-bit Linux, and the comparison runs there only: bindgen output for other
/// targets is not checked.
#[cfg(all(feature = "bindgen", target_os = "linux", target_pointer_width = "64"))]
#[test]
fn checked_in_bindings_are_current() {
    const GENERATED: &str = include_str!(concat!(env!("OUT_DIR"), "/bindings.rs"));
    let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("src/bindings.rs");
    if std::env::var_os("NEVM_SYS_BLESS").is_some() {
        std::fs::write(&path, GENERATED).unwrap();
        return;
    }
    let checked_in = std::fs::read_to_string(&path).unwrap_or_default();
    assert!(
        checked_in == GENERATED,
        "src/bindings.rs is stale; regenerate it with NEVM_SYS_BLESS=1 cargo test -p nevm-sys --features bindgen"
    );
}
