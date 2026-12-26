GENESIS_VALIDATORS = (
    '.data | sort_by(.index | tonumber) | ' +
    'if length > 0 and (map(.index | tonumber) == [range(0; length)]) ' +
    'and all(.[]; .validator.pubkey | test("^0x[0-9a-fA-F]{96}$")) ' +
    'and ((map(.validator.pubkey) | unique | length) == length) ' +
    'then map(.validator.pubkey) | join(",") ' +
    'else error("invalid genesis validator registry") end'
)


def relay_plan(plan):
    def add_service(name, config, **kwargs):
        if name == "mev-relay-api":
            uri = config.cmd[config.cmd.index("--beacon-uris") + 1].split(",")[0]
            if not uri.startswith("http://"):
                fail("unexpected devnet relay beacon URI")
            beacon = uri[len("http://"):].split(":")[0]
            validators = plan.request(
                service_name=beacon,
                recipe=GetHttpRequestRecipe(
                    port_id="http",
                    endpoint="/eth/v1/beacon/states/genesis/validators",
                    extract={"pubkeys": GENESIS_VALIDATORS},
                ),
                acceptable_codes=[200],
                description="load relay validators from the canonical beacon genesis registry",
            )
            config.cmd.extend(["--known-validators", validators["extract.pubkeys"]])
        return plan.add_service(name=name, config=config, **kwargs)

    methods = {name: getattr(plan, name) for name in dir(plan)}
    methods["add_service"] = add_service
    return struct(**methods)


SPLIT_TIMING = [
    '--Eez.L1BlockTimeMs "$EEZ_L1_BLOCK_TIME_MS"',
    '--Eez.ProofTimeMs "$EEZ_PROOF_TIME_MS"',
    '--Eez.SubmissionSlackMs "$EEZ_SUBMISSION_SLACK_MS"',
    '--Eez.ComposeTimeMs "$EEZ_COMPOSE_TIME_MS"',
]


def split_plan(plan, args):
    eez = args.get("eez", {})
    composers = ["eez-composer-{}".format(n) for n in eez.get("nethermind_composers", [])]
    relay = relay_plan(plan)
    sequencer = {}

    def add_service(name, config, **kwargs):
        if name == "eez-sequencer":
            sequencer.update(config.env_vars)
            if eez.get("nethermind_sequencer", False):
                config = split_sequencer(plan, eez, config)
        elif name in composers:
            config = split_composer(eez, name, config, sequencer)
        elif name.endswith("-lighthouse") and name[:-len("-lighthouse")] in composers:
            return None
        return relay.add_service(name=name, config=config, **kwargs)

    methods = {name: getattr(plan, name) for name in dir(plan)}
    methods["add_service"] = add_service
    return struct(**methods)


def split_service(eez, config, environment, files, ports, setup, flags):
    env = dict(config.env_vars)
    env.update(environment)
    ports["l2-rpc"] = PortSpec(number=8545, transport_protocol="TCP", application_protocol="http", wait="5m")
    return ServiceConfig(
        image=eez["nethermind_image"],
        ports=ports,
        files=files,
        env_vars=env,
        entrypoint=["/bin/sh", "-c"],
        cmd=[" ".join(["set -eu; set -a; . /out/deployments.env; set +a;", setup,
                       "exec /bin/sh /nethermind/start-follower.sh"] + flags + SPLIT_TIMING)],
    )


def split_sequencer(plan, eez, config):
    env = config.env_vars
    keys = plan.run_sh(
        description="import the Nethermind sequencer's poster key and resolve its head signer",
        image=eez["proof_signer_image"],
        env_vars={"POSTER_KEY": eez["poster_key"], "SEQUENCER_KEY": eez["sequencer_key"]},
        run="\n".join([
            "set -eu",
            "umask 077",
            "mkdir -p /tmp/keys/keystore /tmp/scratch",
            "printf %s ci-only-public-devnet-key > /tmp/keys/password",
            "address_of() {",
            '  printf %s "$2" | /attester/nethermind-eez-attester keystore-import --keystore-directory "$1" \\',
            "    --password-file /tmp/keys/password | tail -n 1",
            "}",
            'address_of /tmp/keys/keystore "$POSTER_KEY" > /tmp/keys/poster-address',
            # keystore-import prints the address of the key it imports; the head key's copy is dropped.
            'address_of /tmp/scratch "$SEQUENCER_KEY" > /tmp/keys/sequencer-address',
            "grep -qE '^0x[0-9a-fA-F]{40}$' /tmp/keys/poster-address",
            "grep -qE '^0x[0-9a-fA-F]{40}$' /tmp/keys/sequencer-address",
        ]),
        store=[StoreSpec(src="/tmp/keys", name="nethermind-sequencer-keys")],
    )
    files = dict(config.files)
    files["/keys"] = keys.files_artifacts[0]
    return split_service(
        eez,
        config,
        {"NETHERMIND_L1_RPC": env["EEZ_L1_RPC_URL"], "NETHERMIND_L1_CHAIN_ID": env["EEZ_L1_CHAIN_ID"]},
        files,
        {"compose": PortSpec(number=int(env["EEZ_COMPOSE_LISTEN"].split(":")[-1]), transport_protocol="TCP", wait="5m")},
        'mkdir -p /data/keys; cp -R /keys/. /data/keys/; (umask 077; printf %s "$EEZ_SEQUENCER_KEY" > /data/keys/sequencer.key);',
        [
            "--Eez.SequencerEnabled true",
            '--Eez.Provers "[\\"$EEZ_PROVER_URL=$EEZ_ATTESTER_ADDRESS=$EEZ_PROOF_SYSTEM\\"]"',
            "--KeyStore.KeyStoreDirectory /data/keys/keystore",
            '--Eez.PosterAddress "$(cat /data/keys/poster-address)"',
            "--Eez.PosterPasswordFile /data/keys/password",
            '--Eez.L1BuilderRpcUrl "$EEZ_L1_BUILDER_RPC_URL"',
            "--Eez.SequencerHeadKeyFile /data/keys/sequencer.key",
            '--Eez.SequencerAddress "$(cat /data/keys/sequencer-address)"',
            '--Eez.ComposeListen "$EEZ_COMPOSE_LISTEN"',
            '--Eez.ComposeTlsCertFile "$EEZ_COMPOSE_TLS_CERT"',
            '--Eez.ComposeTlsKeyFile "$EEZ_COMPOSE_TLS_KEY"',
            '--Eez.ComposeTlsClientCaFile "$EEZ_COMPOSE_TLS_CLIENT_CA"',
        ],
    )


def split_composer(eez, name, config, sequencer):
    return split_service(
        eez,
        config,
        {
            "NETHERMIND_L1_RPC": sequencer["EEZ_L1_TARGET_RPC_URL"],
            "NETHERMIND_L1_CHAIN_ID": sequencer["EEZ_L1_CHAIN_ID"],
            "EEZ_COMPOSE_TIME_MS": sequencer["EEZ_COMPOSE_TIME_MS"],
        },
        config.files,
        {},
        "",
        [
            "--Eez.ComposerEnabled true",
            '--Eez.ComposeSequencerUrl "$EEZ_SEQUENCER_URL"',
            '--Eez.ComposerName "$EEZ_COMPOSER_NAME"',
            '--Eez.SequencerAddress "$(cat /identity/sequencer-address)"',
            '--Eez.ComposeSequencerTlsCaFile "$EEZ_SEQUENCER_TLS_CA"',
            '--Eez.ComposeClientTlsCertFile "$EEZ_SEQUENCER_TLS_CLIENT_CERT"',
            '--Eez.ComposeClientTlsKeyFile "$EEZ_SEQUENCER_TLS_CLIENT_KEY"',
            # composers.star pays composer n's blocks to 0x000…c00n.
            "--Eez.SequencerFeeRecipient 0x{}c00{}".format("0" * 36, name[len("eez-composer-"):]),
        ],
    )


def add_follower(plan, image, service_name, l1_rpc, l1_chain_id, deployment, l1_beacon=""):
    environment = {"NETHERMIND_L1_RPC": l1_rpc, "NETHERMIND_L1_CHAIN_ID": str(l1_chain_id)}
    if l1_beacon:
        environment["NETHERMIND_L1_BEACON"] = l1_beacon
    plan.add_service(
        name=service_name,
        config=ServiceConfig(
            image=image,
            ports={"rpc": PortSpec(number=8545, transport_protocol="TCP", application_protocol="http", wait="5m")},
            files={"/out": deployment, "/genesis": "el_cl_genesis_data"},
            env_vars=environment,
        ),
    )

def add_initial(plan, args, l1_rpc, l1_chain_id, deployment, l1_beacon=""):
    image = args["nethermind_image"]
    add_follower(plan, image, "nethermind-l2", l1_rpc, l1_chain_id, deployment, l1_beacon)
    plan.run_sh(
        description="record Nethermind canonical L1 connection",
        image="alpine:3.20",
        env_vars={"L1_RPC": l1_rpc, "L1_CHAIN_ID": str(l1_chain_id), "L1_BEACON": l1_beacon},
        run="mkdir -p /out; printf '%s' \"$L1_RPC\" > /out/l1-rpc; printf '%s' \"$L1_CHAIN_ID\" > /out/l1-chain-id; printf '%s' \"$L1_BEACON\" > /out/l1-beacon",
        store=[StoreSpec(src="/out", name="nethermind-connection")],
    )
