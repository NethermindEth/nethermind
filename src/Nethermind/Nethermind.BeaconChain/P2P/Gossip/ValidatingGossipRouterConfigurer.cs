// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Sync;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Logging;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Validates every gossip message with <paramref name="validator"/> before the router forwards it, deferring the work off the router's thread.</summary>
/// <param name="inboundPeers">Lazy because the peer manager is built from the host this configures.</param>
public sealed class ValidatingGossipRouterConfigurer(GossipMessageValidator validator, IBeaconChainConfig config, Lazy<IInboundPeerPolicy> inboundPeers,
    ILogManager logManager) : IGossipRouterConfigurer
{
    private readonly ILogger _logger = logManager.GetClassLogger<ValidatingGossipRouterConfigurer>();
    private GossipTopicSubscriptions? _subscriptions;

    /// <summary>Internal so a test can read the validation queue of the configured router.</summary>
    internal DeferredGossipValidation? DeferredValidationForTest { get; private set; }

    public void Configure(PubsubRouter router, PubsubSettings settings, CancellationToken token)
    {
        DeferredGossipValidation deferredValidation = new(router, validator, config.GossipMaxPendingValidations, config.GossipMaxPendingValidationBytes,
            BeaconSyncOrchestrator.VoteQueueCapacity, settings.PendingValidationTimeout, _logger, token)
        {
            ReportRejectedMessage = (source, detail) => inboundPeers.Value.ReportRejectedGossip(source, detail),
        };
        _subscriptions = new GossipTopicSubscriptions(router, deferredValidation.Verify);
        DeferredValidationForTest = deferredValidation;
        router.VerifyMessage = _subscriptions.Verify;
        router.OnDeferredMessage = deferredValidation.ValidateAsync;
    }

    public ITopic GetTopic(PubsubRouter router, string topicId) =>
        (_subscriptions ?? throw new InvalidOperationException($"{nameof(ValidatingGossipRouterConfigurer)} has not configured a router")).GetTopic(topicId);
}
