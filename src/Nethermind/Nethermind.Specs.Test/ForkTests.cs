// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Specs.Test;

public class ForkTests
{
    [Test]
    public void GetLatest_Matches_FoundationJson()
    {
        // Load foundation.json — source of truth for mainnet forks
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, "../../../../", "Chains/foundation.json");
        ChainSpecFileLoader loader = new(new EthereumJsonSerializer(), LimboLogs.Instance);
        ChainSpec chainSpec = loader.LoadEmbeddedOrFromFile(path);

        // Build spec provider — discovers all transitions automatically
        ChainSpecBasedSpecProvider provider = new(chainSpec);

        // Last timestamp transition = latest fork in foundation.json
        ForkActivation latestActivation = provider.TransitionActivations[^1];
        IReleaseSpec chainSpecLatest = provider.GetSpec(latestActivation);
        IReleaseSpec forkLatest = Fork.GetLatest();

        // Compare all properties except Name (ChainSpecBasedSpecProvider doesn't set it)
        using (Assert.EnterMultipleScope())
        {
            foreach (System.Reflection.PropertyInfo property in typeof(IReleaseSpec).GetProperties())
            {
                if (property.Name == nameof(IReleaseSpec.Name))
                {
                    continue;
                }

                Assert.That(property.GetValue(forkLatest), Is.EqualTo(property.GetValue(chainSpecLatest)), property.Name);
            }
        }
    }

    [Test]
    public void Bpo_forks_are_blob_only_and_do_not_inherit_Amsterdam()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(BPO3.Instance.Parent, Is.SameAs(BPO2.Instance));
            Assert.That(BPO4.Instance.Parent, Is.SameAs(BPO3.Instance));
            Assert.That(BPO5.Instance.Parent, Is.SameAs(BPO4.Instance));

            Assert.That(BPO3.Instance.IsEip7928Enabled, Is.False);
            Assert.That(BPO4.Instance.IsEip7928Enabled, Is.False);
            Assert.That(BPO5.Instance.IsEip7928Enabled, Is.False);
            Assert.That(Amsterdam.Instance.IsEip7928Enabled, Is.True);
        }
    }

    [Test]
    public void Eip8141Prototype_enables_only_frame_transactions_on_top_of_Amsterdam()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Eip8141Prototype.Instance.Parent, Is.SameAs(Amsterdam.Instance));
            Assert.That(Eip8141Prototype.Instance.IsEip8141Enabled, Is.True, "prototype fork must enable frame transactions");
            Assert.That(Eip8141Prototype.Instance.IsEip7928Enabled, Is.True, "Amsterdam-era flags must be inherited");
            Assert.That(Eip8141Prototype.Instance.IsEip4758Enabled, Is.False);
            Assert.That(Bogota.Instance.IsEip4758Enabled, Is.False);
            Assert.That(Amsterdam.Instance.IsEip8141Enabled, Is.False, "no production fork may enable frame transactions");
            Assert.That(Fork.GetLatest().IsEip8141Enabled, Is.False, "latest mainnet fork must not enable frame transactions");
        }
    }

    private static IEnumerable<TestCaseData> AmsterdamPrototypes()
    {
        yield return new TestCaseData(Eip4758Prototype.Instance, (Func<IReleaseSpec, bool>)(static spec => spec.IsEip4758Enabled))
        { TestName = "Eip4758Prototype_enables_only_sendall_on_top_of_Amsterdam" };
        yield return new TestCaseData(Eip8483Prototype.Instance, (Func<IReleaseSpec, bool>)(static spec => spec.IsEip8483Enabled))
        { TestName = "Eip8483Prototype_enables_only_pq_registration_requests_on_top_of_Amsterdam" };
    }

    [TestCaseSource(nameof(AmsterdamPrototypes))]
    public void Prototype_enables_only_its_eip_on_top_of_Amsterdam(NamedReleaseSpec prototype, Func<IReleaseSpec, bool> isEipEnabled)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(prototype.Parent, Is.SameAs(Amsterdam.Instance));
            Assert.That(isEipEnabled(prototype), Is.True);
            Assert.That(prototype.IsEip7805Enabled, Is.False);
            Assert.That(SpecNameParser.Parse(prototype.Name), Is.SameAs(prototype));
            Assert.That(isEipEnabled(Amsterdam.Instance), Is.False);
        }
    }

    [Test]
    public void Eip7805Prototype_enables_FOCIL_on_top_of_Amsterdam()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Eip7805Prototype.Instance.Parent, Is.SameAs(Amsterdam.Instance));
            Assert.That(Eip7805Prototype.Instance.IsEip7805Enabled, Is.True);
            Assert.That(Eip7805Prototype.Instance.EngineApiNewPayloadVersion, Is.EqualTo(EngineApiVersions.NewPayload.V6));
            Assert.That(Eip7805Prototype.Instance.EngineApiForkchoiceVersion, Is.EqualTo(EngineApiVersions.Fcu.V5));
            Assert.That(Eip7805Prototype.Instance.EngineApiGetPayloadVersion, Is.EqualTo(EngineApiVersions.GetPayload.V6));
            Assert.That(Bogota.Instance.IsEip7805Enabled, Is.False);
        }
    }

    [Test]
    public void Frame_transaction_extension_prototypes_each_add_one_eip_to_Eip8141Prototype()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Eip8250Prototype.Instance.Parent, Is.SameAs(Eip8141Prototype.Instance));
            Assert.That(Eip8272Prototype.Instance.Parent, Is.SameAs(Eip8141Prototype.Instance));
            Assert.That(Eip7906Prototype.Instance.Parent, Is.SameAs(Eip8141Prototype.Instance));

            Assert.That(Eip8250Prototype.Instance.IsEip8141Enabled, Is.True);
            Assert.That(Eip8250Prototype.Instance.IsEip8250Enabled, Is.True);
            Assert.That(Eip8250Prototype.Instance.IsEip8272Enabled, Is.False);
            Assert.That(Eip8250Prototype.Instance.IsEip7906Enabled, Is.False);

            Assert.That(Eip8272Prototype.Instance.IsEip8141Enabled, Is.True);
            Assert.That(Eip8272Prototype.Instance.IsEip8250Enabled, Is.False);
            Assert.That(Eip8272Prototype.Instance.IsEip8272Enabled, Is.True);
            Assert.That(Eip8272Prototype.Instance.IsEip7906Enabled, Is.False);

            Assert.That(Eip7906Prototype.Instance.IsEip8141Enabled, Is.True);
            Assert.That(Eip7906Prototype.Instance.IsEip8250Enabled, Is.False);
            Assert.That(Eip7906Prototype.Instance.IsEip8272Enabled, Is.False);
            Assert.That(Eip7906Prototype.Instance.IsEip7906Enabled, Is.True);

            Assert.That(Eip8141Prototype.Instance.IsEip8250Enabled, Is.False);
            Assert.That(Eip8141Prototype.Instance.IsEip8272Enabled, Is.False);
            Assert.That(Eip8141Prototype.Instance.IsEip7906Enabled, Is.False);
            Assert.That(Fork.GetLatest().IsEip8250Enabled, Is.False);
            Assert.That(Fork.GetLatest().IsEip8272Enabled, Is.False);
            Assert.That(Fork.GetLatest().IsEip7906Enabled, Is.False);
        }
    }

    [Test]
    public void FramesDevnet1_enables_frame_transactions_with_all_their_extensions()
    {
        IReleaseSpec spec = SpecNameParser.Parse("FramesDevnet1");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(spec, Is.SameAs(FramesDevnet1.Instance));
            Assert.That(FramesDevnet1.Instance.Parent, Is.SameAs(Eip8141Prototype.Instance));
            Assert.That(spec.IsEip8141Enabled, Is.True);
            Assert.That(spec.IsEip8250Enabled, Is.True);
            Assert.That(spec.IsEip8272Enabled, Is.True);
            Assert.That(spec.IsEip7906Enabled, Is.True);
            Assert.That(spec.IsEip4758Enabled, Is.False);
            Assert.That(spec.IsEip7805Enabled, Is.False);
        }
    }

    [Test]
    public void BogotaDevnet2_adds_its_eips_to_frames_devnet_1()
    {
        IReleaseSpec spec = SpecNameParser.Parse("BogotaDevnet2");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(spec, Is.SameAs(BogotaDevnet2.Instance));
            Assert.That(BogotaDevnet2.Instance.Parent, Is.SameAs(FramesDevnet1.Instance));
            Assert.That(spec.IsEip8141Enabled, Is.True);
            Assert.That(spec.IsEip8250Enabled, Is.True);
            Assert.That(spec.IsEip8272Enabled, Is.True);
            Assert.That(spec.IsEip7906Enabled, Is.True);
            Assert.That(spec.IsEip8253Enabled, Is.True);
            Assert.That(spec.IsEip4758Enabled, Is.True);
            Assert.That(spec.IsEip8298Enabled, Is.True);
            Assert.That(spec.IsEip8151Enabled, Is.True);
            Assert.That(spec.IsEip7805Enabled, Is.False);
        }
    }

    [Test]
    public void Heze_enables_only_pq_registration_requests_on_top_of_Amsterdam()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Heze.Instance.Parent, Is.SameAs(Amsterdam.Instance));
            Assert.That(Heze.Instance.IsEip8483Enabled, Is.True);
            Assert.That(Heze.Instance.IsEip7805Enabled, Is.False);
            Assert.That(Heze.Instance.IsEip8141Enabled, Is.False);
            Assert.That(Heze.Instance.IsEip4758Enabled, Is.False);
            Assert.That(Heze.Instance.EngineApiNewPayloadVersion, Is.EqualTo(Amsterdam.Instance.EngineApiNewPayloadVersion));
            Assert.That(Heze.Instance.EngineApiForkchoiceVersion, Is.EqualTo(Amsterdam.Instance.EngineApiForkchoiceVersion));
            Assert.That(Heze.Instance.EngineApiGetPayloadVersion, Is.EqualTo(Amsterdam.Instance.EngineApiGetPayloadVersion));
        }
    }

    [Test]
    public void Bogota_preserves_Amsterdam_without_inclusion_lists()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Bogota.Instance.Parent, Is.SameAs(Heze.Instance));
            Assert.That(Bogota.Instance.IsEip8483Enabled, Is.True);
            Assert.That(Bogota.Instance.IsEip7805Enabled, Is.False);
            Assert.That(Bogota.Instance.EngineApiNewPayloadVersion, Is.EqualTo(Amsterdam.Instance.EngineApiNewPayloadVersion));
            Assert.That(Bogota.Instance.EngineApiForkchoiceVersion, Is.EqualTo(Amsterdam.Instance.EngineApiForkchoiceVersion));
            Assert.That(Bogota.Instance.EngineApiGetPayloadVersion, Is.EqualTo(Amsterdam.Instance.EngineApiGetPayloadVersion));
            Assert.That(Bogota.Instance.IsEip8141Enabled, Is.False);
            Assert.That(Amsterdam.Instance.IsEip7805Enabled, Is.False);
        }
    }
}
