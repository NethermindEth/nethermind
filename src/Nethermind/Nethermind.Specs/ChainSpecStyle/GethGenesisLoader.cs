// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.ExecutionRequest;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Specs.ChainSpecStyle.Json;
using Nethermind.Specs.Forks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace Nethermind.Specs.ChainSpecStyle;

/// <summary>
/// Loader for Geth-style genesis.json files as defined in EIP-7949.
/// Converts Geth-style genesis format to Nethermind's ChainSpec format.
/// </summary>
public class GethGenesisLoader(IJsonSerializer serializer, ILogManager? logManager = null, ulong? hezeTimestampOverride = null) : IChainSpecLoader
{
    private readonly ILogger _logger = (logManager ?? LimboLogs.Instance).GetClassLogger<GethGenesisLoader>();

    public ChainSpec Load(Stream streamData)
    {
        try
        {
            GethGenesisJson? gethGenesis = serializer.Deserialize<GethGenesisJson>(streamData);
            ArgumentNullException.ThrowIfNull(gethGenesis);
            return ConvertToChainSpec(gethGenesis);
        }
        catch (Exception e)
        {
            throw new InvalidDataException($"Error when loading Geth genesis file ({e.Message})", e);
        }
    }

    private ChainSpec ConvertToChainSpec(GethGenesisJson gethGenesisJson)
    {
        ArgumentNullException.ThrowIfNull(gethGenesisJson);
        GethGenesisConfigJson config = gethGenesisJson.Config
            ?? throw new ArgumentNullException(nameof(gethGenesisJson.Config));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(config.MinHistoryRetentionEpochs ?? 0, (ulong)uint.MaxValue, nameof(config.MinHistoryRetentionEpochs));
        config.HezeTime = hezeTimestampOverride ?? config.HezeTime;
        ValidateForkOrder(config);

        ChainSpec chainSpec = new()
        {
            Name = gethGenesisJson.Name,
            Bootnodes = NetworkNode.ParseNodes(gethGenesisJson.Bootnodes, _logger),
            ChainId = config.ChainId,
            NetworkId = config.ChainId,
            UnsetPreMergeForksNeverActivate = true
        };

        LoadParameters(config, chainSpec);
        LoadGenesis(gethGenesisJson, config, chainSpec);
        LoadEngine(config, chainSpec);
        LoadAllocations(gethGenesisJson, chainSpec);
        LoadTransitions(chainSpec);

        return chainSpec;
    }

    /// <summary>
    /// Rejects a fork schedule that geth rejects, so that a genesis skipping a fork fails instead of loading with that fork off.
    /// </summary>
    /// <remarks>
    /// Ports the fork-order checks of <c>CheckConfigForkOrder</c> from geth's <c>params/config.go</c>: every non-optional
    /// fork must be set up to the last set fork, and each set fork must not come before the previous set fork of the same
    /// kind (block or timestamp). Optional forks may be left out without blocking later ones. Geth's <c>blobSchedule</c>
    /// check (every set cancun, prague and bpoN fork needs an entry) is not ported.
    /// Nethermind-only timestamp labels unknown to geth have no defined order, so they only require every
    /// non-optional fork to be set. EIP-8483's need for Shanghai and Cancun is checked on the expanded transitions in
    /// <see cref="LoadParameters"/>, so it holds for every label that schedules it.
    /// </remarks>
    private static void ValidateForkOrder(GethGenesisConfigJson config)
    {
        if (config.Eip7805PrototypeTime is { } eip7805PrototypeTime)
        {
            if (config.AmsterdamTime is not { } amsterdamTime)
            {
                throw new ArgumentException("Unsupported fork ordering: eip7805PrototypeTime enabled, but amsterdamTime is not enabled");
            }

            if (eip7805PrototypeTime < amsterdamTime)
            {
                throw new ArgumentException($"Unsupported fork ordering: eip7805PrototypeTime enabled at timestamp {eip7805PrototypeTime}, but amsterdamTime enabled at timestamp {amsterdamTime}");
            }
        }

        List<(string Name, ulong? Block, ulong? Timestamp, bool Optional)> forks =
        [
            ("homesteadBlock", config.HomesteadBlock, null, false),
            ("daoForkBlock", config.DaoForkBlock, null, true),
            ("eip150Block", config.Eip150Block ?? config.TangerineWhistleBlock, null, false),
            ("eip155Block", config.Eip155Block ?? config.SpuriousDragonBlock, null, false),
            ("eip158Block", config.Eip158Block ?? config.SpuriousDragonBlock, null, false),
            ("byzantiumBlock", config.ByzantiumBlock, null, false),
            ("constantinopleBlock", config.ConstantinopleBlock, null, false),
            ("petersburgBlock", config.PetersburgBlock, null, false),
            ("istanbulBlock", config.IstanbulBlock, null, false),
            ("muirGlacierBlock", config.MuirGlacierBlock, null, true),
            ("berlinBlock", config.BerlinBlock, null, false),
            ("londonBlock", config.LondonBlock, null, false),
            ("arrowGlacierBlock", config.ArrowGlacierBlock, null, true),
            ("grayGlacierBlock", config.GrayGlacierBlock, null, true),
            ("mergeNetsplitBlock", config.MergeNetsplitBlock, null, true),
            ("shanghaiTime", null, config.ShanghaiTime, false),
            ("cancunTime", null, config.CancunTime, true),
            ("pragueTime", null, config.PragueTime, true),
            ("osakaTime", null, config.OsakaTime, true),
            ("bpo1Time", null, config.Bpo1Time, true),
            ("bpo2Time", null, config.Bpo2Time, true),
            ("amsterdamTime", null, config.AmsterdamTime, true),
            ("hezeTime", null, config.HezeTime, true),
            ("bogotaTime", null, config.BogotaTime, true),
            ("bpo3Time", null, config.Bpo3Time, true),
            ("bpo4Time", null, config.Bpo4Time, true),
            ("bpo5Time", null, config.Bpo5Time, true),
        ];

        string? lastUnsetFork = null;
        (string Name, ulong? Block, ulong? Timestamp) lastSetFork = default;
        foreach ((string name, ulong? block, ulong? timestamp, bool optional) in forks)
        {
            if (block is not null || timestamp is not null)
            {
                if (lastUnsetFork is not null)
                {
                    throw new InvalidDataException(block is not null
                        ? $"Unsupported fork ordering: {lastUnsetFork} not enabled, but {name} enabled at block {block}"
                        : $"Unsupported fork ordering: {lastUnsetFork} not enabled, but {name} enabled at timestamp {timestamp}");
                }

                if (block < lastSetFork.Block)
                {
                    throw new InvalidDataException($"Unsupported fork ordering: {lastSetFork.Name} enabled at block {lastSetFork.Block}, but {name} enabled at block {block}");
                }

                if (timestamp < lastSetFork.Timestamp)
                {
                    throw new InvalidDataException($"Unsupported fork ordering: {lastSetFork.Name} enabled at timestamp {lastSetFork.Timestamp}, but {name} enabled at timestamp {timestamp}");
                }

                lastSetFork = (name, block, timestamp);
            }
            else if (!optional)
            {
                lastUnsetFork = name;
            }
        }

        foreach ((string forkName, ulong timestamp) in ((IHasNamedForks)config).NamedForkTimestamps!)
        {
            if (lastUnsetFork is not null)
            {
                throw new InvalidDataException($"Unsupported fork ordering: {lastUnsetFork} not enabled, but {char.ToLowerInvariant(forkName[0])}{forkName[1..]}Time enabled at timestamp {timestamp}");
            }
        }
    }

    private void LoadEngine(GethGenesisConfigJson config, ChainSpec chainSpec)
    {
        chainSpec.EngineChainSpecParametersProvider = new GethGenesisEngineParametersProvider(config);
        chainSpec.SealEngineType = chainSpec.EngineChainSpecParametersProvider.SealEngineType;
    }

    private void LoadParameters(GethGenesisConfigJson config, ChainSpec chainSpec)
    {
        Dictionary<ulong, OrderedBlobScheduleSettings> blobSchedulesByTimestamp = [];
        IReadOnlyDictionary<string, ulong>? timestamps = ((IHasNamedForks)config).NamedForkTimestamps;
        if (config.BlobSchedule is not null && timestamps is not null)
        {
            foreach ((string forkName, GethBlobScheduleEntry blobSettings) in config.BlobSchedule)
            {
                if (!_blobScheduleForks.TryGetValue(forkName, out BlobScheduleFork fork)) continue;
                if (!timestamps.TryGetValue(forkName, out ulong timestamp)) continue;

                BlobScheduleSettings settings = new()
                {
                    Timestamp = timestamp,
                    Target = blobSettings.Target,
                    Max = blobSettings.Max,
                    BaseFeeUpdateFraction = blobSettings.BaseFeeUpdateFraction
                };

                if (!blobSchedulesByTimestamp.TryGetValue(timestamp, out OrderedBlobScheduleSettings existing)
                    || fork.Order > existing.ForkOrder)
                {
                    blobSchedulesByTimestamp[timestamp] = new OrderedBlobScheduleSettings(fork.Order, settings);
                }
            }
        }

        SortedSet<BlobScheduleSettings> blobSchedule = [];
        foreach (KeyValuePair<ulong, OrderedBlobScheduleSettings> schedule in blobSchedulesByTimestamp)
        {
            blobSchedule.Add(schedule.Value.Settings);
        }

        chainSpec.Parameters = new ChainParameters
        {
            GasLimitBoundDivisor = 0x400,
            MaximumExtraDataSize = 32,
            MinGasLimit = 5000,
            MinHistoryRetentionEpochs = config.MinHistoryRetentionEpochs ?? HistoryRetentionConstants.MinEpochsForBlockRequests,
            MinBalRetentionEpochs = HistoryRetentionConstants.HistoryPruneEpochs,

            Eip7Transition = config.HomesteadBlock,

            // MaxCodeSize (EIP-170) is standard on all networks since Spurious Dragon
            MaxCodeSize = 0x6000,
            MaxCodeSizeTransition = config.Eip158Block ?? config.SpuriousDragonBlock,

            Eip150Transition = config.Eip150Block ?? config.TangerineWhistleBlock,

            Eip160Transition = config.Eip158Block ?? config.SpuriousDragonBlock,
            Eip161abcTransition = config.Eip158Block ?? config.SpuriousDragonBlock,
            Eip161dTransition = config.Eip158Block ?? config.SpuriousDragonBlock,
            Eip155Transition = config.Eip155Block ?? config.SpuriousDragonBlock,

            Eip140Transition = config.ByzantiumBlock,
            Eip211Transition = config.ByzantiumBlock,

            Eip214Transition = config.ByzantiumBlock,
            Eip658Transition = config.ByzantiumBlock,

            Eip145Transition = config.ConstantinopleBlock,

            Eip1014Transition = config.ConstantinopleBlock,
            Eip1052Transition = config.ConstantinopleBlock,
            Eip1283Transition = config.ConstantinopleBlock,

            // geth treats Petersburg as active from Constantinople when petersburgBlock is absent (IsPetersburg in params/config.go).
            Eip1283DisableTransition = config.PetersburgBlock ?? config.ConstantinopleBlock,

            Eip152Transition = config.IstanbulBlock,
            Eip1108Transition = config.IstanbulBlock,
            Eip1344Transition = config.IstanbulBlock,
            Eip1884Transition = config.IstanbulBlock,
            Eip2028Transition = config.IstanbulBlock,
            Eip2200Transition = config.IstanbulBlock,

            Eip2565Transition = config.BerlinBlock,
            Eip2929Transition = config.BerlinBlock,
            Eip2930Transition = config.BerlinBlock,

            Eip1559Transition = config.LondonBlock,
            Eip3198Transition = config.LondonBlock,
            Eip3529Transition = config.LondonBlock,
            Eip3541Transition = config.LondonBlock,
            // Geth applies EIP-3607 throughout chain history.
            Eip3607Transition = 0,

            MergeForkIdTransition = config.MergeNetsplitBlock,
            TerminalTotalDifficulty = config.TerminalTotalDifficulty,
            BeaconChainGenesisTimestamp = config.BeaconChainGenesisTimestamp,

            // Post-merge per-EIP timestamp fan-out is driven off `HardforkLabels.All` below; only
            // the side-effects that don't fit the bulk-label pattern stay here as conditional gates.
            Eip4788ContractAddress = config.CancunTime is null ? null : Eip4788Constants.BeaconRootsAddress,
            Eip2935ContractAddress = config.PragueTime is null ? null : Eip2935Constants.BlockHashHistoryAddress,
            DepositContractAddress = config.PragueTime is null ? null : config.DepositContractAddress ?? Address.Zero,
            Eip7002ContractAddress = config.PragueTime is null ? null : Eip7002Constants.WithdrawalRequestPredeployAddress,
            Eip7251ContractAddress = config.PragueTime is null ? null : Eip7251Constants.ConsolidationRequestPredeployAddress,
            Eip7934MaxRlpBlockSize = Eip7934Constants.DefaultMaxRlpBlockSize,
            ZeroNonceStorageAccounts = config.ZeroNonceStorageAccounts,

            BlobSchedule = blobSchedule
        };

        // Fan out Shanghai/Cancun/Prague/Osaka/Amsterdam timestamps via the shared HardforkLabels
        // table — same source of truth as the Parity loader, driven by Forks/*.cs.
        HardforkLabels.ExpandAll(chainSpec.Parameters, config);

        // After the fan-out, so every label that schedules EIP-8483 gets the predeploy addresses and the prerequisite
        // check, not only eip8483PrototypeTime.
        if (chainSpec.Parameters.Eip8483TransitionTimestamp is not null)
        {
            chainSpec.Parameters.Eip8483ValidatorContractAddress = config.Eip8483ValidatorContractAddress ?? Eip8483Constants.PqValidatorRegistrationRequestPredeployAddress;
            chainSpec.Parameters.Eip8483BuilderContractAddress = config.Eip8483BuilderContractAddress ?? Eip8483Constants.PqBuilderRegistrationRequestPredeployAddress;
        }

        ChainSpecLoader.RequireEip8483Prerequisites(chainSpec.Parameters);
    }

    /// <summary>Precedence of <paramref name="forkName"/>'s <c>blobSchedule</c> entry over others at the same timestamp; <c>null</c> when the key is ignored.</summary>
    internal static int? BlobScheduleOrder(string forkName) =>
        _blobScheduleForks.TryGetValue(forkName, out BlobScheduleFork fork) ? fork.Order : null;

    private readonly record struct BlobScheduleFork(int Order);

    private readonly record struct OrderedBlobScheduleSettings(int ForkOrder, BlobScheduleSettings Settings);

    private static readonly Dictionary<string, BlobScheduleFork> _blobScheduleForks =
        new(StringComparer.OrdinalIgnoreCase)
        {
            [nameof(Cancun)] = new(0),
            [nameof(Prague)] = new(1),
            [nameof(Osaka)] = new(2),
            [nameof(BPO1)] = new(3),
            [nameof(BPO2)] = new(4),
            [nameof(Amsterdam)] = new(5),
            [nameof(BPO3)] = new(6),
            [nameof(BPO4)] = new(7),
            [nameof(BPO5)] = new(8),
            [nameof(Heze)] = new(9),
            [nameof(Bogota)] = new(10),
        };

    /// <summary>Geth's <c>params.GenesisGasLimit</c>, which geth uses for a genesis gas limit of zero.</summary>
    private const ulong DefaultGenesisGasLimit = 4_712_388;

    private static void LoadGenesis(GethGenesisJson gethGenesisJson, GethGenesisConfigJson config, ChainSpec chainSpec)
    {
        ulong nonce = gethGenesisJson.Nonce;
        Hash256 mixHash = gethGenesisJson.MixHash ?? Keccak.Zero;
        ulong timestamp = gethGenesisJson.Timestamp ?? 0;
        UInt256 difficulty = gethGenesisJson.Difficulty;
        byte[] extraData = gethGenesisJson.ExtraData ?? [];
        ulong gasLimit = gethGenesisJson.GasLimit is { } limit and not 0 ? limit : DefaultGenesisGasLimit;
        Address beneficiary = gethGenesisJson.Coinbase ?? Address.Zero;
        UInt256 baseFee = config.LondonBlock switch
        {
            null => gethGenesisJson.BaseFeePerGas ?? UInt256.Zero,
            0 => gethGenesisJson.BaseFeePerGas ?? Eip1559Constants.DefaultForkBaseFee,
            _ => UInt256.Zero,
        };

        BlockHeader genesisHeader = new(
            Keccak.Zero,
            Keccak.OfAnEmptySequenceRlp,
            beneficiary,
            difficulty,
            0,
            gasLimit,
            timestamp,
            extraData)
        {
            Author = beneficiary,
            Hash = Keccak.Zero, // need to run the block to know the actual hash
            Bloom = Bloom.Empty,
            MixHash = mixHash,
            Nonce = nonce,
            ReceiptsRoot = Keccak.EmptyTreeHash,
            StateRoot = Keccak.EmptyTreeHash,
            TxRoot = Keccak.EmptyTreeHash,
            BaseFeePerGas = baseFee
        };

        static bool IsForkActive(ulong? forkTime, ulong timestamp) => forkTime <= timestamp;

        bool isShanghaiActive = IsForkActive(config.ShanghaiTime, genesisHeader.Timestamp);
        bool isCancunActive = IsForkActive(config.CancunTime, genesisHeader.Timestamp);
        bool isAmsterdamActive = IsForkActive(config.AmsterdamTime, genesisHeader.Timestamp);

        // Request EIPs can be scheduled without Prague (EIP-8282 with Amsterdam, EIP-8483 on its own), so follow
        // the resolved transitions, as the chainspec loader does.
        ChainParameters parameters = chainSpec.Parameters;
        bool requestsEnabled = IsForkActive(parameters.Eip6110TransitionTimestamp, genesisHeader.Timestamp)
            || IsForkActive(parameters.Eip7002TransitionTimestamp, genesisHeader.Timestamp)
            || IsForkActive(parameters.Eip7251TransitionTimestamp, genesisHeader.Timestamp)
            || IsForkActive(parameters.Eip8282TransitionTimestamp, genesisHeader.Timestamp)
            || IsForkActive(parameters.Eip8483TransitionTimestamp, genesisHeader.Timestamp);

        if (isShanghaiActive)
        {
            genesisHeader.WithdrawalsRoot = Keccak.EmptyTreeHash;
        }

        if (requestsEnabled)
        {
            genesisHeader.RequestsHash = ExecutionRequestExtensions.EmptyRequestsHash;
        }

        if (isCancunActive)
        {
            genesisHeader.BlobGasUsed = gethGenesisJson.BlobGasUsed ?? 0;
            genesisHeader.ExcessBlobGas = gethGenesisJson.ExcessBlobGas ?? 0;
            genesisHeader.ParentBeaconBlockRoot = gethGenesisJson.ParentBeaconBlockRoot ?? Keccak.Zero;
        }

        if (isAmsterdamActive)
        {
            genesisHeader.BlockAccessListHash = Keccak.OfAnEmptySequenceRlp;
            genesisHeader.SlotNumber = gethGenesisJson.SlotNumber ?? 0;
        }

        chainSpec.Genesis = isAmsterdamActive
            ? new Block(genesisHeader, [], [], [], new())
            : isShanghaiActive
                ? new Block(genesisHeader, [], [], [])
                : new Block(genesisHeader);
    }

    private static void LoadAllocations(GethGenesisJson gethGenesis, ChainSpec chainSpec)
    {
        chainSpec.Allocations = [with(gethGenesis.Alloc?.Count ?? 0)];

        if (gethGenesis.Alloc is not null)
        {
            foreach ((AddressAsKey address, GethGenesisAllocJson? account) in gethGenesis.Alloc)
            {
                if (account is null)
                {
                    throw new JsonException($"Genesis allocation for {address} is null.");
                }

                chainSpec.Allocations[address] = new ChainSpecAllocation(account.Balance ?? 0,
                    account.Nonce ?? 0, account.Code, null, account.Storage);
            }
        }
    }

    private static void LoadTransitions(ChainSpec chainSpec)
    {
        chainSpec.HomesteadBlockNumber = chainSpec.Parameters.Eip7Transition;
        chainSpec.TangerineWhistleBlockNumber = chainSpec.Parameters.Eip150Transition;
        chainSpec.SpuriousDragonBlockNumber = chainSpec.Parameters.Eip160Transition;
        chainSpec.ByzantiumBlockNumber = chainSpec.Parameters.Eip140Transition;
        chainSpec.ConstantinopleBlockNumber = chainSpec.Parameters.Eip145Transition;
        chainSpec.ConstantinopleFixBlockNumber = chainSpec.Parameters.Eip1283DisableTransition;
        chainSpec.IstanbulBlockNumber = chainSpec.Parameters.Eip2200Transition;
        chainSpec.BerlinBlockNumber = chainSpec.Parameters.Eip2929Transition;
        chainSpec.LondonBlockNumber = chainSpec.Parameters.Eip1559Transition;
        chainSpec.ShanghaiTimestamp = chainSpec.Parameters.Eip3651TransitionTimestamp;
        chainSpec.CancunTimestamp = chainSpec.Parameters.Eip4844TransitionTimestamp;
        chainSpec.PragueTimestamp = chainSpec.Parameters.Eip7002TransitionTimestamp;
        chainSpec.OsakaTimestamp = chainSpec.Parameters.Eip7594TransitionTimestamp;
        chainSpec.AmsterdamTimestamp = chainSpec.Parameters.Eip7928TransitionTimestamp;
        chainSpec.HezeTimestamp = chainSpec.Parameters.Eip8483TransitionTimestamp;
        chainSpec.BogotaTimestamp = chainSpec.Parameters.BogotaTransitionTimestamp;
        chainSpec.MergeForkIdBlockNumber = chainSpec.Parameters.MergeForkIdTransition;
        chainSpec.TerminalTotalDifficulty = chainSpec.Parameters.TerminalTotalDifficulty;

        if (chainSpec.EngineChainSpecParametersProvider is not null)
        {
            foreach (IChainSpecEngineParameters chainSpecEngineParameters in chainSpec.EngineChainSpecParametersProvider.AllChainSpecParameters)
            {
                chainSpecEngineParameters.ApplyToChainSpec(chainSpec);
            }
        }
    }
}

/// <summary>
/// Ethash engine parameters provider for Geth-style genesis files.
/// </summary>
internal sealed class GethGenesisEngineParametersProvider(GethGenesisConfigJson config) : IChainSpecParametersProvider
{
    private readonly GethEthashChainSpecEngineParameters _engineParameters =
        new(config ?? throw new ArgumentNullException(nameof(config)));

    public string SealEngineType => Core.SealEngineType.Ethash;

    public IEnumerable<IChainSpecEngineParameters> AllChainSpecParameters => [_engineParameters];

    public T GetChainSpecParameters<T>() where T : IChainSpecEngineParameters
    {
        if (_engineParameters is T typedParameters)
        {
            return typedParameters;
        }

        T target = Activator.CreateInstance<T>();

        if (target.EngineName != Core.SealEngineType.Ethash)
        {
            throw new NotSupportedException($"Geth genesis files do not support engine-specific parameters of type {typeof(T).Name}");
        }

        CopyPublicWritableProperties(_engineParameters, target);
        return target;
    }

    private static void CopyPublicWritableProperties(object source, object target)
    {
        foreach (PropertyInfo sourceProperty in source.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (sourceProperty.CanRead)
            {
                PropertyInfo? targetProperty = target.GetType().GetProperty(sourceProperty.Name, BindingFlags.Public | BindingFlags.Instance);
                if (targetProperty is not null && targetProperty.CanWrite)
                {
                    object? value = sourceProperty.GetValue(source);
                    // Copy null into nullable targets too: a null fork transition means the fork never activates,
                    // and keeping the target's default would activate it at genesis instead.
                    bool copy = value is null
                        ? Nullable.GetUnderlyingType(targetProperty.PropertyType) is not null
                        : targetProperty.PropertyType.IsInstanceOfType(value);
                    if (copy)
                    {
                        targetProperty.SetValue(target, value);
                    }
                }
            }
        }
    }

    private sealed class GethEthashChainSpecEngineParameters(GethGenesisConfigJson config) : IChainSpecEngineParameters
    {
        private static readonly UInt256 FiveEth = new(5_000_000_000_000_000_000ul);
        private static readonly UInt256 ThreeEth = new(3_000_000_000_000_000_000ul);
        private static readonly UInt256 TwoEth = new(2_000_000_000_000_000_000ul);

        public string EngineName => Core.SealEngineType.Ethash;
        public string SealEngineType => Core.SealEngineType.Ethash;

        public ulong? HomesteadTransition { get; } = config.HomesteadBlock;
        public ulong? DaoHardforkTransition { get; } = config.DaoForkBlock;
        public Address? DaoHardforkBeneficiary { get; }
        public Address[] DaoHardforkAccounts { get; } = [];
        public ulong? Eip100bTransition { get; } = config.ByzantiumBlock;
        public ulong? FixedDifficulty { get; }
        public ulong DifficultyBoundDivisor => 0x0800;
        public long DurationLimit => 13;
        public UInt256 MinimumDifficulty => UInt256.Zero;
        public SortedDictionary<ulong, UInt256>? BlockReward { get; } = BuildBlockRewardSchedule(config);
        public IDictionary<ulong, ulong>? DifficultyBombDelays { get; } = BuildDifficultyBombDelays(config);

        public void AddTransitions(SortedSet<ulong> blockNumbers, SortedSet<ulong> timestamps)
        {
            if (DifficultyBombDelays is not null)
            {
                foreach ((ulong blockNumber, _) in DifficultyBombDelays)
                {
                    blockNumbers.Add(blockNumber);
                }
            }

            if (BlockReward is not null)
            {
                foreach ((ulong blockNumber, _) in BlockReward)
                {
                    blockNumbers.Add(blockNumber);
                }
            }

            if (HomesteadTransition is not null)
            {
                blockNumbers.Add(HomesteadTransition.Value);
            }

            if (DaoHardforkTransition is not null)
            {
                blockNumbers.Add(DaoHardforkTransition.Value);
            }

            if (Eip100bTransition is not null)
            {
                blockNumbers.Add(Eip100bTransition.Value);
            }
        }

        public void ApplyToReleaseSpec(ReleaseSpec spec, ulong startBlock, ulong? startTimestamp)
        {
            if (BlockReward is not null)
            {
                foreach ((ulong blockNumber, UInt256 blockReward) in BlockReward)
                {
                    if (blockNumber <= startBlock)
                    {
                        spec.BlockReward = blockReward;
                    }
                }
            }

            if (DifficultyBombDelays is not null)
            {
                foreach ((ulong blockNumber, ulong bombDelay) in DifficultyBombDelays)
                {
                    if (blockNumber <= startBlock)
                    {
                        spec.DifficultyBombDelay += bombDelay;
                    }
                }
            }

            spec.IsEip2Enabled = HomesteadTransition <= startBlock;
            spec.IsEip7Enabled = HomesteadTransition <= startBlock;
            spec.IsEip100Enabled = Eip100bTransition <= startBlock;
            spec.DifficultyBoundDivisor = DifficultyBoundDivisor;
            spec.FixedDifficulty = FixedDifficulty;
        }

        public void ApplyToChainSpec(ChainSpec chainSpec)
        {
            chainSpec.HomesteadBlockNumber = HomesteadTransition;
            chainSpec.DaoForkBlockNumber = DaoHardforkTransition;
            chainSpec.MuirGlacierNumber = config.MuirGlacierBlock;
            chainSpec.ArrowGlacierBlockNumber = config.ArrowGlacierBlock;
            chainSpec.GrayGlacierBlockNumber = config.GrayGlacierBlock;
        }

        private static SortedDictionary<ulong, UInt256> BuildBlockRewardSchedule(GethGenesisConfigJson config)
        {
            SortedDictionary<ulong, UInt256> blockReward = [];
            ulong? constantinopleTransition = GetConstantinopleTransition(config);

            blockReward[0] = constantinopleTransition == 0 ? TwoEth
                : config.ByzantiumBlock == 0 ? ThreeEth
                : FiveEth;

            if (config.ByzantiumBlock is > 0)
            {
                blockReward[config.ByzantiumBlock.Value] = ThreeEth;
            }

            if (constantinopleTransition is > 0)
            {
                blockReward[constantinopleTransition.Value] = TwoEth;
            }

            return blockReward;
        }

        private static SortedDictionary<ulong, ulong>? BuildDifficultyBombDelays(GethGenesisConfigJson config)
        {
            if (config.TerminalTotalDifficulty is not null && config.TerminalTotalDifficulty.Value == UInt256.Zero)
            {
                return null;
            }

            SortedDictionary<ulong, ulong> bombDelays = [];
            ulong previousDelay = 0;
            AddBombDelay(bombDelays, config.ByzantiumBlock, 3_000_000, ref previousDelay);
            AddBombDelay(bombDelays, GetConstantinopleTransition(config), 5_000_000, ref previousDelay);
            AddBombDelay(bombDelays, config.MuirGlacierBlock, 9_000_000, ref previousDelay);
            AddBombDelay(bombDelays, config.LondonBlock, 9_700_000, ref previousDelay);
            AddBombDelay(bombDelays, config.ArrowGlacierBlock, 10_700_000, ref previousDelay);
            AddBombDelay(bombDelays, config.GrayGlacierBlock, 11_400_000, ref previousDelay);

            return bombDelays.Count == 0 ? null : bombDelays;
        }

        private static void AddBombDelay(SortedDictionary<ulong, ulong> bombDelays, ulong? transition, ulong cumulativeDelay, ref ulong previousDelay)
        {
            if (transition is not null)
            {
                ulong delay = cumulativeDelay - previousDelay;
                bombDelays[transition.Value] = !bombDelays.TryGetValue(transition.Value, out ulong existingDelay)
                    ? delay
                    : existingDelay + delay;
                previousDelay = cumulativeDelay;
            }
        }

        private static ulong? GetConstantinopleTransition(GethGenesisConfigJson config)
        {
            if (config.ConstantinopleBlock is null) return config.PetersburgBlock;
            if (config.PetersburgBlock is null) return config.ConstantinopleBlock;
            return Math.Min(config.ConstantinopleBlock.Value, config.PetersburgBlock.Value);
        }
    }
}
