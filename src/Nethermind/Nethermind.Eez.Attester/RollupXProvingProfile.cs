// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using Google.Protobuf;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement.RollupX;

namespace Nethermind.Eez.Attester;

internal sealed class RollupXProvingProfile : StreamingProfile
{
    internal static readonly RollupXProvingProfile Instance = new();

    private RollupXProvingProfile() { }

    internal override StreamingSettlementProfile Settlement => StreamingSettlementProfile.RollupXNative;

    internal override int MaxSessions => 8;

    internal override int MaxStreams => 8;

    internal override Binding Bind(in Inputs inputs)
    {
        EezChainRules rules = inputs.Rules;
        AttesterOptions options = inputs.Options;
        if (rules.NativeFormat is not (NativeSystemTxFormat.ContractV4 or NativeSystemTxFormat.ContractV6 or NativeSystemTxFormat.ContractV7) ||
            options.L1ChainConfigPath is not { } l1Path || options.Registry is not { } registry || options.Manager is not { } manager ||
            registry == Address.Zero || manager == Address.Zero)
            throw new FormatException("RollupX attestation requires the native profile, --l1-chain-config, --registry-address and --manager-address");

        NativeGenesisSnapshot genesis = NativeGenesisSnapshot.Load(File.ReadAllBytes(options.ChainConfigPath), rules.NativeFormat);
        if (genesis.Specs.ChainId != inputs.Specs.ChainId) throw new FormatException("L2 chain id differs from the chain config");
        NativeStreamingProfile native = new(genesis, NativeL1Rules.Load(l1Path));
        NativeOfflineFinalizer finalizer = new(native, inputs.Pipeline.Context, registry, manager, inputs.Signer, inputs.Logs);
        NativeOfflineProfile.Inputs network = native.Offline;
        RollupXValidationIdentity.Inputs identity = new(inputs.Pipeline.Context.RollupId, inputs.Specs.ChainId,
            rules.SystemAddress, rules.Eezl2Address, new Hash256(genesis.SourceDigest),
            new Hash256(NativeOfflineProfile.Compute(in network, native.L1.RuleTimes)), registry, manager,
            network.ValidationVersion == 7 ? RollupXValidationIdentity.CurrentRuntimeVersion : network.ValidationVersion);
        ByteString validationIdentity = ByteString.CopyFrom(RollupXValidationIdentity.Compute(in identity).Bytes);
        return new(new StreamingBlockExecutor(native, inputs.Logs), finalizer.Finalize,
            new StreamingCapabilities(validationIdentity, options, rules.NativeFormat == NativeSystemTxFormat.ContractV7), native);
    }
}
