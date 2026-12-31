// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Abi;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus;
using Nethermind.Consensus.AuRa;
using Nethermind.Consensus.AuRa.Contracts;
using Nethermind.Consensus.AuRa.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Specs.Forks;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Evm.State;

using NSubstitute;
using NUnit.Framework;
using BlockTree = Nethermind.Blockchain.BlockTree;
using System.Text.Json;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;

namespace Nethermind.AuRa.Test.Validators;

public class ContractBasedValidatorTests
{
    private IWorldState _stateProvider = null!;
    private ILogManager _logManager = null!;
    private AuRaParameters.Validator _validator = null!;
    private Block _block = null!;
    private BlockHeader _parentHeader = null!;
    private ITransactionProcessor _transactionProcessor = null!;
    private IAuRaBlockFinalizationManager _blockFinalizationManager = null!;
    private static readonly Address _contractAddress = Address.FromNumber(1000);
    private readonly (Address Sender, byte[] TransactionData) _getValidatorsData = (Address.Zero, AbiCodec.Encode(new AbiSignature("getValidators").With(), default));
    private readonly (Address Sender, byte[] TransactionData) _finalizeChangeData = (Address.SystemUser, AbiCodec.Encode(new AbiSignature("finalizeChange").With(), default));
    private Address[] _initialValidators = null!;
    private IBlockTree _blockTree = null!;
    private IReceiptStorage _receiptsStorage = null!;
    private IValidatorStore _validatorStore = null!;
    private IValidSealerStrategy _validSealerStrategy = null!;
    private IReadOnlyTxProcessorSource _readOnlyTxProcessorSource = null!;
    private ValidatorContract _validatorContract = null!;

    [SetUp]
    public void SetUp()
    {
        _validatorStore = new ValidatorStore(new MemDb());
        _validSealerStrategy = new ValidSealerStrategy();
        _stateProvider = Substitute.For<IWorldState>();
        _logManager = LimboLogs.Instance;
        _blockTree = Substitute.For<IBlockTree>();
        _blockFinalizationManager = Substitute.For<IAuRaBlockFinalizationManager>();
        _receiptsStorage = Substitute.For<IReceiptStorage>();
        _validator = new AuRaParameters.Validator()
        {
            Addresses = new[] { _contractAddress },
            ValidatorType = AuRaParameters.ValidatorType.Contract
        };
        _block = new Block(Build.A.BlockHeader.WithNumber(1).WithStateRoot(TestItem.KeccakA).WithAura(1, []).TestObject, new BlockBody());

        _transactionProcessor = Substitute.For<ITransactionProcessor>();
        _stateProvider.StateRoot.Returns(TestItem.KeccakA);
        _stateProvider.IsContract(_contractAddress).Returns(true);

        _readOnlyTxProcessorSource = Substitute.For<IReadOnlyTxProcessorSource>();
        _readOnlyTxProcessorSource.TryBuild(Arg.Any<BlockHeader>(), out Arg.Any<IReadOnlyTxProcessingScope?>()).Returns(call => call.Succeed(1, new ReadOnlyTxProcessingScope(
            _transactionProcessor,
            new Reactive.AnonymousDisposable(() => { }),
            _stateProvider)));
        _blockTree.Head.Returns(_block);

        _validatorContract = new ValidatorContract(_transactionProcessor, _contractAddress, _stateProvider, _readOnlyTxProcessorSource, new Signer(0, TestItem.PrivateKeyD, LimboLogs.Instance));
    }

    [TearDown]
    public void TearDown()
    {
        _blockFinalizationManager?.Dispose();
        _readOnlyTxProcessorSource?.Dispose();
    }

    [Test]
    public void throws_ArgumentNullException_on_empty_validatorStore()
    {
        Action act = () => new ContractBasedValidator(_validatorContract, _blockTree, _receiptsStorage, null!, _validSealerStrategy, _blockFinalizationManager, default, _logManager, 1);
        Assert.That(act, Throws.TypeOf<ArgumentNullException>());
    }

    [Test]
    public void throws_ArgumentNullException_on_empty_validSealerStrategy()
    {
        Action act = () => new ContractBasedValidator(_validatorContract, _blockTree, _receiptsStorage, _validatorStore, null!, _blockFinalizationManager, default, _logManager, 1);
        Assert.That(act, Throws.TypeOf<ArgumentNullException>());
    }

    [Test]
    public void throws_ArgumentNullException_on_empty_blockTree()
    {
        Action act = () => new ContractBasedValidator(_validatorContract, null!, _receiptsStorage, _validatorStore, _validSealerStrategy, _blockFinalizationManager, default, _logManager, 1);
        Assert.That(act, Throws.TypeOf<ArgumentNullException>());
    }

    [Test]
    public void throws_ArgumentNullException_on_empty_logManager()
    {
        Action act = () => new ContractBasedValidator(_validatorContract, _blockTree, _receiptsStorage, _validatorStore, _validSealerStrategy, _blockFinalizationManager, default, null!, 1);
        Assert.That(act, Throws.TypeOf<ArgumentNullException>());
    }

    [Test]
    public void Retry_at_initialization_loads_validators_from_the_retry_parent()
    {
        Block retry = Build.A.Block.WithParent(_block.Header).WithNumber(2).WithBeneficiary(TestItem.AddressC).WithAura(2, []).TestObject;
        Block refused = Build.A.Block.WithParent(retry.Header).WithNumber(3).WithBeneficiary(TestItem.AddressA).WithAura(3, []).TestObject;
        SetupInitialValidators(retry.Header, TestItem.AddressB);
        _blockTree.FindHeader(retry.Header.ParentHash!, BlockTreeLookupOptions.None, Arg.Any<ulong?>()).Returns(_block.Header);
        _blockTree.FindHeader(refused.Header.ParentHash!, BlockTreeLookupOptions.None, Arg.Any<ulong?>()).Returns(retry.Header);
        using ContractBasedValidator validator = new(_validatorContract, _blockTree, _receiptsStorage, _validatorStore,
            _validSealerStrategy, _blockFinalizationManager, _block.Header, _logManager, 2);

        Assert.That(() => validator.OnBlockProcessingStart(refused), Throws.TypeOf<InvalidBlockException>());
        _initialValidators = [TestItem.AddressC];
        validator.OnBlockProcessingStart(retry);

        Assert.That(_validatorStore.GetValidators(), Is.EqualTo(_initialValidators));
    }

    [Test]
    public void creates_system_account_on_start_block()
    {
        Address initialValidator = Address.FromNumber(2000);
        SetupInitialValidators(initialValidator);
        _block.Header.Beneficiary = initialValidator;
        ContractBasedValidator validator = new(_validatorContract, _blockTree, _receiptsStorage, _validatorStore, _validSealerStrategy, _blockFinalizationManager, default, _logManager, 1);

        validator.OnBlockProcessingStart(_block);

        _stateProvider.Received(1).CreateAccount(Address.SystemUser, UInt256.Zero);
        _stateProvider.Received(1).Commit(Homestead.Instance);
    }

    [Test]
    public void initializes_pendingValidators_from_db()
    {
        _validatorStore = Substitute.For<IValidatorStore>();

        ulong blockNumber = 10;
        Address[] validators = TestItem.Addresses.Take(10).ToArray();
        Hash256 blockHash = Keccak.Compute("Test");
        PendingValidators pendingValidators = new(blockNumber, blockHash, validators);
        _validatorStore.PendingValidators.Returns(pendingValidators);
        _blockTree.Head.Returns((Block?)null);

        IAuRaValidator validator = new ContractBasedValidator(_validatorContract, _blockTree, _receiptsStorage, _validatorStore, _validSealerStrategy, _blockFinalizationManager, default, _logManager, 1);

        _blockFinalizationManager.BlocksFinalized +=
            Raise.EventWith(new AuRaFinalizeEventArgs(_block.Header,
                Build.A.BlockHeader.WithNumber(blockNumber).WithHash(blockHash).TestObject));

        Assert.That(validator.Validators, Is.EqualTo(validators));
    }

    [Test]
    public void loads_initial_validators_from_contract([Values(1UL, 10UL)] ulong blockNumber)
    {
        Address initialValidator = TestItem.AddressA;
        Block block = Build.A.Block.WithParent(_parentHeader).WithNumber(blockNumber).WithBeneficiary(initialValidator).WithAura(1, []).TestObject;
        SetupInitialValidators(block.Header, initialValidator);
        ulong startBlockNumber = 1;
        ContractBasedValidator validator = new(_validatorContract, _blockTree, _receiptsStorage, _validatorStore, _validSealerStrategy, _blockFinalizationManager, _parentHeader, _logManager, startBlockNumber);

        bool finalizeChangeCalled = blockNumber == 1;

        if (!finalizeChangeCalled)
        {
            validator.Validators = new[] { TestItem.AddressD };
        }

        validator.OnBlockProcessingStart(block);

        // getValidators should have been called
        _transactionProcessor.Received()
            .CallAndRestore(
                Arg.Is<Transaction>(t => CheckTransaction(t, _getValidatorsData)),
                Arg.Is<ITxTracer>(t => t is CallOutputTracer));

        // finalizeChange should be called
        _transactionProcessor.Received(finalizeChangeCalled ? 1 : 0)
            .Execute(Arg.Is<Transaction>(t => CheckTransaction(t, _finalizeChangeData)),
                Arg.Is<ITxTracer>(t => t is CallOutputTracer));

        // initial validator should be true
        Address[] expectedValidators = { initialValidator };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(validator.Validators, Is.EqualTo(expectedValidators));
            Assert.That(_validatorStore.GetValidators(), Is.EqualTo(expectedValidators.AsEnumerable()));
        }
    }

    public static IEnumerable<TestCaseData> ConsecutiveInitiateChangeData
    {
        get
        {
            yield return new TestCaseData(new ConsecutiveInitiateChangeTestParameters
            {
                StartBlockNumber = 1,
                Reorganisations = new Dictionary<ulong, ConsecutiveInitiateChangeTestParameters.ChainInfo>()
                {
                    {
                        1, new ConsecutiveInitiateChangeTestParameters.ChainInfo()
                        {
                            BlockNumber = 1,
                            ExpectedFinalizationCount = 6,
                            NumberOfSteps = 30,
                            Validators =
                            [
                                new()
                                {
                                    Addresses = GenerateValidators(1),
                                    InitializeBlock = 0,
                                    FinalizeBlock = 0
                                },
                                new()
                                {
                                    Addresses = GenerateValidators(2),
                                    InitializeBlock = 3,
                                    FinalizeBlock = 3
                                },
                                new()
                                {
                                    Addresses = GenerateValidators(3),
                                    InitializeBlock = 6,
                                    FinalizeBlock = 7
                                },
                                new()
                                {
                                    Addresses = GenerateValidators(4),
                                    InitializeBlock = 10,
                                    FinalizeBlock = 11
                                },
                                new()
                                {
                                    Addresses = GenerateValidators(10),
                                    InitializeBlock = 15,
                                    FinalizeBlock = 17
                                },
                                new()
                                {
                                    Addresses = GenerateValidators(5),
                                    InitializeBlock = 20,
                                    FinalizeBlock = 25
                                },
                            ]
                        }
                    }
                },
                TestName = "consecutive_initiate_change_gets_finalized_and_switch_validators"
            })
            {
                TestName = "consecutive_initiate_change_gets_finalized_and_switch_validators"
            };

            yield return new TestCaseData(new ConsecutiveInitiateChangeTestParameters
            {
                StartBlockNumber = 1,
                Reorganisations = new Dictionary<ulong, ConsecutiveInitiateChangeTestParameters.ChainInfo>()
                {
                    {
                        1, new ConsecutiveInitiateChangeTestParameters.ChainInfo()
                        {
                            BlockNumber = 1,
                            ExpectedFinalizationCount = 4,
                            NumberOfSteps = 11,
                            Validators =
                            [
                                new()
                                {
                                    Addresses = GenerateValidators(1),
                                    InitializeBlock = 0,
                                    FinalizeBlock = 0
                                },
                                new()
                                {
                                    Addresses = GenerateValidators(5),
                                    InitializeBlock = 3,
                                    FinalizeBlock = 3
                                },
                                new()
                                {
                                    Addresses = GenerateValidators(2),
                                    InitializeBlock = 5,
                                    FinalizeBlock = 7
                                },
                                new()
                                {
                                    Addresses = GenerateValidators(20),
                                    InitializeBlock = 7,
                                    FinalizeBlock = Int32.MaxValue // IgnoredInitializeChange
                                },
                                new()
                                {
                                    Addresses = GenerateValidators(3),
                                    InitializeBlock = 9,
                                    FinalizeBlock = 10
                                },
                            ]
                        }
                    }
                },
                TestName = "consecutive_initiate_change_gets_finalized_ignoring_duplicate_initiate_change"
            })
            {
                TestName = "consecutive_initiate_change_gets_finalized_ignoring_duplicate_initiate_change"
            };

            yield return new TestCaseData(new ConsecutiveInitiateChangeTestParameters
            {
                StartBlockNumber = 1,
                Reorganisations = new Dictionary<ulong, ConsecutiveInitiateChangeTestParameters.ChainInfo>()
                {
                    {
                        1, new ConsecutiveInitiateChangeTestParameters.ChainInfo()
                        {
                            BlockNumber = 1,
                            ExpectedFinalizationCount = 2,
                            NumberOfSteps = 11,
                            Validators =
                            [
                                new()
                                {
                                    Addresses = GenerateValidators(1),
                                    InitializeBlock = 0,
                                    FinalizeBlock = 0
                                },
                                new()
                                {
                                    Addresses = GenerateValidators(5),
                                    InitializeBlock = 3,
                                    FinalizeBlock = 3
                                },
                                new()
                                    // this will not get finalized because of reorganisation
                                {
                                    Addresses = GenerateValidators(2),
                                    InitializeBlock = 5,
                                    FinalizeBlock = 7
                                },
                            ]
                        }
                    },
                    {
                        7, new ConsecutiveInitiateChangeTestParameters.ChainInfo()
                        {
                            BlockNumber = 5, //reorganisation to block 5 in order to invalidate last initiate change
                            ExpectedFinalizationCount = 0,
                            NumberOfSteps = 10,
                        }
                    }
                },
                TestName = "consecutive_initiate_change_reorganisation_ignores_reorganised_initiate_change"
            })
            {
                TestName = "consecutive_initiate_change_reorganisation_ignores_reorganised_initiate_change"
            };

            yield return new TestCaseData(new ConsecutiveInitiateChangeTestParameters
            {
                StartBlockNumber = 1,
                Reorganisations = new Dictionary<ulong, ConsecutiveInitiateChangeTestParameters.ChainInfo>()
                {
                    {
                        1, new ConsecutiveInitiateChangeTestParameters.ChainInfo()
                        {
                            BlockNumber = 1,
                            ExpectedFinalizationCount = 2,
                            NumberOfSteps = 11,
                            Validators =
                            [
                                new()
                                {
                                    Addresses = GenerateValidators(1),
                                    InitializeBlock = 0,
                                    FinalizeBlock = 0
                                },
                                new()
                                {
                                    Addresses = GenerateValidators(5),
                                    InitializeBlock = 3,
                                    FinalizeBlock = 3
                                },
                            ]
                        }
                    },
                    {
                        7, new ConsecutiveInitiateChangeTestParameters.ChainInfo()
                        {
                            BlockNumber = 6,
                            ExpectedFinalizationCount = 1,
                            NumberOfSteps = 10,
                            Validators =
                            [
                                new()
                                {
                                    Addresses = GenerateValidators(7),
                                    InitializeBlock = 8,
                                    FinalizeBlock = 10
                                }
                            ],
                        }
                    }
                },
                TestName = "consecutive_initiate_change_reorganisation_finalizes_after_reorganisation"
            })
            {
                TestName = "consecutive_initiate_change_reorganisation_finalizes_after_reorganisation"
            };

            yield return new TestCaseData(new ConsecutiveInitiateChangeTestParameters
            {
                StartBlockNumber = 1,
                Reorganisations = new Dictionary<ulong, ConsecutiveInitiateChangeTestParameters.ChainInfo>()
                {
                    {
                        1, new ConsecutiveInitiateChangeTestParameters.ChainInfo()
                        {
                            BlockNumber = 1,
                            ExpectedFinalizationCount = 2,
                            NumberOfSteps = 11,
                            Validators =
                            [
                                new()
                                {
                                    Addresses = GenerateValidators(1),
                                    InitializeBlock = 0,
                                    FinalizeBlock = 0
                                },
                                new()
                                {
                                    Addresses = GenerateValidators(5),
                                    InitializeBlock = 3,
                                    FinalizeBlock = 3
                                },
                                new()
                                {
                                    Addresses = GenerateValidators(2),
                                    InitializeBlock = 5,
                                    FinalizeBlock = 7
                                },
                            ]
                        }
                    },
                    {
                        7, new ConsecutiveInitiateChangeTestParameters.ChainInfo()
                        {
                            BlockNumber = 6, //reorganisation to block 6 in order to keep last initiate change
                            ExpectedFinalizationCount = 2,
                            NumberOfSteps = 10,
                            Validators =
                            [
                                new()
                                {
                                    Addresses = GenerateValidators(7),
                                    InitializeBlock = 10,
                                    FinalizeBlock = 11
                                }
                            ],
                        }
                    }
                },
                TestName = "consecutive_initiate_change_reorganisation_finalizes_not_reorganised_initiate_change",
            })
            {
                TestName = "consecutive_initiate_change_reorganisation_finalizes_not_reorganised_initiate_change",
            };
        }
    }

    [TestCaseSource(nameof(ConsecutiveInitiateChangeData))]
    public void consecutive_initiate_change_gets_finalized_and_switch_validators(ConsecutiveInitiateChangeTestParameters test)
    {
        Dictionary<ulong, ulong> hashSeeds = [];

        Address[] currentValidators = GenerateValidators(1);
        SetupInitialValidators(currentValidators);

        IAuRaValidator validator = new ContractBasedValidator(_validatorContract, _blockTree, _receiptsStorage, _validatorStore, _validSealerStrategy, _blockFinalizationManager, _blockTree.Head!.Header, _logManager, test.StartBlockNumber);

        test.TryDoReorganisations(test.StartBlockNumber, out _);
        for (uint i = 0; i < test.Current.NumberOfSteps; i++)
        {
            ulong blockNumber = test.Current.BlockNumber + i;

            if (test.TryDoReorganisations(blockNumber, out ConsecutiveInitiateChangeTestParameters.ChainInfo? lastChain))
            {
                ValidateFinalizationForChain(lastChain!);
                i = 0;
                blockNumber = test.Current.BlockNumber + i;
            }

            if (hashSeeds.TryGetValue(blockNumber, out ulong value))
                hashSeeds[blockNumber] = value + 1;
            else
                hashSeeds[blockNumber] = 0UL;

            _block.Header.Number = blockNumber;
            _block.Header.Beneficiary = currentValidators[blockNumber % (ulong)currentValidators.Length];
            _block.Header.RequireAuRa().AuRaStep = blockNumber;
            _block.Header.Hash = Keccak.Compute((blockNumber + hashSeeds[blockNumber]).ToString());
            _block.Header.ParentHash = blockNumber == test.StartBlockNumber
                ? Keccak.Zero
                : Keccak.Compute(((blockNumber - 1UL) + hashSeeds[blockNumber - 1UL]).ToString());

            TxReceipt[] txReceipts = test.GetReceipts(_block, _contractAddress, EncodeAddresses);

            Hash256? blockHashForClosure = _block.Hash;
            _receiptsStorage.Get(Arg.Is<Block>(b => b.Hash == blockHashForClosure)).Returns(txReceipts);

            _block.Header.Bloom = new Bloom(txReceipts.SelectMany(r => r.Logs!).ToArray());

            _blockTree.FindBlock(_block.Header.Hash, Arg.Any<BlockTreeLookupOptions>()).Returns(new Block(_block.Header.Clone()));

            Action preProcess = () => validator.OnBlockProcessingStart(_block);
            Assert.That(preProcess, Throws.Nothing, test.TestName);
            validator.OnBlockProcessingEnd(_block, txReceipts);
            ulong finalizedNumber = blockNumber - validator.Validators!.MinSealersForFinalization() + 1UL;
            _blockFinalizationManager.GetLastLevelFinalizedBy(_block.Header.Hash).Returns(finalizedNumber);
            _blockFinalizationManager.BlocksFinalized += Raise.EventWith(
                new AuRaFinalizeEventArgs(_block.Header, Build.A.BlockHeader.WithNumber(finalizedNumber)
                        .WithHash(Keccak.Compute((finalizedNumber + hashSeeds[finalizedNumber]).ToString())).TestObject));

            currentValidators = test.GetCurrentValidators(blockNumber)!;
            Assert.That(validator.Validators, Is.EqualTo(currentValidators), $"Validator address should be recognized in block {blockNumber}");
        }

        ValidateFinalizationForChain(test.Current);
    }

    [TestCase(8, 5, null)]
    [TestCase(7, 5, 7)]
    [TestCase(6, 5, 7)]
    [TestCase(5, 5, 7)]
    [TestCase(4, 4, 7)]
    [TestCase(2, 2, 4)]
    [TestCase(1, 1, 4)]
    [TestCase(1, 7, null)]
    public void nonconsecutive_non_producing_preProcess_loads_pending_validators_from_receipts(int lastLevelFinalized, int initialValidatorsIndex, int? expectedBlockValidators)
    {
        static IEnumerable<Block> GetAllBlocks(BlockTree bt)
        {

            Block? block = bt.FindBlock(bt.Head!.Hash, BlockTreeLookupOptions.None);
            while (block is not null)
            {
                yield return block;
                block = bt.FindBlock(block.ParentHash, BlockTreeLookupOptions.None);
            }
        }

        Address validators = TestItem.Addresses[initialValidatorsIndex * 10];
        PersistentReceiptStorage receiptStorage = TestPersistentReceiptStorage.Create();
        BlockTreeBuilder blockTreeBuilder = Build.A.BlockTree(MainnetSpecProvider.Instance)
            .WithTransactions(receiptStorage, delegate (Block block, Transaction transaction)
                {
                    byte i = 0;
                    return new[]
                    {
                            Build.A.LogEntry.WithAddress(_contractAddress)
                                .WithData(EncodeAddresses([TestItem.Addresses[block.Number * 10 + i++]]))
                                .WithTopics(ValidatorContract.InitiateChangeEvent.Hash, block.ParentHash!)
                                .TestObject
                    };
                })
            .OfChainLength(9, blockBeneficiaries: validators);

        BlockTree blockTree = blockTreeBuilder.TestObject;
        SetupInitialValidators(blockTree.Head?.Header, blockTree.FindHeader(blockTree.Head?.ParentHash, BlockTreeLookupOptions.None), validators);
        IAuRaValidator validator = new ContractBasedValidator(_validatorContract, blockTree, receiptStorage, _validatorStore, _validSealerStrategy, _blockFinalizationManager, _parentHeader, _logManager, 1);

        _blockFinalizationManager.GetLastLevelFinalizedBy(blockTree.Head!.ParentHash!).Returns((ulong)lastLevelFinalized);

        // The generic BlockTreeBuilder produces plain headers; AuRa always processes AuRaBlockHeaders.
        Block head = blockTree.FindBlock(blockTree.Head.Hash, BlockTreeLookupOptions.None)!;
        validator.OnBlockProcessingStart(head.WithReplacedHeader(AuRaBlockHeader.UpgradeFrom(head.Header)));

        PendingValidators? pendingValidators = null;
        if (expectedBlockValidators.HasValue)
        {
            Block block = GetAllBlocks(blockTree).First(b => b.Number == (ulong)expectedBlockValidators.Value);
            pendingValidators = new PendingValidators(block.Number, block.Hash!, new[] { TestItem.Addresses[block.Number * 10] });
        }

        Assert.That(_validatorStore.PendingValidators, Is.EqualTo(pendingValidators).UsingPropertiesComparer());
    }

    [Test]
    public void Block_with_incorrect_proposer_does_not_replace_pending_validators_of_the_main_chain()
    {
        Address validator = TestItem.Addresses[50];
        PersistentReceiptStorage receiptStorage = TestPersistentReceiptStorage.Create();
        BlockTree blockTree = Build.A.BlockTree(MainnetSpecProvider.Instance)
            .WithTransactions(receiptStorage, (block, _) =>
            [
                Build.A.LogEntry.WithAddress(_contractAddress)
                    .WithData(EncodeAddresses([TestItem.Addresses[block.Number * 10]]))
                    .WithTopics(ValidatorContract.InitiateChangeEvent.Hash, block.ParentHash!)
                    .TestObject
            ])
            .OfChainLength(9, blockBeneficiaries: validator)
            .TestObject;

        Block head = blockTree.FindBlock(blockTree.Head!.Hash, BlockTreeLookupOptions.None)!;
        Block signalBlock = blockTree.FindBlock(7, BlockTreeLookupOptions.None)!;
        Block forkParent = blockTree.FindBlock(3, BlockTreeLookupOptions.None)!;
        SetupInitialValidators(head.Header, blockTree.FindHeader(head.ParentHash, BlockTreeLookupOptions.None), validator);
        _blockFinalizationManager.GetLastLevelFinalizedBy(head.ParentHash!).Returns(7UL);
        _blockFinalizationManager.GetLastLevelFinalizedBy(head.Hash!).Returns(7UL);
        _blockFinalizationManager.GetLastLevelFinalizedBy(forkParent.Hash!).Returns(2UL);
        PendingValidators mainChainPendingValidators = new(signalBlock.Number, signalBlock.Hash!, [TestItem.Addresses[signalBlock.Number * 10]]);

        IAuRaValidator contractValidator = new ContractBasedValidator(_validatorContract, blockTree, receiptStorage, _validatorStore, _validSealerStrategy, _blockFinalizationManager, _parentHeader, _logManager, 1);
        contractValidator.OnBlockProcessingStart(head.WithReplacedHeader(AuRaBlockHeader.UpgradeFrom(head.Header)));
        Assert.That(_validatorStore.PendingValidators, Is.EqualTo(mainChainPendingValidators).UsingPropertiesComparer());

        // A side branch below the signal, sealed by an address that is not a validator.
        Block refused = Build.A.Block.WithHeader(Build.A.BlockHeader.WithParent(forkParent.Header).WithAura(100, []).WithBeneficiary(TestItem.AddressA).TestObject).TestObject;
        Assert.That(() => contractValidator.OnBlockProcessingStart(refused), Throws.TypeOf<InvalidBlockException>());
        Assert.That(_validatorStore.PendingValidators, Is.EqualTo(mainChainPendingValidators).UsingPropertiesComparer(),
            "a refused block must not write the pending validators of its branch to the store");

        Block next = Build.A.Block.WithHeader(Build.A.BlockHeader.WithParent(head.Header).WithAura(101, []).WithBeneficiary(validator).TestObject).TestObject;
        contractValidator.OnBlockProcessingStart(next);
        Assert.That(_validatorStore.PendingValidators, Is.EqualTo(mainChainPendingValidators).UsingPropertiesComparer());
    }

    private void ValidateFinalizationForChain(ConsecutiveInitiateChangeTestParameters.ChainInfo chain)
    {
        // finalizeChange should be called or not based on test spec
        _transactionProcessor.Received(chain.ExpectedFinalizationCount)
            .Execute(Arg.Is<Transaction>(t => CheckTransaction(t, _finalizeChangeData)),
                Arg.Is<ITxTracer>(t => t is CallOutputTracer));

        _transactionProcessor.ClearReceivedCalls();
    }

    private static Address[] GenerateValidators(int number) =>
        Enumerable.Range(1, number).Select(static i => Address.FromNumber((UInt256)i)).ToArray();

    private void SetupInitialValidators(params Address[] initialValidators) =>
        SetupInitialValidators(_block.Header, initialValidators);

    private void SetupInitialValidators(BlockHeader header, params Address[] initialValidators) =>
        SetupInitialValidators(header, null, initialValidators);

    private void SetupInitialValidators(BlockHeader? header, BlockHeader? parentHeader, params Address[] initialValidators)
    {
        _initialValidators = initialValidators;

        if (parentHeader is null)
        {
            parentHeader = _parentHeader = Build.A.BlockHeader.WithNumber(header!.Number - 1UL).TestObject;
            _blockTree.FindHeader(header.ParentHash!, BlockTreeLookupOptions.None, Arg.Any<ulong?>()).Returns(_parentHeader);
        }

        _transactionProcessor.When(x => x.CallAndRestore(
                Arg.Is<Transaction>(t => CheckTransaction(t, _getValidatorsData)),
                Arg.Is<ITxTracer>(t => t is CallOutputTracer)))
            .Do(args =>
                args.Arg<ITxTracer>().MarkAsSuccess(
                    args.Arg<Transaction>().To!,
                    0,
                    EncodeAddresses(_initialValidators),
                    []));
    }

    private static byte[] EncodeAddresses(Address[] addresses) => AbiCodec.Encode(ValidatorContract.InitiateChangeData, addresses);

    private bool CheckTransaction(Transaction t, (Address Sender, byte[] TransactionData) transactionInfo) =>
        t.SenderAddress == transactionInfo.Sender && t.To == _contractAddress && t.Data.Span.SequenceEqual(transactionInfo.TransactionData);

    public class ConsecutiveInitiateChangeTestParameters
    {
        private ChainInfo _last = null!;

        public ulong StartBlockNumber { get; set; }

        public ChainInfo Current { get; set; } = null!;

        public IDictionary<ulong, ChainInfo> Reorganisations { get; set; } = null!;

        public string TestName { get; set; } = null!;

        public override string ToString() => JsonSerializer.Serialize(this);

        public bool TryDoReorganisations(ulong blockNumber, out ChainInfo? last)
        {
            if (Reorganisations.TryGetValue(blockNumber, out ChainInfo? chainInfo))
            {
                _last = last = Current;
                Current = chainInfo;
                Reorganisations.Remove(blockNumber);
                return true;
            }

            last = null;
            return false;
        }

        public TxReceipt[] GetReceipts(Block block, Address contractAddress, Func<Address[], byte[]> dataFunc)
        {
            Address[]? validators = Current.Validators?.FirstOrDefault(v => v.InitializeBlock == (int)block.Number)?.Addresses;
            if (validators is null)
            {
                return [];
            }
            else
            {
                LogEntry[] logs = new[]
                {
                    new LogEntry(contractAddress,
                        dataFunc(validators),
                        new[] {ValidatorContract.InitiateChangeEvent.Hash, block.ParentHash!})
                };

                return new TxReceipt[]
                {
                    new()
                    {
                        Logs = logs,
                        Bloom = new Bloom(logs)
                    }
                };
            }
        }

        public Address[]? GetCurrentValidators(ulong blockNumber)
        {
            ValidatorsInfo? LastFinalizedInitChange(ChainInfo chainInfo, uint maxInitializeBlockNumber = int.MaxValue) =>
                chainInfo?.Validators?.LastOrDefault(v => v.FinalizeBlock <= (int)blockNumber && v.InitializeBlock < maxInitializeBlockNumber);

            ValidatorsInfo? finalizedInitChange = LastFinalizedInitChange(Current);
            ValidatorsInfo previousReorgFinalizedInitChange = LastFinalizedInitChange(_last, Current.BlockNumber)!;
            ValidatorsInfo? lastFinalizedInitChange = finalizedInitChange ?? previousReorgFinalizedInitChange;
            return lastFinalizedInitChange?.Addresses;
        }

        public class ValidatorsInfo
        {
            public Address[] Addresses { get; set; } = null!;

            public int InitializeBlock { get; set; }

            public int FinalizeBlock { get; set; }
        }

        public class ChainInfo
        {
            public uint BlockNumber { get; set; }
            public int NumberOfSteps { get; set; }
            public int ExpectedFinalizationCount { get; set; }
            public IList<ValidatorsInfo> Validators { get; set; } = null!;
        }
    }
}
