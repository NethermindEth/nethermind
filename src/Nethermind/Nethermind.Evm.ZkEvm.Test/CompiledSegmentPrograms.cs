// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Evm.ZkEvm.Test;

/// <summary>
/// The programs whose traces from position 0 the test guest profile, <c>compiled-segments.nmgp</c>, compiles: the
/// shapes the segment compiler writes by hand, which the zkEVM tests run against the interpreter.
/// </summary>
/// <remarks>
/// Shared with <c>Nethermind.Stateless.AotGenerator.Test</c>, which checks that the profile is the one these programs
/// make, and rewrites it on request. Each program stops with STOP or an instruction no segment holds, so its trace is all
/// that runs before the interpreter takes over, and leaves its results on the stack, where the tests compare them.
/// </remarks>
internal static class CompiledSegmentPrograms
{
    /// <param name="Name">What the program covers.</param>
    /// <param name="Hex">The bytecode.</param>
    /// <param name="Hash">The Keccak-256 hash of the bytecode, which a zkEVM test process cannot compute.</param>
    /// <param name="Takes">Which way the trace follows each conditional jump.</param>
    internal sealed record Program(string Name, string Hex, string Hash, bool Takes = true)
    {
        public byte[] Code => System.Convert.FromHexString(Hex);
    }

    public const string ProfileFileName = "compiled-segments.nmgp";

    public static readonly Program[] All =
    [
        // Arithmetic and logic on the words the tests seed the stack with, and on constants at the limb edges. Compares
        // and bitwise operations take two different words, compares in both orders.
        new("add of stack words", "01010100",
            "21ff64fc8e834347831e5d6670b7563e0e9e3e07b57ac8e0f88c632e8a0c98af"),
        new("add carrying across every limb", "7fffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff0160010100",
            "7a5300a1775afb5d9103bd80622e942a6de98afefdfaf2ea5e8dc7d899877b6e"),
        new("sub of stack words", "030300",
            "c4dc136ccb1d930a9a8f41130d90f7f500fba57500631bcc7143f334dbbdd8da"),
        new("sub borrowing across every limb", "600160000390600103900300",
            "2acfa71dd1b11ab46a7df8414f219e7359355a8f445e73bfbc44d687bfe5badc"),
        new("unsigned compares", "818110818310838311838511848614858014811500",
            "79da7fb05796b31cb6f30afd2c7789fb4c765096f318e244e3e5df74e14c23cb"),
        new("signed compares of mixed signs", "7f800000000000000000000000000000000000000000000000000000000000000080831281841360016000031260001960011300",
            "af43ff950939d6c94abdf66ef934f978e122484c3d23cef2227606527200f8ab"),
        new("bitwise", "818116828217838318801900",
            "0795c9fa05f50cf4c3b5f06f48a6578cc1d7515116b67e01cba8213bd7dcd922"),
        new("shifts by 0, 63, 64, 255 and 256", "8060001b8160001c82603f1b83603f1c8460401b8560401c8660ff1b8760ff1c886101001b896101001c00",
            "41ad834ab8a8301b20c9f9796e3a03212ab53bc7aca62b2c8d6b7d2a9902a65c"),
        new("shifts past the word", "806102001b8161ffff1c00",
            "800a5a1e56eeb66896a08f33d43dd8a3ca92d6247be50fe45a5e0c24c9aec899"),
        new("dups, swaps and pops", "808182838f909192939f5050505000",
            "0d628117a686e689b0c36927581f9f1d43e31d78c8264bc4d804dd49344401dc"),
        new("push0", "5f5f015f0100",
            "3f28818420e4c2d36b237e59155ce255c8bdd9aec8c7b7a67394eb83a916061b"),

        // Paths across jumps: a branch on a stack word either way, an internal call and its return, a jump to a word.
        new("branch taken", "600b5760aa6001010000005b60bb60020100",
            "b39e567795ba86bdca5407e39909f6ffe7b4bfbb702581e2273e039cb6384d83", Takes: true),
        new("branch not taken", "600b5760aa6001010000005b60bb6002010000",
            "28ec3f7733a082fd26583e759e0373e87de58230ffa406199d03804baefc8042", Takes: false),
        new("internal call and return", "6006600856005b005b60059056",
            "1d5225092909cb06170c1a5d6c7e5376125ba03018dd77327f39e0e4a7a7eadd"),
        new("jump to a stack word", "600401565b00",
            "02e2fa72d8f20e1e6fe519849e4b24aaa28c10b578f04e79b7ab5d356b3999f5"),

        // Memory: a store that grows it, loads inside and outside it, a load before any store (left by running the path
        // again) and after one (left by writing the stack back), a store over a word the path read before, which running
        // the path again would read changed, and offsets from the stack.
        new("store growing memory, then loads", "602a6000526000516020516101005100",
            "fc13b9e77ee68eeb3b4602028a5778a588cc0f48769a80a87360bb712dd4b72b"),
        new("store far out, then load", "602a61010052610100516101205100",
            "8bbb80607b7cb7807c7851deccfa6f7919fee87a45687f6c91983a5c9c979bb1"),
        new("load before a store, store, load after", "600051602a60405260205160805100",
            "d051c8a2870dee4042d7f29d94cd459e4da3dc6d075428306fe33cee12bfbe04"),
        new("store over a word loaded before, then leave", "602a6020526000516001016000526000516101005100",
            "e37edc502eb35fa233d78aadb926d609b5d500769d0aff2d92b7b4281a6abdce"),
        new("store and load at stack offsets", "808152815100",
            "2078034aad453eb5f3e3d77daad61e54aecafc2e5bb989a28c315e94a30c4edb"),

        // Calldata: whole words, a word past its end, an offset from the stack.
        new("calldata loads", "600035600435601c3536803500",
            "bdd5ae41b3e0fd1566f80fa0fe1c0cd8e927dc8b308e5db47c417a65422d2a44"),
    ];
}
