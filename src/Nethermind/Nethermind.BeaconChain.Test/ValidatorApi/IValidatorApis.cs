// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.AggregatorDuties;
using Nethermind.BeaconChain.ValidatorApi.AttesterDuties;
using Nethermind.BeaconChain.ValidatorApi.ProposerDuties;
using Nethermind.BeaconChain.ValidatorApi.PtcDuties;
using Nethermind.BeaconChain.ValidatorApi.SyncCommitteeDuties;

namespace Nethermind.BeaconChain.Test.ValidatorApi;

/// <summary>Every validator API as one type, so one substitute can stand in for all of them.</summary>
public interface IValidatorApis : IBeaconNodeValidatorApi, IAttesterApi, IAggregatorApi, IProposerApi, IGloasProposerApi, ISyncCommitteeApi, IPtcApi
{
}
