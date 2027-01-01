// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Frozen;
using System.Collections.Generic;
using Nethermind.Int256;

namespace Nethermind.Core.Specs
{
    /// <summary>
    /// https://github.com/ethereum/EIPs
    /// </summary>
    /// <remarks>Fork flags carry no default implementations, because no single default is safe: a
    /// root spec wants the new EIP off, while a forwarding one that inherited that default would
    /// report it off on a chain enabling it — a silent consensus divergence. Derive from
    /// <c>ReleaseSpec</c> (new flags off until set) or <see cref="ReleaseSpecDecorator"/> (new flags
    /// forwarded) to absorb added flags; implementing this interface directly opts into a compile
    /// error per added flag, which is the only signal that the choice was made deliberately. The
    /// exceptions are prototype EIPs no network schedules (<see cref="IReleaseSpec.IsEip4758Enabled"/>,
    /// <see cref="IReleaseSpec.IsEip8483Enabled"/>), which default to off so that specs outside this repository need
    /// no change for them; <see cref="ReleaseSpecDecorator"/> still forwards them.</remarks>
    public interface IReleaseSpec : IEip1559Spec, IReceiptSpec
    {
        public string Name { get; }
        long MaximumExtraDataSize { get; }
        long MaxCodeSize { get; }
        ulong MinGasLimit { get; }
        ulong MinHistoryRetentionEpochs { get; }
        ulong MinBalRetentionEpochs { get; }
        ulong GasLimitBoundDivisor { get; }
        UInt256 BlockReward { get; }
        ulong DifficultyBombDelay { get; }
        ulong DifficultyBoundDivisor { get; }
        ulong? FixedDifficulty { get; }
        int MaximumUncleCount { get; }

        /// <summary>
        /// ---
        /// In chainspec - Ethash.Duration
        /// </summary>
        bool IsTimeAdjustmentPostOlympic { get; }

        /// <summary>
        /// Homestead contract creation via transaction cost set to 21000 + 32000 (previously 21000)
        /// Failing init does not create an empty code contract
        /// Difficulty adjustment changed
        /// Transaction signature uniqueness (s-value has to be less or equal than than secp256k1n/2)
        /// </summary>
        bool IsEip2Enabled { get; }

        /// <summary>
        /// Homestead DELEGATECALL instruction added
        /// </summary>
        bool IsEip7Enabled { get; }

        /// <summary>
        /// Byzantium Change difficulty adjustment to target mean block time including uncles
        /// </summary>
        bool IsEip100Enabled { get; }

        /// <summary>
        /// Byzantium REVERT instruction in the Ethereum Virtual Machine
        /// ---
        /// in chainspec Ethash.Eip100bTransition
        /// </summary>
        bool IsEip140Enabled { get; }

        /// <summary>
        /// Tangerine Whistle Gas cost of IO operations increased
        /// </summary>
        bool IsEip150Enabled { get; }

        /// <summary>
        /// Spurious Dragon Chain ID in signatures (replay attack protection)
        /// </summary>
        bool IsEip155Enabled { get; }

        /// <summary>
        /// Spurious Dragon State clearing
        /// </summary>
        bool IsEip158Enabled { get; }

        /// <summary>
        /// Spurious Dragon EXP cost increase
        /// </summary>
        bool IsEip160Enabled { get; }

        /// <summary>
        /// Spurious Dragon Code size limit
        /// ---
        /// in chainspec MaxCodeSizeTransition
        /// </summary>
        bool IsEip170Enabled { get; }

        /// <summary>
        /// Byzantium Precompiled contracts for addition and scalar multiplication on the elliptic curve alt_bn128
        /// ---
        /// in chainspec in builtin accounts
        /// </summary>
        bool IsEip196Enabled { get; }

        /// <summary>
        /// Byzantium Precompiled contracts for optimal ate pairing check on the elliptic curve alt_bn128
        /// ---
        /// in chainspec in builtin accounts
        /// </summary>
        bool IsEip197Enabled { get; }

        /// <summary>
        /// Byzantium Precompiled contract for bigint modular exponentiation
        /// ---
        /// in chainspec in builtin accounts
        /// </summary>
        bool IsEip198Enabled { get; }

        /// <summary>
        /// Byzantium New opcodes: RETURNDATASIZE and RETURNDATACOPY
        /// </summary>
        bool IsEip211Enabled { get; }

        /// <summary>
        /// Byzantium New opcode STATICCALL
        /// </summary>
        bool IsEip214Enabled { get; }

        /// <summary>
        /// Byzantium Difficulty Bomb Delay and Block Reward Reduction
        /// ---
        /// in chainspec as DifficultyBombDelays
        /// </summary>
        bool IsEip649Enabled { get; }

        /// <summary>
        /// Constantinople SHL, SHR, SAR instructions
        /// </summary>
        bool IsEip145Enabled { get; }

        /// <summary>
        /// Constantinople Skinny CREATE2
        /// </summary>
        bool IsEip1014Enabled { get; }

        /// <summary>
        /// Constantinople EXTCODEHASH instructions
        /// </summary>
        bool IsEip1052Enabled { get; }

        /// <summary>
        /// Constantinople Net gas metering for SSTORE operations
        /// </summary>
        bool IsEip1283Enabled { get; }

        /// <summary>
        /// Constantinople Difficulty Bomb Delay and Block Reward Adjustment
        /// ---
        /// in chainspec as DifficultyBombDelays and BlockReward
        /// </summary>
        bool IsEip1234Enabled { get; }

        /// <summary>
        /// Istanbul ChainID opcode
        /// </summary>
        bool IsEip1344Enabled { get; }

        /// <summary>
        /// Istanbul transaction data gas cost reduction
        /// </summary>
        bool IsEip2028Enabled { get; }

        /// <summary>
        /// Istanbul Blake2F precompile
        /// </summary>
        bool IsEip152Enabled { get; }

        /// <summary>
        /// Istanbul alt_bn128 gas cost reduction
        /// </summary>
        bool IsEip1108Enabled { get; }

        /// <summary>
        /// Istanbul state opcodes gas cost increase
        /// </summary>
        bool IsEip1884Enabled { get; }

        /// <summary>
        /// Istanbul net-metered SSTORE
        /// </summary>
        bool IsEip2200Enabled { get; }

        /// <summary>
        /// Berlin BLS crypto precompiles
        /// </summary>
        bool IsEip2537Enabled { get; }

        /// <summary>
        /// Berlin MODEXP precompiles
        /// </summary>
        bool IsEip2565Enabled { get; }

        /// <summary>
        /// Berlin gas cost increases for state reading opcodes
        /// </summary>
        bool IsEip2929Enabled { get; }

        /// <summary>
        /// Berlin access lists
        /// </summary>
        bool IsEip2930Enabled { get; }

        /// <summary>
        /// Account for which EIP-158 state clearing should be ignored.
        /// </summary>
        /// <remarks>This is needed for SystemUser account compatibility with Parity on AuRa chains.</remarks>
        Address? Eip158IgnoredAccount => null;

        /// <summary>
        /// BaseFee opcode
        /// </summary>
        bool IsEip3198Enabled { get; }

        /// <summary>
        /// Reduction in refunds
        /// </summary>
        bool IsEip3529Enabled { get; }

        /// <summary>
        /// Reject new contracts starting with the 0xEF byte
        /// </summary>
        bool IsEip3541Enabled { get; }

        /// <summary>
        /// Reject transactions where senders have non-empty code hash
        /// </summary>
        bool IsEip3607Enabled { get; }

        /// <summary>
        /// Warm COINBASE
        /// </summary>
        bool IsEip3651Enabled { get; }

        /// <summary>
        /// Transient storage
        /// </summary>
        bool IsEip1153Enabled { get; }


        /// <summary>
        /// PUSH0 instruction
        /// </summary>
        bool IsEip3855Enabled { get; }

        /// <summary>
        /// MCOPY instruction
        /// </summary>
        bool IsEip5656Enabled { get; }

        /// <summary>
        /// EIP-3860: Limit and meter initcode
        /// </summary>
        bool IsEip3860Enabled { get; }

        /// <summary>
        /// Gets or sets a value indicating whether the
        /// <see href="https://eips.ethereum.org/EIPS/eip-4895">EIP-4895</see>
        /// validator withdrawals are enabled.
        /// </summary>
        bool IsEip4895Enabled { get; }

        /// <summary>
        /// Blob transactions
        /// </summary>
        bool IsEip4844Enabled { get; }

        /// <summary>
        /// Parent Beacon Block precompile
        /// </summary>
        bool IsEip4788Enabled { get; }
        Address? Eip4788ContractAddress { get; }


        /// <summary>
        /// EIP-6110: Supply validator deposits on chain
        /// </summary>
        bool IsEip6110Enabled { get; }
        Address? DepositContractAddress { get; }

        /// <summary>
        /// Execution layer triggerable exits
        /// </summary>
        bool IsEip7002Enabled { get; }
        Address? Eip7002ContractAddress { get; }


        /// <summary>
        /// EIP-7251: triggered consolidations
        /// </summary>
        bool IsEip7251Enabled { get; }
        Address? Eip7251ContractAddress { get; }


        /// <summary>
        /// Save historical block hashes in state
        /// </summary>
        bool IsEip2935Enabled { get; }

        /// <summary>
        /// Fetch blockHashes from the state for BLOCKHASH opCode
        /// </summary>
        bool IsEip7709Enabled { get; }
        Address? Eip2935ContractAddress { get; }

        /// <summary>
        /// EIP-2935 ring buffer size for historical block hash storage.
        /// Defaults to 8,191 blocks for Ethereum mainnet.
        /// </summary>
        public ulong Eip2935RingBufferSize { get; }

        /// <summary>
        /// SELFDESTRUCT only in same transaction
        /// </summary>
        bool IsEip6780Enabled { get; }

        /// <summary>
        /// EIP-8282: builder execution requests (builder deposit + builder exit predeploys).
        /// </summary>
        bool IsEip8282Enabled { get; }

        /// <summary>
        /// EIP-8483: post-quantum material registration requests (validator + builder registration predeploys).
        /// </summary>
        bool IsEip8483Enabled => false;
        /// <summary>The EIP-8483 validator registration predeploy; <c>null</c> while EIP-8483 is off.</summary>
        Address? Eip8483ValidatorContractAddress => null;
        /// <summary>The EIP-8483 builder registration predeploy; <c>null</c> while EIP-8483 is off.</summary>
        Address? Eip8483BuilderContractAddress => null;

        /// <summary>
        /// EIP-8141: frame transactions (abstract transaction validation, execution, and gas payment).
        /// </summary>
        bool IsEip8141Enabled { get; }

        /// <summary>
        /// EIP-8250: keyed nonces for frame transactions.
        /// </summary>
        bool IsEip8250Enabled { get; }

        /// <summary>
        /// EIP-8272: recent roots for frame transactions.
        /// </summary>
        bool IsEip8272Enabled { get; }

        /// <summary>
        /// EIP-7906: transaction outcome assertions.
        /// </summary>
        bool IsEip7906Enabled { get; }

        /// <summary>
        /// EIP-8151: ecRecover returns the recovered address only when its raw code is empty or an EIP-7702 delegation.
        /// </summary>
        bool IsEip8151Enabled { get; }

        /// <summary>
        /// EIP-7979: call and return opcodes (<c>CALLSUB</c>, <c>CALLDEST</c>, <c>RETURNSUB</c>) with a per-frame return stack.
        /// </summary>
        /// <remarks>Assumes EIP-8024 is active: a <c>CALLDEST</c> byte in a valid EIP-8024 immediate is never a destination.</remarks>
        bool IsEip7979Enabled { get; }

        /// <summary>
        /// EIP-8038: State-access gas cost update
        /// </summary>
        bool IsEip8038Enabled { get; }

        /// <summary>
        /// EIP-8024: Backward-compatible SWAPN, DUPN, EXCHANGE
        /// </summary>
        bool IsEip8024Enabled { get; }

        /// <summary>
        /// Transactions that allows code delegation for EOA
        /// </summary>
        bool IsEip7702Enabled { get; }

        /// <summary>
        /// Set upper bounds for MODEXP
        /// </summary>
        bool IsEip7823Enabled { get; }

        /// <summary>
        /// Blob base fee bounded by execution cost
        /// </summary>
        bool IsEip7918Enabled { get; }

        /// <summary>
        /// Blob base fee collection for Gnosis
        /// </summary>
        bool IsEip4844FeeCollectorEnabled { get; }

        /// <summary>
        /// SecP256r1 precompile
        /// </summary>
        bool IsRip7212Enabled { get; }
        bool IsEip7951Enabled { get; }

        /// <summary>
        ///  Increase call data cost
        /// </summary>
        bool IsEip7623Enabled { get; }

        /// <summary>
        ///  Transaction gas limit cap
        /// </summary>
        bool IsEip7825Enabled { get; }

        /// <summary>
        ///  Increase ModExp Gas Cost
        /// </summary>
        bool IsEip7883Enabled { get; }

        /// <summary>
        ///  RLP Execution Block Size Limit
        /// </summary>
        bool IsEip7934Enabled { get; }
        int Eip7934MaxRlpBlockSize { get; }

        /// <summary>
        ///  Increase Calldata Floor Cost
        /// </summary>
        bool IsEip7976Enabled { get; }

        /// <summary>
        /// Access List Token Floor Pricing
        /// </summary>
        bool IsEip7981Enabled { get; }

        /// <summary>
        /// EIP-8131: Unified Transaction Content Floor.
        /// </summary>
        /// <remarks>
        /// Replaces the EIP-7976 calldata floor and the EIP-7981 access-list surcharge with a flat 64 gas per content
        /// byte (calldata, access-list entries, authorizations and blob versioned hashes) at the floor.
        /// </remarks>
        bool IsEip8131Enabled { get; }

        /// <summary>
        /// EIP-8279: Block Access List Byte Floor.
        /// </summary>
        /// <remarks>
        /// Meters the bytes execution adds to the EIP-7928 block access list at 64 gas per byte into the transaction
        /// floor, checked against the gas limit before each insertion, and adds each authorization's worst-case block
        /// access list bytes to the static floor. Requires EIP-8131.
        /// </remarks>
        bool IsEip8279Enabled { get; }

        /// <summary>
        /// Should transactions be validated against chainId.
        /// </summary>
        /// <remarks>Backward compatibility for early Kovan blocks.</remarks>
        public bool ValidateChainId { get; }

        /// <summary>
        /// EIP-7780: Add blob schedule to EL config files
        /// </summary>
        public ulong TargetBlobCount { get; }
        public ulong MaxBlobCount { get; }
        public ulong MaxBlobsPerTx { get; }
        public ulong BlobBaseFeeUpdateFraction { get; }

        public ulong WithdrawalTimestamp { get; }

        public ulong Eip4844TransitionTimestamp { get; }

        public bool IsEip7594Enabled { get; }


        /// <summary>
        /// Gets a cached set of all precompiled contract addresses for this release specification.
        /// Chain-specific implementations can override this to include their own precompiled contracts.
        /// </summary>
        FrozenSet<AddressAsKey> Precompiles { get; }

        /// <summary>Whether <paramref name="address"/> names a precompile active at this fork.</summary>
        /// <param name="address">The call target to test.</param>
        /// <remarks>On the interface rather than beside it because the answer depends on the fork, so only
        /// the spec can hold a form of it faster than a set probe — a caller memoising one has to re-check
        /// which fork it belongs to on every call, which costs more than it saves. The default is the probe
        /// itself, so an implementation that has nothing better keeps today's behaviour.</remarks>
        bool IsPrecompile(Address address) => address.CouldBePrecompile() && Precompiles.Contains(address);

        /// <summary>
        /// EIP-7939 - CLZ - Count leading zeros instruction
        /// </summary>
        public bool IsEip7939Enabled { get; }

        /// <summary>
        /// EIP-7928: Block-Level Access Lists
        /// </summary>
        public bool IsEip7928Enabled { get; }
        bool BlockLevelAccessListsEnabled => IsEip7928Enabled;

        /// <summary>
        /// EIP-8037: Cost Per State Byte / State Size Limit.
        /// Two-dimensional gas metering for state growth control.
        /// </summary>
        public bool IsEip8037Enabled { get; }

        /// <summary>
        /// EIP-7708: ETH transfers and burns emit a log
        /// </summary>
        public bool IsEip7708Enabled { get; }

        /// <summary>
        /// EIP-7843: SLOTNUM opcode
        /// </summary>
        public bool IsEip7843Enabled { get; }

        /// <summary>
        /// EIP-7954: Increase Maximum Contract Size
        /// </summary>
        public bool IsEip7954Enabled { get; }

        /// <summary>
        /// EIP-8246: SELFDESTRUCT no longer burns ETH
        /// </summary>
        public bool IsEip8246Enabled { get; }

        /// <summary>
        /// EIP-8253: Bump nonce of zero-nonce storage accounts.
        /// </summary>
        /// <remarks>
        /// Irregular state transition at the fork block: each listed account gets nonce 1 before any
        /// pre-execution system call, so a later CREATE/CREATE2 to it fails the EIP-684 nonce check.
        /// </remarks>
        public bool IsEip8253Enabled { get; }

        /// <summary>The accounts the EIP-8253 transition sets to nonce 1, from the chain configuration; empty while EIP-8253 is disabled and when none are listed.</summary>
        IReadOnlyList<Address> Eip8253Accounts { get; }

        /// <summary>
        /// EIP-2780: Reduce intrinsic transaction gas (TX_BASE_COST) and reprice value-transfer
        /// and cold-account costs against actual state work.
        /// </summary>
        /// <remarks>Must be co-activated with EIP-7708: the value-transfer cost prices the transfer log.</remarks>
        public bool IsEip2780Enabled { get; }

        /// <summary>
        /// EIP-5920: PAY opcode (<c>0xfc</c>), transferring ether to an address without executing its code.
        /// </summary>
        /// <remarks>Requires EIP-2929 and EIP-7523; the opcode's access and new-account rules assume both.</remarks>
        public bool IsEip5920Enabled { get; }

        /// <summary>
        /// EIP-8563: KECCAKF1600 opcode (<c>0x21</c>), applying the Keccak-f[1600] permutation in place to 200 bytes of memory.
        /// </summary>
        public bool IsEip8563Enabled => false;

        /// <summary>
        /// leanPCS draft: MULFIELD opcode (<c>0x1f</c>), multiplying two elements of GF(2^192). No network activates it.
        /// </summary>
        public bool IsMulFieldEnabled => false;

        /// <summary>
        /// leanPCS draft: the <c>LEANPCS_VERIFIER</c> proof frame. No network activates it.
        /// </summary>
        /// <remarks>
        /// Unsafe to activate alone: a proof frame only checks that its PIOP contract returns the statement, not that the
        /// statement is true, so a false one is accepted until the block's aggregate proof (EIP-8288) covers it.
        /// </remarks>
        public bool IsLeanPcsEnabled => false;

        /// <summary>
        /// EIP-8360: TCREATE opcode, creating contracts whose code, nonce and storage exist only for one transaction.
        /// </summary>
        bool IsEip8360Enabled { get; }

        /// <summary>
        /// EIP-3298: Remove the SSTORE storage-clear refund and the EIP-3529 transaction refund cap.
        /// </summary>
        /// <remarks>
        /// Requires EIP-7778: removing the cap is only safe while block gas excludes refunds, otherwise uncapped
        /// refunds would let a block exceed its gas limit in work. Specified as a delta on EIP-8037 and EIP-8038;
        /// enabled without them, it still strikes whichever storage-clear refund and refund cap the spec would
        /// otherwise apply, and the pre-EIP-3529 SELFDESTRUCT refund, which no same-transaction charge bounds.
        /// </remarks>
        public bool IsEip3298Enabled { get; }

        /// <summary>
        /// EIP-7805: Inclusion lists
        /// </summary>
        bool IsEip7805Enabled { get; }

        /// <summary>
        /// EIP-8298: SETCODEFROM code reuse instruction
        /// </summary>
        public bool IsEip8298Enabled { get; }

        /// <summary>
        /// EIP-4758: Deactivate SELFDESTRUCT (SENDALL).
        /// </summary>
        /// <remarks>
        /// SELFDESTRUCT only moves the executing account's whole balance to the beneficiary and halts. It never
        /// destroys the account, removing the same-transaction deletion EIP-6780 kept and the EIP-8246 tombstone.
        /// </remarks>
        public bool IsEip4758Enabled => false;

        /// <summary>
        /// EIP-7851: code-controlled EOA delegation, the <c>SETSELFDELEGATE</c> opcode and the <c>0xef0101</c>
        /// ECDSA-disabled delegation indicator.
        /// </summary>
        /// <remarks>Requires EIP-7702, whose delegation indicator it extends.</remarks>
        public bool IsEip7851Enabled { get; }

        /// <summary>
        /// EIP-8565: the <c>VOUCH</c> instruction, which writes the vouch storage ecRecover then reads when the EIP-8151
        /// account code check rejects the recovered address.
        /// </summary>
        /// <remarks>Requires EIP-8151, whose ecRecover rule it extends.</remarks>
        public bool IsEip8565Enabled => false;

        /// <summary>
        /// Precomputed gas cost and refund constants derived from this spec.
        /// Values are cached per spec instance (singletons per fork) to avoid
        /// repeated interface dispatch on the EVM opcode hot path.
        /// </summary>
        SpecGasCosts GasCosts { get; }
    }
}
