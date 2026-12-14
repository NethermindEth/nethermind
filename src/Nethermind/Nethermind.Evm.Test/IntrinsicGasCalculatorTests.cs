// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using Nethermind.Core;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.GasPolicy;
using Nethermind.Int256;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NUnit.Framework;

namespace Nethermind.Evm.Test
{

    [Flags]
    public enum GasOptions
    {
        None = 0,
        AfterRepricing = 1,
        FloorCostEnabled = 2,
    }

    [TestFixture]
    public class IntrinsicGasCalculatorTests
    {
        public static IEnumerable<(Transaction Tx, ulong cost, string Description)> TestCaseSource()
        {
            yield return (Build.A.Transaction.SignedAndResolved().TestObject, 21000UL, "empty");
        }

        public static IEnumerable<(List<object> orderQueue, ulong Cost)> AccessTestCaseSource()
        {
            yield return (new List<object> { }, 0UL);
            yield return (new List<object> { Address.Zero }, 2400UL);
            yield return (new List<object> { Address.Zero, (UInt256)1 }, 4300UL);
            yield return (new List<object> { Address.Zero, (UInt256)1, TestItem.AddressA, (UInt256)1 }, 8600UL);
            yield return (new List<object> { Address.Zero, (UInt256)1, Address.Zero, (UInt256)1 }, 8600UL);
        }

        public static IEnumerable<(byte[] Data, ulong OldCost, ulong NewCost, ulong FloorCost)> DataTestCaseSource()
        {
            yield return ([0], 4UL, 4UL, 21010UL);
            yield return ([1], 68UL, 16UL, 21040UL);
            yield return ([0, 0, 1], 76UL, 24UL, 21060UL);
            yield return ([1, 1, 0], 140UL, 36UL, 21090UL);
            yield return ([0, 0, 1, 1], 144UL, 40UL, 21100UL);
        }
        [TestCaseSource(nameof(TestCaseSource))]
        public void Intrinsic_cost_is_calculated_properly((Transaction Tx, ulong Cost, string Description) testCase)
        {
            EthereumIntrinsicGas gas = IntrinsicGasCalculator.Calculate(testCase.Tx, Berlin.Instance);
            Assert.That(gas, Is.EqualTo(new EthereumIntrinsicGas(Standard: testCase.Cost, FloorGas: 0)));
        }

        [TestCaseSource(nameof(AccessTestCaseSource))]
        public void Intrinsic_cost_is_calculated_properly((List<object> orderQueue, ulong Cost) testCase)
        {
            AccessList.Builder accessListBuilder = new();
            foreach (object o in testCase.orderQueue)
            {
                if (o is Address address)
                {
                    accessListBuilder.AddAddress(address);
                }
                else if (o is UInt256 index)
                {
                    accessListBuilder.AddStorage(index);
                }
            }

            AccessList accessList = accessListBuilder.Build();
            Transaction tx = Build.A.Transaction.SignedAndResolved().WithAccessList(accessList).TestObject;

            void Test(IReleaseSpec spec, bool supportsAccessLists)
            {
                if (!supportsAccessLists)
                {
                    Assert.Throws<InvalidDataException>(() => IntrinsicGasCalculator.Calculate(tx, spec));
                }
                else
                {
                    EthereumIntrinsicGas gas = IntrinsicGasCalculator.Calculate(tx, spec);
                    Assert.That(gas, Is.EqualTo(new EthereumIntrinsicGas(Standard: 21000 + testCase.Cost, FloorGas: 0)), spec.Name);
                }
            }

            Test(Homestead.Instance, false);
            Test(Frontier.Instance, false);
            Test(SpuriousDragon.Instance, false);
            Test(TangerineWhistle.Instance, false);
            Test(Byzantium.Instance, false);
            Test(Constantinople.Instance, false);
            Test(ConstantinopleFix.Instance, false);
            Test(Istanbul.Instance, false);
            Test(MuirGlacier.Instance, false);
            Test(Berlin.Instance, true);
        }

        [TestCaseSource(nameof(DataTestCaseSource))]
        public void Intrinsic_cost_of_data_is_calculated_properly((byte[] Data, ulong OldCost, ulong NewCost, ulong FloorCost) testCase)
        {
            Transaction tx = Build.A.Transaction.SignedAndResolved().WithData(testCase.Data).TestObject;


            void Test(IReleaseSpec spec, GasOptions options)
            {
                EthereumIntrinsicGas gas = IntrinsicGasCalculator.Calculate(tx, spec);

                bool isAfterRepricing = options.HasFlag(GasOptions.AfterRepricing);
                bool floorCostEnabled = options.HasFlag(GasOptions.FloorCostEnabled);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(gas.Standard, Is.EqualTo(21000UL + (isAfterRepricing ? testCase.NewCost : testCase.OldCost)), $"{spec.Name}: {testCase.Data.ToHexString()}");
                    Assert.That(gas.FloorGas, Is.EqualTo(floorCostEnabled ? testCase.FloorCost : 0UL));

                    Assert.That(gas, Is.EqualTo(new EthereumIntrinsicGas(
                            Standard: 21000UL + (isAfterRepricing ? testCase.NewCost : testCase.OldCost),
                            FloorGas: floorCostEnabled ? testCase.FloorCost : 0UL)), $"{spec.Name}: {testCase.Data.ToHexString()}");
                }
            }

            Test(Homestead.Instance, GasOptions.None);
            Test(Frontier.Instance, GasOptions.None);
            Test(SpuriousDragon.Instance, GasOptions.None);
            Test(TangerineWhistle.Instance, GasOptions.None);
            Test(Byzantium.Instance, GasOptions.None);
            Test(Constantinople.Instance, GasOptions.None);
            Test(ConstantinopleFix.Instance, GasOptions.None);
            Test(Istanbul.Instance, GasOptions.AfterRepricing);
            Test(MuirGlacier.Instance, GasOptions.AfterRepricing);
            Test(Berlin.Instance, GasOptions.AfterRepricing);
            Test(GrayGlacier.Instance, GasOptions.AfterRepricing);
            Test(Shanghai.Instance, GasOptions.AfterRepricing);
            Test(Cancun.Instance, GasOptions.AfterRepricing);
            Test(Prague.Instance, GasOptions.AfterRepricing | GasOptions.FloorCostEnabled);
        }

        public static IEnumerable<(AuthorizationTuple[] contractCode, ulong expectedCost)> AuthorizationListTestCaseSource()
        {
            yield return (
                [], 0UL);
            yield return (
                [new AuthorizationTuple(
                    TestContext.CurrentContext.Random.NextULong(),
                    new Address(TestContext.CurrentContext.Random.NextBytes(20)),
                    TestContext.CurrentContext.Random.NextULong(),
                    TestContext.CurrentContext.Random.NextByte(),
                    new UInt256(TestContext.CurrentContext.Random.NextBytes(10)),
                    new UInt256(TestContext.CurrentContext.Random.NextBytes(10)))
                ],
                GasCostOf.NewAccount);
            yield return (
               [new AuthorizationTuple(
                   TestContext.CurrentContext.Random.NextULong(),
                    new Address(TestContext.CurrentContext.Random.NextBytes(20)),
                    TestContext.CurrentContext.Random.NextULong(),
                    TestContext.CurrentContext.Random.NextByte(),
                    new UInt256(TestContext.CurrentContext.Random.NextBytes(10)),
                    new UInt256(TestContext.CurrentContext.Random.NextBytes(10))),
                   new AuthorizationTuple(
                    TestContext.CurrentContext.Random.NextULong(),
                    new Address(TestContext.CurrentContext.Random.NextBytes(20)),
                    TestContext.CurrentContext.Random.NextULong(),
                    TestContext.CurrentContext.Random.NextByte(),
                    new UInt256(TestContext.CurrentContext.Random.NextBytes(10)),
                    new UInt256(TestContext.CurrentContext.Random.NextBytes(10)))
               ],
               GasCostOf.NewAccount * 2);
            yield return (
               [new AuthorizationTuple(
                    TestContext.CurrentContext.Random.NextULong(),
                    new Address(TestContext.CurrentContext.Random.NextBytes(20)),
                    TestContext.CurrentContext.Random.NextULong(),
                    TestContext.CurrentContext.Random.NextByte(),
                    new UInt256(TestContext.CurrentContext.Random.NextBytes(10)),
                    new UInt256(TestContext.CurrentContext.Random.NextBytes(10))),
                   new AuthorizationTuple(
                    TestContext.CurrentContext.Random.NextULong(),
                    new Address(TestContext.CurrentContext.Random.NextBytes(20)),
                    TestContext.CurrentContext.Random.NextULong(),
                    TestContext.CurrentContext.Random.NextByte(),
                    new UInt256(TestContext.CurrentContext.Random.NextBytes(10)),
                    new UInt256(TestContext.CurrentContext.Random.NextBytes(10))),
                   new AuthorizationTuple(
                    TestContext.CurrentContext.Random.NextULong(),
                    new Address(TestContext.CurrentContext.Random.NextBytes(20)),
                    TestContext.CurrentContext.Random.NextULong(),
                    TestContext.CurrentContext.Random.NextByte(),
                    new UInt256(TestContext.CurrentContext.Random.NextBytes(10)),
                    new UInt256(TestContext.CurrentContext.Random.NextBytes(10)))
               ],
               GasCostOf.NewAccount * 3);
        }
        [TestCaseSource(nameof(AuthorizationListTestCaseSource))]
        public void Calculate_TxHasAuthorizationList_ReturnsExpectedCostOfTx((AuthorizationTuple[] AuthorizationList, ulong ExpectedCost) testCase)
        {
            Transaction tx = Build.A.Transaction.SignedAndResolved()
                .WithAuthorizationCode(testCase.AuthorizationList)
                .TestObject;

            EthereumIntrinsicGas gas = IntrinsicGasCalculator.Calculate(tx, Prague.Instance);
            Assert.That(gas.Standard, Is.EqualTo(GasCostOf.Transaction + (testCase.ExpectedCost)));
        }

        [Test]
        public void Calculate_TxHasAuthorizationListBeforePrague_ThrowsInvalidDataException()
        {
            Transaction tx = Build.A.Transaction.SignedAndResolved()
                .WithAuthorizationCode(
                new AuthorizationTuple(
                    0,
                    TestItem.AddressF,
                    0,
                    TestContext.CurrentContext.Random.NextByte(),
                    new UInt256(TestContext.CurrentContext.Random.NextBytes(10)),
                    new UInt256(TestContext.CurrentContext.Random.NextBytes(10)))
                )
                .TestObject;

            Assert.That(() => IntrinsicGasCalculator.Calculate(tx, Cancun.Instance), Throws.InstanceOf<InvalidDataException>());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Eip8037_policy_intrinsic_gas_splits_authorization_cost(bool eip8038Enabled)
        {
            Transaction tx = Build.A.Transaction.SignedAndResolved()
                .WithAuthorizationCode(new AuthorizationTuple(1, TestItem.AddressF, 0, 0, UInt256.One, UInt256.One))
                .TestObject;
            OverridableReleaseSpec spec = new(Amsterdam.Instance) { IsEip8038Enabled = eip8038Enabled };
            IntrinsicGas<EthereumGasPolicy> intrinsicGas = EthereumGasPolicy.CalculateIntrinsicGas(tx, spec);

            // Recipient touch: COLD + TX_VALUE (transfer log folded into TX_VALUE); authorization: state-independent base.
            ulong recipientExecution = (eip8038Enabled ? Eip8038Constants.ColdAccountAccess : GasCostOf.ColdAccountAccess) + GasCostOf.TxValueCostEip2780;
            ulong authorizationExecution = eip8038Enabled ? Eip8038Constants.PerAuthBaseExecution : GasCostOf.PerAuthBaseExecution;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(intrinsicGas.Standard.Value, Is.EqualTo(GasCostOf.TransactionEip2780 + recipientExecution + authorizationExecution));
                Assert.That(intrinsicGas.Standard.StateReservoir, Is.Zero);
            }
        }

        [Test]
        public void Eip8037_nongeneric_intrinsic_gas_excludes_top_frame_state_gas_for_create()
        {
            Transaction tx = Build.A.Transaction.SignedAndResolved()
                .WithCode(Array.Empty<byte>())
                .TestObject;
            EthereumIntrinsicGas gas = IntrinsicGasCalculator.Calculate(tx, Amsterdam.Instance);

            // Create execution = CREATE_ACCESS (value endowment adds nothing); NEW_ACCOUNT is top-frame state gas.
            ulong expectedExecution = GasCostOf.TransactionEip2780 + Eip8038Constants.CreateAccess;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(gas.Standard, Is.EqualTo(expectedExecution));
                Assert.That(gas.MinimalGas, Is.EqualTo(Math.Max(gas.Standard, gas.FloorGas)));
            }
        }

        [Test]
        public void Eip8037_nongeneric_intrinsic_gas_excludes_top_frame_state_gas_for_setcode()
        {
            Transaction tx = Build.A.Transaction.SignedAndResolved()
                .WithAuthorizationCode(new AuthorizationTuple(1, TestItem.AddressF, 0, 0, UInt256.One, UInt256.One))
                .TestObject;
            EthereumIntrinsicGas gas = IntrinsicGasCalculator.Calculate(tx, Amsterdam.Instance);

            ulong recipientExecution = Eip8038Constants.ColdAccountAccess + GasCostOf.TxValueCostEip2780;
            ulong expectedExecution = GasCostOf.TransactionEip2780 + recipientExecution + Eip8038Constants.PerAuthBaseExecution;
            Assert.That(gas.Standard, Is.EqualTo(expectedExecution));
        }

        [Test]
        public void Eip8037_nongeneric_minimal_gas_is_at_least_execution_intrinsic()
        {
            // A create tx with no calldata: floor gas is low, Standard = execution intrinsic.
            Transaction tx = Build.A.Transaction.SignedAndResolved()
                .WithCode(Array.Empty<byte>())
                .TestObject;
            EthereumIntrinsicGas gas = IntrinsicGasCalculator.Calculate(tx, Amsterdam.Instance);

            ulong execution = GasCostOf.TransactionEip2780 + Eip8038Constants.CreateAccess;
            Assert.That(gas.MinimalGas, Is.GreaterThanOrEqualTo(execution));
        }

        // EIP-2780 fixed-cost vectors: the intrinsic is state-independent, so the recipient
        // touch and value-move costs are flat for every non-self recipient.
        private const ulong TxBaseEip2780 = GasCostOf.TransactionEip2780;
        private const ulong ColdAccess = GasCostOf.ColdAccountAccess;
        private const ulong TxValueCost = GasCostOf.TxValueCostEip2780;

        [TestCase(false, 1ul, TxBaseEip2780 + ColdAccess + TxValueCost, TestName = "Eip2780_intrinsic_value_transfer_20600")]
        [TestCase(true, 1ul, TxBaseEip2780, TestName = "Eip2780_intrinsic_self_transfer_12000")]
        [TestCase(false, 0ul, TxBaseEip2780 + ColdAccess, TestName = "Eip2780_intrinsic_no_transfer_14600")]
        [TestCase(true, 0ul, TxBaseEip2780, TestName = "Eip2780_intrinsic_self_no_transfer_12000")]
        public void Eip2780_intrinsic_gas_is_calculated_properly(bool selfTransfer, ulong value, ulong expectedStandard)
        {
            OverridableReleaseSpec spec = new(Prague.Instance) { IsEip2780Enabled = true, IsEip7708Enabled = true };
            Address to = selfTransfer ? TestItem.AddressA : TestItem.AddressB; // AddressA == sender (PrivateKeyA)
            Transaction tx = Build.A.Transaction.WithValue(value).WithTo(to)
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject;

            EthereumIntrinsicGas gas = IntrinsicGasCalculator.Calculate(tx, spec);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(gas.Standard, Is.EqualTo(expectedStandard));
                Assert.That(gas.MinimalGas, Is.EqualTo(Math.Max(expectedStandard, TxBaseEip2780)));
            }
        }

        [Test]
        public void Eip2780_access_list_does_not_discount_the_flat_recipient_touch()
        {
            OverridableReleaseSpec spec = new(Prague.Instance) { IsEip2780Enabled = true, IsEip7708Enabled = true };
            AccessList accessList = new AccessList.Builder().AddAddress(TestItem.AddressB).Build();
            Transaction tx = Build.A.Transaction.WithValue(1).WithTo(TestItem.AddressB).WithAccessList(accessList)
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject;

            ulong actual = IntrinsicGasCalculator.Calculate(tx, spec).Standard;

            Assert.That(actual, Is.EqualTo(TxBaseEip2780 + GasCostOf.AccessAccountListEntry + ColdAccess + TxValueCost));
        }

        [TestCase(false, TestName = "Eip2780_create_value_independent_pre8038")]
        [TestCase(true, TestName = "Eip2780_create_value_independent_8038")]
        public void Eip2780_intrinsic_gas_for_create_is_value_independent(bool eip8038Enabled)
        {
            OverridableReleaseSpec spec = new(Prague.Instance) { IsEip2780Enabled = true, IsEip7708Enabled = true, IsEip8038Enabled = eip8038Enabled };

            Transaction createZero = Build.A.Transaction.WithValue(0).WithCode(Array.Empty<byte>())
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            Transaction createValue = Build.A.Transaction.WithValue(1).WithCode(Array.Empty<byte>())
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject;

            // The create charge (CREATE_ACCESS under EIP-8038) already covers the recipient balance write,
            // so a value endowment adds nothing — create-with-value equals create-with-zero-value.
            ulong createCharge = eip8038Enabled ? Eip8038Constants.CreateAccess : GasCostOf.TxCreate;
            ulong expected = TxBaseEip2780 + createCharge;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(IntrinsicGasCalculator.Calculate(createZero, spec).Standard, Is.EqualTo(expected));
                Assert.That(IntrinsicGasCalculator.Calculate(createValue, spec).Standard, Is.EqualTo(expected));
            }
        }

        [TestCase(false, GasCostOf.ColdAccountAccess)]
        [TestCase(true, Eip8038Constants.ColdAccountAccess)]
        public void Eip2780_calldata_floor_uses_the_active_cold_account_cost(bool eip8038Enabled, ulong coldAccountCost)
        {
            // Without reducing the floor base, the legacy 21,000 floor would dominate and negate the EIP.
            OverridableReleaseSpec spec = new(Prague.Instance)
            {
                IsEip2780Enabled = true,
                IsEip7708Enabled = true,
                IsEip8038Enabled = eip8038Enabled,
            };
            Transaction tx = Build.A.Transaction
                .WithValue(0)
                .WithTo(TestItem.AddressB)
                .WithData([1])
                .SignedAndResolved(TestItem.PrivateKeyA)
                .TestObject;

            EthereumIntrinsicGas gas = IntrinsicGasCalculator.Calculate(tx, spec);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(gas.Standard, Is.EqualTo(TxBaseEip2780 + coldAccountCost + GasCostOf.TxDataNonZeroEip2028));
                Assert.That(gas.FloorGas, Is.EqualTo(TxBaseEip2780 + coldAccountCost + GasCostOf.TotalCostFloorPerTokenEip7623 * GasCostOf.TxDataNonZeroMultiplierEip2028));
            }
        }

        [Test]
        public void Eip2780_disabled_keeps_legacy_intrinsic_base()
        {
            Transaction tx = Build.A.Transaction.WithValue(1).WithTo(TestItem.AddressB)
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject;

            EthereumIntrinsicGas gas = IntrinsicGasCalculator.Calculate(tx, Prague.Instance);

            Assert.That(gas.Standard, Is.EqualTo(GasCostOf.Transaction));
        }

        [Test]
        public void Calculate_Eip7623FloorWithoutEip2028_UsesFixedTokenCost()
        {
            ReleaseSpec spec = new()
            {
                IsEip2Enabled = true,
                IsEip7623Enabled = true,
                IsEip2028Enabled = false,
            };

            byte[] data = new byte[30];
            for (int i = 0; i < 10; i++) data[i] = 0x01; // 10 non-zero, 20 zero bytes
            Transaction tx = Build.A.Transaction.SignedAndResolved().WithData(data).TestObject;

            EthereumIntrinsicGas gas = IntrinsicGasCalculator.Calculate(tx, spec);

            const ulong zeros = 20, nonZeros = 10;
            ulong expectedFloor = GasCostOf.Transaction
                + GasCostOf.TotalCostFloorPerTokenEip7623 * (zeros + nonZeros * GasCostOf.TxDataNonZeroMultiplierEip2028);
            ulong expectedStandard = GasCostOf.Transaction
                + (zeros + nonZeros * spec.GasCosts.TxDataNonZeroMultiplier) * GasCostOf.TxDataZero;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(gas.FloorGas, Is.EqualTo(expectedFloor));   // 21600
                Assert.That(gas.Standard, Is.EqualTo(expectedStandard)); // 21760, still 68/non-zero byte
            }
        }

        [Test]
        public void IntrinsicGasWithoutMemo_DoesNotCreateOrReplaceMemo([Values] bool existingMemo)
        {
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressA).WithData([0, 1]).TestObject;
            if (existingMemo) EthereumGasPolicy.CalculateIntrinsicGas(tx, Cancun.Instance);
            object? memo = tx.IntrinsicGasMemo;

            IntrinsicGas<EthereumGasPolicy> gas = EthereumGasPolicy.CalculateIntrinsicGasWithoutMemo(tx, Prague.Instance);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(gas.StandardGas, Is.EqualTo(21_020));
                Assert.That(gas.MinRequiredGasLimit, Is.EqualTo(21_050));
                Assert.That(tx.IntrinsicGasMemo, Is.SameAs(memo));
            }
        }

        [TestCase(true, true, true, TestName = "Memo_ForSameSpec_ServesTheCachedResult")]
        [TestCase(false, true, false, TestName = "Memo_ForDifferentSpec_Recomputes")]
        [TestCase(true, false, true, TestName = "Memo_ForDifferentBlockGasLimit_StillHits")]
        public void IntrinsicGasMemo_AtGivenKey_HitsOnlyOnSpecMatch(bool sameSpec, bool sameLimit, bool expectHit)
        {
            Transaction tx = Build.A.Transaction.WithData(new byte[1024]).SignedAndResolved().TestObject;
            IntrinsicGas<EthereumGasPolicy> first = EthereumGasPolicy.CalculateIntrinsicGas(tx, Prague.Instance, 30_000_000);
            object? memoAfterFirst = tx.IntrinsicGasMemo;
            Assert.That(memoAfterFirst, Is.Not.Null, "precondition: the first computation populates the memo");

            IReleaseSpec spec = sameSpec ? Prague.Instance : Cancun.Instance;
            ulong limit = sameLimit ? 30_000_000UL : 60_000_000UL;
            IntrinsicGas<EthereumGasPolicy> second = EthereumGasPolicy.CalculateIntrinsicGas(tx, spec, limit);

            Transaction fresh = Build.A.Transaction.WithData(new byte[1024]).SignedAndResolved().TestObject;
            IntrinsicGas<EthereumGasPolicy> expected = EthereumGasPolicy.CalculateIntrinsicGas(fresh, spec, limit);
            Assert.That(second, Is.EqualTo(expected), "a hit or a recompute must be indistinguishable from a fresh computation");

            if (expectHit)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(tx.IntrinsicGasMemo, Is.SameAs(memoAfterFirst), "a spec match must not rebuild the memo");
                    Assert.That(second, Is.EqualTo(first));
                }
            }
            else
            {
                Assert.That(tx.IntrinsicGasMemo, Is.Not.SameAs(memoAfterFirst), "a spec mismatch must recompute and replace the memo");
            }
        }

        [TestCase(false, TestName = "Memo_Hit_MatchesFreshComputation_Prague")]
        [TestCase(true, TestName = "Memo_Hit_MatchesFreshComputation_Amsterdam")]
        public void IntrinsicGasMemo_Hit_ReturnsEveryFieldOfTheFreshComputation(bool amsterdam)
        {
            IReleaseSpec spec = amsterdam ? Amsterdam.Instance : Prague.Instance;
            Transaction tx = Build.A.Transaction.SignedAndResolved()
                .WithData([0, 1, 2, 0])
                .WithAuthorizationCode(new AuthorizationTuple(1, TestItem.AddressF, 0, 0, UInt256.One, UInt256.One))
                .TestObject;
            IntrinsicGas<EthereumGasPolicy> expected = EthereumGasPolicy.CalculateIntrinsicGasWithoutMemo(tx, spec);

            EthereumGasPolicy.CalculateIntrinsicGas(tx, spec);
            object? memo = tx.IntrinsicGasMemo;
            IntrinsicGas<EthereumGasPolicy> hit = EthereumGasPolicy.CalculateIntrinsicGas(tx, spec);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tx.IntrinsicGasMemo, Is.SameAs(memo));
                Assert.That(hit, Is.EqualTo(expected));
            }
        }

        [Test]
        public void IntrinsicGasMemo_Reuses_equal_results_without_mutating_previous_transactions()
        {
            Transaction first = Build.A.Transaction.WithData([1, 0]).TestObject;
            Transaction second = Build.A.Transaction.WithData([0, 1]).TestObject;
            IntrinsicGas<EthereumGasPolicy> expected = EthereumGasPolicy.CalculateIntrinsicGas(first, Prague.Instance);
            EthereumGasPolicy.CalculateIntrinsicGas(second, Prague.Instance);

            // The extra zero bytes change both charges while preserving the cache index.
            Transaction collision = Build.A.Transaction.WithData([1, 0, .. new byte[512]]).TestObject;
            IntrinsicGas<EthereumGasPolicy> other = EthereumGasPolicy.CalculateIntrinsicGas(collision, Prague.Instance);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(second.IntrinsicGasMemo, Is.SameAs(first.IntrinsicGasMemo));
                Assert.That(other, Is.Not.EqualTo(expected));
                Assert.That(other, Is.EqualTo(EthereumGasPolicy.CalculateIntrinsicGasWithoutMemo(collision, Prague.Instance)));
                Assert.That(EthereumGasPolicy.CalculateIntrinsicGas(first, Prague.Instance), Is.EqualTo(expected));
            }
        }

        [Test]
        public void IntrinsicGasMemo_WhenEip2780SenderIsResolved_RecomputesSelfTransfer()
        {
            Transaction tx = Build.A.Transaction
                .WithValue(0)
                .WithTo(TestItem.AddressA)
                .Signed(TestItem.PrivateKeyA)
                .TestObject;
            Assert.That(tx.SenderAddress, Is.Null, "precondition: txpool validation runs before sender recovery");

            IntrinsicGas<EthereumGasPolicy> unresolved = EthereumGasPolicy.CalculateIntrinsicGas(tx, Amsterdam.Instance);
            object? unresolvedMemo = tx.IntrinsicGasMemo;
            tx.SenderAddress = TestItem.AddressA;
            IntrinsicGas<EthereumGasPolicy> resolved = EthereumGasPolicy.CalculateIntrinsicGas(tx, Amsterdam.Instance);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(unresolved.Standard.Value, Is.EqualTo(TxBaseEip2780 + Eip8038Constants.ColdAccountAccess));
                Assert.That(unresolved.FloorGas.Value, Is.EqualTo(TxBaseEip2780 + Eip8038Constants.ColdAccountAccess));
                Assert.That(resolved.Standard.Value, Is.EqualTo(TxBaseEip2780));
                Assert.That(resolved.FloorGas.Value, Is.EqualTo(TxBaseEip2780));
                Assert.That(tx.IntrinsicGasMemo, Is.Not.SameAs(unresolvedMemo));
            }
        }

        [Test]
        public void IntrinsicGasMemo_WhenEip2780ClassificationIsUnchanged_IsReused([Values] bool contractCreation)
        {
            Transaction tx = (contractCreation
                    ? Build.A.Transaction.WithTo(null)
                    : Build.A.Transaction.WithTo(TestItem.AddressB))
                .WithValue(0)
                .Signed(TestItem.PrivateKeyA)
                .TestObject;

            EthereumGasPolicy.CalculateIntrinsicGas(tx, Amsterdam.Instance);
            object? unresolvedMemo = tx.IntrinsicGasMemo;
            Assert.That(unresolvedMemo, Is.Not.Null);
            tx.SenderAddress = TestItem.AddressA;
            EthereumGasPolicy.CalculateIntrinsicGas(tx, Amsterdam.Instance);

            Assert.That(tx.IntrinsicGasMemo, Is.SameAs(unresolvedMemo));
        }

        [TestCase(true, TestName = "Memo_WhenNewBytesArrive_IsInvalidated")]
        [TestCase(false, TestName = "Memo_WhenTheHashIsReassigned_IsInvalidated")]
        public void IntrinsicGasMemo_WhenTheTransactionChanges_IsInvalidated(bool viaPreHash)
        {
            Transaction tx = Build.A.Transaction.SignedAndResolved().TestObject;
            EthereumGasPolicy.CalculateIntrinsicGas(tx, Prague.Instance, 30_000_000);
            Assert.That(tx.IntrinsicGasMemo, Is.Not.Null, "precondition: the memo is populated");

            if (viaPreHash)
            {
                tx.SetPreHash([1, 2, 3]);
            }
            else
            {
                tx.Hash = TestItem.KeccakA;
            }

            Assert.That(tx.IntrinsicGasMemo, Is.Null, "a changed transaction must not serve a stale intrinsic gas");
        }

    }
}
