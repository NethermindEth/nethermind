import re

from verify import equal


WAVE_GROUPS = {
    "wave-mixed": ("inbound", "mixed"),
    "wave-mixed-pure": ("inbound", "mixed-pure"),
    "wave-state-chaining": ("inbound", "state-chaining"),
    "recovery": ("inbound", "outbound"),
}
NATIVE_WAVE_GROUPS = {"composer": ("inbound",)}


NATIVE_PROTOCOL_CHECK = """jq -e '.suite.complete == true and .suite.excluded_from_all == [] and
    .skipped == []' "$RESULT_DIR/protocol-e2e/summary.json" >/dev/null || {
    echo "CI requires the complete pinned protocol suite with no exclusions or skips" >&2
    exit 1
}
"""


def wave_groups(profile):
    return {**WAVE_GROUPS, **NATIVE_WAVE_GROUPS} if profile == "rollupx" else WAVE_GROUPS


def replace_once(source, old, new):
    if source.count(old) != 1:
        raise ValueError("upstream partition boundary changed: " + old[:100])
    return source.replace(old, new)


def adapt_driver(commands, package, profile, suite):
    if suite not in (*wave_groups(profile), "protocol", "ingress", "faults"):
        raise ValueError("unexpected live partition")
    selected = "verify-cross-chain-waves" if suite in wave_groups(profile) else {
        "ingress": "verify-ingress-admission", "faults": "verify-fault-recovery",
    }.get(suite, "run-protocol-e2e")
    names = ["verify-eezl2-deployment", "verify-cross-chain-waves", "run-protocol-e2e"]
    if profile == "rollup0":
        names += ["verify-ingress-admission", "verify-fault-recovery"]
    observed = re.findall(r'(?m)^bash "\$NETHERMIND_OBSERVE_SCRIPT" ([a-z0-9-]+)$', commands)
    equal(sorted(observed), sorted(names + ["recovery"]), "upstream scenario invocation inventory")
    retained = []
    for name in names:
        pattern = (r'(?m)^(?:(?:L2="\$l2" |timed_phase [a-z-]+ )?bash "\$HERE/scripts/'
                   + re.escape(name) + r'\.sh")\n'
                   + r'bash "\$NETHERMIND_OBSERVE_SCRIPT" ' + re.escape(name) + r'$')
        matches = list(re.finditer(pattern, commands))
        if len(matches) != 1:
            raise ValueError("upstream scenario partition boundary changed: " + name)
        if name not in ("verify-eezl2-deployment", selected):
            commands = commands[:matches[0].start()] + commands[matches[0].end():]
        else:
            retained.append(name)
    if selected == "verify-cross-chain-waves":
        adapt_waves(package / "scripts/verify-cross-chain-waves.sh", wave_groups(profile)[suite])
    if suite == "faults":
        adapt_fault_readiness(package)
    if profile == "rollupx":
        commands = partition_native_protocol_check(commands, suite)
        if suite == "protocol":
            readiness = '# Canonical replay proves readiness; an observer receipt alone does not.\n'
            inbound = ('timed_phase settlement-inbound env EEZ_WAVE_MODE=inbound EEZ_WAVE_COUNT=1 '
                       'EEZ_INCLUDE_REVERTS=1 bash "$HERE/scripts/cross-chain-wave.sh"\n\n')
            commands = replace_once(commands, readiness, inbound + readiness)
        elif suite != "recovery":
            commands = defer_native_settlement(commands, selected)
    if suite != "recovery":
        commands = replace_once(commands, '\nbash "$NETHERMIND_OBSERVE_SCRIPT" recovery\n', "\n")
    teardown = '    bash "$HERE/stop.sh" || true\n'
    if commands.count(teardown) != 1:
        raise ValueError("upstream teardown boundary changed")
    commands = replace_once(commands, teardown + '    exit "$status"\n}',
                            '    exit "$status"\n}')
    summary = '\nif [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then\n'
    if commands.count(summary) != 1:
        raise ValueError("upstream full-suite summary boundary changed")
    commands = commands[:commands.index(summary)] + '\necho "upstream partition $EEZ_SUITE passed"\n'
    return commands, retained


def partition_native_protocol_check(commands, suite):
    if commands.count(NATIVE_PROTOCOL_CHECK) != 1:
        raise ValueError("upstream protocol completeness boundary changed")
    if suite != "protocol":
        commands = replace_once(commands, NATIVE_PROTOCOL_CHECK, "")
        commands = commands.replace('echo "==> running eez-core-protocol network scenario suite"\n', "")
    return commands


def adapt_fault_readiness(package):
    script = package / "scripts/verify-fault-recovery.sh"
    ready = replace_once(script.read_text(), "wait_l2_rpc\nreplayed=",
                         'wait_l2_rpc\nretry timeout 5s cast chain-id --rpc-url "$L1F" >/dev/null\nreplayed=')
    script.write_text(ready)


def defer_native_settlement(commands, selected):
    start = '# Canonical replay proves readiness; an observer receipt alone does not.\n'
    end = '\necho "==> running native cross-chain wave suite"'
    if commands.count(start) != 1 or commands.count(end) != 1:
        raise ValueError("upstream native settlement readiness boundary changed")
    begin, finish = commands.index(start), commands.index(end)
    if finish <= begin:
        raise ValueError("upstream native settlement readiness order changed")
    readiness = commands[begin:finish]
    commands = replace_once(commands, readiness, "")
    invocation = re.compile(r'(?m)^(?:timed_phase [a-z-]+ )?bash "\$HERE/scripts/' + re.escape(selected) + r'\.sh"$')
    matches = list(invocation.finditer(commands))
    if len(matches) != 1:
        raise ValueError("upstream native settlement scenario boundary changed")
    call = matches[0].group(0)
    readiness = ('readiness_started=$SECONDS\n'
                 'deadline=$((SECONDS + ${EEZ_CI_READY_TIMEOUT_SECS:-900}))\n' + readiness)
    return replace_once(commands, call, call + "\n" + readiness)


def adapt_waves(path, selected):
    source = path.read_text()
    start = source.index("for mode in inbound outbound mixed; do\n")
    blocks = source[start:]
    basic, rest = blocks.split('\nrun_check "cross-chain-wave-mixed-pure"', 1)
    pure, state = ('run_check "cross-chain-wave-mixed-pure"' + rest).split('\nrun_check "state-chaining"', 1)
    state = 'run_check "state-chaining"' + state
    if selected not in (*WAVE_GROUPS.values(), *NATIVE_WAVE_GROUPS.values()):
        raise ValueError("unexpected wave partition")
    modes = " ".join(mode for mode in selected if mode in ("inbound", "outbound", "mixed"))
    chosen = basic.replace("for mode in inbound outbound mixed; do", "for mode in " + modes + "; do")
    if "mixed-pure" in selected:
        chosen += "\n" + pure
    if "state-chaining" in selected:
        chosen += "\n" + state
    if blocks.count('bash "$HERE/cross-chain-wave.sh"') != 2 or blocks.count('bash "$HERE/verify-state-chaining.sh"') != 1:
        raise ValueError("upstream wave invocation inventory changed")
    path.write_text(source[:start] + chosen + "\n")
