#!/usr/bin/env python3
import argparse
import json
import os
from pathlib import Path
import re
import shutil

from partitions import WAVE_GROUPS, adapt_driver, adapt_waves
from verify import EXECUTION_PROFILES, equal, replace_once


def image(value, prefix):
    if not re.fullmatch(prefix + r":[a-z0-9._-]+", value):
        raise ValueError("invalid isolated candidate image")
    return value

def candidate_args(text, args, **values):
    values = {
        "enable_explorers": "false",
        "eez_node_image": image(args.node_image, "eez-composer"),
        "proof_signer_image": image(args.signer_image, "eez-proof-signer"),
        "deploy_image": image(args.deploy_image, "eez-deploy"),
        **values,
    }
    for name, value in values.items():
        text, count = re.subn(r"(?m)^  " + re.escape(name) + r":.*$", "  " + name + ": " + value, text)
        if count != 1:
            raise ValueError("upstream argument is missing or duplicated: " + name)
    return text + "\n  nethermind_image: " + image(args.follower_image, "eez-nethermind") + "\n"


def prepare(args):
    if os.environ["EEZ_SUITE"] in ("r0-split", "r0-split-mixed"):
        return prepare_split(args)
    upstream = args.upstream.resolve()
    profile = os.environ["EEZ_PROFILE"]
    native = profile == "rollupx"
    source = Path(__file__).resolve().parent
    package = upstream / "testing/kurtosis"
    main = package / "main.star"
    original = main.read_text()
    if native:
        original = prepare_native_prover_tls(original)
    elif '"EEZ_PROVER_URL": "http://{}:{}".format(prover_service, PROOF_SIGNER_GRPC_PORT)' not in original:
        raise ValueError("upstream prover deployment seam changed")
    beacon = ", l1_cl.beacon_http_url" if native else ""
    if native and "l1_cl = participants[0].cl_context" not in original:
        raise ValueError("upstream beacon endpoint boundary changed")
    original, launches = re.subn(
        r"ethereum_package\.run\((plan|resources\.relay_startup_plan\(plan\)), eth_args\)",
        r"ethereum_package.run(nethermind.relay_plan(\1), eth_args)", original)
    if launches != 1:
        raise ValueError("upstream relay startup boundary changed")
    if native:
        prepare_native_evidence(package)
        if os.environ["EEZ_SUITE"] == "protocol":
            prepare_protocol_evidence(package, source)
    marker = "\n    if enable_explorers:\n"
    add_initial = "\n    nethermind.add_initial(plan, eez, l1_el.rpc_http_url, chain_id, deploy.files_artifacts[0]" + beacon + ")\n"
    main.write_text('nethermind = import_module("./nethermind.star")\n' + replace_once(original, marker, add_initial + marker))
    shutil.copyfile(source / "nethermind.star", package / "nethermind.star")
    args.output.write_text(candidate_args((package / "ci-args.yaml").read_text(), args))
    driver = package / "run-ci.sh"
    commands = driver.read_text()
    names = []
    def hook(match):
        name = Path(match.group(1)).stem
        if not re.fullmatch(r"[a-z0-9-]+", name):
            raise ValueError("invalid upstream scenario name")
        names.append(name)
        return match.group(0) + '\nbash "$NETHERMIND_OBSERVE_SCRIPT" ' + name
    commands = re.sub(r'(?m)^(?:L2="\$l2" )?bash "\$HERE/scripts/([^"\n]+)"$', hook, commands)
    if native:
        for phase, name in (("waves-and-state-chaining", "verify-cross-chain-waves"), ("protocol-suite", "run-protocol-e2e")):
            command = 'timed_phase ' + phase + ' bash "$HERE/scripts/' + name + '.sh"'
            if commands.count(command) != 1:
                raise ValueError("upstream native scenario boundary changed: " + phase)
            commands = commands.replace(command, command + '\nbash "$NETHERMIND_OBSERVE_SCRIPT" ' + name)
            names.append(name)
    if not names or "verify-cross-chain-waves" not in names:
        raise ValueError("upstream scenario driver changed; no cross-chain observation boundary")
    marker = "\ncapture_service_log eez-proof-signer\n"
    commands = replace_once(commands, marker, '\nbash "$NETHERMIND_OBSERVE_SCRIPT" recovery\n' + marker)
    log_loop = 'for service in eez-node eez-proof-signer '
    if commands.count(log_loop) != (2 if native else 1):
        raise ValueError("upstream diagnostic boundary changed")
    commands = commands.replace(log_loop, 'for service in nethermind-l2 nethermind-l2-late eez-node eez-proof-signer ')
    if not native:
        commands = replace_once(commands, 'timeout 10s kurtosis service logs "$KURTOSIS_ENCLAVE" eez-node',
                                'timeout 10s kurtosis service logs --all "$KURTOSIS_ENCLAVE" eez-node')
    capture = '    timeout 30s kurtosis service logs ' + ('--all ' if native else '') + '"$KURTOSIS_ENCLAVE" "$service" '
    commands = replace_once(commands, capture,
        '    [[ ! -s "$RESULT_DIR/$service.log" ]] || return 0\n'
        '    timeout 30s kurtosis service logs --all "$KURTOSIS_ENCLAVE" "$service" ')
    commands, names = adapt_driver(commands, package, profile, os.environ["EEZ_SUITE"])
    driver.write_text(partition_observations(commands, names))
    (args.output.parent / "scenario-hooks.json").write_text(json.dumps(names) + "\n")


def partition_observations(commands, names):
    if len(names) != 2:
        raise ValueError("upstream partition observation inventory changed")
    initial = 'bash "$NETHERMIND_OBSERVE_SCRIPT" verify-eezl2-deployment'
    commands = replace_once(commands, initial, 'bash "$NETHERMIND_OBSERVE_SCRIPT" genesis')
    selected = 'bash "$NETHERMIND_OBSERVE_SCRIPT" ' + names[1]
    return replace_once(commands, selected, initial + "\n" + selected)

def prepare_split(args):
    package = args.upstream.resolve() / "testing/kurtosis"
    mixed = os.environ["EEZ_SUITE"] == "r0-split-mixed"
    main = package / "main.star"
    main.write_text('nethermind = import_module("./nethermind.star")\n' + replace_once(main.read_text(),
        "def run(plan, args):\n", "def run(plan, args):\n    plan = nethermind.split_plan(plan, args)\n"))
    shutil.copyfile(Path(__file__).resolve().parent / "nethermind.star", package / "nethermind.star")
    lane = package / "composers-args.yaml"
    text = lane.read_text()
    if not re.search(r"(?m)^  composers: 2$", text):
        raise ValueError("upstream composers lane changed")
    # A Nethermind Rollup0 follower derives calldata DA only, and the upstream sequencer of the mixed lane would post blobs.
    text = candidate_args(text, args, **({"settlement_profile": "calldata"} if mixed else {}))
    text += "  nethermind_sequencer: " + ("false" if mixed else "true") + "\n"
    text += "  nethermind_composers: " + ("[2]" if mixed else "[1, 2]") + "\n"
    lane.write_text(text)
    args.output.write_text(text)
    if mixed:
        prepare_mixed(package)


def remove_between(text, start, end):
    if text.count(start) != 1 or text.count(end) != 1 or text.index(start) > text.index(end):
        raise ValueError("upstream boundary changed: " + start[:100])
    return text[:text.index(start)] + text[text.index(end):]


def prepare_mixed(package):
    adapt_waves(package / "scripts/verify-cross-chain-waves.sh", WAVE_GROUPS["wave-mixed"])
    driver = package / "run-composers.sh"
    text = remove_between(driver.read_text(), "# Every other composer: every kind of tx in one wave.\n",
                          'run_check composers bash "$HERE/scripts/verify-composers.sh"\n')
    text = replace_once(text, """    jq -e '.type == "0x3" and (.blobVersionedHashes | length > 0)' \\
        <<<"$(cast tx "$tx" --json --rpc-url "$EEZ_DEVNET_L1_RPC")" >/dev/null \\
        || { echo "settlement $tx is not a blob transaction" >&2; exit 1; }
""", "")
    text = replace_once(text, "settlement posts are type-3 blob transactions", "settlement posts succeeded")
    marker = 'run_check composers bash "$HERE/scripts/verify-composers.sh"\n'
    driver.write_text(replace_once(text, marker,
        marker + 'run_check nethermind-composer-2 bash "$NETHERMIND_COMPOSER_CHECK" 2\n'))
    follower = package / "scripts/verify-follower.sh"
    follower.write_text(replace_once(follower.read_text(), ' eez-l2-follower l2-rpc)', ' eez-composer-2 l2-rpc)'))
    checks = package / "scripts/verify-composers.sh"
    text = remove_between(checks.read_text(), 'echo "==> devp2p peering"\n', 'echo "==> setup: ')
    text = remove_between(text, "if (( COMPOSERS >= 2 )); then\n", 'echo "==> composer restart: eez-composer-1"\n')
    checks.write_text(replace_once(text, 'for n in $(seq 1 "$COMPOSERS"); do rich_slot "$n" "after the sequencer\'s restart"; done',
                                   'rich_slot 1 "after the sequencer\'s restart"'))


def prepare_native_prover_tls(source):
    command = '&& chmod -R a+rX /tls".format(\n'
    arguments = '            "capture" if capture else "direct", PROOF_SIGNER_GRPC_PORT, PROOF_SIGNER_GRPC_PORT,\n'
    return replace_once(source, command + arguments,
        '&& cp /tls/{}/eez-proof-signer:{}/cert.pem /tls/signer/composer.pem && chmod -R a+rX /tls".format(\n'
        + arguments + '            "capture-client" if capture else "composer", PROOF_SIGNER_GRPC_PORT,\n')


def prepare_native_evidence(package):
    path = package / "scripts/verify-static-counter-l2.sh"
    text = path.read_text()
    for name, source in (("causal_graph", "$causal_tmp/output.json"), ("blob_da", "$blob_evidence_file")):
        argument = '--argjson ' + name + ' "$' + name + '"'
        if argument not in text:
            continue
        field = name + ': $' + name + ','
        if text.count(argument) != 1 or text.count(field) != 1:
            raise ValueError("upstream native evidence JSON boundary changed: " + name)
        text = text.replace(argument, '--rawfile ' + name + ' "' + source + '"')
        text = text.replace(field, name + ': ($' + name + ' | fromjson),')
    path.write_text(text)


def prepare_protocol_evidence(package, source):
    scripts = package / "scripts"
    collector = scripts / "collect-protocol-e2e-evidence.sh"
    text = collector.read_text()
    old = r'''mapfile -t upstream_errors < <(grep '^ERROR:' "$SCENARIO_LOG" || true)
refused_submissions=()
refusal_pattern='^ERROR: submission refused \((reconciliation|quote_busy|stale_context)\) chain=([0-9]+) nonce=([0-9]+) hash=(0x[[:xdigit:]]{64}): ERROR: eth_sendRawTransaction failed$'
for diagnostic in "${upstream_errors[@]}"; do
    [[ "$diagnostic" =~ $refusal_pattern ]] || die "upstream log contains an unreconciled ERROR"
    refused_submissions+=("${BASH_REMATCH[2]} ${BASH_REMATCH[3]} ${BASH_REMATCH[4]}")
done
'''
    text = replace_once(text, old,
        'refusals="$(python3 "$(dirname "$0")/protocol-submissions.py" "$SCENARIO_LOG")" \\\n'
        '    || die "upstream log contains an unreconciled ERROR"\n'
        'refused_submissions=()\n'
        'if [[ -n "$refusals" ]]; then mapfile -t refused_submissions <<<"$refusals"; fi\n')
    text = replace_once(text, 'read -r refused_chain refused_nonce refused_hash <<<"$refused"',
                        'read -r refused_chain refused_nonce refused_hash _ <<<"$refused"')
    text = replace_once(text, '# Upstream logs a refusal before retrying the identical signed transaction.',
                        '# Check the mined trigger for every retry, including fresh fee quotes.')
    text = replace_once(text, '{chain_id: .[0], nonce: .[1], hash: .[2]}',
        '{chain_id: .[0], nonce: .[1], hash: .[2]} + (if length == 4 then {rejected_hash: .[3]} else {} end)')
    collector.write_text(text)
    shutil.copyfile(source / "protocol-submissions.py", scripts / "protocol-submissions.py")


def late(args):
    source = Path(__file__).resolve().parent
    args.output.mkdir(parents=True, exist_ok=False)
    shutil.copyfile(source / "nethermind.star", args.output / "nethermind.star")
    (args.output / "kurtosis.yml").write_text("name: github.com/NethermindEth/nethermind/eez-late-follower\n")
    (args.output / "main.star").write_text('follower = import_module("./nethermind.star")\n\ndef run(plan, args):\n'
        '    follower.add_follower(plan, args["image"], "nethermind-l2-late", args["l1_rpc"], args["l1_chain_id"], "eez-deployments", args["l1_beacon"])\n')
    (args.output / "args.json").write_text(json.dumps({"image": image(args.follower_image, "eez-nethermind"),
        "l1_rpc": (args.connection / "l1-rpc").read_text(), "l1_chain_id": int((args.connection / "l1-chain-id").read_text()),
        "l1_beacon": (args.connection / "l1-beacon").read_text() if (args.connection / "l1-beacon").exists() else ""}) + "\n")

def check(args):
    profile, directory = os.environ["EEZ_PROFILE"], Path(os.environ["EEZ_CI_RESULT_DIR"])
    result = json.loads((directory / "result.json").read_text())
    counts, wire = result["proof_flow"], "prove.v2" if profile == "rollupx" else "prove.v1"
    equal((result["result"], result["exit_code"]), ("pass", 0), "upstream partition result")
    equal(result["commits"], {"root": args.revision, "protocol": args.protocol}, "upstream partition source")
    equal(result["images"]["proof_signer"], os.environ["EEZ_PROOF_SIGNER_IMAGE"], "candidate prover image")
    if not all(type(counts[name]) is int and counts[name] > 0 for name in ("signed_windows", "remote_attestations")):
        raise ValueError("missing actual signed windows or remote attestations")
    log = directory / "eez-proof-signer.log"
    if log.stat().st_size > 64 * 1024 * 1024:
        raise ValueError("prover log exceeds its limit")
    signed, passthrough = 0, False
    for line in log.open():
        passthrough |= "streaming prover TLS passthrough backend is ready" in line
        match = re.search(r'(\{"event_name":"eez\.proof_signer\.window_signed".*\})', line)
        if match is None:
            equal('"event_name":"eez.proof_signer.window_signed"' in line, False, "malformed signed-window evidence")
            continue
        event = json.loads(match[1])["fields"]
        start, end = event["validated_from_block"], event["validated_to_block"]
        if event.get("wire") != wire or type(start) is not int or type(end) is not int or not 0 <= start <= end \
                or not re.fullmatch(r"0x[0-9a-fA-F]{64}", event["recomputed_public_inputs_hash"]):
            raise ValueError("invalid or fallback signed-window evidence")
        signed += 1
    equal(signed, counts["signed_windows"], "signed-window evidence and upstream count")
    equal(passthrough, profile == "rollupx", "candidate prover TLS transport")
    phases = json.loads((directory / "scenario-hooks.json").read_text())
    if os.environ["EEZ_SUITE"] == "recovery":
        phases += ["before-restart", "after-restart", "fresh-follower"]
    for phase in phases:
        observation = json.loads((directory / (phase + ".json")).read_text())
        equal((observation["result"], observation["phase"], observation["profile"]),
              ("pass", phase, EXECUTION_PROFILES[profile][1]), "candidate observation")
        if observation["verified_blocks"] <= 1 or profile == "rollupx" and phase != "verify-eezl2-deployment" and not all(
                observation[name] > 0 for name in ("verified_receipts", "verified_native_transactions")):
            raise ValueError("candidate observation has no verified work: " + phase)


def main():
    parser = argparse.ArgumentParser()
    commands = parser.add_subparsers(dest="mode", required=True)
    start = commands.add_parser("prepare")
    start.add_argument("--upstream", type=Path, required=True)
    start.add_argument("--output", type=Path, required=True)
    for name in ["node-image", "signer-image", "deploy-image", "follower-image"]:
        start.add_argument("--" + name, required=True)
    finish = commands.add_parser("late")
    finish.add_argument("--output", type=Path, required=True)
    finish.add_argument("--connection", type=Path, required=True)
    finish.add_argument("--follower-image", required=True)
    verify = commands.add_parser("check")
    verify.add_argument("--revision", required=True)
    verify.add_argument("--protocol", required=True)
    args = parser.parse_args()
    {"prepare": prepare, "late": late, "check": check}[args.mode](args)

if __name__ == "__main__":
    main()
