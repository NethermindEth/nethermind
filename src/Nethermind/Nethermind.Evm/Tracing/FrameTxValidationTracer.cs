// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Core.Precompiles;
using Nethermind.Core.Specs;
using Nethermind.Evm.State;
using Nethermind.Int256;

namespace Nethermind.Evm.Tracing;

/// <summary>Enforces the EIP-8141 validation-prefix opcode rules during mempool prefix simulation,
/// and captures the resolved payer.</summary>
/// <param name="timeout">Wall-clock bound on the simulation, or <see cref="TimeSpan.Zero"/> for none.</param>
/// <param name="timeProvider">The clock <paramref name="timeout"/> is measured against; the system clock by default.</param>
/// <param name="token">Cancels the simulation cooperatively; polled by the interpreter.</param>
/// <param name="preempt">Polled with <paramref name="token"/>; once it returns true the simulation stops and
/// <see cref="Preempted"/> stays set.</param>
/// <param name="maxCodeDependencies">The most distinct accounts <see cref="CodeDependencies"/> may hold; recording one
/// more violates the prefix.</param>
public sealed class FrameTxValidationTracer(
    Address sender,
    Address expiryVerifier,
    IReadOnlyStateProvider state,
    IReleaseSpec spec,
    TimeSpan timeout = default,
    TimeProvider? timeProvider = null,
    CancellationToken token = default,
    Func<bool>? preempt = null,
    ulong maxVerifyGas = Eip8141Constants.MaxVerifyGas,
    int maxCodeDependencies = int.MaxValue)
    : TxTracer, ITxTracer, IFrameTxReceiptTracer, IFrameTxPrefixTracer, IInstructionTracingFilter
{
    /// <summary>The opcodes that reach <see cref="StartOperation"/>; every other opcode runs untraced.</summary>
    /// <remarks>Must cover every opcode the <c>switch</c> in <see cref="StartOperation"/> handles, otherwise the rule for a missing opcode is silently skipped.
    /// <see cref="Instruction.SLOAD"/> is included only so <c>_inRecentRootCode</c> is current before <c>LoadOperationStorage</c> reads it.</remarks>
    public UInt256 InstructionMask => new(0x9C02_0000_0000_0000, 0x0000_0000_0430_0DBF, 0x0008_0080_0000_0000, 0xD477_0000_0000_0000);

    // Only the pool's expiry check needs Keccak. Verifier address lookups also run in guest dispatch.
    private static readonly ValueHash256 ExpiryVerifierCodeHash = ValueKeccak.Compute(Eip8141Constants.ExpiryVerifierCode);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    private readonly long _deadline = Deadline(timeProvider ?? TimeProvider.System, timeout);

    private static long Deadline(TimeProvider time, TimeSpan timeout) =>
        timeout > TimeSpan.Zero ? time.GetTimestamp() + (long)(timeout.TotalSeconds * time.TimestampFrequency) : 0;

    // Stack slots holding the current CALL*/EXTCODE* target and value operands, or -1. Set in StartOperation
    // and consumed in SetOperationStack, as the operands aren't available any earlier.
    private int _targetStackIndex = -1;
    private int _valueStackIndex = -1;
    private int _frameParamStackIndex = -1;

    /// <summary>Whether the current call target must be a precompile permitted in the pure context.</summary>
    private bool _requiresPureContextTarget;

    /// <summary>Whether the current opcode is a call rather than an <c>EXTCODE*</c>.</summary>
    private bool _isCall;

    /// <summary>Whether the current opcode is a <c>STATICCALL</c> that the code at the top level of the sender's <c>VERIFY</c> frame executes.</summary>
    private bool _isTopLevelStaticCall;

    /// <summary>Whether the current opcode is a <c>CALL</c> that the initcode of tx.sender executes, which may only target <c>KEYSTORE</c>.</summary>
    private bool _requiresKeystoreTarget;

    /// <summary>The <c>FRAMEPARAM</c> parameter <c>FRAMEPARAM_EXECUTION_GAS_USED</c>.</summary>
    private const ulong FrameParamExecutionGasUsed = 0x0A;

    /// <summary>Whether the executing frame is the prefix-opening deploy frame, the only one whose
    /// carve-outs let it write state.</summary>
    private bool _inDeployFrame;
    private bool _inExpiryFrame;
    private bool _inProofFrame;

    /// <summary>Whether the executing frame is the <c>VERIFY</c> frame of a sender that runs the default code.</summary>
    private bool _inSenderDefaultCodeFrame;

    /// <summary>Whether the executing frame is the <c>VERIFY</c> frame that targets tx.sender.</summary>
    private bool _inSenderVerifyFrame;

    /// <summary>Whether a Keystore call of the sender's <c>VERIFY</c> frame is still the code that runs.</summary>
    private bool _inKeystoreCall;

    /// <summary>The number of actions open when the running Keystore call opened; the call ends when that number is open again.</summary>
    private int _keystoreCallActionDepth;

    /// <summary>The number of actions reported and not yet ended in the executing frame.</summary>
    private int _actionDepth;

    /// <summary>Whether the current <c>STATICCALL</c> to <c>KEYSTORE</c> is a Keystore call by its address and waits for its action,
    /// which comes once the instruction has paid for the access.</summary>
    private bool _keystoreCallPending;

    /// <summary>Whether the open action is a precompile, which runs no code, so a revert of it is its failure.</summary>
    private bool _precompileActionOpen;

    private bool _frameMadeKeystoreCall;
    private bool _frameHadHalt;

    /// <summary>The distinct accounts other than precompiles that the Keystore calls of the executing frame called.</summary>
    private List<Address>? _keystoreCallees;

    private UInt256? _keystoreRowSlot;

    /// <summary>The counts slot and, if the input names an id, the row slot of tx.sender that the running <c>addSigner</c> call of the initcode may touch, or <c>null</c> outside such a call.</summary>
    private (UInt256 Counts, UInt256? Row)? _addSignerSlots;

    /// <summary>The number of prefix frames other than proof frames started so far.</summary>
    private int _prefixFrameIndex;

    /// <summary>Set between a CREATE2 and the creation frame it is expected to open.</summary>
    private bool _createPending;
    private bool _senderCreationOpen;

    /// <summary>The <c>RECENT_ROOT_ADDRESS</c> storage keys the executing EIP-8272 <c>recent_root_verify</c> frame
    /// derives from its tuples, or <c>null</c> outside one.</summary>
    /// <remarks>EIP-8272 public-mempool rule: the frame is a violation unless the fork is active and that address
    /// runs exactly <c>RECENT_ROOT_CODE</c>, since code needing neither permission would otherwise pass.</remarks>
    private HashSet<UInt256>? _recentRootKeys;

    /// <summary>Whether the current opcode runs <c>RECENT_ROOT_CODE</c> at the top level of a <c>recent_root_verify</c> frame.</summary>
    private bool _inRecentRootCode;

    public override bool IsTracingInstructions => true;
    public override bool IsTracingOpLevelStorage => true;
    public override bool IsTracingStack => true;
    public override bool IsTracingStackPushes => false;
    public override bool IsTracingReceipt => true;

    // Explicit: ITxTracer declares these as default members, so the mapping must be made on this type
    // for the interpreter (which polls through the interface) to see them.
    bool ITxTracer.IsCancelable => true;

    /// <inheritdoc/>
    /// <remarks>Polled by the interpreter every 1024 opcodes; aborting at the first violation denies a
    /// spammer the rest of the <c>MAX_VERIFY_GAS</c> budget per rejected transaction.</remarks>
    bool ITxTracer.IsCancelled => Violated || TimedOut || (_preempted = _preempted || preempt?.Invoke() == true) || token.IsCancellationRequested;

    /// <summary>True once the preemption callback asked the simulation to stop.</summary>
    public bool Preempted => _preempted;

    private bool _preempted;

    /// <summary>True once the wall-clock bound was reached; the transaction is then rejected, not cancelled.</summary>
    public bool TimedOut => _deadline != 0 && _time.GetTimestamp() > _deadline;

    // The VM reports the address a creation frame is entered at; recomputing it here would duplicate
    // CREATE2's initcode hashing for no gain.
    public override bool IsTracingActions => true;

    public bool Violated { get; private set; }

    /// <summary>The first violation recorded; later ones do not overwrite it.</summary>
    public string? ViolationReason { get; private set; }

    public Address? Payer { get; private set; }

    /// <summary>Whether a <c>VERIFY</c> frame of the prefix made a Keystore call, so that its result depends on the storage of <c>KEYSTORE</c>.</summary>
    public bool MadeKeystoreCall { get; private set; }

    public ulong MaxVerifyGas => maxVerifyGas;

    /// <summary>Accounts the prefix relied on whose code could change: EIP-7702 delegates of paymasters, EIP-8298
    /// targets reachable through DELEGATECALL or CALLCODE, and accounts EIP-8151 ecRecover returned.</summary>
    public IReadOnlyList<FrameTxCodeDependency> CodeDependencies => _codeDependencies ?? (IReadOnlyList<FrameTxCodeDependency>)[];

    private List<FrameTxCodeDependency>? _codeDependencies;

    void IFrameTxPrefixTracer.StartPrefixFrame(TxFrame frame, bool isDeployFrame, Address target)
    {
        SettleCreate();
        if (_inDeployFrame && frame.Mode == FrameMode.Verify && target == sender) CheckDeployedDelegate();
        _inDeployFrame = isDeployFrame;
        _senderCreationOpen = false;
        _recentRootKeys = null;
        if (FrameTxValidation.IsRecentRootVerifyFrame(frame))
        {
            if (!spec.IsEip8272Enabled || state.GetCodeHash(Eip8272Constants.RecentRootAddress) != Eip8272Constants.RecentRootCodeHash)
            {
                Violate("recent_root_verify frame without RECENT_ROOT_CODE at RECENT_ROOT_ADDRESS");
            }
            else
            {
                _recentRootKeys = RecentRootKeys(frame.Data.Span);
            }
        }

        _inProofFrame = frame.IsProof;
        _inKeystoreCall = false;
        _keystoreRowSlot = null;
        _addSignerSlots = null;
        _actionDepth = 0;
        _keystoreCallPending = false;
        _precompileActionOpen = false;
        _frameMadeKeystoreCall = false;
        _frameHadHalt = false;
        _keystoreCallees = null;
        _inSenderVerifyFrame = frame.Mode == FrameMode.Verify && target == sender;
        _inSenderDefaultCodeFrame = _inSenderVerifyFrame && spec.IsEip8141Enabled
            && Eip8141Constants.IsDelegatedToDefaultAccount(state.GetCodeSpan(sender));
        _inExpiryFrame = !frame.IsProof && _prefixFrameIndex++ == 0 && !isDeployFrame && target == expiryVerifier;

        // The processor dispatches a verifier rather than an opcode, so it never meets the CALL* rule below,
        // and it is the one arbitrary address the prefix executes. A delegated verifier is mutable by its
        // authority, which is the dependency that rule exists to close. A protocol verifier runs no code.
        bool runsVerifierCode = frame.IsProof && !Eip8141Constants.IsProtocolVerifier(target);
        if (isDeployFrame && state.GetCodeHash(target) != Eip7997Constants.FactoryCodeHash)
        {
            Violate($"deploy frame target {target} does not hold the EIP-7997 factory code");
        }
        else if (runsVerifierCode && IsForbiddenCallTarget(target))
        {
            Violate($"proof frame verifier {target} is neither a precompile nor an undelegated contract");
        }
        else if (runsVerifierCode && HasMutableCode(target))
        {
            Violate($"proof frame verifier {target} has mutable code");
        }
        else if (!isDeployFrame && target != sender && !spec.IsPrecompile(target))
        {
            CheckPrefixFrameTarget(target, isPayFrame: frame.Mode == FrameMode.Verify && (frame.Flags & FrameFlags.ApprovePayment) != 0);
        }
    }

    /// <summary>EIP-8141 public-mempool rule: a deploy frame may leave tx.sender with an EIP-7851 delegation only to the default
    /// code or to an existing contract that is neither a precompile nor delegated.</summary>
    /// <remarks>The delegate exists only in the simulation, so the pool cannot find it at head: like a paymaster's delegate it must
    /// satisfy the EIP-8298 mutability rule, and is recorded in <see cref="CodeDependencies"/> when it can change its code by delegating.</remarks>
    private void CheckDeployedDelegate()
    {
        ReadOnlySpan<byte> code = state.GetCodeSpan(sender);
        if (!Eip7851Constants.IsEcdsaDisabledDelegatedCode(code)) return;

        Address delegateAddress = new(code[Eip7702Constants.DelegationHeaderLength..]);
        if (delegateAddress == Eip8141Constants.DefaultAccountAddress) return;

        if (spec.IsPrecompile(delegateAddress) || !state.IsContract(delegateAddress) || Eip7851Constants.IsAnyDelegatedCode(state.GetCodeSpan(delegateAddress)))
        {
            Violate($"deploy frame delegated tx.sender to {delegateAddress}, which is not an undelegated contract");
        }
        else if (HasMutableCode(delegateAddress))
        {
            Violate($"deploy frame delegated tx.sender to {delegateAddress}, which has mutable code");
        }
    }

    /// <summary>Applies the CALL* target rules to a prefix frame target other than tx.sender or a precompile.</summary>
    /// <remarks>
    /// A codeless EOA or an account delegated to the default code may run default verify code, which reads only the
    /// target's own key slots, tracked with the payer's account. A paymaster may be an EIP-7702 delegated account: it then runs
    /// its delegate under the EIP-8141 paymaster cap, so the delegate must be an undelegated contract satisfying the
    /// EIP-8298 mutability rule, and is recorded in <see cref="CodeDependencies"/>. Any other target must not be delegated.
    /// </remarks>
    /// <param name="isPayFrame">Whether <paramref name="target"/> is the paymaster of a pay frame.</param>
    private void CheckPrefixFrameTarget(Address target, bool isPayFrame)
    {
        ValueHash256 codeHash = state.GetCodeHash(target);
        if (codeHash == ValueKeccak.OfAnEmptyString) return;
        if (spec.IsEip8141Enabled && Eip8141Constants.IsDelegatedToDefaultAccount(state.GetCodeSpan(in codeHash))) return;

        if (!spec.IsEip7702Enabled || !ICodeInfoRepository.TryGetDelegatedAddress(state.GetCodeSpan(in codeHash), out Address? delegateAddress))
        {
            if (HasMutableCode(target, codeHash)) Violate($"prefix frame target {target} has mutable code");
            return;
        }

        if (!isPayFrame)
        {
            Violate($"prefix frame target {target} is a delegated account");
            return;
        }

        ValueHash256 delegateCodeHash = state.GetCodeHash(delegateAddress);
        if (spec.IsPrecompile(delegateAddress) || delegateCodeHash == ValueKeccak.OfAnEmptyString || state.IsDelegatedCode(in delegateCodeHash))
        {
            Violate($"prefix frame target {target} delegate {delegateAddress} is not an undelegated contract");
        }
        else if (GetCodeMutability(delegateAddress, delegateCodeHash) == CodeMutability.Direct)
        {
            Violate($"prefix frame target {target} delegate {delegateAddress} has mutable code");
        }
        else if (delegateAddress != sender)
        {
            AddCodeDependency(delegateAddress, delegateCodeHash);
        }
    }

    public override void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env)
    {
        _targetStackIndex = -1;
        _valueStackIndex = -1;
        _frameParamStackIndex = -1;
        _requiresPureContextTarget = false;
        _isCall = false;
        _isTopLevelStaticCall = false;
        _requiresKeystoreTarget = false;
        SettleCreate();
        if (Violated) return;

        _inRecentRootCode = _recentRootKeys is not null && env.CallDepth == 0 && env.ExecutingAccount == Eip8272Constants.RecentRootAddress;

        switch (opcode)
        {
            case Instruction.GAS:
                // A proof frame's gas depends only on the transaction.
                if (_inProofFrame) break;

                // Permitted only immediately before a *CALL, the gas-forwarding idiom that adds no
                // mempool dependency. GAS has no immediate, so the next opcode is the byte at pc + 1.
                ReadOnlySpan<byte> code = env.CodeInfo.CodeSpan;
                int next = pc + 1;
                if (IsSenderInitCode(env) || _inKeystoreCall)
                {
                    bool beforePermittedCall = next < code.Length
                        && ((Instruction)code[next] == Instruction.STATICCALL || (!_inKeystoreCall && (Instruction)code[next] == Instruction.CALL));
                    if (!beforePermittedCall)
                    {
                        Violate(_inKeystoreCall
                            ? "GAS not immediately followed by a STATICCALL in the call to the Keystore"
                            : "GAS not immediately followed by a CALL or STATICCALL in the initcode of tx.sender");
                    }
                }
                else if (next >= code.Length || !IsCall((Instruction)code[next]))
                {
                    Violate("GAS not immediately followed by a call");
                }
                break;
            case Instruction.TIMESTAMP:
                // EIP-8141 permits TIMESTAMP only in the leading canonical expiry frame.
                if (!_inExpiryFrame || env.CallDepth != 0
                    || state.GetCodeHash(expiryVerifier) != ExpiryVerifierCodeHash)
                {
                    Violate("banned opcode TIMESTAMP in validation prefix");
                }
                break;
            case Instruction.SLOTNUM:
                if (!_inRecentRootCode) Violate($"banned opcode {opcode} in validation prefix");
                break;
            case Instruction.CALL or Instruction.CALLCODE or Instruction.DELEGATECALL or Instruction.EXTCODESIZE or Instruction.EXTCODECOPY or Instruction.EXTCODEHASH when _inKeystoreCall:
                Violate($"{opcode} in the call to the Keystore");
                break;
            case Instruction.CALL when IsSenderInitCode(env):
                _targetStackIndex = 1;
                _valueStackIndex = 2;
                _requiresKeystoreTarget = true;
                break;
            case Instruction.CALLCODE or Instruction.DELEGATECALL or Instruction.EXTCODESIZE or Instruction.EXTCODECOPY or Instruction.EXTCODEHASH or Instruction.CREATE2 when IsSenderInitCode(env):
                Violate($"{opcode} in the initcode of tx.sender");
                break;
            case Instruction.STATICCALL when IsSenderInitCode(env):
                _targetStackIndex = 1;
                _requiresPureContextTarget = true;
                break;
            case Instruction.FRAMEPARAM when IsSenderInitCode(env) || _inKeystoreCall:
                _frameParamStackIndex = 1;
                break;
            case Instruction.CALL:
            case Instruction.CALLCODE:
                _targetStackIndex = 1; // [gas, address, value, ...]
                _valueStackIndex = 2;
                _isCall = true;
                break;
            case Instruction.DELEGATECALL:
                _targetStackIndex = 1; // [gas, address, ...]
                _isCall = true;
                break;
            case Instruction.STATICCALL:
                _targetStackIndex = 1;
                _isCall = true;
                _isTopLevelStaticCall = _inSenderVerifyFrame && env.CallDepth == 0;
                break;
            case Instruction.EXTCODESIZE:
            case Instruction.EXTCODEHASH:
            case Instruction.EXTCODECOPY:
                _targetStackIndex = 0; // [address, ...]
                break;
            case Instruction.GASPRICE:
            case Instruction.BLOCKHASH:
            case Instruction.COINBASE:
            case Instruction.NUMBER:
            case Instruction.PREVRANDAO:
            case Instruction.GASLIMIT:
            case Instruction.BASEFEE:
            case Instruction.BLOBBASEFEE:
            case Instruction.INVALID:
            case Instruction.SELFDESTRUCT:
            case Instruction.PAY when spec.IsEip5920Enabled:
            case Instruction.BALANCE:
            case Instruction.SELFBALANCE:
                Violate($"banned opcode {opcode} in validation prefix");
                break;
            // EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE
            // case Instruction.SETCODEFROM when spec.IsEip8298Enabled:
            //     Violate($"banned opcode {opcode} in validation prefix");
            //     break;
            case Instruction.SETSELFDELEGATE when spec.IsEip7851Enabled:
                if (!_inDeployFrame || !_senderCreationOpen || env.ExecutingAccount != sender) Violate($"banned opcode {opcode} in validation prefix");
                break;
            case Instruction.CREATE:
                // Its address is f(factory, factory.nonce), which any third party can move by making the
                // factory create again; only CREATE2 makes the deployment a pure function of the transaction.
                Violate($"banned opcode {opcode} in validation prefix");
                break;
            case Instruction.TCREATE when spec.IsEip8360Enabled:
                // EIP-8360: never installs code at tx.sender, the one creation the prefix admits.
                Violate($"banned opcode {opcode} in validation prefix");
                break;
            case Instruction.CREATE2:
                // Allowed only in the deploy frame, and only to install code at tx.sender; the address is
                // checked when the creation frame opens. Slot 0 is the endowment, banned as a funded CALL is.
                if (!_inDeployFrame)
                {
                    Violate($"banned opcode {opcode} in validation prefix");
                    break;
                }

                _valueStackIndex = 0;
                _createPending = true;
                break;
            case Instruction.SSTORE:
                // Allowed only in the deploy frame; SetOperationStorage confines it to tx.sender.
                if (!_inDeployFrame) Violate($"banned opcode {opcode} in validation prefix");
                break;
        }
    }

    public override void SetOperationStack(TraceStack stack)
    {
        int index = _targetStackIndex;
        int valueIndex = _valueStackIndex;
        int frameParamIndex = _frameParamStackIndex;
        bool requiresPureContextTarget = _requiresPureContextTarget;
        bool requiresKeystoreTarget = _requiresKeystoreTarget;
        bool isCall = _isCall;
        bool isTopLevelStaticCall = _isTopLevelStaticCall;
        _targetStackIndex = -1;
        _valueStackIndex = -1;
        _frameParamStackIndex = -1;
        _requiresPureContextTarget = false;
        _requiresKeystoreTarget = false;
        _isCall = false;
        _isTopLevelStaticCall = false;
        if (Violated) return;

        if (frameParamIndex >= 0 && stack.Count > frameParamIndex && stack.PeekUInt256(frameParamIndex) == FrameParamExecutionGasUsed)
        {
            Violate(_inKeystoreCall ? "FRAMEPARAM_EXECUTION_GAS_USED in the call to the Keystore" : "FRAMEPARAM_EXECUTION_GAS_USED in the initcode of tx.sender");
            return;
        }

        if (index >= 0)
        {
            // A malformed stack faults the frame and rejects the prefix anyway; skip classification.
            if (stack.Count <= index) return;

            Address target = stack.PeekAddress(index);
            if (requiresKeystoreTarget)
            {
                if (target != Eip8141Constants.KeystoreAddress) Violate("CALL in the initcode of tx.sender");
                else if (IsValueCarrying(stack, valueIndex)) Violate("value-carrying CALL in validation prefix");
                else _keystoreCallPending = true;
                return;
            }

            if (requiresPureContextTarget)
            {
                if (target == Eip8141Constants.KeystoreAddress)
                {
                    _keystoreCallPending = true;
                    return;
                }

                if (!IsPureContextPrecompile(target)) Violate($"STATICCALL in the initcode of tx.sender to {target}, which is not a precompile permitted in the pure context");
                return;
            }

            if (_addSignerSlots is not null)
            {
                Violate("STATICCALL in the addSigner call to the Keystore");
                return;
            }

            if (_inKeystoreCall)
            {
                CheckKeystoreCallTarget(target);
                return;
            }

            if (isCall && _inSenderVerifyFrame && target == Eip8141Constants.KeystoreAddress)
            {
                if (isTopLevelStaticCall) _keystoreCallPending = true;
                else Violate("call to KEYSTORE that is not a STATICCALL by the code at the top level of the VERIFY frame of tx.sender");
                return;
            }

            if (IsForbiddenCallTarget(target))
            {
                Violate($"CALL*/EXTCODE* to disallowed target {target} in validation prefix");
                return;
            }

            if (HasMutableCode(target))
            {
                Violate($"CALL*/EXTCODE* target {target} has mutable code in validation prefix");
                return;
            }
        }

        // A funded call or create executes or pushes zero on the caller's balance alone, which is the same
        // one-bit dependency on unindexed state that the BALANCE ban closes; the transfer itself is also a
        // write neither deploy-frame carve-out covers.
        if (IsValueCarrying(stack, valueIndex))
        {
            Violate(index < 0
                ? "endowed CREATE2 in validation prefix"
                : "value-carrying CALL in validation prefix");
        }
    }

    private static bool IsValueCarrying(TraceStack stack, int valueIndex) =>
        valueIndex >= 0 && stack.Count > valueIndex && !stack.PeekUInt256(valueIndex).IsZero;

    public override void LoadOperationStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> value)
    {
        if (_inKeystoreCall)
        {
            if (address != Eip8141Constants.KeystoreAddress)
            {
                Violate($"SLOAD by {address} in the call to the Keystore");
            }
            else if (_addSignerSlots is { } addSignerSlots)
            {
                if (!IsAddSignerSlot(addSignerSlots, storageIndex)) Violate("KEYSTORE read more than the counts and the row of tx.sender in the addSigner call");
            }
            else if (_inSenderDefaultCodeFrame || _inDeployFrame)
            {
                _keystoreRowSlot ??= storageIndex;
                if (_keystoreRowSlot != storageIndex) Violate("KEYSTORE read more than the one row of tx.sender");
            }

            return;
        }

        // SLOAD may read only tx.sender storage, including transitively via CALL*/DELEGATECALL.
        if (!Violated && address != sender && !IsRecentRootKeyRead(address, storageIndex)) Violate("SLOAD outside tx.sender storage");
    }

    public override void SetOperationStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> newValue, ReadOnlySpan<byte> currentValue)
    {
        // The carve-out is the deploy frame's alone, and covers tx.sender's storage only. Every other prefix
        // frame is static, so this is belt-and-braces -- but that is an invariant held in another file.
        if (Violated) return;

        if (_addSignerSlots is { } addSignerSlots && address == Eip8141Constants.KeystoreAddress)
        {
            if (!IsAddSignerSlot(addSignerSlots, storageIndex)) Violate("KEYSTORE wrote more than the counts and the row of tx.sender in the addSigner call");
        }
        else if (!_inDeployFrame || address != sender)
        {
            Violate("SSTORE outside tx.sender storage");
        }
    }

    public override void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input, ExecutionType callType, bool isPrecompileCall = false)
    {
        bool keystoreCallPending = _keystoreCallPending;
        _keystoreCallPending = false;
        if (keystoreCallPending)
        {
            ReadOnlyMemory<byte> naturalInput = EvmPooledMemory.IsSwizzled ? SwizzledMemory.ToNatural(input) : input;
            if (_inDeployFrame) OpenDeployFrameKeystoreCall(callType, naturalInput.Span);
            else if (Eip8141DefaultCode.IsKeystoreViewCall(naturalInput.Span, sender)) OpenKeystoreCall();
            else Violate("STATICCALL to KEYSTORE whose input is not a view call about tx.sender");
        }
        else if (_inSenderDefaultCodeFrame && !_inKeystoreCall && to == Eip8141Constants.KeystoreAddress && from == sender && callType == ExecutionType.STATICCALL)
        {
            OpenKeystoreCall();
        }
        else if (_inKeystoreCall && !Violated && !isPrecompileCall && !spec.IsPrecompile(to))
        {
            CheckKeystoreCallee(to);
        }

        _precompileActionOpen = isPrecompileCall;
        _actionDepth++;

        if (!callType.IsAnyCreate()) return;

        _createPending = false;
        if (to == sender) _senderCreationOpen = true;
        // The carve-out covers code installed at tx.sender only; a contract deployed anywhere else is a
        // state write whose result the prefix would silently depend on.
        if (!Violated && to != sender) Violate("CREATE outside tx.sender");
    }

    public override void ReportActionEnd(ulong gas, ReadOnlyMemory<byte> output)
    {
        EndAction();
        SettleCreate();
    }

    public override void ReportActionEnd(ulong gas, Address deploymentAddress, ReadOnlyMemory<byte> deployedCode)
    {
        if (deploymentAddress == sender) _senderCreationOpen = false;
        EndAction();
        SettleCreate();
    }

    public override void ReportActionError(EvmExceptionType evmExceptionType)
    {
        RecordHalt(evmExceptionType);
        EndAction();
        SettleCreate();
    }

    public override void ReportActionRevert(ulong gas, ReadOnlyMemory<byte> output)
    {
        if (_precompileActionOpen) RecordHalt(EvmExceptionType.PrecompileFailure);
        EndAction();
        SettleCreate();
    }

    /// <summary>Opens a Keystore call of the initcode of tx.sender once its <c>CALL</c> or <c>STATICCALL</c> has paid for the access to <c>KEYSTORE</c>:
    /// an <c>addSigner</c> by <c>CALL</c>, or an <c>authenticateTransaction</c> about tx.sender by <c>STATICCALL</c>.</summary>
    private void OpenDeployFrameKeystoreCall(ExecutionType callType, ReadOnlySpan<byte> input)
    {
        if (callType == ExecutionType.CALL && Eip8141DefaultCode.IsAddSignerCall(input))
        {
            UInt256? rowSlot = input.Length >= 4 + ValueHash256.MemorySize ? Eip8141DefaultCode.KeystoreRowSlot(sender, input.Slice(4, ValueHash256.MemorySize)) : null;
            if (OpenKeystoreCall()) _addSignerSlots = (Eip8141DefaultCode.KeystoreCountsSlot(sender), rowSlot);
        }
        else if (callType == ExecutionType.STATICCALL && Eip8141DefaultCode.IsAuthenticateTransactionCall(input, sender))
        {
            if (OpenKeystoreCall()) _keystoreRowSlot = null;
        }
        else
        {
            Violate("call to KEYSTORE by the initcode of tx.sender that is not an addSigner CALL or an authenticateTransaction STATICCALL about tx.sender");
        }
    }

    private static bool IsAddSignerSlot((UInt256 Counts, UInt256? Row) slots, UInt256 storageIndex) =>
        storageIndex == slots.Counts || storageIndex == slots.Row;

    /// <summary>Opens a Keystore call once its <c>STATICCALL</c> has paid for the access to <c>KEYSTORE</c>.</summary>
    /// <returns>Whether the call opened, which it does not if <c>KEYSTORE</c> lacks the canonical code.</returns>
    private bool OpenKeystoreCall()
    {
        if (state.GetCodeHash(Eip8141Constants.KeystoreAddress) != Eip8141Constants.KeystoreCodeHash)
        {
            Violate("KEYSTORE does not hold the canonical code");
            return false;
        }

        _inKeystoreCall = true;
        _keystoreCallActionDepth = _actionDepth;
        _frameMadeKeystoreCall = true;
        MadeKeystoreCall = true;
        if (_frameHadHalt) Violate("a call halted exceptionally in a VERIFY frame that makes a Keystore call");
        return true;
    }

    /// <summary>EIP-8141 public-mempool rules: a deploy frame may not hold an exceptional halt of any call, handled or not,
    /// and a <c>VERIFY</c> frame that makes a Keystore call may not hold one before, in or after that call.</summary>
    private void RecordHalt(EvmExceptionType evmExceptionType)
    {
        _frameHadHalt = true;
        if (_inDeployFrame) Violate($"a call halted exceptionally with {evmExceptionType} in a deploy frame");
        else if (_frameMadeKeystoreCall) Violate($"a call halted exceptionally with {evmExceptionType} in a VERIFY frame that makes a Keystore call");
    }

    private void EndAction()
    {
        _precompileActionOpen = false;
        _keystoreCallPending = false;
        _actionDepth--;
        if (_inKeystoreCall && _actionDepth == _keystoreCallActionDepth)
        {
            _inKeystoreCall = false;
            _addSignerSlots = null;
        }
    }

    /// <summary>The address checks of a <c>STATICCALL</c> in a Keystore call, which read no state, so they run before the instruction pays for the access.</summary>
    /// <remarks>A precompile the pure context permits passes whatever code its address holds and is no callee. Any other target must be neither
    /// <c>KEYSTORE</c> nor tx.sender, and counts once towards <see cref="Eip8141Constants.MaxKeystoreCallees"/>.</remarks>
    private void CheckKeystoreCallTarget(Address target)
    {
        if (target == sender || target == Eip8141Constants.KeystoreAddress)
        {
            Violate($"STATICCALL in the call to the Keystore to disallowed target {target}");
        }
        else if (spec.IsPrecompile(target))
        {
            if (!IsPureContextPrecompile(target)) Violate($"STATICCALL in the call to the Keystore to disallowed target {target}, a precompile the pure context does not permit");
        }
        else
        {
            List<Address> callees = _keystoreCallees ??= [];
            if (callees.Contains(target)) return;
            if (!_inDeployFrame && callees.Count >= Eip8141Constants.MaxKeystoreCallees) Violate($"the Keystore calls of the frame call more than {Eip8141Constants.MaxKeystoreCallees} accounts");
            else callees.Add(target);
        }
    }

    /// <summary>The state checks of a callee in a Keystore call, made once its <c>STATICCALL</c> has paid for the access: it must hold code that is not a delegation indicator.</summary>
    private void CheckKeystoreCallee(Address callee)
    {
        if (!state.IsContract(callee) || Eip7851Constants.IsAnyDelegatedCode(state.GetCodeSpan(callee)))
        {
            Violate($"STATICCALL in the call to the Keystore to disallowed target {callee}");
        }
        else if (HasMutableCode(callee))
        {
            Violate($"STATICCALL in the call to the Keystore to {callee}, which has mutable code");
        }
    }

    /// <inheritdoc/>
    /// <remarks>EIP-8151 ecRecover returns the recovered account only while its code is empty or an EIP-7702 delegation,
    /// so the prefix depends on that account's code. Under EIP-8298 the account can change its own code by executing
    /// SETCODEFROM in its own context (an EOA through a 7702 delegation), so a returned account is recorded in
    /// <see cref="CodeDependencies"/>, and the pool revalidates the transaction when a block touches the account.
    /// A withheld account is not recorded: it holds regular code, which SETCODEFROM can replace only with other regular
    /// code (it refuses an empty or 0xEF-prefixed source) and an EIP-7702 authorization cannot replace at all, so ecRecover
    /// keeps withholding it. A vouched account is returned but not recorded: a vouch adds no dependency, since it is a
    /// vouch-storage write made inside the same transaction by the account itself or by a call target already checked.
    /// Under EIP-7851 a delegated account can likewise turn its <c>0xef0100</c> delegation into the <c>0xef0101</c> form, which
    /// EIP-8151 withholds, and that form is irreversible, so the same accounts are recorded.
    /// Without either EIP nothing can flip the result: a key-controlled address cannot be a CREATE, CREATE2 or TCREATE target,
    /// so it only ever holds empty code or a delegation, both of which EIP-8151 passes, and regular code is permanent under
    /// EIP-6780. Trade-off: the per-account cap (FrameTxMaxPendingPerDelegatingCode, EIP-8151's pending transaction limit)
    /// bounds re-simulation amplification but now applies to signing keys, so anyone who knows a key's public key, which any
    /// transaction it signed reveals, can craft ecRecover inputs that recover to it without any of its signatures and fill
    /// that key's slots, a paymaster's pay frame recovering it included. tx.sender is exempt, its code hash being tracked already.</remarks>
    public override void ReportPrecompileAccountRead(Address address)
    {
        if (Violated || !(spec.IsEip8298Enabled || spec.IsEip7851Enabled) || address == sender) return;

        ValueHash256 codeHash = state.GetCodeHash(address);
        if (codeHash == ValueKeccak.OfAnEmptyString || state.IsDelegatedCode(in codeHash)) AddCodeDependency(address, codeHash);
    }

    void IFrameTxReceiptTracer.ReportFrameTxReceipt(Address payer, TxFrameReceipt[] frameReceipts)
    {
        // The prefix ends here, so anything still owed a creation frame has to be settled before the payer
        // stands -- otherwise a trailing CREATE that opened none would be admitted rather than reported.
        SettleCreate();
        Payer = payer;
    }

    /// <summary>Closes out a CREATE2 that opened no creation frame.</summary>
    /// <remarks>Such a create returned zero on a collision, nonce-overflow or call-depth condition, none
    /// of which is an indexed dependency of the transaction, so the prefix must not turn on it.</remarks>
    private void SettleCreate()
    {
        if (!_createPending) return;
        _createPending = false;
        Violate("CREATE opened no creation frame");
    }

    private void Violate(string reason)
    {
        if (Violated) return;
        Violated = true;
        ViolationReason = reason;
    }

    /// <summary>Whether the current opcode runs in the initcode that the deploy frame runs at tx.sender.</summary>
    private bool IsSenderInitCode(in ExecutionEnvironment env) => _inDeployFrame && env.ExecutingAccount == sender;

    /// <summary>Whether <paramref name="target"/> is an active precompile that the pure context permits, which excludes
    /// ecRecover under EIP-8151.</summary>
    private bool IsPureContextPrecompile(Address target) =>
        spec.IsPrecompile(target) && !(spec.IsEip8151Enabled && target == PrecompiledAddresses.ECRecover);

    /// <summary>Disallowed unless an undelegated existing contract or a precompile; tx.sender is exempt,
    /// its code hash and nonce being tracked dependencies already.</summary>
    private bool IsForbiddenCallTarget(Address target)
    {
        if (target == sender || spec.IsPrecompile(target)) return false;
        if (!state.IsContract(target)) return true;
        // EIP-7851: an ECDSA-disabled delegation can still change its delegate, so it is as mutable as an EIP-7702 one.
        return state.IsDelegatedCode(target) || (spec.IsEip7851Enabled && Eip7851Constants.IsEcdsaDisabledDelegatedCode(state.GetCodeSpan(target)));
    }

    /// <summary>Under EIP-8298, whether a contract other than tx.sender can rewrite its own code by running SETCODEFROM.</summary>
    /// <remarks>
    /// Code changes only through SETCODEFROM run in the account's own context, directly or via code it
    /// DELEGATECALLs or CALLCODEs, and EIP-6780 rules out redeployment, so the scan has no false negatives.
    /// Direct SETCODEFROM is refused. A target that can only reach it by delegating, such as a proxy
    /// implementation, is admitted but recorded in <see cref="CodeDependencies"/>, so the pool revalidates
    /// when its code changes and caps how many pending transactions rely on that account.
    /// </remarks>
    private bool HasMutableCode(Address target) =>
        spec.IsEip8298Enabled && target != sender && !spec.IsPrecompile(target) && HasMutableCode(target, state.GetCodeHash(target));

    /// <inheritdoc cref="HasMutableCode(Address)"/>
    /// <param name="codeHash">The code hash of <paramref name="target"/>, already read by the caller; <paramref name="target"/> must not be a precompile.</param>
    private bool HasMutableCode(Address target, in ValueHash256 codeHash)
    {
        CodeMutability mutability = GetCodeMutability(target, codeHash);
        if (mutability == CodeMutability.ViaDelegation) AddCodeDependency(target, codeHash);
        return mutability == CodeMutability.Direct;
    }

    /// <summary>Classifies how <paramref name="target"/> can rewrite its own code under EIP-8298, without recording it.</summary>
    /// <param name="codeHash">The code hash of <paramref name="target"/>; <paramref name="target"/> must not be a precompile.</param>
    private CodeMutability GetCodeMutability(Address target, in ValueHash256 codeHash)
    {
        if (!spec.IsEip8298Enabled || target == sender) return CodeMutability.None;

        (ValueHash256, bool) key = (codeHash, spec.IsEip8024Enabled);
        if (!MutableCodeCache.TryGet(key, out CodeMutability mutability))
        {
            mutability = ScanCodeMutability(state.GetCode(in codeHash).Span, key.Item2);
            MutableCodeCache.Set(key, mutability);
        }

        return mutability;
    }

    /// <summary>Records <paramref name="target"/> once, or violates the prefix when <c>maxCodeDependencies</c> other
    /// accounts are recorded already.</summary>
    private void AddCodeDependency(Address target, in ValueHash256 codeHash)
    {
        List<FrameTxCodeDependency> dependencies = _codeDependencies ??= [];
        foreach (FrameTxCodeDependency dependency in dependencies)
        {
            if (dependency.Account == target) return;
        }

        if (dependencies.Count >= maxCodeDependencies)
        {
            Violate($"validation prefix relies on the code of more than {maxCodeDependencies} accounts");
            return;
        }

        dependencies.Add(new FrameTxCodeDependency(target, codeHash));
    }

    internal enum CodeMutability : byte
    {
        None,
        ViaDelegation,
        Direct,
    }

    /// <summary>EIP-8298 code mutability verdicts, keyed by code hash and whether EIP-8024 immediates are skipped.</summary>
    internal static readonly ClockCache<(ValueHash256, bool), CodeMutability> MutableCodeCache =
        new(4_096, comparer: EqualityComparer<(ValueHash256, bool)>.Default);

    /// <summary>Classifies <paramref name="code"/> by whether it holds SETCODEFROM, or else DELEGATECALL or CALLCODE, as an instruction.</summary>
    /// <remarks>
    /// Skips PUSH data, and, under EIP-8024, valid DUPN/SWAPN/EXCHANGE immediates. Those are never PUSH or
    /// JUMPDEST bytes, so every jump destination stays an instruction boundary of this scan.
    /// </remarks>
    private static CodeMutability ScanCodeMutability(ReadOnlySpan<byte> code, bool eip8024)
    {
        CodeMutability mutability = CodeMutability.None;
        for (int i = 0; i < code.Length; i++)
        {
            Instruction opcode = (Instruction)code[i];
            switch (opcode)
            {
                // EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE
                // case Instruction.SETCODEFROM:
                //     return CodeMutability.Direct;
                case Instruction.DELEGATECALL or Instruction.CALLCODE:
                    mutability = CodeMutability.ViaDelegation;
                    break;
                case >= Instruction.PUSH1 and <= Instruction.PUSH32:
                    i += opcode - Instruction.PUSH0;
                    break;
                case Instruction.DUPN or Instruction.SWAPN or Instruction.EXCHANGE when eip8024 && HasEip8024Immediate(code, i):
                    i++;
                    break;
            }
        }

        return mutability;
    }

    /// <summary>Whether the byte after the DUPN/SWAPN/EXCHANGE at <paramref name="i"/> is its valid EIP-8024 immediate, and so not an instruction.</summary>
    private static bool HasEip8024Immediate(ReadOnlySpan<byte> code, int i) =>
        i + 1 < code.Length && ((Instruction)code[i] == Instruction.EXCHANGE
            ? EvmInstructions.IsValidEip8024PairImmediate(code[i + 1])
            : EvmInstructions.IsValidEip8024SingleImmediate(code[i + 1]));

    /// <summary>EIP-8272: <c>RECENT_ROOT_CODE</c> may read the keys its own frame's tuples derive, and nothing else.</summary>
    private bool IsRecentRootKeyRead(Address address, in UInt256 storageIndex) =>
        _inRecentRootCode && address == Eip8272Constants.RecentRootAddress && _recentRootKeys!.Contains(storageIndex);

    private static HashSet<UInt256> RecentRootKeys(ReadOnlySpan<byte> tuples)
    {
        HashSet<UInt256> keys = [];
        for (int offset = 0; offset < tuples.Length; offset += Eip8272Constants.RecentRootTupleLength)
        {
            (ValueHash256 sourceId, ulong slot, _) = RecentRootStore.ReadTuple(tuples.Slice(offset));
            keys.Add(RecentRootStore.ReferenceCell(sourceId, slot).Index);
        }

        return keys;
    }

    private static bool IsCall(Instruction opcode) => opcode is
        Instruction.CALL or Instruction.CALLCODE or Instruction.DELEGATECALL or Instruction.STATICCALL;
}
