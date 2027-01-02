// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Precompiles;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.State;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;
using NUnit.Framework;

namespace Nethermind.TxPool.Test;

/// <summary>
/// A pending frame transaction is simulated again when the rules or the code it relies on change,
/// not when a head merely touches the account holding that code.
/// </summary>
[Parallelizable(ParallelScope.All)]
public class FrameTxCodeDependencyRevalidationTests
{
    private const FrameFlags SelfPay = FrameFlags.ApproveExecutionAndPayment;
    private const int Senders = 100;
    private const ulong ForkTimestamp = 1_000_100;

    private static readonly Address Delegate = TestItem.AddressD;
    private static readonly Address OtherDelegate = TestItem.AddressE;
    private static readonly Address Paymaster = TestItem.AddressF;
    private static readonly Address UnindexedHelper = TestItem.PrivateKeys[51].Address;
    private static readonly Address HelperPaymaster = TestItem.PrivateKeys[52].Address;
    private static readonly PrivateKey Sponsor = TestItem.PrivateKeys[40];
    private static readonly byte[] Invalid = [(byte)Instruction.INVALID];
    private static readonly byte[] EcRecoverAndApprove =
        [.. Prepare.EvmCode.StaticCall(PrecompiledAddresses.ECRecover, 5_000).Op(Instruction.POP).Done, .. Approve(SelfPay)];

    public enum Touch
    {
        Read,
        Storage,
        Balance,
        Nonce,
    }

    [Test]
    public async Task Touching_a_shared_delegate_without_changing_its_code_simulates_nothing([Values] Touch touch)
    {
        using FrameTxRevalidationChain chain = CreateChain(state => InstallDelegatedSenders(state, Senders, Delegate));
        await using FrameTxRevalidationNode node = await CreateNode(chain, SelfPayingTxs(Senders));

        int simulations = await node.Next(state => Apply(touch, state, Delegate));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Head.AccountChanges, Is.Null, "the pool must have consumed the change list");
            Assert.That(node.Pending, Has.Length.EqualTo(Senders));
            Assert.That(simulations, Is.Zero);
        }
    }

    [Test]
    public async Task Changing_the_code_of_a_shared_delegate_simulates_every_dependent_and_evicts_the_invalid([Values] bool stillValid)
    {
        using FrameTxRevalidationChain chain = CreateChain(state => InstallDelegatedSenders(state, Senders, Delegate));
        await using FrameTxRevalidationNode node = await CreateNode(chain, SelfPayingTxs(Senders));

        int changed = await node.Next(state => SetCode(state, Delegate, stillValid ? [.. Approve(SelfPay), .. Invalid] : Invalid));
        int touched = await node.Next(static state => Apply(Touch.Storage, state, Delegate));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changed, Is.EqualTo(Senders));
            Assert.That(node.Pending, Has.Length.EqualTo(stillValid ? Senders : 0));
            Assert.That(touched, Is.Zero, "the new code is the judged one");
        }
    }

    [Test]
    public async Task Head_that_changes_the_rules_simulates_every_pending_transaction([Values] bool delegateTouched)
    {
        using FrameTxRevalidationChain chain = CreateChain(static state => InstallDelegatedSenders(state, 3, Delegate, EcRecoverAndApprove), ForkSpec());
        await using FrameTxRevalidationNode node = await CreateNode(chain, SelfPayingTxs(3));

        int simulations = await node.Next(state => Apply(Touch.Balance, state, delegateTouched ? Delegate : TestItem.AddressA), timestamp: ForkTimestamp);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(simulations, Is.EqualTo(3));
            Assert.That(node.Pending, Is.Empty);
        }
    }

    [Test]
    public async Task Rule_change_whose_simulation_reached_no_verdict_stays_unjudged([Values] bool carried)
    {
        using FrameTxRevalidationChain chain = CreateChain(static state => InstallDelegatedSenders(state, 1, Delegate, EcRecoverAndApprove), ForkSpec());
        await using FrameTxRevalidationNode node = await CreateNode(chain, new TxPoolConfig { FrameTxRevalidationDeferralBudget = carried ? 1 : 0 }, null,
            FrameTx(Sender(0)));

        node.Verdict = FrameTxSimulationResult.RejectIndeterminate("budget exhausted");
        int deferred = await node.Next(static state => Apply(Touch.Balance, state, TestItem.AddressA), timestamp: ForkTimestamp);
        Assert.That(node.Pending, Has.Length.EqualTo(1));
        node.Verdict = null;
        int retried = await node.Next(state => Apply(Touch.Balance, state, carried ? TestItem.AddressA : Delegate));

        using (Assert.EnterMultipleScope())
        {
            Assert.That((deferred, retried), Is.EqualTo((1, 1)));
            Assert.That(node.Pending, Is.Empty);
        }
    }

    [Test]
    public async Task Reorganisation_back_across_the_fork_requires_another_recheck_when_the_rules_change_again()
    {
        using FrameTxRevalidationChain chain = CreateChain(static state => InstallDelegatedSenders(state, 1, Delegate), ForkSpec());
        await using FrameTxRevalidationNode node = await CreateNode(chain, FrameTx(Sender(0)));
        Block parent = node.Head;
        Block fork = chain.Extend(parent, static state => Apply(Touch.Balance, state, TestItem.AddressA), timestamp: ForkTimestamp);
        Block sibling = chain.Extend(parent, static state => SetCode(state, Delegate, EcRecoverAndApprove), timestamp: ForkTimestamp - 1);

        await node.Process(fork);
        int restored = await node.Process(sibling, previous: fork);
        Assert.That(node.Pending, Has.Length.EqualTo(1));
        int crossedAgain = await node.Next(static state => Apply(Touch.Balance, state, TestItem.AddressA), timestamp: ForkTimestamp);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((restored, crossedAgain), Is.EqualTo((1, 1)));
            Assert.That(node.Pending, Is.Empty);
        }
    }

    [Test]
    public async Task Delegate_storage_touch_after_the_fork_simulates_nothing()
    {
        using FrameTxRevalidationChain chain = CreateChain(static state => InstallDelegatedSenders(state, 1, Delegate), ForkSpec());
        await using FrameTxRevalidationNode node = await CreateNode(chain, FrameTx(Sender(0)));

        int crossed = await node.Next(static state => Apply(Touch.Balance, state, TestItem.AddressA), timestamp: ForkTimestamp);
        int touched = await node.Next(static state => Apply(Touch.Storage, state, Delegate));

        using (Assert.EnterMultipleScope())
        {
            Assert.That((crossed, touched), Is.EqualTo((1, 0)));
            Assert.That(node.Pending, Has.Length.EqualTo(1));
        }
    }

    [Test]
    public async Task Delegate_that_delegates_or_loses_its_code_invalidates_its_senders([Values] bool delegates)
    {
        using FrameTxRevalidationChain chain = CreateChain(static state =>
        {
            InstallDelegatedSenders(state, 2, Delegate);
            SetCode(state, OtherDelegate, Approve(SelfPay));
        });
        await using FrameTxRevalidationNode node = await CreateNode(chain, SelfPayingTxs(2));

        int simulations = await node.Next(state => SetCode(state, Delegate, delegates ? DelegationTo(OtherDelegate) : []));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(simulations, Is.EqualTo(2));
            Assert.That(node.Pending, Is.Empty);
        }
    }

    [Test]
    public async Task Touching_a_delegate_still_evicts_a_transaction_beyond_its_paymasters_width()
    {
        using FrameTxRevalidationChain chain = CreateChain(static state =>
        {
            InstallDelegatedSenders(state, 2, Delegate, Approve(FrameFlags.ApproveExecution));
            SetCode(state, Paymaster, Approve(FrameFlags.ApprovePayment));
        });
        await using FrameTxRevalidationNode node = await CreateNode(chain, new TxPoolConfig { FrameTxWidthEnabled = true }, null);
        Transaction baseline = FrameTx(Sender(0), Paymaster);
        Transaction additional = FrameTx(Sender(1), Paymaster);
        node.WidthLedger.EarnWidthOnFinalization(Build.A.Block.WithTransactions(baseline).TestObject,
            [new TxReceipt { Payer = Paymaster, GasUsed = FrameTxValidation.AdmissionGas(additional, chain.Spec) }]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Pool.SubmitTx(baseline, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(node.Pool.SubmitTx(additional, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
        }

        await node.Next(static state => Apply(Touch.Balance, state, Delegate));

        Assert.That(node.Pending, Is.EqualTo(new[] { baseline.Hash }));
    }

    [Test]
    public async Task Delegate_touch_rechecks_a_prefix_that_observes_a_precompile_becoming_live()
    {
        byte[] code = Prepare.EvmCode.PushData(PrecompiledAddresses.Identity).Op(Instruction.EXTCODEHASH).Op(Instruction.ISZERO)
            .PushData((byte)FrameFlags.ApprovePayment).Op(Instruction.MUL).PushData(0).PushData(0).Op(Instruction.APPROVE).Done;
        using FrameTxRevalidationChain chain = CreateChain(state =>
        {
            InstallDelegatedSenders(state, 1, Delegate, Approve(FrameFlags.ApproveExecution));
            SetCode(state, Paymaster, code);
        });
        await using FrameTxRevalidationNode node = await CreateNode(chain, FrameTx(Sender(0), Paymaster));

        int simulations = await node.Next(static state =>
        {
            Apply(Touch.Balance, state, Delegate);
            Apply(Touch.Balance, state, PrecompiledAddresses.Identity);
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(simulations, Is.EqualTo(1));
            Assert.That(node.Pending, Is.Empty);
        }
    }

    [Test]
    public async Task Delegate_that_also_pays_is_a_dependency_beyond_its_code_only_for_the_transaction_it_pays()
    {
        byte[] code = Prepare.EvmCode.Op(Instruction.ADDRESS).PushData(Delegate).Op(Instruction.EQ).Op(Instruction.ISZERO)
            .PushData((byte)FrameFlags.ApprovePayment).Op(Instruction.ADD).PushData(0).PushData(0).Op(Instruction.APPROVE).Done;
        using FrameTxRevalidationChain chain = CreateChain(state =>
        {
            InstallDelegatedSenders(state, 2, Delegate);
            SetCode(state, Delegate, code);
            SetCode(state, Paymaster, Approve(FrameFlags.ApprovePayment));
        });
        Transaction paidByDelegate = FrameTx(Sender(0), Delegate);
        Transaction paidByOther = FrameTx(Sender(1), Paymaster);
        await using FrameTxRevalidationNode node = await CreateNode(chain, paidByDelegate, paidByOther);

        int simulations = await node.Next(static state => state.SubtractFromBalance(Delegate, state.GetBalance(Delegate), Eip8141Prototype.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(simulations, Is.EqualTo(1));
            Assert.That(node.Pending, Is.EqualTo(new[] { paidByOther.Hash }), "the drained payer must be noticed");
        }
    }

    [Test]
    public async Task Delegate_that_also_sends_is_a_dependency_beyond_its_code_only_for_the_transaction_it_sends()
    {
        using FrameTxRevalidationChain chain = CreateChain(static state => InstallDelegatedSenders(state, 1, Delegate, ApproveUnlessLocked));
        Transaction sentByDelegate = FrameTx(Delegate);
        Transaction sentThroughDelegate = FrameTx(Sender(0));
        await using FrameTxRevalidationNode node = await CreateNode(chain, sentByDelegate, sentThroughDelegate);

        int simulations = await node.Next(static state => state.Set(new StorageCell(Delegate, UInt256.Zero), UInt256.One));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(simulations, Is.EqualTo(1));
            Assert.That(node.Pending, Is.EqualTo(new[] { sentThroughDelegate.Hash }));
        }
    }

    [Test]
    public async Task Sender_that_delegates_elsewhere_follows_the_code_of_its_new_delegate_only()
    {
        using FrameTxRevalidationChain chain = CreateChain(static state =>
        {
            InstallDelegatedSenders(state, 1, Delegate);
            SetCode(state, OtherDelegate, Approve(SelfPay));
        });
        await using FrameTxRevalidationNode node = await CreateNode(chain, FrameTx(Sender(0)));

        int redelegated = await node.Next(static state => SetCode(state, Sender(0), DelegationTo(OtherDelegate)));
        int oldChanged = await node.Next(static state => SetCode(state, Delegate, Invalid));
        int newTouched = await node.Next(static state => Apply(Touch.Storage, state, OtherDelegate));
        int newChanged = await node.Next(static state => SetCode(state, OtherDelegate, Invalid));

        using (Assert.EnterMultipleScope())
        {
            Assert.That((redelegated, oldChanged, newTouched, newChanged), Is.EqualTo((1, 0, 0, 1)));
            Assert.That(node.Pending, Is.Empty);
        }
    }

    [Test]
    public async Task Delegate_code_restored_by_a_reorganisation_is_judged_again()
    {
        using FrameTxRevalidationChain chain = CreateChain(static state => InstallDelegatedSenders(state, 1, Delegate));
        await using FrameTxRevalidationNode node = await CreateNode(chain, FrameTx(Sender(0)));
        Block parent = node.Head;
        Block changing = chain.Extend(parent, static state => SetCode(state, Delegate, [.. Approve(SelfPay), .. Invalid]));
        Block sibling = chain.Extend(parent, static state => Apply(Touch.Storage, state, Delegate));

        int changed = await node.Process(changing);
        int restored = await node.Process(sibling, previous: changing);
        int touched = await node.Next(static state => Apply(Touch.Storage, state, Delegate));
        int changedAgain = await node.Next(static state => SetCode(state, Delegate, Invalid));

        using (Assert.EnterMultipleScope())
        {
            Assert.That((changed, restored, touched, changedAgain), Is.EqualTo((1, 1, 0, 1)));
            Assert.That(node.Pending, Is.Empty);
        }
    }

    [Test]
    public async Task Code_changed_between_the_simulation_and_the_indexing_is_not_taken_as_judged([Values] bool atAdmission)
    {
        using FrameTxRevalidationChain chain = CreateChain(static state => InstallDelegatedSenders(state, 1, Delegate));
        await using FrameTxRevalidationNode node = await CreateNode(chain, atAdmission ? [] : [FrameTx(Sender(0))]);
        Block judged = atAdmission ? node.Head : chain.Extend(node.Head, static state => SetCode(state, Delegate, [.. Approve(SelfPay), .. Invalid]));
        Block changing = chain.Extend(judged, static state => SetCode(state, Delegate, Invalid));
        node.AfterNextSimulation = () => node.SetHead(changing);

        if (atAdmission) Assert.That(node.Pool.SubmitTx(FrameTx(Sender(0)), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
        else Assert.That(await node.Process(judged), Is.EqualTo(1));
        int simulations = await node.Process(changing);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(simulations, Is.EqualTo(1));
            Assert.That(node.Pending, Is.Empty);
        }
    }

    [Test]
    public async Task Code_change_whose_simulation_reached_no_verdict_stays_unjudged([Values] bool codeDependency, [Values] bool carried)
    {
        using FrameTxRevalidationChain chain = CreateChain(state =>
        {
            InstallDelegatedSenders(state, 1, Delegate);
            SetCode(state, OtherDelegate, Approve(FrameFlags.ApprovePayment));
            SetCode(state, Paymaster, DelegationTo(OtherDelegate));
            if (codeDependency) SetCode(state, Sender(0), Approve(FrameFlags.ApproveExecution));
        });
        Address changing = codeDependency ? OtherDelegate : Delegate;
        await using FrameTxRevalidationNode node = await CreateNode(chain, new TxPoolConfig { FrameTxRevalidationDeferralBudget = carried ? 1 : 0 }, null,
            FrameTx(Sender(0), codeDependency ? Paymaster : null));

        node.Verdict = FrameTxSimulationResult.RejectIndeterminate("budget exhausted");
        int deferred = await node.Next(state => SetCode(state, changing, Invalid));
        node.Verdict = null;
        int retried = await node.Next(state => Apply(Touch.Balance, state, carried ? TestItem.AddressA : changing));

        using (Assert.EnterMultipleScope())
        {
            Assert.That((deferred, retried), Is.EqualTo((1, 1)));
            Assert.That(node.Pending, Is.Empty);
        }
    }

    [Test]
    public async Task Unjudged_transaction_is_simulated_when_its_delegate_is_touched_and_not_again_once_judged()
    {
        using FrameTxRevalidationChain chain = CreateChain(static state => InstallDelegatedSenders(state, 1, Delegate));
        await using FrameTxRevalidationNode node = await CreateNode(chain);
        node.Verdict = FrameTxSimulationResult.Undecided("simulator unavailable");
        Assert.That(node.Pool.SubmitTx(FrameTx(Sender(0)), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
        node.Verdict = null;

        int first = await node.Next(static state => Apply(Touch.Balance, state, Delegate));
        int second = await node.Next(static state => Apply(Touch.Balance, state, Delegate));

        Assert.That((first, second), Is.EqualTo((1, 0)));
    }

    [Test]
    public async Task Touching_a_shared_delegate_that_is_the_beneficiary_simulates_nothing()
    {
        using FrameTxRevalidationChain chain = CreateChain(static state => InstallDelegatedSenders(state, Senders, Delegate));
        await using FrameTxRevalidationNode node = await CreateNode(chain, SelfPayingTxs(Senders));

        int simulations = await node.Next(static state => Apply(Touch.Balance, state, Delegate), beneficiary: Delegate);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(simulations, Is.Zero);
            Assert.That(node.Pending, Has.Length.EqualTo(Senders));
        }
    }

    [Test]
    public async Task Paymaster_cannot_rely_on_warm_access_to_a_helper_that_is_the_beneficiary()
    {
        using FrameTxRevalidationChain chain = CreateChain(static state =>
        {
            SetCode(state, Sender(0), Approve(FrameFlags.ApproveExecution));
            InstallHelperPaymaster(state);
        });
        await using FrameTxRevalidationNode node = await CreateNode(chain);
        await node.Next(static state => Apply(Touch.Balance, state, UnindexedHelper), beneficiary: UnindexedHelper);

        AcceptTxResult result = node.Pool.SubmitTx(FrameTx(Sender(0), HelperPaymaster, paymentGasLimit: 4_000), TxHandlingOptions.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(AcceptTxResult.FrameSimulationFailed));
            Assert.That(node.Head.Header.GasBeneficiary, Is.EqualTo(UnindexedHelper));
            Assert.That(node.Pool.SubmitTx(FrameTx(Sender(0), HelperPaymaster), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(await node.Next(static state => Apply(Touch.Balance, state, UnindexedHelper)), Is.Zero);
        }
    }

    [Test]
    public async Task Touching_a_shared_codeless_sponsor_that_stays_solvent_simulates_nothing([Values] Touch touch)
    {
        using FrameTxRevalidationChain chain = CreateSponsoredChain(Senders);
        await using FrameTxRevalidationNode node = await CreateNode(chain, SponsoredTxs(Senders));

        int simulations = await node.Next(state => Apply(touch, state, Sponsor.Address));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Pending, Has.Length.EqualTo(Senders));
            Assert.That(simulations, Is.Zero);
        }
    }

    [Test]
    public async Task Codeless_sponsor_cannot_pay_with_only_warm_access_gas([Values] bool beneficiary)
    {
        using FrameTxRevalidationChain chain = CreateSponsoredChain(1);
        await using FrameTxRevalidationNode node = await CreateNode(chain);
        await node.Next(static state => Apply(Touch.Balance, state, Sponsor.Address), beneficiary: beneficiary ? Sponsor.Address : null);
        Transaction tx = SponsoredTx(Sender(0), paymentGasLimit: 1_000);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Pool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.FrameSimulationFailed));
            Assert.That(node.Pending, Is.Empty);
        }
    }

    [Test]
    public async Task Sponsor_that_gains_approving_code_and_loses_it_is_simulated_on_both_changes()
    {
        using FrameTxRevalidationChain chain = CreateSponsoredChain(1);
        await using FrameTxRevalidationNode node = await CreateNode(chain, SponsoredTx(Sender(0)));

        int gained = await node.Next(static state =>
        {
            SetCode(state, OtherDelegate, Approve(FrameFlags.ApprovePayment));
            SetCode(state, Sponsor.Address, DelegationTo(OtherDelegate));
        });
        int lost = await node.Next(static state => SetCode(state, Sponsor.Address, []));

        using (Assert.EnterMultipleScope())
        {
            Assert.That((gained, lost), Is.EqualTo((1, 1)));
            Assert.That(node.Pending, Has.Length.EqualTo(1));
        }
    }

    [Test]
    public async Task Codeless_sponsor_left_with_less_than_it_holds_reserved_keeps_what_it_covers()
    {
        using FrameTxRevalidationChain chain = CreateSponsoredChain(2);
        Transaction[] txs = SponsoredTxs(2);
        await using FrameTxRevalidationNode node = await CreateNode(chain, txs);
        Assert.That(FrameTxValidation.TryCalculateMaxCost(txs[0], chain.Spec, out UInt256 cost), Is.True);

        int covered = await node.Next(state => SetBalance(state, Sponsor.Address, cost * 2));
        int drained = await node.Next(state => SetBalance(state, Sponsor.Address, cost * 2 - 1));

        using (Assert.EnterMultipleScope())
        {
            Assert.That((covered, drained), Is.EqualTo((0, 2)));
            Assert.That(node.Pending, Has.Length.EqualTo(1));
        }
    }

    [Test]
    public async Task Codeless_sponsor_that_gains_code_invalidates_what_it_pays_for([Values] bool delegates)
    {
        using FrameTxRevalidationChain chain = CreateSponsoredChain(2);
        await using FrameTxRevalidationNode node = await CreateNode(chain, SponsoredTxs(2));

        int simulations = await node.Next(state => SetCode(state, Sponsor.Address, delegates ? DelegationTo(OtherDelegate) : Invalid));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(simulations, Is.InRange(1, 2));
            Assert.That(node.Pending, Is.Empty);
        }
    }

    [Test]
    public async Task Missing_account_does_not_match_a_zero_code_hash()
    {
        using FrameTxRevalidationChain chain = CreateChain(static state =>
        {
            InstallDelegatedSenders(state, 1, Delegate);
            state.CreateAccountIfNotExists(OtherDelegate, 1.Ether);
        });
        await using FrameTxRevalidationNode node = new(chain, stateReader: new ZeroingStateReader(chain.StateManager.GlobalStateReader)) { Verdict = FrameTxSimulationResult.Accept(Sender(0), [new FrameTxCodeDependency(OtherDelegate, default)]) };
        Assert.That(node.Pool.SubmitTx(FrameTx(Sender(0)), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
        await node.Next(static state => Apply(Touch.Balance, state, TestItem.PrivateKeys[60].Address));

        int simulations = await node.Next(static state => SetBalance(state, OtherDelegate, UInt256.Zero));

        Assert.That(simulations, Is.EqualTo(1));
    }

    [Test]
    public async Task Unreadable_delegate_does_not_prevent_inclusion_or_revalidation([Values] bool missingNode)
    {
        using FrameTxRevalidationChain chain = CreateChain(static state => InstallDelegatedSenders(state, 3, Delegate));
        ZeroingStateReader stateReader = new(chain.StateManager.GlobalStateReader);
        Transaction[] txs = SelfPayingTxs(3);
        await using FrameTxRevalidationNode node = await CreateNode(chain, new TxPoolConfig(), stateReader, txs);
        stateReader.Unreadable = [Delegate];
        if (!missingNode) stateReader.Failure = new InvalidOperationException();
        Block block = chain.Extend(node.Head, static state => Apply(Touch.Balance, state, Delegate), included: [txs[0]]);

        int simulations = await node.Process(block);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stateReader.FailedReads, Is.EqualTo(1));
            Assert.That(simulations, Is.EqualTo(2));
            Assert.That(node.Pending, Is.EquivalentTo(new[] { txs[1].Hash, txs[2].Hash }));
        }
    }

    [Test]
    public async Task First_failed_read_rechecks_the_remaining_touched_dependencies_without_reading_them()
    {
        using FrameTxRevalidationChain chain = CreateChain(static state =>
        {
            InstallDelegatedSenders(state, 1, Delegate);
            SetCode(state, OtherDelegate, Approve(SelfPay));
            SetCode(state, Sender(1), DelegationTo(OtherDelegate));
            SetCode(state, Sender(2), Approve(SelfPay));
        });
        ZeroingStateReader stateReader = new(chain.StateManager.GlobalStateReader);
        await using FrameTxRevalidationNode node = await CreateNode(chain, new TxPoolConfig(), stateReader, SelfPayingTxs(3));
        stateReader.Unreadable = [Delegate, OtherDelegate];

        int simulations = await node.Next(static state =>
        {
            Apply(Touch.Balance, state, Delegate);
            Apply(Touch.Balance, state, OtherDelegate);
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stateReader.FailedReads, Is.EqualTo(1));
            Assert.That(simulations, Is.EqualTo(2));
        }
        stateReader.Unreadable = [];
        Assert.That(await node.Next(static state => Apply(Touch.Balance, state, Delegate)), Is.Zero);
    }

    [Test]
    public async Task Incomplete_change_list_simulates_every_pending_transaction()
    {
        using FrameTxRevalidationChain chain = CreateChain(static state => InstallDelegatedSenders(state, 2, Delegate));
        await using FrameTxRevalidationNode node = await CreateNode(chain, SelfPayingTxs(2));
        Block block = chain.Extend(node.Head, static state => SetCode(state, Delegate, Invalid));
        block.DisposeAccountChanges();

        int simulations = await node.Process(block);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(simulations, Is.EqualTo(2));
            Assert.That(node.Pending, Is.Empty);
        }
    }

    [Test]
    public async Task Replacement_and_removal_leave_only_the_pooled_transaction_dependent_on_the_delegate()
    {
        using FrameTxRevalidationChain chain = CreateChain(static state => InstallDelegatedSenders(state, 2, Delegate));
        Transaction replaced = FrameTx(Sender(0));
        Transaction replacement = FrameTx(Sender(0), feePerGas: 2.GWei);
        Transaction removed = FrameTx(Sender(1));
        await using FrameTxRevalidationNode node = await CreateNode(chain, replaced, removed, replacement);
        node.Pool.RemoveTransaction(removed.Hash);
        Hash256[] pending = node.Pending;

        int simulations = await node.Next(static state => SetCode(state, Delegate, Invalid));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pending, Is.EqualTo(new[] { replacement.Hash }));
            Assert.That(simulations, Is.EqualTo(1));
            Assert.That(node.Pending, Is.Empty);
        }
    }

    /// <remarks>The second pool is given no change lists, so it revalidates every pending transaction at every head.</remarks>
    [Test]
    public async Task Pool_decides_as_a_full_recheck_would_over_random_blocks([Values(1, 2, 3, 4)] int seed)
    {
        const int blocks = 150;
        Random random = new(seed);
        Address[] delegates = [Delegate, OtherDelegate, TestItem.AddressB];
        Address[] paymasters = [Paymaster, TestItem.AddressC];
        Address helper = TestItem.AddressA;
        byte[][] delegateCodes = [Approve(SelfPay), ApproveUnlessLocked, EcRecoverAndApprove, [.. Approve(SelfPay), .. Invalid], Invalid, DelegationTo(Delegate), []];
        byte[][] senderCodes = [.. delegates.Select(DelegationTo), Approve(SelfPay), ApproveUnlessLocked];
        byte[] asksHelper = ApproveIfHelperSucceeds(helper);
        byte[][] helperCodes = [[(byte)Instruction.STOP, (byte)Instruction.DELEGATECALL], [(byte)Instruction.INVALID, (byte)Instruction.DELEGATECALL]];
        byte[][] paymasterCodes = [asksHelper, Approve(FrameFlags.ApprovePayment), DelegationTo(TestItem.PrivateKeys[50].Address)];
        Address paymasterDelegate = TestItem.PrivateKeys[50].Address;
        Address[] everyone = [.. delegates, .. paymasters, helper, paymasterDelegate, Sponsor.Address, UnindexedHelper, HelperPaymaster, .. Enumerable.Range(0, 18).Select(Sender)];
        Address[] beneficiaries = [.. everyone, Address.Zero];

        using FrameTxRevalidationChain chain = CreateChain(state =>
        {
            InstallDelegatedSenders(state, 10, Delegate);
            foreach (Address account in delegates) SetCode(state, account, Approve(SelfPay));
            foreach (Address paymaster in paymasters) SetCode(state, paymaster, asksHelper);
            SetCode(state, paymasterDelegate, Approve(FrameFlags.ApprovePayment));
            SetCode(state, helper, helperCodes[0]);
            state.CreateAccountIfNotExists(Sponsor.Address, 1.Ether);
            InstallHelperPaymaster(state);
            for (int i = 10; i < 18; i++) SetCode(state, Sender(i), Approve(FrameFlags.ApproveExecution));
        }, ForkSpec(forks: 60, eip8298: true));
        Transaction[] txs =
        [
            .. Enumerable.Range(0, 10).Select(static i => FrameTx(Sender(i))),
            FrameTx(Sender(10), Paymaster), FrameTx(Sender(11), TestItem.AddressC), FrameTx(Delegate),
            .. Enumerable.Range(12, 4).Select(static i => SponsoredTx(Sender(i))),
        ];
        await using FrameTxRevalidationNode node = await CreateNode(chain, txs);
        await using FrameTxRevalidationNode reference = new(chain, recheckAll: true);
        foreach (Transaction tx in txs) reference.Pool.SubmitTx(tx, TxHandlingOptions.None);
        await reference.Process(node.Head);

        Assert.That(FrameTxValidation.TryCalculateMaxCost(txs[^1], chain.Spec, out UInt256 sponsoredCost), Is.True);

        txs = [.. txs, SponsoredTx(Sender(16), paymentGasLimit: 1_000), FrameTx(Sender(17), HelperPaymaster, paymentGasLimit: 4_000)];
        const int slotSeconds = 10;
        int simulations = 0, referenceSimulations = 0, evictions = 0, crossings = 0;
        for (int i = 0; i < blocks; i++)
        {
            Block? replaced = i > 0 && random.Next(8) == 0 ? node.Head : null;
            bool deferred = replaced is null && random.Next(10) == 0;
            Block parent = replaced is null ? node.Head : chain.Parent(replaced);
            ulong timestamp = (parent.Timestamp / slotSeconds + (ulong)random.Next(1, 5)) * slotSeconds;
            Block block = chain.Extend(parent, state =>
            {
                for (int change = random.Next(1, 4); change > 0; change--) Mutate(state, mayDrain: !deferred);
            }, beneficiary: Pick(beneficiaries), timestamp: timestamp);
            if (!ReferenceEquals(chain.SpecProvider.GetSpec(node.Head.Header), chain.SpecProvider.GetSpec(block.Header))) crossings++;
            if (random.Next(20) == 0) block.DisposeAccountChanges();
            int before = node.Pending.Length;
            if (deferred) node.Verdict = FrameTxSimulationResult.RejectIndeterminate("budget exhausted");

            simulations += await node.Process(block, replaced);
            referenceSimulations += await reference.Process(block, replaced);
            if (deferred)
            {
                node.Verdict = null;
                Block next = chain.Extend(block, static state => Apply(Touch.Balance, state, TestItem.PrivateKeys[60].Address),
                    beneficiary: Pick(beneficiaries), timestamp: timestamp + (ulong)random.Next(1, slotSeconds));
                simulations += await node.Process(next);
                referenceSimulations += await reference.Process(next);
            }

            Assert.That(node.Pending, Is.EqualTo(reference.Pending), $"seed {seed}, block {i}");
            evictions += before - node.Pending.Length;
            foreach (Transaction tx in txs)
            {
                AcceptTxResult result = node.Pool.SubmitTx(tx, TxHandlingOptions.None);
                Assert.That(reference.Pool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(result), $"seed {seed}, block {i}");
            }
        }

        TestContext.Out.WriteLine($"seed={seed} blocks={blocks} crossings={crossings} evictions={evictions} simulations={simulations} full_recheck_simulations={referenceSimulations}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(crossings, Is.GreaterThan(0));
            Assert.That(evictions, Is.GreaterThan(blocks / 10), "the blocks must invalidate transactions");
            Assert.That(simulations, Is.LessThan(referenceSimulations));
        }

        void Mutate(IWorldState state, bool mayDrain)
        {
            switch (random.Next(10))
            {
                case 0:
                    SetCode(state, Pick(delegates), Pick(delegateCodes));
                    break;
                case 1:
                    SetCode(state, Sender(random.Next(10)), Pick(senderCodes));
                    break;
                case 2:
                    state.Set(new StorageCell(Pick(everyone), UInt256.Zero), (UInt256)random.Next(2));
                    break;
                case 3:
                    SetCode(state, helper, Pick(helperCodes));
                    break;
                case 4:
                    SetCode(state, Pick(paymasters), Pick(paymasterCodes));
                    break;
                case 5:
                    SetCode(state, paymasterDelegate, random.Next(2) == 0 ? Approve(FrameFlags.ApprovePayment) : Invalid);
                    break;
                case 6 when mayDrain:
                    Address funded = Pick(everyone);
                    SetBalance(state, funded, state.GetBalance(funded).IsZero ? 1.Ether : UInt256.Zero);
                    break;
                case 7 when mayDrain:
                    if (random.Next(3) == 0) SetCode(state, Sponsor.Address, random.Next(2) == 0 ? DelegationTo(helper) : []);
                    else SetBalance(state, Sponsor.Address, random.Next(2) == 0 ? UInt256.Zero : sponsoredCost * 4);
                    break;
                default:
                    Apply((Touch)random.Next(4), state, Pick(everyone));
                    break;
            }
        }

        T Pick<T>(T[] items) => items[random.Next(items.Length)];
    }

    private static ISpecProvider ForkSpec(int forks = 1, bool eip8298 = false)
    {
        IReleaseSpec before = new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8151Enabled = false, IsEip8298Enabled = eip8298 };
        IReleaseSpec after = new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8151Enabled = true, IsEip8298Enabled = eip8298 };
        return new CustomSpecProvider([
            (new ForkActivation(0), before),
            .. Enumerable.Range(0, forks).Select(i => (ForkActivation.TimestampOnly(ForkTimestamp + (ulong)i * 100), i % 2 == 0 ? after : before)),
        ]);
    }

    private static FrameTxRevalidationChain CreateChain(Action<IWorldState> genesis, ISpecProvider? specProvider = null) =>
        new(specProvider ?? new TestSpecProvider(Eip8141Prototype.Instance), genesis);

    private static Task<FrameTxRevalidationNode> CreateNode(FrameTxRevalidationChain chain, params Transaction[] txs) => CreateNode(chain, new TxPoolConfig(), null, txs);

    /// <summary>A node holding <paramref name="txs"/>, past the first head, whose change list the pool does not trust.</summary>
    private static async Task<FrameTxRevalidationNode> CreateNode(FrameTxRevalidationChain chain, TxPoolConfig config, IStateReader? stateReader, params Transaction[] txs)
    {
        FrameTxRevalidationNode node = new(chain, config, stateReader: stateReader);
        foreach (Transaction tx in txs)
        {
            Assert.That(node.Pool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
        }

        await node.Next(static state => Apply(Touch.Balance, state, TestItem.PrivateKeys[60].Address));
        return node;
    }

    private static Address Sender(int index) => TestItem.Addresses[100 + index];

    private static void InstallHelperPaymaster(IWorldState state)
    {
        SetCode(state, UnindexedHelper, [(byte)Instruction.STOP]);
        SetCode(state, HelperPaymaster, ApproveIfHelperSucceeds(UnindexedHelper));
    }

    private static byte[] ApproveIfHelperSucceeds(Address helper) => Prepare.EvmCode.StaticCall(helper, 20_000)
        .PushData((byte)FrameFlags.ApprovePayment).Op(Instruction.MUL).PushData(0).PushData(0).Op(Instruction.APPROVE).Done;

    private static void InstallDelegatedSenders(IWorldState state, int count, Address target, byte[]? delegateCode = null)
    {
        SetCode(state, target, delegateCode ?? Approve(SelfPay));
        for (int i = 0; i < count; i++) SetCode(state, Sender(i), DelegationTo(target));
    }

    private static void SetCode(IWorldState state, Address address, byte[] code)
    {
        state.CreateAccountIfNotExists(address, 1.Ether);
        state.InsertCode(address, code, Eip8141Prototype.Instance);
    }

    private static void Apply(Touch touch, IWorldState state, Address address)
    {
        state.CreateAccountIfNotExists(address, 1.Ether);
        switch (touch)
        {
            case Touch.Read:
                state.GetBalance(address);
                break;
            case Touch.Storage:
                state.Get(new StorageCell(address, 1), out UInt256 current);
                state.Set(new StorageCell(address, 1), current + 1);
                break;
            case Touch.Balance:
                state.AddToBalance(address, UInt256.One, Eip8141Prototype.Instance);
                break;
            case Touch.Nonce:
                state.IncrementNonce(address);
                break;
        }
    }

    private static byte[] DelegationTo(Address target) => [.. Eip7702Constants.DelegationHeader, .. target.Bytes];

    private static byte[] Approve(FrameFlags scope) => Prepare.EvmCode.PushData((byte)scope).PushData(0).PushData(0).Op(Instruction.APPROVE).Done;

    /// <summary>Approves while slot 0 of the executing account is zero: an approval of scope zero reverts the frame.</summary>
    private static readonly byte[] ApproveUnlessLocked = Prepare.EvmCode.PushData(0).Op(Instruction.SLOAD).Op(Instruction.ISZERO)
        .PushData((byte)SelfPay).Op(Instruction.MUL).PushData(0).PushData(0).Op(Instruction.APPROVE).Done;

    private static FrameTxRevalidationChain CreateSponsoredChain(int senders) => CreateChain(state =>
    {
        state.CreateAccountIfNotExists(Sponsor.Address, 10.Ether);
        for (int i = 0; i < senders; i++) SetCode(state, Sender(i), Approve(FrameFlags.ApproveExecution));
    });

    private static void SetBalance(IWorldState state, Address address, in UInt256 balance)
    {
        state.CreateAccountIfNotExists(address, UInt256.Zero);
        state.SubtractFromBalance(address, state.GetBalance(address), Eip8141Prototype.Instance);
        state.AddToBalance(address, balance, Eip8141Prototype.Instance);
    }

    private static Transaction[] SponsoredTxs(int count) => [.. Enumerable.Range(0, count).Select(static i => SponsoredTx(Sender(i)))];

    /// <summary>A frame transaction paid by <see cref="Sponsor"/> through the default code.</summary>
    private static Transaction SponsoredTx(Address sender, ulong paymentGasLimit = 50_000)
    {
        Transaction tx = FrameTx(sender, Sponsor.Address, paymentGasLimit: paymentGasLimit);
        tx.Frames = [FrameTxTestFrames.Secp256k1Proof(Sponsor.Address), .. tx.Frames!];
        FrameTxTestFrames.SignSecp256k1(tx, Sponsor, proofIndex: 0);
        tx.Hash = tx.CalculateHash();
        return tx;
    }

    private static Transaction[] SelfPayingTxs(int count) => [.. Enumerable.Range(0, count).Select(static i => FrameTx(Sender(i)))];

    /// <summary>A frame transaction whose prefix runs <paramref name="sender"/>'s code, paid by the sender or by <paramref name="paymaster"/>.</summary>
    private static Transaction FrameTx(Address sender, Address? paymaster = null, UInt256? feePerGas = null, ulong paymentGasLimit = 50_000)
    {
        UInt256 fee = feePerGas ?? 1.GWei;
        Transaction tx = new()
        {
            Type = TxType.FrameTx,
            ChainId = TestBlockchainIds.ChainId,
            SenderAddress = sender,
            Frames = paymaster is null
                ? [new TxFrame(FrameMode.Verify, SelfPay, target: null, gasLimit: 50_000, UInt256.Zero, Array.Empty<byte>())]
                :
                [
                    new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 50_000, UInt256.Zero, Array.Empty<byte>()),
                    new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, paymaster, paymentGasLimit, UInt256.Zero, Array.Empty<byte>()),
                ],
            GasLimit = 1_000_000,
            GasPrice = fee,
            MaxFee = fee * 1_000_000,
            DecodedMaxFeePerGas = fee,
        };
        tx.Hash = tx.CalculateHash();
        return tx;
    }

    /// <summary>Returns a zeroed struct for a missing account, as the flat database's reader does.</summary>
    private sealed class ZeroingStateReader(IStateReader inner) : IStateReader
    {
        public Address[] Unreadable { get; set; } = [];
        public Exception Failure { get; set; } = new MissingTrieNodeException("missing", null, TreePath.Empty, Keccak.Zero);
        public int FailedReads { get; private set; }

        public bool TryGetAccount(BlockHeader? baseBlock, Address address, out AccountStruct account)
        {
            if (Unreadable.Contains(address))
            {
                FailedReads++;
                throw Failure;
            }

            if (inner.TryGetAccount(baseBlock, address, out account)) return true;

            account = default;
            return false;
        }

        public void GetStorage(BlockHeader? baseBlock, Address address, in UInt256 index, out UInt256 value) => inner.GetStorage(baseBlock, address, in index, out value);
        public byte[]? GetCode(Hash256 codeHash) => inner.GetCode(codeHash);
        public byte[]? GetCode(in ValueHash256 codeHash) => inner.GetCode(in codeHash);
        public bool HasStateForBlock(BlockHeader? baseBlock) => inner.HasStateForBlock(baseBlock);

        public void RunTreeVisitor<TCtx>(ITreeVisitor<TCtx> treeVisitor, BlockHeader? baseBlock, VisitingOptions? visitingOptions = null, VisitingStats? diagnostics = null) where TCtx : struct, INodeContext<TCtx> =>
            throw new NotSupportedException();

        public void RunTreeVisitor<TCtx>(INodeRecordVisitor<TCtx> visitor, BlockHeader? baseBlock, VisitingOptions? visitingOptions, VisitingStats? diagnostics) where TCtx : struct, INodeContext<TCtx> =>
            throw new NotSupportedException();
    }
}
