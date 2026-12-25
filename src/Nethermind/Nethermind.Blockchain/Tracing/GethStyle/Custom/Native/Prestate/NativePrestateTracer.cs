// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Serialization.Json;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;

namespace Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Prestate;

public class NativePrestateTracer : GethLikeNativeTxTracer, IInstructionTracingFilter, ITraceOperationStart
{
    public const string PrestateTracer = "prestateTracer";

    public UInt256 InstructionMask { get; }

    /// <inheritdoc/>
    /// <remarks>The prestate reads operands from the stack snapshot of the instructions in <see cref="InstructionMask"/>.</remarks>
    public override bool IsTracingStackPushes => false;

    private static readonly UInt256 CaptureMask = CreateCaptureMask();
    private static readonly EthereumEcdsa AuthorityRecovery = new(0);

    private readonly IWorldState? _worldState;
    private readonly Hash256? _txHash;
    private TraceMemory _memoryTrace;
    private Instruction _op;
    private Address? _executingAccount;
    // As in Geth, a storage opcode that fails before it executes reads no slot, so the slot it added is dropped.
    private UInt256? _slotAddedByOperation;
    private readonly Dictionary<AddressAsKey, NativePrestateTracerAccount> _prestate = [];
    private readonly Dictionary<AddressAsKey, NativePrestateTracerAccount>? _poststate;
    private readonly HashSet<AddressAsKey>? _createdAccounts;
    private readonly HashSet<AddressAsKey>? _deletedAccounts;
    // EIP-8360: storage opcodes of these accounts act on transient storage, so they read no state.
    private HashSet<AddressAsKey>? _transientCreates;
    private List<AddressAsKey>? _nonexistentAccounts;
    private List<AddressAsKey>? _initiallyEmptyAccounts;
    private HashSet<AddressAsKey>? _delegationsChecked;
    private HashSet<AddressAsKey>? _authorities;
    private readonly bool _isFrameTx;
    [MemberNotNullWhen(true, nameof(_poststate), nameof(_createdAccounts), nameof(_deletedAccounts))]
    private bool DiffMode { get; }
    // Before EIP-5920, 0xfc is an undefined opcode and its operand is no account.
    private readonly bool _isEip5920Enabled;
    private readonly bool _isEip7702Enabled;
    private readonly bool _isEip8298Enabled;
    // EIP-7851: SETSELFDELEGATE, and the EIP-8141 default code's set-delegate, change code during execution.
    private readonly bool _isEip7851Enabled;
    private readonly IReleaseSpec? _releaseSpec;
    // EIP-4758: SELFDESTRUCT acts as SENDALL and never deletes the executing account.
    private readonly bool _isEip4758Enabled;
    // EIP-6780: SELFDESTRUCT deletes only an account created in the same transaction.
    private readonly bool _isEip6780Enabled;
    // EIP-8246: a self-destructed account that ends the transaction with a balance survives.
    private readonly bool _isEip8246Enabled;
    private readonly bool _includeEmpty;
    private readonly bool _disableCode;
    private readonly bool _disableStorage;

    public NativePrestateTracer(
        IWorldState worldState,
        GethTraceOptions options,
        Hash256? txHash,
        Address? from,
        Address? to = null,
        Address? beneficiary = null,
        Transaction? transaction = null,
        IReleaseSpec? releaseSpec = null,
        AuthorizationTuple[]? authorizations = null)
        : base(options)
    {
        IsTracingActions = true;
        IsTracingMemory = true;
        IsTracingStack = true;
        IsTracingOpLevelStorage = false;
        IsTracingReturnData = false;

        _worldState = worldState;
        _txHash = txHash;
        _isEip7702Enabled = releaseSpec?.IsEip7702Enabled ?? false;
        _isEip5920Enabled = releaseSpec?.IsEip5920Enabled == true;
        _isEip8298Enabled = releaseSpec?.IsEip8298Enabled == true;
        _isEip7851Enabled = releaseSpec?.IsEip7851Enabled == true;
        _releaseSpec = releaseSpec;
        _isEip4758Enabled = releaseSpec?.IsEip4758Enabled == true;
        _isEip6780Enabled = releaseSpec?.IsEip6780Enabled == true;
        _isEip8246Enabled = releaseSpec?.IsEip8246Enabled == true;
        UInt256 instructionMask = CaptureMask;
        if (_isEip5920Enabled) instructionMask |= UInt256.One << (int)Instruction.PAY;
        // EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE
        // if (_isEip8298Enabled) instructionMask |= UInt256.One << (int)Instruction.SETCODEFROM;
        NativePrestateTracerConfig config = NativePrestateTracerConfig.FromJson(options.TracerConfig, EthereumJsonSerializer.JsonOptions);
        DiffMode = config.DiffMode;
        _includeEmpty = config.IncludeEmpty;
        _disableCode = config.DisableCode;
        _disableStorage = config.DisableStorage;
        if (_disableStorage)
            instructionMask &= ~((UInt256.One << (int)Instruction.SLOAD) | (UInt256.One << (int)Instruction.SSTORE));
        InstructionMask = instructionMask;
        if (config.DiffMode)
        {
            _poststate = [];
            _deletedAccounts = [];
            _createdAccounts = [];
        }

        ArgumentNullException.ThrowIfNull(from);
        LookupAccount(from);
        if (transaction?.Frames is null)
        {
            Address recipient = to ?? ContractAddress.From(from, _prestate[from].Nonce ?? 0);
            LookupAccount(recipient);
            if (to is not null) LookupDelegation(to, duringExecution: false);
            // As in geth, a contract-creation transaction creates its recipient.
            if (DiffMode && to is null)
                _createdAccounts.Add(recipient);
        }
        else
        {
            _isFrameTx = true;
            LookupFrameTxState(from, transaction);
        }
        LookupAccount(beneficiary ?? Address.Zero);
        if (authorizations is not null)
        {
            // Geth captures recoverable authorities even when chain ID or nonce prevents applying the authorization.
            foreach (AuthorizationTuple authorization in authorizations)
            {
                if (HasValidAuthoritySignature(authorization.AuthoritySignature)
                    && (authorization.Authority ??= AuthorityRecovery.RecoverAddress(authorization)) is { } authority)
                {
                    LookupAccount(authority);
                    (_authorities ??= []).Add(authority);
                }
            }
        }
    }

    private static bool HasValidAuthoritySignature(Signature signature)
    {
        UInt256 r = new(signature.RAsSpan, isBigEndian: true);
        UInt256 s = new(signature.SAsSpan, isBigEndian: true);
        return (signature.V == Signature.VOffset || signature.V == Signature.VOffset + 1)
            && !r.IsZero && r < SecP256k1Curve.N && !s.IsZero && s <= SecP256k1Curve.HalfN;
    }

    /// <summary>Records the state an EIP-8141 transaction touches outside the VM, before anything reports it.</summary>
    /// <remarks>A frame transaction creates no contract. The payer, always a frame target, is charged at approval,
    /// which default code performs without entering the VM; approval also consumes EIP-8250 keyed nonces through
    /// <c>NONCE_MANAGER</c> storage, so every frame target and consumed nonce slot is read up front. A frame enters
    /// its target without a CALL, so an EIP-7702 delegate is resolved here too; one that an earlier frame installs
    /// under EIP-7851 is resolved again on frame entry.</remarks>
    private void LookupFrameTxState(Address sender, Transaction transaction)
    {
        foreach (TxFrame frame in transaction.Frames!)
        {
            Address target = frame.Target ?? sender;
            LookupAccount(target);
            LookupDelegation(target, duringExecution: false);
        }

        if (transaction.NonceKeys is { } nonceKeys && KeyedNonceManager.UsesKeyedDomain(nonceKeys))
        {
            foreach (UInt256 nonceKey in nonceKeys)
                LookupStorage(KeyedNonceManager.StorageSlot(sender, nonceKey));
        }
    }

    private void LookupStorage(in StorageCell cell)
    {
        LookupAccount(cell.Address);
        LookupStorage(cell.Address, cell.Index);
        // Protocol-managed storage exists independently of the account record (EIP-8250).
        if (!_disableStorage)
            _initiallyEmptyAccounts?.Remove(cell.Address);
    }

    protected override GethLikeTxTrace CreateTrace() => new();

    private static UInt256 CreateCaptureMask()
    {
        UInt256 mask = UInt256.Zero;
        for (int opcode = 0; opcode <= byte.MaxValue; opcode++)
        {
            if (RequiresStack((Instruction)opcode))
                mask |= UInt256.One << opcode;
        }
        return mask;
    }

    private static bool RequiresStack(Instruction opcode) => opcode is Instruction.SLOAD or Instruction.SSTORE
        or Instruction.EXTCODECOPY or Instruction.EXTCODEHASH or Instruction.EXTCODESIZE
        or Instruction.BALANCE or Instruction.SELFDESTRUCT
        or Instruction.DELEGATECALL or Instruction.CALL or Instruction.STATICCALL or Instruction.CALLCODE
        or Instruction.CREATE or Instruction.CREATE2 or Instruction.TCREATE;

    public override GethLikeTxTrace BuildResult()
    {
        GethLikeTxTrace result = base.BuildResult();

        if (_initiallyEmptyAccounts is not null)
        {
            foreach (AddressAsKey address in _initiallyEmptyAccounts)
            {
                // EIP-8250's nonce manager can have storage without an account record.
                if (!DiffMode || (_prestate.TryGetValue(address, out NativePrestateTracerAccount? account)
                    && account.Storage is not { Count: > 0 }))
                    _prestate.Remove(address);
            }
        }

        result.TxHash = _txHash;
        result.CustomTracerResult = new GethLikeCustomTrace
        {
            Value = DiffMode
                ? new NativePrestateTracerDiffMode { pre = _prestate, post = _poststate }
                : _prestate
        };

        return result;
    }

    public override void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null)
    {
        base.MarkAsSuccess(recipient, gasSpent, output, logs, stateRoot);
        if (DiffMode)
            ProcessDiffState();
    }

    public override void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null)
    {
        base.MarkAsFailed(recipient, gasSpent, output, error, stateRoot);
        if (DiffMode)
            ProcessDiffState();
    }

    /// <remarks>Each EIP-8141 frame enters its target as a top-level call, after earlier frames may have changed that
    /// target's delegation, so the delegate it runs is resolved on entry.</remarks>
    public override void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input, ExecutionType callType, bool isPrecompileCall = false)
    {
        if (_isFrameTx && Depth < 0) LookupDelegation(to, duringExecution: true);
        base.ReportAction(gas, value, from, to, input, callType, isPrecompileCall);
    }

    public override void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env)
    {
        base.StartOperation(pc, opcode, gas, env);

        _op = opcode;
        _executingAccount = env.ExecutingAccount;
        _slotAddedByOperation = null;

        IsTracingMemory = _op is Instruction.CREATE2 or Instruction.TCREATE;
        IsTracingStack = (RequiresStack(_op) && !(_isFrameTx && _op == Instruction.SELFDESTRUCT))
            || (_op == Instruction.PAY && _isEip5920Enabled);
        // EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE
        // || (_op == Instruction.SETCODEFROM && _isEip8298Enabled);
    }

    /// <remarks>EIP-8151: ecRecover reads the recovered account's code to decide its output. The VM reports it, so the
    /// account is found wherever a state override moved ecRecover, and only when the read happened.</remarks>
    public override void ReportPrecompileAccountRead(Address address)
    {
        base.ReportPrecompileAccountRead(address);
        LookupAccount(address);
    }

    /// <remarks>No opcode names an account that fee settlement credits, but its balance changes.</remarks>
    public override void ReportFeeRecipient(Address address)
    {
        base.ReportFeeRecipient(address);
        LookupAccount(address);
    }

    public override void SetOperationMemory(TraceMemory memoryTrace)
    {
        base.SetOperationMemory(memoryTrace);
        _memoryTrace = memoryTrace;
    }

    public override void SetOperationStack(TraceStack stack)
    {
        base.SetOperationStack(stack);

        int stackLen = stack.Count;
        Address address;

        switch (_op)
        {
            case Instruction.SLOAD:
            case Instruction.SSTORE:
                // As in Geth, an SSTORE missing its value underflows before it executes and reads no slot.
                if (stackLen >= (_op == Instruction.SSTORE ? 2 : 1) && _transientCreates?.Contains(_executingAccount!) != true)
                {
                    UInt256 index = stack.PeekUInt256(0);
                    if (_prestate[_executingAccount!].Storage?.ContainsKey(index) != true)
                        _slotAddedByOperation = index;
                    LookupStorage(_executingAccount!, index);
                }
                break;
            case Instruction.EXTCODECOPY:
            case Instruction.EXTCODEHASH:
            case Instruction.EXTCODESIZE:
            case Instruction.BALANCE:
            case Instruction.SELFDESTRUCT:
            case Instruction.PAY when _isEip5920Enabled:
                if (stackLen >= 1)
                {
                    address = stack.PeekAddress(0);
                    LookupAccount(address);
                    // As in geth, the executing account is deleted when the opcode runs, but after EIP-6780 only if
                    // it was created in this transaction, and never under EIP-4758 (SENDALL).
                    if (DiffMode && _op == Instruction.SELFDESTRUCT && !_isEip4758Enabled
                        && (!_isEip6780Enabled || _createdAccounts.Contains(_executingAccount!)))
                        _deletedAccounts.Add(_executingAccount!);
                }
                break;
            // EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE
            // case Instruction.SETCODEFROM when _isEip8298Enabled:
            //     if (stackLen >= 1) LookupAccount(stack.PeekAddress(0));
            //     break;
            case Instruction.DELEGATECALL:
            case Instruction.CALL:
            case Instruction.STATICCALL:
            case Instruction.CALLCODE:
                if (stackLen >= 5)
                {
                    address = stack.PeekAddress(1);
                    LookupAccount(address);
                    LookupDelegation(address, duringExecution: true);
                }
                break;
            case Instruction.CREATE2:
            case Instruction.TCREATE:
                if (stackLen >= 4)
                {
                    int offset = stack.Peek(1).ReadEthInt32();
                    int length = stack.Peek(2).ReadEthInt32();
                    ReadOnlySpan<byte> initCode;
                    try
                    {
                        initCode = _memoryTrace.Slice(offset, length);
                    }
                    catch (Exception e) when (e is ArgumentOutOfRangeException or InvalidOperationException)
                    {
                        /*
                         * The init code cannot be read: an offset or length that does not fit, or a slice
                         * past the traced memory's 1 MiB padding limit (as in geth). The account is then not
                         * looked up; StartOperation resets the state for the next operation
                         */
                        break;
                    }

                    ReadOnlySpan<byte> salt = stack.Peek(3);
                    address = _op == Instruction.TCREATE
                        ? ContractAddress.FromTransientCreate(_executingAccount!, salt, initCode)
                        : ContractAddress.From(_executingAccount!, salt, initCode);
                    LookupAccount(address);
                    if (DiffMode)
                        _createdAccounts.Add(address);
                    if (_op == Instruction.TCREATE)
                        (_transientCreates ??= []).Add(address);
                }
                break;
            case Instruction.CREATE:
                ulong nonce = _worldState!.GetNonce(_executingAccount!);
                address = ContractAddress.From(_executingAccount, nonce);
                LookupAccount(address!);
                if (DiffMode)
                    _createdAccounts.Add(address);
                break;
        }
    }

    /// <inheritdoc/>
    public void ReportOperationStart(ulong gasCost, int stackHead, int stackInputs, int stackGrowth) { }

    /// <inheritdoc/>
    public void ReportOperationReady(ulong gasCost, string? error)
    {
        if (error is not null && _slotAddedByOperation is UInt256 slot)
            _prestate[_executingAccount!].Storage?.Remove(slot);
        _slotAddedByOperation = null;
    }

    /// <remarks>
    /// Only the authorization list sets a delegation, and it is applied after this tracer is created but before execution,
    /// so during execution each account is checked once, reusing the code its prestate read unless the transaction
    /// authorizes it; reading the code on every call into a contract dominated the trace. EIP-8298's SETCODEFROM can
    /// change code during execution, so it keeps the per-call check. EIP-7851's SETSELFDELEGATE writes only when a
    /// top-level frame completes, so only frame transactions, whose later frames see earlier frames' writes, keep it.
    /// </remarks>
    private void LookupDelegation(Address address, bool duringExecution)
    {
        if (!_isEip7702Enabled) return;
        bool once = duringExecution && !_isEip8298Enabled && !(_isFrameTx && _isEip7851Enabled);
        if (once && !(_delegationsChecked ??= []).Add(address)) return;

        ReadOnlyMemory<byte> code = once && _authorities?.Contains(address) != true
            && _prestate.TryGetValue(address, out NativePrestateTracerAccount? account) && !account.Code.IsEmpty
            ? account.Code
            : _worldState!.GetCode(address);
        // EIP-7702 is enabled, so the spec is too.
        if (ICodeInfoRepository.TryGetDelegatedAddress(code.Span, _releaseSpec!, out Address? target))
            LookupAccount(target);
    }

    protected void LookupAccount(Address addr)
    {
        ref NativePrestateTracerAccount? entry = ref CollectionsMarshal.GetValueRefOrAddDefault(_prestate, addr, out bool exists);
        if (exists) return;

        NativePrestateTracerAccount snapshot;
        try
        {
            if (_worldState!.TryGetAccount(addr, out AccountStruct account))
            {
                ReadOnlyMemory<byte> code = _disableCode ? default : _worldState.GetCode(addr);
                snapshot = new NativePrestateTracerAccount(account.Balance, account.Nonce, code)
                {
                    CodeHash = account.CodeHash != default(ValueHash256) && account.CodeHash != Keccak.OfAnEmptyString.ValueHash256
                        ? account.CodeHash : (ValueHash256?)null
                };
            }
            else
            {
                snapshot = new NativePrestateTracerAccount { Balance = UInt256.Zero };
                if (DiffMode && !_worldState.AccountExists(addr))
                    (_nonexistentAccounts ??= []).Add(addr);
            }
        }
        catch
        {
            _prestate.Remove(addr);
            throw;
        }

        entry = snapshot;
        if (!_includeEmpty && snapshot.Balance.GetValueOrDefault().IsZero
            && snapshot.Nonce.GetValueOrDefault().IsZero && snapshot.CodeHash is null)
            (_initiallyEmptyAccounts ??= []).Add(addr);
    }

    protected void LookupStorage(Address addr, UInt256 index)
    {
        if (_disableStorage) return;

        NativePrestateTracerAccount account = _prestate[addr];
        account.Storage ??= [];

        ref UInt256 storage = ref CollectionsMarshal.GetValueRefOrAddDefault(account.Storage, index, out bool exists);
        if (!exists)
        {
            try
            {
                _worldState!.Get(new StorageCell(addr, index), out storage);
            }
            catch
            {
                account.Storage.Remove(index);
                throw;
            }
        }
    }

    private static bool IsEmpty(NativePrestateTracerAccount account) =>
        (account.Balance ?? UInt256.Zero).IsZero && account.Nonce is null && account.Code.IsEmpty && account.CodeHash is null;

    private void ProcessDiffState()
    {
        Debug.Assert(DiffMode);
        foreach ((AddressAsKey addr, NativePrestateTracerAccount prestateAccount) in _prestate)
        {
            // If an account was deleted then don't show it in the postState trace. Unlike geth, under EIP-8246 one
            // that still exists kept its balance as a balance-only account, so it is a normal diff; EIP-161 removed
            // it if the balance was zero.
            if (_deletedAccounts.Contains(addr) && !(_isEip8246Enabled && _worldState!.AccountExists(addr)))
                continue;

            _worldState!.TryGetAccount(addr, out AccountStruct poststateAccountStruct);
            bool sameCodeHash = !_disableCode && prestateAccount.CodeHash is { } preCodeHash && preCodeHash == poststateAccountStruct.CodeHash;
            NativePrestateTracerAccount poststateAccount = new(
                poststateAccountStruct.Balance,
                poststateAccountStruct.Nonce,
                _disableCode ? default : sameCodeHash ? prestateAccount.Code : _worldState.GetCode(addr));
            NativePrestateTracerAccount? diffAccount = new();

            bool modified = false;
            if (!poststateAccount.Balance.Equals(prestateAccount.Balance))
            {
                modified = true;
                diffAccount.Balance = poststateAccount.Balance;
            }
            if (!poststateAccount.Nonce.Equals(prestateAccount.Nonce))
            {
                modified = true;
                diffAccount.Nonce = poststateAccount.Nonce;
            }
            ValueHash256 postCodeHash = _worldState.AccountExists(addr) ? poststateAccountStruct.CodeHash : default;
            if (postCodeHash != (prestateAccount.CodeHash ?? Keccak.OfAnEmptyString.ValueHash256))
            {
                modified = true;
                diffAccount.CodeHash = postCodeHash;
            }
            if (!_disableCode && !sameCodeHash && !poststateAccount.Code.Span.SequenceEqual(prestateAccount.Code.Span))
            {
                modified = true;
                diffAccount.Code = poststateAccount.Code;
                diffAccount.IncludeEmptyCode = poststateAccount.Code.IsEmpty;
            }

            if (!_disableStorage && prestateAccount.Storage is not null)
            {
                foreach ((UInt256 index, UInt256 prestateStorage) in prestateAccount.Storage)
                {
                    // Remove any empty slots from the state diff
                    if (prestateStorage.IsZero)
                        prestateAccount.Storage.Remove(index);

                    _worldState!.Get(new StorageCell(addr, index), out UInt256 poststateStorage);
                    if (!prestateStorage.Equals(poststateStorage))
                    {
                        modified = true;
                        if (!poststateStorage.IsZero)
                        {
                            diffAccount.Storage ??= [];
                            diffAccount.Storage.Add(index, poststateStorage);
                        }
                    }
                    else
                    {
                        // Remove the storage slot from the prestate trace if it wasn't modified
                        prestateAccount.Storage.Remove(index);
                    }
                }
            }

            // If any account fields were modified then add the account to the poststate trace
            if (modified)
                _poststate.Add(addr, diffAccount);

            // If no account fields were modified or the account was created then remove it from the prestate trace;
            // a created account counts as new when it was empty before, judged by balance, nonce and code hash.
            if (!modified || (_createdAccounts.Contains(addr) && IsEmpty(prestateAccount)))
                _prestate.Remove(addr);
        }

        if (_nonexistentAccounts is not null)
        {
            foreach (AddressAsKey addr in _nonexistentAccounts)
            {
                // EIP-8250's nonce manager can have storage without an account record.
                if (_prestate.TryGetValue(addr, out NativePrestateTracerAccount? account) && account.Storage is not { Count: > 0 })
                    _prestate.Remove(addr);
            }
        }
    }
}
