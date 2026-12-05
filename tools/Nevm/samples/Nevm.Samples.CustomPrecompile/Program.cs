// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.Precompiles;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using Nevm;

// Adds a precompile to the fork's own: a 256-bit word sum at 0x...0100, callable by transactions and contracts.

Address alice = new("0x00000000000000000000000000000000000a11ce");
Address sum = new("0x0000000000000000000000000000000000000100");
Address proxy = new("0x000000000000000000000000000000000000c0de");

// proxy: forwards its call data to the precompile with STATICCALL and returns the 32-byte result.
//    CALLDATASIZE PUSH1 0 PUSH1 0 CALLDATACOPY
//    PUSH1 32 PUSH1 0 CALLDATASIZE PUSH1 0 PUSH2 0x0100 GAS STATICCALL POP PUSH1 32 PUSH1 0 RETURN
byte[] proxyCode = Convert.FromHexString("366000600037" + "602060003660006101005afa" + "5060206000f3");

InMemoryDb db = new InMemoryDb().WithAccount(alice, 1 * Unit.Ether).WithCode(proxy, proxyCode);
NevmEngine engine = NevmEngine.Create(new NevmOptions
{
    Spec = Osaka.Instance,
    // An address must have its first 16 bytes zero, like every Ethereum precompile; one at an existing address replaces it.
    ExtraPrecompiles = new Dictionary<Address, IPrecompile> { [sum] = new WordSumPrecompile() },
}, db);

// Both calls cost the same: their execution is cheaper than the EIP-7623 floor for 96 bytes of mostly-zero call data.
byte[] words = [.. Word(1), .. Word(2), .. Word(39)];
ExecutionResult direct = engine.Call(new TxBuilder().WithSender(alice).WithTo(sum).WithData(words).Build());
ExecutionResult nested = engine.Call(new TxBuilder().WithSender(alice).WithTo(proxy).WithData(words).Build());
// A failed precompile halts its frame, which the client reports as running out of gas.
ExecutionResult malformed = engine.Call(new TxBuilder().WithSender(alice).WithTo(sum).WithData(new byte[33]).Build());

Console.WriteLine($"direct:    {direct.Status}, gas {direct.GasUsed}, sum {new UInt256(direct.Output, isBigEndian: true)}");
Console.WriteLine($"via proxy: {nested.Status}, gas {nested.GasUsed}, sum {new UInt256(nested.Output, isBigEndian: true)}");
Console.WriteLine($"33 bytes:  {malformed.Status}, {malformed.Error}");

return direct.IsSuccess && nested.IsSuccess && !malformed.IsSuccess ? 0 : 1;

static byte[] Word(ulong value) => new UInt256(value).ToBigEndian();

/// <summary>Returns the sum, modulo 2^256, of the 32-byte big-endian words in its input.</summary>
/// <remarks>Costs 15 gas plus 3 per word. Input whose length is not a multiple of 32 fails, which consumes all the gas the call was given.</remarks>
sealed class WordSumPrecompile : IPrecompile
{
    public string Name => "WORDSUM";

    public ulong BaseGasCost(IReleaseSpec releaseSpec) => 15;

    public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => 3 * (ulong)(inputData.Length / 32);

    public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec)
    {
        if (inputData.Length % 32 != 0)
            return Result<byte[]>.Fail("input is not a whole number of words", []);

        UInt256 total = UInt256.Zero;
        for (int offset = 0; offset < inputData.Length; offset += 32)
            total += new UInt256(inputData.Span.Slice(offset, 32), isBigEndian: true);
        return total.ToBigEndian();
    }
}
