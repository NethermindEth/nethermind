#!/usr/bin/env python3
import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import time

from verify import HEADER, SYSTEM, Rpc, equal, registry, replace_once, verify_prefix


CASES = {
    "durability": {
        "restart_with_datadir_ahead_of_l1_retreats_before_production":
            ("unsettled-restart", ("before-restart", "after-restart")),
        "l1_only_restart_restores_finalized":
            ("finalized-restart", ("before-restart", "after-restart")),
        "settled_safe_prefix_survives_restart_and_fresh_follower_replay":
            ("durability", ("before-restart", "after-restart", "after-new-traffic", "fresh-follower")),
        "l1_only_restart_behind_finality_seeds_at_the_checkpoint":
            ("behind-finality", ("before-restart", "after-restart")),
    },
    "resumption": {
        "resumed_batch_settles_only_its_new_suffix":
            ("resumption", ("before-resumption", "after-resumption")),
    },
    "resumption_append": {
        "a_resumed_batch_appends_the_l2_content_of_the_entries_it_settled":
            ("resumption-append", ("before-resumption", "after-resumption")),
    },
    "contract_post": {
        "a_contract_post_derives_identically_and_an_untraced_node_stops":
            ("contract-post", ("after-contract-post", "after-subsequent-settlement")),
    },
    "partial_consumption": {
        "inclusion_revert_settles_a_mixed_prefix_and_follower_converges":
            ("partial-prefix", ("after-partial-settlement",)),
        "inclusion_revert_can_settle_only_the_anchor":
            ("anchor-only", ("after-anchor-settlement",)),
    },
    "native_system": {
        "two_composers_two_keyless_followers":
            ("native-system", ("after-deposit", "after-outbound", "fresh-follower")),
    },
}


NATIVE_CASES = {
    "queue_reorg": {
        "imported_history_reorg_recovers_twenty_ordinary_transactions_without_settlement":
            ("unsafe-history-reorg", ("before-reorg", "after-reorg", "after-restart", "after-settlement")),
        "native_l1_reorg_recovers_confirmed_and_unresolved_source_generations_in_nonce_order":
            ("native-source-reorg", ("before-reorg", "after-reorg", "after-settlement", "after-settled-restart")),
        "outbound_recovery_restores_competing_spend_and_settles_successor_and_peer":
            ("outbound-recovery", ("after-settlement",)),
        "depth_excluded_original_wins_reorg_with_one_canonical_effect":
            ("depth-excluded-recovery", ("after-settlement",)),
    },
}


def adapt_native(source):
    additions = []

    def after(name, marker, addition):
        nonlocal source
        start = source.index("async fn " + name + "(")
        end = source.find("#[tokio::test", start + 1)
        end = len(source) if end < 0 else end
        body = source[start:end]
        if body.count(marker) != 1:
            raise ValueError("upstream native observation boundary changed: " + name)
        source = source[:start] + body.replace(marker, marker + addition) + source[end:]
        additions.append(addition)

    module = '\n\n#[path = "nethermind/mod.rs"]\nmod nethermind;'
    source = replace_once(source, "use std::time::Duration;", "use std::time::Duration;" + module)
    additions.append(module)
    first, second, outbound, depth = NATIVE_CASES["queue_reorg"]
    marker = "    let l1 = ProviderBuilder::new().connect_http(world.l1_rpc().parse().unwrap());"
    for name in (first, second, outbound, depth):
        label = NATIVE_CASES["queue_reorg"][name][0]
        setup = marker.replace(".unwrap()", "?") if name == depth else marker
        mutable = "mut " if name in (first, second) else ""
        after(name, setup, '\n    let ' + mutable + 'candidate = nethermind::Candidate::start_native("' + label + '", &world).await.unwrap();')
    after(outbound, '        "SourceNonceSpent"\n    );',
          '\n    let recovered_hash = canonical_receipt(&l2, original).await.unwrap().unwrap().block_hash.unwrap();\n'
          '    candidate.verify_settled(&world.l2_rpc(), &format!("{recovered_hash:#x}"), "after-settlement").await.unwrap();')
    after(depth, '        onchain_nonce(&world.l2_rpc(), ANVIL_KEY_4).await?,\n        nonce + 1\n    );',
          '\n    let recovered_hash = canonical_receipt(&l2, source).await?.unwrap().block_hash.unwrap();\n'
          '    candidate.verify_settled(&world.l2_rpc(), &format!("{recovered_hash:#x}"), "after-settlement").await?;')
    after(first, "    assert!(ancestor.number >= setup_tip);",
          '\n    candidate.verify_unsafe(&world.l2_rpc(), &serde_json::json!(hashes), "before-reorg").await.unwrap();')
    after(first, "    assert_eq!(after_chain.state_root, before_chain.state_root);",
          '\n    candidate.verify_unsafe(&world.l2_rpc(), &serde_json::json!(hashes), "after-reorg").await.unwrap();\n'
          '    candidate.restart().await.unwrap();\n'
          '    candidate.verify_unsafe(&world.l2_rpc(), &serde_json::json!(hashes), "after-restart").await.unwrap();')
    after(first, "    assert!(settled.status());",
          '\n    candidate.verify(&world.l2_rpc(), settled.block_number.unwrap(), "after-settlement").await.unwrap();')
    after(second, "    sources.push(send(2).await.unwrap());",
          '\n    candidate.verify_unsafe(&world.l2_rpc(), &serde_json::json!([sources[0], sources[1]]), "before-reorg").await.unwrap();')
    marker = "    wait_for_safe_prefix_convergence(&[&world.node, &follower], covered, TIMEOUT)\n        .await\n        .unwrap();"
    after(second, marker,
          '\n    candidate.verify_unsafe(&world.l2_rpc(), &serde_json::json!(sources), "after-reorg").await.unwrap();\n'
          '    candidate.verify(&world.l2_rpc(), covered, "after-settlement").await.unwrap();\n'
          '    candidate.restart().await.unwrap();\n'
          '    candidate.verify_unsafe(&world.l2_rpc(), &serde_json::json!(sources), "after-settled-restart").await.unwrap();')
    marker = "    for hash in sources {"
    start = source.index("async fn " + second + "(")
    stop = source.find("#[tokio::test", start + 1)
    stop = len(source) if stop < 0 else stop
    if source[start:stop].count(marker) != 1:
        raise ValueError("upstream native source completion boundary changed")
    position = source.index(marker, start, stop)
    capture = "    let snap_sources = sources.clone();\n"
    source = source[:position] + capture + source[position:]
    additions.append(capture)
    marker = '\n        .await\n        .unwrap();\n    }\n}'
    end = source.index(marker, position, stop + len(capture)) + len(marker) - 1
    finalization = ('    let finalized = l1.get_block_by_number(alloy_rpc_types_eth::BlockNumberOrTag::Latest).await.unwrap().unwrap();\n'
                    '    world.l1_reorg_control.as_mut().unwrap().finalize_to(finalized.header.number, finalized.header.hash).await.unwrap();\n'
                    '    candidate.verify_snap_sync(&world.l2_rpc(), &serde_json::json!(snap_sources)).await.unwrap();\n')
    source = source[:end] + finalization + source[end:]
    additions.append(finalization)
    restored = source
    for addition in reversed(additions):
        if restored.count(addition) != 1:
            raise ValueError("native candidate observation is not unique")
        restored = restored.replace(addition, "", 1)
    return source, restored


def verify_unsafe(settings, directory, l1, reference, candidate, genesis, call, deadline):
    transactions = settings["unsafe_transactions"]
    if not isinstance(transactions, list) or not transactions or any(not re.fullmatch(r"0x[a-fA-F0-9]{64}", item) for item in transactions):
        raise ValueError("unsafe scenario requires exact transaction hashes")
    while time.monotonic() < deadline:
        snapshot = l1.call("eth_getBlockByNumber", "latest", False)
        commitment = registry(l1, settings["registry"], call, snapshot)
        endpoint = reference.call("eth_getBlockByNumber", "latest", False)
        height = int(endpoint["number"], 16)
        own = candidate.call("eth_getBlockByNumber", endpoint["number"], False)
        safe = candidate.call("eth_getBlockByNumber", "safe", False)
        if own is None or own["hash"] != endpoint["hash"] or safe["hash"] != commitment or height <= int(safe["number"], 16):
            time.sleep(0.25)
            continue
        expected = [reference.call("eth_getTransactionReceipt", transaction) for transaction in transactions]
        actual = [candidate.call("eth_getTransactionReceipt", transaction) for transaction in transactions]
        if any(left is None for left in expected):
            raise AssertionError("upstream unsafe fixture did not execute its required transactions")
        if any(right is None or left["blockHash"] != right["blockHash"] for left, right in zip(expected, actual)):
            time.sleep(0.25)
            continue
        result = verify_prefix(reference, candidate, endpoint["hash"], genesis, 8192, "rollupx")
        for transaction, left, right in zip(transactions, expected, actual):
            for field in ("transactionHash", "blockHash", "blockNumber", "status", "gasUsed", "logs"):
                equal(left[field], right[field], "unsafe receipt " + transaction + " " + field)
        equal(l1.call("eth_getBlockByNumber", snapshot["number"], False)["hash"], snapshot["hash"], "unsafe canonical L1 recheck")
        for node in (reference, candidate):
            equal(node.call("eth_getBlockByNumber", endpoint["number"], False)["hash"], endpoint["hash"], "unsafe canonical L2 recheck")
        finality = {}
        finalized_l1 = l1.call("eth_getBlockByNumber", "finalized", False)
        finalized_commitment = (genesis if int(finalized_l1["number"], 16) < settings["registry_deploy_block"]
                                else registry(l1, settings["registry"], call, finalized_l1))
        finalized = candidate.call("eth_getBlockByNumber", "finalized", False)
        if finalized["hash"] != finalized_commitment:
            time.sleep(0.25)
            continue
        for tag, right in (("safe", safe), ("finalized", finalized)):
            equal(candidate.call("eth_getBlockByNumber", right["number"], False)["hash"], right["hash"], "candidate canonical " + tag)
            equal(reference.call("eth_getBlockByNumber", right["number"], False)["hash"], right["hash"], "reference canonical " + tag)
            finality[tag + "_height"] = int(right["number"], 16)
            finality[tag + "_hash"] = right["hash"]
        equal(l1.call("eth_getBlockByNumber", finalized_l1["number"], False)["hash"], finalized_l1["hash"], "canonical finalized L1")
        if finality["safe_height"] >= height:
            time.sleep(0.25)
            continue
        if settings["case"] == "unsafe-history-reorg":
            equal(finality["safe_height"], 0, "upstream no-settlement case must remain unsettled")
        result.update(finality, unsafe_height=height, unsafe_transactions=transactions, mode="unsafe", result="pass", case=settings["case"], phase=settings["phase"],
                      image_id=settings["image_id"], candidate_revision=settings["candidate_revision"], canonical_l1_hash=snapshot["hash"],
                      database_id=settings["database_id"], container=settings["container"])
        (directory / (settings["case"] + "-" + settings["phase"] + ".json")).write_text(json.dumps(result, indent=2) + "\n")
        print(json.dumps(result))
        return
    raise TimeoutError("candidate did not execute the live unsafe chain and required receipts")


def adapt(suite, source):
    additions = []

    def after(marker, addition):
        nonlocal source
        source = replace_once(source, marker, marker + addition)
        additions.append(addition)

    module_marker = {
        "native_system": "use serde_json::{Value, json};",
        "contract_post": "use std::time::{Duration, Instant};",
        "partial_consumption": "const TIMEOUT: Duration = Duration::from_mins(6);",
        "resumption": "use std::time::{Duration, SystemTime, UNIX_EPOCH};",
    }.get(suite, "use std::time::Duration;")
    after(module_marker, '\n\n#[path = "nethermind/mod.rs"]\nmod nethermind;')
    if suite == "native_system":
        after("    let withdrawal_before = l2_balance(&l1_rpc, world.withdrawal_recipient).await?;", '\n    let candidate = nethermind::Candidate::start_cross_chain("native-system", &world).await?;\n    let mut native_expected = json!({\n        "system_balance": "0x0", "system_nonce": "0x0",\n        "recipient": world.recipient, "recipient_balance": format!("{:#x}", recipient_before + deposit),\n    });')
        after("    // Drain any already accepted Composer 1 bundle before switching producers.",
              '\n    candidate.verify_native(&primary_rpc, 1, "after-deposit", &native_expected).await?;')
        after("    // Joining after both native directions settled exercises reconstruction from L1 history.",
              '\n    let native_receipt = rpc(&mirror_rpc, "eth_getTransactionReceipt", json!([outbound])).await?;\n    let native_height = u64::from_str_radix(\n        native_receipt["blockNumber"].as_str().ok_or_else(|| anyhow::anyhow!("producing Composer is missing the outbound receipt"))?.trim_start_matches("0x"),\n        16,\n    )?;\n    native_expected["system_balance"] = json!(format!("{withdrawal:#x}"));\n    candidate.verify_native(&primary_rpc, native_height, "after-outbound", &native_expected).await?;')
        after("    world.node.assert_no_divergence_failure_logs();", '\n    drop(candidate);\n    let fresh = nethermind::Candidate::start_cross_chain("native-system", &world).await?;\n    fresh.verify_native(&primary_rpc, final_height, "fresh-follower", &native_expected).await?;')
    elif suite == "contract_post":
        after("    let w = setup_cross_chain_with_env(&[external]).await.unwrap();",
              '\n    let candidate = nethermind::Candidate::start_cross_chain("contract-post", &w).await.unwrap();')
        after("    let first = commitment_at(&w, copied).await.unwrap();",
              '\n    candidate.verify_settled(&w.l2_rpc(), &first.to_string(), "after-contract-post").await.unwrap();')
        after("    assert_safe_holds_commitment(&w, &[&w.node, &traced], later).await;",
              '\n    let committed = commitment_at(&w, later).await.unwrap();\n    candidate.verify_settled(&w.l2_rpc(), &committed.to_string(), "after-subsequent-settlement").await.unwrap();')
    elif suite == "partial_consumption":
        for name, label in (("inclusion_revert_settles_a_mixed_prefix_and_follower_converges", "partial-prefix"),
                            ("inclusion_revert_can_settle_only_the_anchor", "anchor-only")):
            after("async fn " + name + "() {\n    let w = setup_cross_chain().await.unwrap();",
                  '\n    let candidate = nethermind::Candidate::start_cross_chain("' + label + '", &w).await.unwrap();')
        after("    assert_follower_reaches(&w, settled).await;",
              '\n    candidate.verify_settled(&l2_rpc, &settled.1.to_string(), "after-partial-settlement").await.unwrap();')
        after("    assert_follower_reaches(&w, (settled.0, settled.1)).await;",
              '\n    candidate.verify_settled(&l2_rpc, &settled.1.to_string(), "after-anchor-settlement").await.unwrap();')
    elif suite == "durability":
        after('    let env = harness.env_for(STAGING_USER_KEY, true).await.unwrap();',
              '\n    let mut candidate = nethermind::Candidate::start("unsettled-restart", harness.l2_genesis_path(), &harness.follower_env().await.unwrap()).await.unwrap();')
        after('            "the precondition requires every staged L2 block to be absent from L1"\n        );',
              '\n        candidate.verify_unsettled(&node.l2_rpc_url(), &format!("{staged_tx:#x}"), "before-restart").await.unwrap();\n        candidate.restart().await.unwrap();')
        after('        "the unfunded poster must not accidentally make the staged suffix L1-canonical"\n    );',
              '\n    candidate.verify_unsettled(&restarted.l2_rpc_url(), &format!("{staged_tx:#x}"), "after-restart").await.unwrap();')
        after("async fn l1_only_restart_restores_finalized() {\n"
              "    // L1 finalizes 16 blocks behind its head.\n"
              "    let harness = Harness::fresh_with_slots_in_an_epoch(8).await.unwrap();",
              '\n    let mut candidate = nethermind::Candidate::start("finalized-restart", harness.l2_genesis_path(), &harness.follower_env().await.unwrap()).await.unwrap();')
        after('        .expect("composer never finalized an L1-settled batch");',
              '\n        let finalized = tag_number(&rpc, BlockNumberOrTag::Finalized).await.unwrap().unwrap();\n        candidate.verify_finalized(&rpc, finalized, "before-restart").await.unwrap();\n        candidate.stop();')
        after('            panic!("boot did not raise finalized at {rpc} to L1\'s finalized root {root}: {err:#}")\n        });\n    }',
              '\n    candidate.restart().await.unwrap();\n    let restored = tag_number(&restarted.sequencer_rpc_url(), BlockNumberOrTag::Finalized).await.unwrap().unwrap();\n    candidate.verify_exact_finality(&restarted.sequencer_rpc_url(), restored, &format!("{root:#x}"), "after-restart").await.unwrap();')
        after('            panic!("safe at {rpc} is not the block L1 stores after the reorg: {err:#}")\n        });\n    }',
              '\n    candidate.verify_exact_finality(&restarted.sequencer_rpc_url(), restored, &format!("{root:#x}"), "after-reorg").await.unwrap();')
        after('                    "composer A saved no boot checkpoint in {}: {err:#}",\n                    dir.display()\n                )\n            });\n    }',
              '\n    let mut candidate = nethermind::Candidate::start("behind-finality", harness.l2_genesis_path(), &harness.follower_env().await.unwrap()).await.unwrap();\n    candidate.verify(&composer_a.l2_rpc_url(), 1, "before-restart").await.unwrap();\n    candidate.stop();')
        after('            "safe at {rpc} is not L1\'s commitment"\n        );\n    }',
              '\n    candidate.restart().await.unwrap();\n    let restored = tag_number(&composer_a.sequencer_rpc_url(), BlockNumberOrTag::Finalized).await.unwrap().unwrap();\n    candidate.verify_exact_finality(&composer_a.sequencer_rpc_url(), restored, &format!("{root:#x}"), "after-restart").await.unwrap();')
        after("    let states_before = chain.executed_states().await.unwrap();", "\n    let mut candidate = nethermind::Candidate::start(\"durability\", harness.l2_genesis_path(), &harness.follower_env().await.unwrap()).await.unwrap();")
        after('        .expect("composer did not retain its newly settled safe block");', '\n        candidate.verify(&node.l2_rpc_url(), settled_before_restart.0, "before-restart").await.unwrap();\n        candidate.restart().await.unwrap();')
        after('    .expect("restarted composer did not restore the exact pre-crash safe prefix");', '\n    candidate.verify(&restarted.l2_rpc_url(), settled_before_restart.0, "after-restart").await.unwrap();')
        after("    follower.assert_no_process_death();", '\n    candidate.verify(&restarted.l2_rpc_url(), settled_after_restart.0, "after-new-traffic").await.unwrap();\n    drop(candidate);\n    let fresh = nethermind::Candidate::start("durability", harness.l2_genesis_path(), &follower_env).await.unwrap();\n    fresh.verify(&restarted.l2_rpc_url(), settled_after_restart.0, "fresh-follower").await.unwrap();')
    elif suite == "resumption":
        after('    let node = NodeHandle::start("resume-composer", &NodeConfig::default(), &env)\n        .await\n        .unwrap();', '\n    let candidate = nethermind::Candidate::start("resumption", harness.l2_genesis_path(), &harness.follower_env().await.unwrap()).await.unwrap();')
        marker = "    chain.set_interval_mining(0).await.unwrap();"
        addition = '    candidate.verify(&node.l2_rpc_url(), 1, "before-resumption").await.unwrap();\n'
        source = replace_once(source, marker, addition + marker)
        additions.append(addition)
        after("    node.assert_no_process_death();", '\n    candidate.verify(&node.l2_rpc_url(), 1, "after-resumption").await.unwrap();')
    elif suite == "resumption_append":
        after("    let w = setup_cross_chain().await.unwrap();", '\n    let candidate = nethermind::Candidate::start_cross_chain("resumption-append", &w).await.unwrap();')
        after("    let eez = w.cfg.eez_address;", '\n    candidate.verify(&l2, 1, "before-resumption").await.unwrap();')
        marker = '    .expect(\n        "no batch settled after the resumed append: the L1 commitment never \\\n         caught up to a new L2 safe block",\n    );'
        after(marker, '\n    candidate.verify(&l2, 1, "after-resumption").await.unwrap();')
    else:
        raise ValueError("unknown candidate integration suite")
    original = source
    for addition in reversed(additions):
        if addition:
            if original.count(addition) != 1:
                raise ValueError("candidate observation is not unique")
            original = original.replace(addition, "", 1)
    return source, original


def candidate_helper(profile):
    here = Path(__file__).parent
    source = (here / "embedded.rs").read_text() + "\n" + (here / ("embedded." + profile + ".rs")).read_text()
    return ("mod snap_sync;\n\n" if profile == "rollupx" else "") + source


def prepare_native_finality(upstream):
    controller = upstream / "scripts/native-l1-consensus.py"
    source = controller.read_text()
    marker = "        delay_path = args.control / 'delay-slot.json'\n"
    if source.count(marker) != 1 or "finalize-result.json" in source:
        raise ValueError("native finality controller boundary changed")
    extra = """        finalize_path = args.control / 'finalize.json'
        if finalize_path.exists():
            pending = json.loads(finalize_path.read_text())
            finalize_path.rename(args.control / 'finalize.used.json')
            number = pending['number']
            if (type(number) is not int or number < 0 or number > int(head['number'], 16)
                    or (finalized is not None and number < int(finalized['number'], 16))):
                raise ValueError('invalid finalized fixture height')
            canonical = rpc('eth_getBlockByNumber', [hex(number), False])
            if canonical is None or canonical['hash'] != pending['hash']:
                raise ValueError('finalized fixture block is not canonical')
            final_hash = canonical['hash']
            fcu(head['hash'])
            finalized = canonical
            write('finalize-result.json', {'number': number, 'hash': final_hash})
"""
    changed = source.replace(marker, extra + marker)
    if changed.replace(extra, "", 1) != source:
        raise ValueError("native finality adapter changed existing controller code")
    control = upstream / "crates/eez-testkit/src/l1_reorg.rs"
    original = control.read_text()
    if "pub async fn finalize_to(" in original:
        raise ValueError("upstream now provides finality control; use its API")
    method = Path(__file__).with_name("embedded.finality-control.rs").read_text()
    controller.write_text(changed)
    control.write_text(original + "\n" + method)


def prepare_quorum_prover_startup(upstream):
    fixture = upstream / "crates/eez-testkit/src/lib.rs"
    source = fixture.read_text()
    marker = ('        let mut child = command.spawn().context("spawn eez-proof-signer")?;\n\n'
              '        for _ in 0..100 {')
    source = replace_once(source, marker,
        '        let mut child = command.spawn().context("spawn eez-proof-signer")?;\n\n'
        '        // The Docker launcher waits for the prover and then starts its proxy.\n'
        '        let startup_secs = if std::env::var("EEZ_TEST_DOCKER_PROVER").as_deref() == Ok("1") {\n'
        '            75\n'
        '        } else {\n'
        '            10\n'
        '        };\n'
        '        for _ in 0..startup_secs * 10 {')
    fixture.write_text(replace_once(source, 'eez-proof-signer did not bind within 10s;',
                                    'eez-proof-signer did not bind within {startup_secs}s;'))


def tests(source):
    return set(re.findall(r"#\[tokio::test[^\n]*\n(?:[ \t]*#\[[^\n]*\n)*[ \t]*async fn ([a-zA-Z0-9_]+)\(", source))


def prepare(args):
    upstream = args.upstream.resolve()
    profile = os.environ["EEZ_PROFILE"]
    directory = upstream / "crates/eez-node-e2e/tests"
    changes = []
    for suite, expected in (NATIVE_CASES if profile == "rollupx" else CASES).items():
        path = directory / (suite + ".rs")
        source = path.read_text()
        equal(sorted(tests(source)), sorted(expected), "upstream " + suite + " cases need candidate observations")
        changed, restored = adapt_native(source) if profile == "rollupx" else adapt(suite, source)
        equal(restored, source, "all original upstream bytes and assertions must remain")
        changes.append((path, changed))
    helper = directory / "nethermind/mod.rs"
    helper.parent.mkdir()
    helper.write_text(candidate_helper(profile))
    if profile == "rollupx":
        helper.with_name("snap_sync.rs").write_text(Path(__file__).with_name("embedded.snap-sync.rs").read_text())
        prepare_native_finality(upstream)
        prepare_quorum_prover_startup(upstream)
    for path, changed in changes:
        path.write_text(changed)


def verify(settings_path):
    settings = json.loads(settings_path.read_text())
    directory = Path(os.environ["EEZ_EMBEDDED_RESULTS"]).resolve()
    equal(str(directory), str(Path(settings["result_directory"]).resolve()), "candidate result directory")
    equal(settings["candidate_revision"], os.environ["GITHUB_SHA"], "candidate source")
    if not re.fullmatch(r"sha256:[a-f0-9]{64}", settings["image_id"]):
        raise ValueError("candidate must use immutable image identity")
    image = json.loads(subprocess.check_output(["docker", "image", "inspect", settings["image_id"]], text=True))[0]
    equal(image["Id"], settings["image_id"], "candidate image")
    container = json.loads(subprocess.check_output(["docker", "container", "inspect", settings["container"]], text=True))[0]
    equal(container["Image"], settings["image_id"], "running candidate image")
    if settings["reference"] == settings["candidate"]:
        raise ValueError("candidate must be an independent node")
    equal(image["Config"]["Labels"]["org.opencontainers.image.revision"], settings["candidate_revision"], "candidate image source")
    case, phase = settings["case"], settings["phase"]
    allowed = [phases for selected in {**CASES, **NATIVE_CASES}.values() for label, phases in selected.values() if label == case]
    if len(allowed) != 1 or (phase not in allowed[0] and (case, phase) != ("finalized-restart", "after-reorg")):
        raise ValueError("untracked candidate observation")
    call = subprocess.check_output(["cast", "calldata", "rollups(uint64)", settings["rollup_id"]], text=True).strip()
    deadline = time.monotonic() + 180
    l1, reference, candidate = [Rpc(settings[name], deadline) for name in ("l1", "reference", "candidate")]
    equal(l1.call("eth_chainId"), hex(int(settings["l1_chain_id"])), "L1 chain identity")
    equal(reference.call("eth_chainId"), candidate.call("eth_chainId"), "L2 chain identity")
    genesis = reference.call("eth_getBlockByNumber", "0x0", False)["hash"]
    if "unsafe_transactions" in settings:
        settings["container"] = container["Id"]
        return verify_unsafe(settings, directory, l1, reference, candidate, genesis, call, deadline)
    expected_hash = settings.get("settled_hash")
    expected_height = 0
    if expected_hash is not None:
        if not re.fullmatch(r"0x[a-fA-F0-9]{64}", expected_hash):
            raise ValueError("invalid scenario settlement hash")
        expected = reference.call("eth_getBlockByHash", expected_hash, False)
        if expected is None or expected["hash"] != expected_hash or int(expected["number"], 16) == 0:
            raise ValueError("reference is missing the scenario settlement")
        expected_height = int(expected["number"], 16)
    previous = None
    if case == "finalized-restart" and phase == "after-restart":
        previous = json.loads((directory / "finalized-restart-before-restart.json").read_text())
        equal((previous["result"], previous["case"], previous["phase"]),
              ("pass", case, "before-restart"), "finality restart baseline")
        for field in ("candidate_revision", "image_id", "database_id"):
            equal(previous[field], settings[field], "finality restart " + field)
        if previous["container"] == container["Id"]:
            raise ValueError("finality check requires an actual candidate restart")
    while time.monotonic() < deadline:
        snapshot = l1.call("eth_getBlockByNumber", "latest", False)
        commitment = registry(l1, settings["registry"], call, snapshot)
        endpoint = reference.call("eth_getBlockByHash", commitment, False)
        own = candidate.call("eth_getBlockByHash", commitment, False)
        if endpoint is None or own is None or int(endpoint["number"], 16) < max(settings["minimum_height"], expected_height):
            time.sleep(1)
            continue
        finality = None
        if case == "finalized-restart" or (case, phase) == ("behind-finality", "after-restart"):
            finality = check_finalized(reference, candidate, settings["finalized_minimum"], int(endpoint["number"], 16),
                                       previous, settings.get("finalized_expected"))
            if finality is None or (case == "behind-finality" or phase == "after-reorg") and finality["safe_hash"] != commitment:
                time.sleep(1)
                continue
        if case == "unsettled-restart":
            equal(commitment, genesis, "unsettled scenario must remain at the registered genesis")
            result = check_unsettled(reference, candidate, genesis, settings["staged_transaction"], phase)
        else:
            result = verify_prefix(reference, candidate, commitment, genesis, 8192, settings["profile"])
        if finality is not None:
            result.update(finality)
            if settings.get("finalized_expected") is not None:
                result["finalized_expected"] = settings["finalized_expected"]
        if case == "native-system":
            state = settings["native_state"]
            minimum = 1 if phase == "after-deposit" else 2
            if result["verified_native_transactions"] < minimum:
                raise ValueError("native scenario did not execute the required system transactions")
            equal(state["system_nonce"], "0x0", "native scenario nonce")
            check_native_state(reference, candidate, commitment, state)
            result["native_state"] = state
        equal(l1.call("eth_getBlockByNumber", snapshot["number"], False)["hash"], snapshot["hash"], "canonical L1 recheck")
        for node in (reference, candidate):
            equal(node.call("eth_getBlockByNumber", hex(result["height"]), False)["hash"], commitment, "canonical settled endpoint")
            if expected_hash is not None:
                equal(node.call("eth_getBlockByNumber", hex(expected_height), False)["hash"], expected_hash,
                      "canonical scenario settlement")
        if expected_hash is not None:
            result.update(settled_hash=expected_hash, settled_height=expected_height)
        if case == "resumption-append" and phase == "after-resumption" and result["verified_native_transactions"] == 0:
            raise AssertionError("append scenario has no verified native transactions")
        result.update({"result": "pass", "case": case, "phase": phase, "image_id": settings["image_id"],
                       "candidate_revision": settings["candidate_revision"], "canonical_l1_hash": snapshot["hash"],
                       "database_id": settings["database_id"], "container": container["Id"]})
        (directory / (case + "-" + phase + ".json")).write_text(json.dumps(result, indent=2) + "\n")
        print(json.dumps(result))
        return
    raise TimeoutError("candidate did not derive the required settled prefix")


def check_unsettled(reference, candidate, genesis, transaction, phase):
    if not re.fullmatch(r"0x[a-fA-F0-9]{64}", transaction):
        raise ValueError("invalid staged transaction hash")
    left = reference.call("eth_getBlockByNumber", "0x0", True)
    right = candidate.call("eth_getBlockByNumber", "0x0", True)
    for field in (*HEADER, "transactions"):
        equal(left[field], right[field], "unsettled genesis " + field)
    for node in (reference, candidate):
        for tag in ("safe", "finalized"):
            equal(node.call("eth_getBlockByNumber", tag, False)["hash"], genesis, "unsettled " + tag)
    equal(candidate.call("eth_getBlockByNumber", "latest", False)["hash"], genesis, "candidate imported unsettled tail")
    equal(candidate.call("eth_getTransactionReceipt", transaction), None, "candidate imported unsettled receipt")
    receipt = reference.call("eth_getTransactionReceipt", transaction)
    equal(receipt is not None, phase == "before-restart", "upstream staged receipt lifecycle")
    if receipt is not None:
        equal(receipt["transactionHash"], transaction, "staged receipt identity")
    return {"height": 0, "endpoint": genesis, "verified_blocks": 1, "verified_receipts": 0,
            "verified_native_transactions": 0, "staged_transaction": transaction}


def check_finalized(reference, candidate, minimum, height, previous=None, expected=None):
    if not isinstance(minimum, int) or minimum <= 0:
        raise ValueError("finalized scenario needs a non-genesis anchor")
    safe = candidate.call("eth_getBlockByNumber", "safe", False)
    if safe is None or int(safe["number"], 16) > height:
        return None
    safe_height = int(safe["number"], 16)
    if previous is not None:
        previous_safe = previous["safe_height"]
        if safe_height < previous_safe or (safe_height == previous_safe and expected is None):
            return None
    blocks = [node.call("eth_getBlockByNumber", "finalized", False) for node in (reference, candidate)]
    if expected is not None and any(block is None or block["hash"] != expected for block in blocks):
        return None
    if previous is not None:
        if blocks[1] is None or int(blocks[1]["number"], 16) < previous["finalized_height"]:
            raise AssertionError("candidate finalized head regressed after safe advanced")
        for node in (reference, candidate):
            equal(node.call("eth_getBlockByNumber", hex(previous["finalized_height"]), False)["hash"],
                  previous["finalized_hash"], "pre-restart finalized block")
    if any(block is None or not minimum <= int(block["number"], 16) <= height for block in blocks):
        return None
    if int(blocks[1]["number"], 16) > safe_height:
        return None
    anchor = reference.call("eth_getBlockByNumber", hex(minimum), False)
    equal(candidate.call("eth_getBlockByNumber", hex(minimum), False)["hash"], anchor["hash"], "finalized anchor")
    for node, block in zip((reference, candidate), blocks):
        equal(node.call("eth_getBlockByNumber", block["number"], False)["hash"], block["hash"], "canonical finalized block")
    equal(candidate.call("eth_getBlockByNumber", safe["number"], False)["hash"], safe["hash"], "canonical safe block")
    return {"safe_height": safe_height, "safe_hash": safe["hash"],
            "finalized_height": int(blocks[1]["number"], 16), "finalized_hash": blocks[1]["hash"],
            "finalized_anchor_height": minimum, "finalized_anchor_hash": anchor["hash"]}


def check_native_state(reference, candidate, commitment, expected):
    context = {"blockHash": commitment, "requireCanonical": True}
    for node in (reference, candidate):
        equal(node.call("eth_getBalance", SYSTEM, "0x0"), "0x0", "native genesis balance")
        equal(node.call("eth_getTransactionCount", SYSTEM, "0x0"), "0x0", "native genesis nonce")
        equal(node.call("eth_getBalance", SYSTEM, context), expected["system_balance"], "native system balance")
        equal(node.call("eth_getTransactionCount", SYSTEM, context), expected["system_nonce"], "native system nonce")
        equal(node.call("eth_getBalance", expected["recipient"], context), expected["recipient_balance"], "native recipient balance")


def different(left, right, message):
    if left == right:
        raise AssertionError(message)


def check():
    directory, suite = Path(os.environ["EEZ_EMBEDDED_RESULTS"]), os.environ["EEZ_SUITE"].removeprefix("embedded-")
    read = lambda name: json.loads((directory / (name + ".json")).read_text())
    for label, phases in {**CASES, **NATIVE_CASES}[suite].values():
        if label == "finalized-restart":
            phases += ("after-reorg",)
        observations = [read(label + "-" + phase) for phase in phases]
        for phase, item in zip(phases, observations):
            equal((item["result"], item["case"], item["phase"], item["candidate_revision"], item["image_id"]),
                  ("pass", label, phase, os.environ["GITHUB_SHA"], os.environ["EEZ_CANDIDATE_IMAGE"]), "candidate execution")
            if item["verified_blocks"] < (1 if label == "unsettled-restart" else 2):
                raise AssertionError("missing actual candidate execution: " + label + "-" + phase)
            if suite == "queue_reorg" and phase != "after-settlement" and (item.get("mode") != "unsafe"
                    or not item.get("unsafe_transactions") or item.get("unsafe_height", 0) <= item.get("safe_height", 0)):
                raise AssertionError("missing live candidate execution before settlement")
            if (suite in ("contract_post", "partial_consumption") or label in ("outbound-recovery", "depth-excluded-recovery")) and (not re.fullmatch(r"0x[a-fA-F0-9]{64}",
                    item.get("settled_hash", "")) or not 0 < item.get("settled_height", 0) <= item["height"]):
                raise AssertionError("missing exact scenario settlement evidence")
        if label == "native-source-reorg":
            snap_sync = read("snap-sync")
            equal((snap_sync["result"], snap_sync["scope"], snap_sync["fresh_database"], snap_sync["candidate_revision"],
                   snap_sync["image_id"]), ("pass", "snap-sync-and-follow", True, os.environ["GITHUB_SHA"],
                   os.environ["EEZ_CANDIDATE_IMAGE"]), "fresh SNAP consumer")
            if snap_sync["post_pivot_height"] <= int(snap_sync["pivot"]["number"], 16) or snap_sync["post_pivot_transactions"] <= 0:
                raise AssertionError("snap sync must execute native blocks after the pivot")
            first, second = snap_sync["before_restart"], snap_sync["after_restart"]
            for item, phase in ((first, "before-reorg"), (second, "after-settled-restart")):
                equal((item["result"], item["case"], item["phase"], item["candidate_revision"], item["image_id"]),
                      ("pass", label, phase, os.environ["GITHUB_SHA"], os.environ["EEZ_CANDIDATE_IMAGE"]), "snap sync observation")
                if not item["unsafe_transactions"] or item["verified_native_transactions"] <= 0 or item["verified_receipts"] <= 0:
                    raise AssertionError("SNAP follower must execute and verify native traffic and receipts")
            equal(first["database_id"], second["database_id"], "SNAP consumer restart database")
            different(first["database_id"], snap_sync["server_database"], "SNAP consumer must use its own fresh database")
            different(first["container"], second["container"], "SNAP consumer must restart its process")
            before, base, restarted = observations[1:]
            equal(before["unsafe_transactions"], restarted["unsafe_transactions"], "same settled restart transactions")
            if not 0 < before["safe_height"] <= restarted["safe_height"] or before["finalized_height"] > restarted["finalized_height"]:
                raise AssertionError("settled or finalized head regressed during native restart")
        elif label == "unsafe-history-reorg":
            before, base, restarted, _ = observations
            equal(before["unsafe_transactions"], base["unsafe_transactions"], "same recovered unsafe transactions")
            equal(base["unsafe_transactions"], restarted["unsafe_transactions"], "same restarted unsafe transactions")
        elif label in ("unsettled-restart", "finalized-restart", "behind-finality"):
            before = base = observations[0]
            restarted = observations[1]
        elif label == "durability":
            before, restarted, advanced, fresh = observations
            base = before
            equal(restarted["database_id"], advanced["database_id"], "durability database after new traffic")
            different(fresh["database_id"], before["database_id"], "fresh recovery must use a different database")
        elif label == "native-system":
            before, advanced, fresh = observations
            equal(before["database_id"], advanced["database_id"], "native follower database")
            different(fresh["database_id"], before["database_id"], "native recovery must use a new database")
            equal(advanced["native_state"], fresh["native_state"], "native fresh recovery state")
            continue
        else:
            continue
        equal(base["database_id"], restarted["database_id"], label + " restart must retain its database")
        different(base["container"], restarted["container"], label + " restart must replace its container")
        if label == "unsettled-restart":
            equal(before["staged_transaction"], restarted["staged_transaction"], "same unsettled transaction")
            for item in observations:
                equal((item["height"], item["verified_blocks"], item["verified_receipts"]), (0, 1, 0), "candidate must retain only genesis")
        elif label == "finalized-restart":
            if not 0 < before["finalized_anchor_height"] <= before["finalized_height"] <= restarted["finalized_height"]:
                raise AssertionError("candidate finalized head regressed across restart")
            if not before["finalized_height"] <= before["safe_height"] <= restarted["safe_height"] <= restarted["height"]:
                raise AssertionError("candidate safe head regressed across restart")
            expected = restarted.get("finalized_expected", "")
            if not re.fullmatch(r"0x[a-fA-F0-9]{64}", expected) or before["finalized_height"] >= restarted["finalized_height"]:
                raise AssertionError("candidate did not restore a later finalized block while L1 was frozen")
            equal((restarted["finalized_hash"], restarted["finalized_anchor_hash"], restarted["finalized_anchor_height"]),
                  (expected, expected, restarted["finalized_height"]), "restored L1 finalized root")
            if len(observations) == 3:
                after = observations[2]
                equal((after["database_id"], after["container"], after["finalized_hash"], after["safe_hash"]),
                      (restarted["database_id"], restarted["container"], restarted["finalized_hash"], after["endpoint"]),
                      "reorg keeps the restarted process, its database and the finalized root")
        elif label == "behind-finality":
            if not before["height"] < restarted["finalized_height"] <= restarted["safe_height"]:
                raise AssertionError("restart did not catch up past the previously observed state")
            equal((restarted["finalized_hash"], restarted["safe_hash"]), (restarted["finalized_expected"], restarted["endpoint"]),
                  "catch-up finalized and safe match L1")


def main():
    parser = argparse.ArgumentParser()
    commands = parser.add_subparsers(dest="mode", required=True)
    commands.add_parser("prepare").add_argument("--upstream", type=Path, required=True)
    commands.add_parser("verify").add_argument("settings", type=Path)
    commands.add_parser("check")
    args = parser.parse_args()
    if args.mode == "prepare":
        prepare(args)
    elif args.mode == "verify":
        verify(args.settings)
    else:
        check()


if __name__ == "__main__":
    main()
