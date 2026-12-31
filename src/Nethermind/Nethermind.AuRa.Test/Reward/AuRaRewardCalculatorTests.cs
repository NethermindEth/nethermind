// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Abi;
using Nethermind.Blockchain.Contracts;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.AuRa.Config;
using Nethermind.Consensus.AuRa.Rewards;
using Nethermind.Consensus.Rewards;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.AuRa.Test.Reward
{
    public class AuRaRewardCalculatorTests
    {
        private AuRaChainSpecEngineParameters _auraParameters = null!;
        private ITransactionProcessor _transactionProcessor = null!;
        private Block _block = null!;
        private static readonly AbiSignature<(Address[], ushort[])> RewardSignature = new AbiSignature("reward").With(AbiType.Array(AbiType.Address), AbiType.Array(AbiType.UInt16));
        private static readonly AbiSignature<(Address[], UInt256[])> RewardReturns = new AbiSignature().With(AbiType.Array(AbiType.Address), AbiType.Array(AbiType.UInt256));
        private Address _address10 = null!;
        private Address _address50 = null!;
        private Address _address150 = null!;

        [SetUp]
        public void SetUp()
        {
            _address10 = TestItem.AddressA;
            _address50 = TestItem.AddressB;
            _address150 = TestItem.AddressC;
            _auraParameters = new AuRaChainSpecEngineParameters()
            {
                BlockRewardContractAddress = _address10,
                BlockRewardContractTransition = 10,
                BlockReward = new SortedDictionary<ulong, UInt256>() { { 0, 200 } },
            };

            _transactionProcessor = Substitute.For<ITransactionProcessor>();

            _block = new Block(Build.A.BlockHeader.TestObject, new BlockBody());
        }

        [Test]
        public void constructor_throws_ArgumentNullException_on_null_auraParameters()
        {
            Action action = () => new AuRaRewardCalculator(null!, _transactionProcessor);
            Assert.That(action, Throws.TypeOf<ArgumentNullException>());
        }

        [Test]
        public void constructor_throws_ArgumentNullException_on_null_transactionProcessor()
        {
            Action action = () => new AuRaRewardCalculator(_auraParameters, null!);
            Assert.That(action, Throws.TypeOf<ArgumentNullException>());
        }

        [Test]
        public void constructor_throws_ArgumentException_on_BlockRewardContractTransition_higher_than_BlockRewardContractTransitions()
        {
            _auraParameters.BlockRewardContractTransitions = new Dictionary<ulong, Address>()
            {
                {2, Address.FromNumber(2)}
            };

            Action action = () => new AuRaRewardCalculator(_auraParameters, _transactionProcessor);
            Assert.That(action, Throws.TypeOf<ArgumentException>());
        }

        [TestCase(1ul, 200ul)]
        [TestCase(5ul, 200ul)]
        [TestCase(9ul, 200ul)]
        public void calculates_rewards_correctly_before_contract_transition(ulong blockNumber, ulong expectedReward)
        {
            _block.Header.Number = blockNumber;
            AuRaRewardCalculator calculator = new(_auraParameters, _transactionProcessor);
            BlockReward[] result = calculator.CalculateRewards(_block);
            Assert.That(result, Is.EquivalentTo(new[] { new BlockReward(_block.Beneficiary!, expectedReward) }).UsingPropertiesComparer());
        }

        [Test]
        public void calculates_rewards_correctly_for_genesis()
        {
            _block.Header.Number = 0;
            AuRaRewardCalculator calculator = new(_auraParameters, _transactionProcessor);
            BlockReward[] result = calculator.CalculateRewards(_block);
            Assert.That(result, Is.Empty);
        }

        [TestCase(10ul, 100ul)]
        [TestCase(15ul, 150ul)]
        public void calculates_rewards_correctly_after_contract_transition(ulong blockNumber, ulong expectedReward)
        {
            _block.Header.Number = blockNumber;
            BlockReward expected = new(_block.Beneficiary!, expectedReward, BlockRewardType.External);
            SetupBlockRewards(new Dictionary<Address, BlockReward[]>() { { _address10, new[] { expected } } });
            AuRaRewardCalculator calculator = new(_auraParameters, _transactionProcessor);
            BlockReward[] result = calculator.CalculateRewards(_block);
            Assert.That(result, Is.EquivalentTo(new[] { expected }).UsingPropertiesComparer());
        }

        public static IEnumerable SubsequentTransitionsTestCases
        {
            get
            {
                yield return new TestCaseData(10UL, 100ul, TestItem.AddressA);
                yield return new TestCaseData(50UL, 150ul, TestItem.AddressB);
                yield return new TestCaseData(150UL, 200ul, TestItem.AddressC);
            }
        }

        [TestCaseSource(nameof(SubsequentTransitionsTestCases))]
        public void calculates_rewards_correctly_after_subsequent_contract_transitions(ulong blockNumber, ulong expectedReward, Address address)
        {
            _auraParameters.BlockRewardContractTransitions = new Dictionary<ulong, Address>()
            {
                {50, _address50},
                {150, _address150}
            };
            _block.Header.Number = blockNumber;
            BlockReward expected = new(_block.Beneficiary!, expectedReward, BlockRewardType.External);
            SetupBlockRewards(new Dictionary<Address, BlockReward[]>() { { address, new[] { expected } } });
            AuRaRewardCalculator calculator = new(_auraParameters, _transactionProcessor);
            BlockReward[] result = calculator.CalculateRewards(_block);
            Assert.That(result, Is.EquivalentTo(new[] { expected }).UsingPropertiesComparer());
        }

        [TestCase(10ul, 100ul)]
        [TestCase(15ul, 150ul)]
        public void calculates_rewards_correctly_for_uncles(ulong blockNumber, ulong expectedReward)
        {
            _block.Header.Number = blockNumber;
            _block = _block.WithReplacedBody(new BlockBody(_block.Body.Transactions, new[]
            {
                 Build.A.BlockHeader.WithBeneficiary(TestItem.AddressB).WithNumber(blockNumber - 1).TestObject,
                 Build.A.BlockHeader.WithBeneficiary(TestItem.AddressD).WithNumber(blockNumber - 2).TestObject
            }));

            BlockReward[] expected = {
                new(_block.Beneficiary!, expectedReward, BlockRewardType.External),
                new(_block.Body.Uncles[0].Beneficiary!, expectedReward, BlockRewardType.External),
                new(_block.Body.Uncles[1].Beneficiary!, expectedReward, BlockRewardType.External),
            };

            SetupBlockRewards(new Dictionary<Address, BlockReward[]>() { { _address10, expected } });
            AuRaRewardCalculator calculator = new(_auraParameters, _transactionProcessor);
            BlockReward[] result = calculator.CalculateRewards(_block);
            Assert.That(result, Is.EquivalentTo(expected).UsingPropertiesComparer());
        }

        [Test]
        public void calculates_rewards_correctly_for_external_addresses()
        {
            _block.Header.Number = 10;
            _block = _block.WithReplacedBody(new BlockBody(_block.Body.Transactions, new[]
            {
                 Build.A.BlockHeader.WithBeneficiary(TestItem.Addresses[0]).WithNumber(9).TestObject,
                 Build.A.BlockHeader.WithBeneficiary(TestItem.Addresses[1]).WithNumber(8).TestObject
            }));

            BlockReward[] expected = {
                new(TestItem.AddressA, 1, BlockRewardType.External),
                new(TestItem.AddressB, 3, BlockRewardType.External),
                new(TestItem.AddressC, 5, BlockRewardType.External),
                new(TestItem.AddressD, 8, BlockRewardType.External),
            };

            SetupBlockRewards(new Dictionary<Address, BlockReward[]>() { { _address10, expected } });
            AuRaRewardCalculator calculator = new(_auraParameters, _transactionProcessor);
            BlockReward[] result = calculator.CalculateRewards(_block);
            Assert.That(result, Is.EquivalentTo(expected).UsingPropertiesComparer());
        }

        [Test]
        public void reward_contract_call_uses_the_given_gas_limit([Values] bool limited)
        {
            _block.Header.Number = 10;
            SetupBlockRewards(new Dictionary<Address, BlockReward[]>() { { _address10, [new BlockReward(_block.Beneficiary!, 100, BlockRewardType.External)] } });
            ulong gasLimit = 0;
            _transactionProcessor.When(x => x.Execute(Arg.Any<Transaction>(), Arg.Any<ITxTracer>()))
                .Do(args => gasLimit = args.Arg<Transaction>().GasLimit);

            AuRaRewardCalculator calculator = new(_auraParameters, _transactionProcessor, limited ? RewardContractGasLimit.Rpc : null);
            calculator.CalculateRewards(_block);

            Assert.That(gasLimit, Is.EqualTo(limited ? CallableContract.SystemTransactionGasLimit : CallableContract.UnlimitedGas));
        }

        private void SetupBlockRewards(IDictionary<Address, BlockReward[]> rewards) =>
            _transactionProcessor.When(x => x.Execute(
                    Arg.Is<Transaction>(t => CheckTransaction(t, rewards.Keys)),
                    Arg.Is<ITxTracer>(t => t is CallOutputTracer)))
                .Do(args =>
                {
                    Address? recipient = args.Arg<Transaction>().To;
                    args.Arg<ITxTracer>().MarkAsSuccess(
                        recipient!,
                        0,
                        EncodeRewards(rewards[recipient!]),
                        []);
                });

        private bool CheckTransaction(Transaction t, ICollection<Address> addresses) =>
            t.SenderAddress == Address.SystemUser
            && (t.To == _auraParameters.BlockRewardContractAddress || addresses.Contains(t.To!))
            && t.Data.Span.SequenceEqual(AbiCodec.Encode(RewardSignature, ExpectedRewardArgs()));

        // reward(benefactors, kind): the author has kind 0 and an uncle 100 + its distance.
        private (Address[], ushort[]) ExpectedRewardArgs() => (
            [_block.Beneficiary!, .. _block.Uncles.Select(static u => u.Beneficiary)!],
            [0, .. _block.Uncles.Select(u => (ushort)(100 + _block.Number - u.Number))]);

        private static byte[] EncodeRewards(params BlockReward[] rewards) =>
            AbiCodec.Encode(RewardReturns, (rewards.Select(static r => r.Address).ToArray(), rewards.Select(static r => r.Value).ToArray()));
    }
}
