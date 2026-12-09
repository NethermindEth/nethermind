// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Core.Specs;
using Nethermind.Logging;
using Nethermind.Specs;
using NUnit.Framework;

namespace Nethermind.Evm.Test
{
    [TestFixture]
    [Parallelizable(ParallelScope.Self)]
    public class InvalidOpcodeTests : VirtualMachineTestsBase
    {
        private static readonly Instruction[] FrontierInstructions =
        {
            Instruction.STOP, Instruction.ADD, Instruction.MUL, Instruction.SUB, Instruction.DIV, Instruction.SDIV,
            Instruction.MOD, Instruction.SMOD, Instruction.ADDMOD, Instruction.MULMOD, Instruction.EXP,
            Instruction.SIGNEXTEND, Instruction.LT, Instruction.GT, Instruction.SLT, Instruction.SGT,
            Instruction.EQ, Instruction.ISZERO, Instruction.AND, Instruction.OR, Instruction.XOR, Instruction.NOT,
            Instruction.BYTE, Instruction.KECCAK256, Instruction.ADDRESS, Instruction.BALANCE, Instruction.ORIGIN,
            Instruction.CALLER, Instruction.CALLVALUE, Instruction.CALLDATALOAD, Instruction.CALLDATASIZE,
            Instruction.CALLDATACOPY, Instruction.CODESIZE, Instruction.CODECOPY, Instruction.GASPRICE,
            Instruction.EXTCODESIZE, Instruction.EXTCODECOPY, Instruction.BLOCKHASH, Instruction.COINBASE,
            Instruction.TIMESTAMP, Instruction.NUMBER, Instruction.PREVRANDAO, Instruction.GASLIMIT,
            Instruction.POP, Instruction.MLOAD, Instruction.MSTORE, Instruction.MSTORE8, Instruction.SLOAD,
            Instruction.SSTORE, Instruction.JUMP, Instruction.JUMPI, Instruction.PC, Instruction.MSIZE,
            Instruction.GAS, Instruction.JUMPDEST, Instruction.PUSH1, Instruction.PUSH2, Instruction.PUSH3,
            Instruction.PUSH4, Instruction.PUSH5, Instruction.PUSH6, Instruction.PUSH7, Instruction.PUSH8,
            Instruction.PUSH9, Instruction.PUSH10, Instruction.PUSH11, Instruction.PUSH12, Instruction.PUSH13,
            Instruction.PUSH14, Instruction.PUSH15, Instruction.PUSH16, Instruction.PUSH17, Instruction.PUSH18,
            Instruction.PUSH19, Instruction.PUSH20, Instruction.PUSH21, Instruction.PUSH22, Instruction.PUSH23,
            Instruction.PUSH24, Instruction.PUSH25, Instruction.PUSH26, Instruction.PUSH27, Instruction.PUSH28,
            Instruction.PUSH29, Instruction.PUSH30, Instruction.PUSH31, Instruction.PUSH32, Instruction.DUP1,
            Instruction.DUP2, Instruction.DUP3, Instruction.DUP4, Instruction.DUP5, Instruction.DUP6,
            Instruction.DUP7, Instruction.DUP8, Instruction.DUP9, Instruction.DUP10, Instruction.DUP11,
            Instruction.DUP12, Instruction.DUP13, Instruction.DUP14, Instruction.DUP15, Instruction.DUP16,
            Instruction.SWAP1, Instruction.SWAP2, Instruction.SWAP3, Instruction.SWAP4, Instruction.SWAP5,
            Instruction.SWAP6, Instruction.SWAP7, Instruction.SWAP8, Instruction.SWAP9, Instruction.SWAP10,
            Instruction.SWAP11, Instruction.SWAP12, Instruction.SWAP13, Instruction.SWAP14, Instruction.SWAP15,
            Instruction.SWAP16, Instruction.LOG0, Instruction.LOG1, Instruction.LOG2, Instruction.LOG3,
            Instruction.LOG4, Instruction.CREATE, Instruction.CALL, Instruction.CALLCODE, Instruction.RETURN,
            Instruction.SELFDESTRUCT
        };

        private static readonly Instruction[] HomesteadInstructions =
            FrontierInstructions.Union(
                new[] { Instruction.DELEGATECALL }).ToArray();

        private static readonly Instruction[] ByzantiumInstructions =
            HomesteadInstructions.Union(
                new[]
                {
                    Instruction.REVERT, Instruction.STATICCALL, Instruction.RETURNDATACOPY,
                    Instruction.RETURNDATASIZE
                }).ToArray();

        private static readonly Instruction[] ConstantinopleFixInstructions =
            ByzantiumInstructions.Union(
                new[]
                {
                    Instruction.CREATE2, Instruction.EXTCODEHASH, Instruction.SHL, Instruction.SHR,
                    Instruction.SAR
                }).ToArray();

        private static readonly Instruction[] IstanbulInstructions =
            ConstantinopleFixInstructions.Union(
                new[] { Instruction.SELFBALANCE, Instruction.CHAINID }).ToArray();

        private static readonly Instruction[] LondonInstructions =
            IstanbulInstructions.Union(
                new Instruction[]
                {
                    Instruction.BASEFEE
                }
            ).ToArray();

        private static readonly Instruction[] ShanghaiInstructions =
            LondonInstructions.Union(
                new Instruction[]
                {
                    Instruction.PUSH0
                }
            ).ToArray();

        private static readonly Instruction[] CancunInstructions =
            ShanghaiInstructions.Union(
                new Instruction[]
                {
                    Instruction.TSTORE,
                    Instruction.TLOAD,
                    Instruction.MCOPY,
                    Instruction.BLOBHASH,
                    Instruction.BLOBBASEFEE
                }
            ).ToArray();

        private static readonly Instruction[] OsakaInstructions =
            CancunInstructions.Union(
                new Instruction[]
                {
                    Instruction.CLZ,
                }
            ).ToArray();

        private static readonly Instruction[] AmsterdamInstructions =
            OsakaInstructions.Union(
                new Instruction[]
                {
                    Instruction.SLOTNUM,
                    Instruction.SWAPN,
                    Instruction.DUPN,
                    Instruction.EXCHANGE,
                }
            ).ToArray();

        private readonly Dictionary<ForkActivation, Instruction[]> _validOpcodes
            = new()
            {
                {(ForkActivation)0, FrontierInstructions},
                {(ForkActivation)MainnetSpecProvider.HomesteadBlockNumber, HomesteadInstructions},
                {(ForkActivation)MainnetSpecProvider.SpuriousDragonBlockNumber, HomesteadInstructions},
                {(ForkActivation)MainnetSpecProvider.TangerineWhistleBlockNumber, HomesteadInstructions},
                {(ForkActivation)MainnetSpecProvider.ByzantiumBlockNumber, ByzantiumInstructions},
                {(ForkActivation)MainnetSpecProvider.ConstantinopleFixBlockNumber, ConstantinopleFixInstructions},
                {(ForkActivation)MainnetSpecProvider.IstanbulBlockNumber, IstanbulInstructions},
                {(ForkActivation)MainnetSpecProvider.MuirGlacierBlockNumber, IstanbulInstructions},
                {(ForkActivation)MainnetSpecProvider.BerlinBlockNumber, IstanbulInstructions},
                {(ForkActivation)MainnetSpecProvider.LondonBlockNumber, LondonInstructions},
                {MainnetSpecProvider.ShanghaiActivation, ShanghaiInstructions},
                {MainnetSpecProvider.CancunActivation, CancunInstructions},
                {MainnetSpecProvider.PragueActivation, CancunInstructions},
                {MainnetSpecProvider.OsakaActivation, OsakaInstructions},
                {MainnetSpecProvider.AmsterdamActivation, AmsterdamInstructions},
                {(long.MaxValue, ulong.MaxValue), AmsterdamInstructions}
            };

        private const string InvalidOpCodeErrorMessage = "BadInstruction";

        private ILogManager _logManager = LimboLogs.Instance;

        protected override ILogManager GetLogManager()
        {
            _logManager ??= new TestLogManager(LogLevel.Warn);
            return _logManager;
        }

        [TestCase(0UL)]
        [TestCase(MainnetSpecProvider.HomesteadBlockNumber)]
        [TestCase(MainnetSpecProvider.SpuriousDragonBlockNumber)]
        [TestCase(MainnetSpecProvider.TangerineWhistleBlockNumber)]
        [TestCase(MainnetSpecProvider.ByzantiumBlockNumber)]
        [TestCase(MainnetSpecProvider.IstanbulBlockNumber)]
        [TestCase(MainnetSpecProvider.ConstantinopleFixBlockNumber)]
        [TestCase(MainnetSpecProvider.MuirGlacierBlockNumber)]
        [TestCase(MainnetSpecProvider.BerlinBlockNumber)]
        [TestCase(MainnetSpecProvider.LondonBlockNumber)]
        [TestCase(MainnetSpecProvider.ParisBlockNumber + 1, MainnetSpecProvider.ShanghaiBlockTimestamp)]
        [TestCase(MainnetSpecProvider.ParisBlockNumber + 2, MainnetSpecProvider.CancunBlockTimestamp)]
        [TestCase(MainnetSpecProvider.ParisBlockNumber + 3, MainnetSpecProvider.PragueBlockTimestamp)]
        [TestCase(MainnetSpecProvider.ParisBlockNumber + 4, MainnetSpecProvider.OsakaBlockTimestamp)]
        [TestCase(MainnetSpecProvider.ParisBlockNumber + 7, MainnetSpecProvider.AmsterdamBlockTimestamp)]
        public void Test(ulong blockNumber, ulong? timestamp = null)
        {
            ILogger logger = _logManager.GetClassLogger<InvalidOpcodeTests>();
            Instruction[] validOpcodes = _validOpcodes[(blockNumber, timestamp)];
            for (int i = 0; i <= byte.MaxValue; i++)
            {
                logger.Info($"============ Testing opcode {i}==================");
                Instruction opcode = (Instruction)i;

                // Provide an in-range EIP-8024 immediate so the test checks opcode validity rather
                // than end-of-code immediate decoding or stack behavior.
                byte[] code = opcode is Instruction.DUPN or Instruction.SWAPN or Instruction.EXCHANGE
                    ? Prepare.EvmCode.Op((byte)i).Data(0x80).Done
                    : Prepare.EvmCode.Op((byte)i).Done;

                bool isValidOpcode = ((Instruction)i != Instruction.INVALID) && validOpcodes.Contains((Instruction)i);
                TestAllTracerWithOutput result = Execute((blockNumber, timestamp ?? 0), 1_000_000, code);

                if (isValidOpcode)
                {
                    Assert.That(result.Error, Is.Not.EqualTo(InvalidOpCodeErrorMessage), ((Instruction)i).ToString());
                }
                else
                {
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(result.Error, Is.EqualTo(InvalidOpCodeErrorMessage), ((Instruction)i).ToString());
                        Assert.That(result.StatusCode, Is.EqualTo(0), ((Instruction)i).ToString());
                    }
                }
            }
        }

        // Two names on one byte compile silently but let the later dispatch-table entry shadow the earlier one.
        [Test]
        public void Every_opcode_owns_a_distinct_byte()
        {
            Dictionary<Instruction, string> claimed = [];
            foreach (string name in Enum.GetNames<Instruction>())
            {
                if (name == nameof(Instruction.SETSELFDELEGATE)) continue;
                Instruction opcode = Enum.Parse<Instruction>(name);
                Assert.That(claimed.TryAdd(opcode, name), Is.True,
                    $"0x{(byte)opcode:x2} is claimed by both {claimed.GetValueOrDefault(opcode)} and {name}");
            }
        }
    }
}
