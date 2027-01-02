// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Logging;
using Nethermind.Trie.NodeBuffer;

namespace Nethermind.Trie
{
    public class TrieStatsCollector : INodeRecordVisitor<TrieStatsCollector.Context>
    {
        private readonly ClockCache<ValueHash256, int> _existingCodeHash = new(1024 * 8);
        private readonly IKeyValueStore _codeKeyValueStore;

        private readonly ILogger _logger;
        private readonly VisitorProgressTracker _progressTracker;
        private readonly CancellationToken _cancellationToken;
        private readonly bool _verifyCodeHashes;

        // Combine both `TreePathContextWithStorage` and `OldStyleTrieVisitContext`
        public struct Context : INodeContext<Context>
        {
            private TreePathContextWithStorage PathContext;
            private OldStyleTrieVisitContext OldStyleTrieVisitContext;

            public readonly ValueHash256? Storage => PathContext.Storage;
            public readonly TreePath Path => PathContext.Path;
            public readonly bool IsStorage => OldStyleTrieVisitContext.IsStorage;
            public readonly int Level => OldStyleTrieVisitContext.Level;

            public readonly Context Add(ReadOnlySpan<byte> nibblePath) => new()
            {
                PathContext = PathContext.Add(nibblePath),
                OldStyleTrieVisitContext = OldStyleTrieVisitContext.Add(nibblePath)
            };

            public readonly Context Add(byte nibble) => new()
            {
                PathContext = PathContext.Add(nibble),
                OldStyleTrieVisitContext = OldStyleTrieVisitContext.Add(nibble)
            };

            public readonly Context AddStorage(in ValueHash256 storage) => new()
            {
                PathContext = PathContext.AddStorage(storage),
                OldStyleTrieVisitContext = OldStyleTrieVisitContext.AddStorage(storage)
            };
        }

        public bool ExpectAccounts { get; }

        public TrieStatsCollector(IKeyValueStore codeKeyValueStore, ILogManager logManager, CancellationToken cancellationToken = default, bool expectAccounts = true)
            : this(codeKeyValueStore, logManager, "Trie Verification", cancellationToken, expectAccounts, verifyCodeHashes: false)
        {
        }

        /// <summary>Creates a collector with optional validation that code content matches each account's code hash.</summary>
        /// <param name="codeKeyValueStore">The store containing contract bytecode keyed by code hash.</param>
        /// <param name="logManager">The log manager used for progress and validation diagnostics.</param>
        /// <param name="cancellationToken">The token used to cancel trie visitation.</param>
        /// <param name="expectAccounts">Whether state-trie leaves are expected to contain accounts.</param>
        /// <param name="verifyCodeHashes">Whether loaded code must hash to the code hash declared by its account.</param>
        public TrieStatsCollector(
            IKeyValueStore codeKeyValueStore,
            ILogManager logManager,
            CancellationToken cancellationToken,
            bool expectAccounts,
            bool verifyCodeHashes)
            : this(codeKeyValueStore, logManager, "Trie Verification", cancellationToken, expectAccounts, verifyCodeHashes)
        {
        }

        protected TrieStatsCollector(IKeyValueStore codeKeyValueStore, ILogManager logManager, string progressTrackerName, CancellationToken cancellationToken, bool expectAccounts)
            : this(codeKeyValueStore, logManager, progressTrackerName, cancellationToken, expectAccounts, verifyCodeHashes: false)
        {
        }

        private TrieStatsCollector(
            IKeyValueStore codeKeyValueStore,
            ILogManager logManager,
            string progressTrackerName,
            CancellationToken cancellationToken,
            bool expectAccounts,
            bool verifyCodeHashes)
        {
            _codeKeyValueStore = codeKeyValueStore ?? throw new ArgumentNullException(nameof(codeKeyValueStore));
            _logger = logManager.GetClassLogger<TrieStatsCollector>();
            ExpectAccounts = expectAccounts;
            _cancellationToken = cancellationToken;
            _verifyCodeHashes = verifyCodeHashes;
            _progressTracker = new VisitorProgressTracker(progressTrackerName, logManager);
        }

        public TrieStats Stats { get; } = new();

        public bool IsFullDbScan => true;
        public bool IsRangeScan => true;
        public void VisitTree(in Context nodeContext, in ValueHash256 rootHash)
        {
        }

        public bool ShouldVisit(in Context nodeContext, in ValueHash256 nextNode) => true;

        public void VisitMissingNode(in Context nodeContext, in ValueHash256 nodeHash)
        {
            if (nodeContext.IsStorage)
            {
                if (_logger.IsWarn) _logger.Warn($"Missing node. Storage: {nodeContext.Storage} Path: {nodeContext.Path} Hash: {nodeHash}");
                Interlocked.Increment(ref Stats._missingStorage);
            }
            else
            {
                if (_logger.IsWarn) _logger.Warn($"Missing node. Path: {nodeContext.Path} Hash: {nodeHash}");
                Interlocked.Increment(ref Stats._missingState);
            }

            IncrementLevel(nodeContext, isLeaf: false);
        }

        /// <inheritdoc/>
        public void VisitBranch(in Context nodeContext, NodeRecordRef node)
        {
            _cancellationToken.ThrowIfCancellationRequested();

            if (nodeContext.IsStorage)
            {
                Interlocked.Add(ref Stats._storageSize, node.Rlp.Length);
                Interlocked.Increment(ref Stats._storageBranchCount);
            }
            else
            {
                Interlocked.Add(ref Stats._stateSize, node.Rlp.Length);
                Interlocked.Increment(ref Stats._stateBranchCount);
            }

            IncrementLevel(nodeContext, isLeaf: false);
        }

        /// <inheritdoc/>
        public void VisitExtension(in Context nodeContext, NodeRecordRef node)
        {
            if (nodeContext.IsStorage)
            {
                Interlocked.Add(ref Stats._storageSize, node.Rlp.Length);
                Interlocked.Increment(ref Stats._storageExtensionCount);
            }
            else
            {
                Interlocked.Add(ref Stats._stateSize, node.Rlp.Length);
                Interlocked.Increment(ref Stats._stateExtensionCount);
            }

            IncrementLevel(nodeContext, isLeaf: false);
        }

        /// <inheritdoc/>
        public virtual void VisitLeaf(in Context nodeContext, NodeRecordRef node)
        {
            if (nodeContext.IsStorage)
            {
                Interlocked.Add(ref Stats._storageSize, node.Rlp.Length);
                Interlocked.Increment(ref Stats._storageLeafCount);
            }
            else
            {
                Interlocked.Add(ref Stats._stateSize, node.Rlp.Length);
                Interlocked.Increment(ref Stats._accountCount);
            }

            IncrementLevel(nodeContext, isLeaf: true);
        }

        /// <inheritdoc/>
        public void VisitAccount(in Context nodeContext, NodeRecordRef node, in AccountStruct account)
        {
            if (!account.HasCode) return;
            ValueHash256 key = account.CodeHash;
            bool codeExist = _existingCodeHash.TryGet(key, out int codeLength);
            bool codeHashMismatch = false;
            if (!codeExist)
            {
                byte[]? code = _codeKeyValueStore[key.Bytes];
                if (code is not null)
                {
                    if (_verifyCodeHashes)
                    {
                        ValueHash256 actualCodeHash = ValueKeccak.Compute(code);
                        codeHashMismatch = actualCodeHash != key;
                        if (codeHashMismatch && _logger.IsWarn) _logger.Warn($"Code hash mismatch. Expected: {key} Actual: {actualCodeHash}");
                    }

                    if (!codeHashMismatch)
                    {
                        codeExist = true;
                        codeLength = code.Length;
                        _existingCodeHash.Set(key, codeLength);
                    }
                }
            }

            if (codeExist)
            {
                Interlocked.Add(ref Stats._codeSize, codeLength);
                Interlocked.Increment(ref Stats._codeCount);
            }
            else
            {
                if (!codeHashMismatch && _logger.IsWarn) _logger.Warn($"Missing code. Hash: {account.CodeHash}");
                Interlocked.Increment(ref Stats._missingCode);
            }

            IncrementLevel(nodeContext, Stats._codeLevels);
        }

        private void IncrementLevel(Context context, bool isLeaf)
        {
            long[] levels = context.IsStorage ? Stats._storageLevels : Stats._stateLevels;
            IncrementLevel(context, levels);

            // Track all nodes for display; only state nodes used for progress calculation
            _progressTracker.OnNodeVisited(context.Path, context.IsStorage, isLeaf);
        }

        private static void IncrementLevel(Context context, long[] levels) => Interlocked.Increment(ref levels[context.Level]);

        public void Finish() => _progressTracker.Finish();
    }
}
