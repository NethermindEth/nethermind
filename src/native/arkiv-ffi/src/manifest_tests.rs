//! The manifest's direct dependencies and the lockfile's pinned sources.

const MANIFEST: &str = include_str!("../Cargo.toml");
const LOCK: &str = include_str!("../Cargo.lock");

/// The sources the lockfile pins for Arkiv's, its reth fork's and GolemDB's crates: the v1.0.0 release's.
const PINNED: [&str; 3] = [
    "git+https://github.com/Arkiv-Network/arkiv?tag=v1.0.0#827a83b25b9ca23a78b586975fd1596c1de5cc4f",
    "git+https://github.com/Arkiv-Network/golemdb?tag=v1.0.0#aa20dbee0feb4228d7bf2ac33bbf3956d0ba00c3",
    "git+https://github.com/Arkiv-Network/reth?tag=custom-golemdb-v2.7.0-v1.0.0#a91d8516b17a5eedb5e738b69000af8612c70faa",
];

/// Crates nothing here uses, which the manifest must not name directly (other crates may still depend on them).
const UNUSED: [&str; 3] = ["alloy-evm", "arkiv-tokenomics", "reth-chainspec"];

/// The names under `[dependencies]` in the manifest.
fn manifest_dependencies() -> Vec<&'static str> {
    MANIFEST
        .lines()
        .skip_while(|line| line.trim() != "[dependencies]")
        .skip(1)
        .take_while(|line| !line.starts_with('['))
        .filter(|line| !line.trim_start().starts_with('#'))
        .filter_map(|line| line.split_once('=').map(|(name, _)| name.trim()))
        .collect()
}

/// The dependencies the lockfile records for this crate.
fn locked_dependencies() -> Vec<&'static str> {
    LOCK.lines()
        .skip_while(|line| *line != "name = \"arkiv-ffi\"")
        .skip_while(|line| *line != "dependencies = [")
        .skip(1)
        .take_while(|line| *line != "]")
        .map(|line| line.trim().trim_end_matches(',').trim_matches('"'))
        .collect()
}

#[test]
fn neither_manifest_nor_lockfile_names_an_unused_direct_dependency() {
    let manifest = manifest_dependencies();
    let locked = locked_dependencies();
    assert!(manifest.contains(&"arkiv-reth-executor") && locked.contains(&"arkiv-reth-executor"));
    for name in UNUSED {
        assert!(!manifest.contains(&name), "the manifest names {name}");
        assert!(!locked.contains(&name), "the lockfile names {name} as a dependency of arkiv-ffi");
    }
}

#[test]
fn every_arkiv_reth_and_golemdb_crate_keeps_its_locked_revision() {
    let sources: Vec<&str> = LOCK
        .lines()
        .filter_map(|line| line.strip_prefix("source = \""))
        .map(|source| source.trim_end_matches('"'))
        .filter(|source| source.starts_with("git+https://github.com/Arkiv-Network/"))
        .collect();
    for source in &sources {
        assert!(PINNED.contains(source), "{source} is not a pinned revision");
    }
    for pinned in PINNED {
        assert!(sources.contains(&pinned), "nothing is locked at {pinned}");
    }
}
