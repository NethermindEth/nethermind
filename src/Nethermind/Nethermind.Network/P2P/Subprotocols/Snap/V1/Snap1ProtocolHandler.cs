// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Logging;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P.EventArg;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.P2P.Subprotocols.Snap.Messages;
using Nethermind.Network.P2P.Subprotocols.Snap.V1.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Snap;
using Nethermind.State.SnapServer;
using Nethermind.Stats;
using Nethermind.Stats.Model;

namespace Nethermind.Network.P2P.Subprotocols.Snap.V1
{
    public class Snap1ProtocolHandler : ZeroProtocolHandlerBase, ISnapSyncPeer, IStaticProtocolInfo
    {
        protected ISnapServer SyncServer { get; }
        private bool CanServe { get; }

        public override string Name => "snap1";
        protected override TimeSpan InitTimeout => Timeouts.Eth;

        public static byte Version => SnapVersions.Snap1;
        public static string Code => Protocol.Snap;
        public override byte ProtocolVersion => Version;
        public override string ProtocolCode => Code;
        public byte SnapProtocolVersion => ProtocolVersion;
        public override int MessageIdSpaceSize => 8;

        private const string DisconnectMessage = "Serving snap data is not implemented in this node.";

        private readonly MessageDictionary<GetAccountRangeMessage, AccountRangeMessage> _getAccountRangeRequests;
        private readonly MessageDictionary<GetStorageRangeMessage, StorageRangeMessage> _getStorageRangeRequests;
        private readonly MessageDictionary<GetByteCodesMessage, ByteCodesMessage> _getByteCodesRequests;
        private readonly MessageDictionary<GetTrieNodesMessage, TrieNodesMessage> _getTrieNodesRequests;
        private static readonly Func<AccountRangeMessage, int, AccountRangeMessage> SelectAccountRange =
            static (message, _) => message;
        private static readonly Func<StorageRangeMessage, int, StorageRangeMessage> SelectStorageRanges =
            static (message, _) => message;
        private static readonly Func<ByteCodesMessage, int, ByteCodesMessage> SelectByteCodes =
            static (message, _) => message;
        private static readonly Func<TrieNodesMessage, int, TrieNodesMessage> SelectTrieNodes =
            static (message, _) => message;
        private static readonly byte[] _emptyBytes = [0];

        /// <summary>Signature kept for handlers built against the earlier contract; uses the system clock.</summary>
        public Snap1ProtocolHandler(ISession session,
            INodeStatsManager nodeStats,
            IMessageSerializationService serializer,
            IBackgroundTaskScheduler backgroundTaskScheduler,
            ILogManager logManager,
            ISyncConfig syncConfig,
            ISnapServer snapServer)
            : this(session, nodeStats, serializer, backgroundTaskScheduler, logManager, syncConfig, snapServer, TimeProvider.System)
        {
        }

        public Snap1ProtocolHandler(ISession session,
            INodeStatsManager nodeStats,
            IMessageSerializationService serializer,
            IBackgroundTaskScheduler backgroundTaskScheduler,
            ILogManager logManager,
            ISyncConfig syncConfig,
            ISnapServer snapServer,
            TimeProvider? timeProvider = null)
            : base(session, nodeStats, serializer, backgroundTaskScheduler, logManager, timeProvider)
        {
            _getAccountRangeRequests = new(this);
            _getStorageRangeRequests = new(this);
            _getByteCodesRequests = new(this);
            _getTrieNodesRequests = new(this);
            SyncServer = snapServer;
            CanServe = snapServer.CanServe;
            SnapMessageLimits.GetTrieNodesPathsPerGroupRlpLimit = RlpLimit.For<PathGroup>(syncConfig.SnapServingMaxPathsPerGroup, nameof(PathGroup.Group));
        }

        public override void Init() => NotifyProtocolInitialized(new ProtocolInitializedEventArgs(this));

        public override void Dispose() { }

        protected override bool HandleMessageCore(ZeroPacket message)
        {
            int size = message.Content.Length;

            switch (message.PacketType)
            {
                case Snap1MessageCode.GetAccountRange:
                    if (ShouldServeSnap())
                        HandleInBackground<GetAccountRangeMessage, AccountRangeMessage>(message, Handle);
                    return true;
                case Snap1MessageCode.AccountRange:
                    HandleCorrelatedResponse(_getAccountRangeRequests, message, size, SelectAccountRange);
                    return true;
                case Snap1MessageCode.GetStorageRanges:
                    if (ShouldServeSnap())
                        HandleInBackground<GetStorageRangeMessage, StorageRangeMessage>(message, Handle);
                    return true;
                case Snap1MessageCode.StorageRanges:
                    HandleCorrelatedResponse(_getStorageRangeRequests, message, size, SelectStorageRanges);
                    return true;
                case Snap1MessageCode.GetByteCodes:
                    if (ShouldServeSnap())
                        HandleInBackground<GetByteCodesMessage, ByteCodesMessage>(message, Handle);
                    return true;
                case Snap1MessageCode.ByteCodes:
                    HandleCorrelatedResponse(_getByteCodesRequests, message, size, SelectByteCodes);
                    return true;
                case Snap1MessageCode.GetTrieNodes:
                    if (ShouldServeSnap())
                        HandleLeasingRequestInBackground<GetTrieNodesMessage, TrieNodesMessage>(message, Handle);
                    return true;
                case Snap1MessageCode.TrieNodes:
                    HandleCorrelatedResponse(_getTrieNodesRequests, message, size, SelectTrieNodes);
                    return true;
                default:
                    return false;
            }
        }

        protected bool ShouldServeSnap()
        {
            if (!CanServe)
            {
                Session.InitiateDisconnect(DisconnectReason.SnapServerNotImplemented, DisconnectMessage);
                if (Logger.IsDebug)
                    Logger.Debug($"Peer disconnected because of requesting Snap data. Peer: {Session.Node.ClientId:hide}");
                return false;
            }

            return true;
        }

        private ValueTask<AccountRangeMessage> Handle(GetAccountRangeMessage getAccountRangeMessage, CancellationToken cancellationToken)
        {
            using GetAccountRangeMessage message = getAccountRangeMessage;
            AccountRangeMessage? response = FulfillAccountRangeMessage(message, cancellationToken);
            response.RequestId = message.RequestId;
            return new ValueTask<AccountRangeMessage>(response);
        }

        private ValueTask<StorageRangeMessage> Handle(GetStorageRangeMessage getStorageRangesMessage, CancellationToken cancellationToken)
        {
            using GetStorageRangeMessage message = getStorageRangesMessage;
            StorageRangeMessage? response = FulfillStorageRangeMessage(message, cancellationToken);
            response.RequestId = message.RequestId;
            return new ValueTask<StorageRangeMessage>(response);
        }

        private ValueTask<ByteCodesMessage> Handle(GetByteCodesMessage getByteCodesMessage, CancellationToken cancellationToken)
        {
            using GetByteCodesMessage message = getByteCodesMessage;
            ByteCodesMessage? response = FulfillByteCodesMessage(message, cancellationToken);
            response.RequestId = message.RequestId;
            return new ValueTask<ByteCodesMessage>(response);
        }

        private ValueTask<TrieNodesMessage> Handle(GetTrieNodesMessage getTrieNodesMessage, CancellationToken cancellationToken)
        {
            using GetTrieNodesMessage message = getTrieNodesMessage;
            TrieNodesMessage? response = FulfillTrieNodesMessage(message, cancellationToken);
            response.RequestId = message.RequestId;
            return new ValueTask<TrieNodesMessage>(response);
        }

        public override void DisconnectProtocol(DisconnectReason disconnectReason, string details) => Dispose();

        private TrieNodesMessage FulfillTrieNodesMessage(GetTrieNodesMessage getTrieNodesMessage, CancellationToken cancellationToken)
        {
            IByteArrayList? trieNodes = SyncServer.GetTrieNodes(getTrieNodesMessage.Paths, getTrieNodesMessage.RootHash, getTrieNodesMessage.Bytes, cancellationToken);
            return new TrieNodesMessage(trieNodes);
        }

        private AccountRangeMessage FulfillAccountRangeMessage(GetAccountRangeMessage getAccountRangeMessage, CancellationToken cancellationToken)
        {
            AccountRange? accountRange = getAccountRangeMessage.AccountRange;
            (IOwnedReadOnlyList<PathWithAccount>? ranges, IByteArrayList? proofs) = SyncServer.GetAccountRanges(accountRange.RootHash, accountRange.StartingHash,
                accountRange.LimitHash, getAccountRangeMessage.ResponseBytes, cancellationToken);
            return new AccountRangeMessage { Proofs = proofs, PathsWithAccounts = ranges };
        }

        private StorageRangeMessage FulfillStorageRangeMessage(GetStorageRangeMessage getStorageRangeMessage, CancellationToken cancellationToken)
        {
            StorageRange? storageRange = getStorageRangeMessage.StorageRange;
            Hash256 rootHash = storageRange.RootHash
                ?? throw new InvalidOperationException("A storage range request requires a root hash.");
            (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>>? ranges, IByteArrayList? proofs) = SyncServer.GetStorageRanges(rootHash, storageRange.Accounts,
                storageRange.StartingHash, storageRange.LimitHash, getStorageRangeMessage.ResponseBytes, cancellationToken);
            return new StorageRangeMessage { Proofs = proofs ?? EmptyByteArrayList.Instance, Slots = ranges ?? IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>>.Empty };
        }

        private ByteCodesMessage FulfillByteCodesMessage(GetByteCodesMessage getByteCodesMessage, CancellationToken cancellationToken)
        {
            IByteArrayList byteCodes = SyncServer.GetByteCodes(getByteCodesMessage.Hashes, getByteCodesMessage.Bytes, cancellationToken);
            return new ByteCodesMessage(byteCodes);
        }

        public async Task<AccountsAndProofs> GetAccountRange(AccountRange range, CancellationToken token)
        {
            AccountRangeMessage response = await _nodeStats.RunLatencyRequestSizer(RequestType.SnapRanges, bytesLimit =>
                SendRequest(new GetAccountRangeMessage()
                {
                    AccountRange = range,
                    ResponseBytes = bytesLimit
                }, _getAccountRangeRequests, token));

            return new AccountsAndProofs { PathAndAccounts = response.PathsWithAccounts, Proofs = response.Proofs };
        }

        public async Task<SlotsAndProofs> GetStorageRange(StorageRange range, CancellationToken token)
        {
            _ = range.RootHash
                ?? throw new ArgumentException("A storage range request requires a root hash.", nameof(range));

            StorageRangeMessage response = await _nodeStats.RunLatencyRequestSizer(RequestType.SnapRanges, bytesLimit =>
                SendRequest(new GetStorageRangeMessage()
                {
                    StorageRange = range.Copy(),
                    ResponseBytes = bytesLimit
                }, _getStorageRangeRequests, token));

            return new SlotsAndProofs { PathsAndSlots = response.Slots, Proofs = response.Proofs };
        }

        public async Task<IByteArrayList> GetByteCodes(IReadOnlyList<ValueHash256> codeHashes, CancellationToken token)
        {
            ByteCodesMessage response = await _nodeStats.RunLatencyRequestSizer(RequestType.SnapRanges, bytesLimit =>
                SendRequest(new GetByteCodesMessage
                {
                    Hashes = codeHashes.ToPooledList(),
                    Bytes = bytesLimit,
                }, _getByteCodesRequests, token));

            return response.Codes;
        }

        public async Task<IByteArrayList> GetTrieNodes(AccountsToRefreshRequest request, CancellationToken token)
        {
            RlpPathGroupList groups = GetPathGroups(request);

            return await GetTrieNodes(request.RootHash, groups, TransferSpeedType.SnapRanges, token);
        }

        /// <remarks>
        /// Records no speed: state sync reports <see cref="TransferSpeedType.NodeData"/> from the bytes it validated, including
        /// zero for a request that timed out, so a peer serving junk or nothing drops in that ranking.
        /// </remarks>
        public async Task<IByteArrayList> GetTrieNodes(GetTrieNodesRequest request, CancellationToken token)
            => await GetTrieNodes(request.RootHash, request.AccountAndStoragePaths, TransferSpeedType.NodeData, token);

        private async Task<IByteArrayList> GetTrieNodes(Hash256 rootHash, IOwnedReadOnlyList<PathGroup> groups, TransferSpeedType speedType, CancellationToken token)
        {
            TrieNodesMessage response = await _nodeStats.RunLatencyRequestSizer(RequestType.SnapRanges, bytesLimit =>
                SendRequest(new GetTrieNodesMessage
                {
                    RootHash = rootHash,
                    Paths = groups,
                    Bytes = bytesLimit
                }, _getTrieNodesRequests, speedType, token));

            return response.Nodes;
        }

        public static RlpPathGroupList GetPathGroups(AccountsToRefreshRequest request)
        {
            using DeferredRlpItemList.Builder builder = new();
            DeferredRlpItemList.Builder.Writer rootWriter = builder.BeginRootContainer();
            ReadOnlySpan<AccountWithStorageStartingHash> paths = request.Paths.AsSpan();
            for (int i = 0; i < paths.Length; i++)
            {
                AccountWithStorageStartingHash path = paths[i];
                PathWithAccount pathAndAccount = path.PathAndAccount
                    ?? throw new ArgumentException("An account refresh request requires an account path.", nameof(request));
                using DeferredRlpItemList.Builder.Writer groupWriter = rootWriter.BeginContainer();
                groupWriter.WriteValue(pathAndAccount.Path.Bytes);
                groupWriter.WriteValue(_emptyBytes);
            }
            rootWriter.Dispose();

            return new RlpPathGroupList(builder.ToRlpItemList());
        }

        protected Task<TOut> SendRequest<TIn, TOut>(TIn msg, MessageDictionary<TIn, TOut> messageDictionary, CancellationToken token)
            where TIn : SnapMessageBase
            where TOut : SnapMessageBase
            => SendRequest(msg, messageDictionary, TransferSpeedType.SnapRanges, token);

        protected async Task<TOut> SendRequest<TIn, TOut>(TIn msg, MessageDictionary<TIn, TOut> messageDictionary, TransferSpeedType speedType, CancellationToken token)
            where TIn : SnapMessageBase
            where TOut : SnapMessageBase
        {
            Request<TIn, TOut> request = new(msg);
            messageDictionary.Send(request);

            return await HandleResponse(request, speedType, static req => req.ToString() ?? typeof(TIn).Name, token,
                recordResponseSpeed: msg is not (GetAccountRangeMessage or GetStorageRangeMessage or GetByteCodesMessage or GetTrieNodesMessage));
        }
    }
}
