// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Eez.Attester;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Prove.V2;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

/// <summary>Drives one upstream native observation capture through the attester session until each finalization.</summary>
internal sealed class NativeObservationSession : IDisposable
{
    private const string Capture = UpstreamVectors.RollupXSigner + "native-history-observations";
    private readonly PrivateKey _key = new("59c6995e998f97a5a0044966f0945389dc9e86dae88c7a8412f4603b6b78690d");
    private readonly JsonDocument _identity;
    private readonly StreamingBlockExecutor _executor;
    private readonly StreamingSessionRegistry _sessions;
    private readonly StreamingConnection _connection;
    private readonly MemoryStream _input;
    private ServerFrame _previous;

    private NativeObservationSession(string filename)
    {
        Genesis = NativeGenesisSnapshot.Load(File.ReadAllBytes(StatelessFixtures.PathOf(Capture, "l2-genesis.json")));
        NativeStreamingProfile profile = new(Genesis, NativeL1Rules.LoadEthereum(File.ReadAllBytes(StatelessFixtures.PathOf(Capture, "l1-genesis.json"))));
        _identity = JsonDocument.Parse(File.ReadAllBytes(StatelessFixtures.PathOf(Capture, "identity.json")));
        JsonElement metadata = _identity.RootElement;
        foreach (JsonElement item in metadata.GetProperty("cases").EnumerateArray())
            if (item.GetProperty("request").GetString() == filename) Selected = item;
        Assert.That(Selected.ValueKind, Is.EqualTo(JsonValueKind.Object));
        byte[] request = File.ReadAllBytes(StatelessFixtures.PathOf(Capture, filename));
        Assert.That(ValueKeccak.Compute(request), Is.EqualTo(new ValueHash256(Selected.GetProperty("request_hash").GetString()!)));
        Context = new(metadata.GetProperty("rollup_id").GetUInt64(), Genesis.Specs.ChainId,
            new Address(metadata.GetProperty("proof_system").GetString()!), new ValueHash256(metadata.GetProperty("vkey").GetString()!),
            Genesis.Rules.Schedule!.BlockIntervalSeconds);
        Attester = new Address(metadata.GetProperty("attester").GetString()!);
        Finalizer = new(profile, Context, new Address(metadata.GetProperty("registry").GetString()!),
            new Address(metadata.GetProperty("manager").GetString()!), new EezAttestationSigner(_key), LimboLogs.Instance);
        _executor = new(profile, LimboLogs.Instance);
        _sessions = new(2, new WindowLimits(64, 8 * 1024 * 1024, 100_000), RollupXProvingProfile.Instance.Protocol, profile);
        _connection = new(_sessions, "composer", Context.RollupId);
        EezTxType.RegisterDecoders(Genesis.Rules, TxDecoder.Instance);
        _input = new(request, writable: false);
        _previous = _connection.Dispatch(ClientFrame.Parser.ParseDelimitedFrom(_input)).Response!;
    }

    public NativeGenesisSnapshot Genesis { get; }
    public JsonElement Selected { get; }
    public EezSettlementContext Context { get; }
    public Address Attester { get; }
    public NativeOfflineFinalizer Finalizer { get; }

    public static async Task<NativeObservationSession> Open(string filename)
    {
        await RollupXProvingProfile.Instance.InitializeAsync();
        return new NativeObservationSession(filename);
    }

    /// <summary>Commits every block frame up to the next finalization and returns its operation, or null at the end of the capture.</summary>
    public SessionOperation? NextFinalize(Action<ClientFrame>? changeFinalize = null)
    {
        while (_input.Position < _input.Length)
        {
            ClientFrame frame = ClientFrame.Parser.ParseDelimitedFrom(_input);
            frame.SessionId = _previous.SessionId;
            frame.Epoch = _previous.Epoch;
            if (frame.Block is null) changeFinalize?.Invoke(frame);
            SessionOperation operation = _connection.Dispatch(frame).Operation!;
            Assert.That(operation, Is.Not.Null);
            if (frame.Block is null)
            {
                Assert.That(frame.Finalize, Is.Not.Null);
                return operation;
            }
            try { _previous = _connection.CommitBlock(operation, _executor.Execute(operation, CancellationToken.None)); }
            finally { _connection.FinishOperation(operation); }
        }
        return null;
    }

    public void CompleteProof(SessionOperation operation, Proof proof) => _previous = _connection.CompleteProof(operation, proof);

    public void Finish(SessionOperation operation) => _connection.FinishOperation(operation);

    public void Dispose()
    {
        _input.Dispose();
        _sessions.Dispose();
        _identity.Dispose();
        _key.Dispose();
        TxDecoder.Instance.RegisterDecoder(new EezNativeSystemTxDecoder(EezConstants.RollupXEezl2Address));
        TxDecoder.Instance.RegisterDecoder(new EezNativeHistoryTxDecoder());
    }
}
