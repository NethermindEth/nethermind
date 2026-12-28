// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using static Nethermind.PQ.Ethereum.LeanSig.PoseidonTables;

namespace Nethermind.PQ.Ethereum.LeanSig;

/// <summary>
/// Verification of sixteen signatures at once: every permutation of the sixteen verifications runs as one
/// sixteen-state call (the message hashes, the chain steps of all chains of all sixteen signatures through one
/// scheduler, the leaf sponges, the Merkle paths). Each lane has its own public key, epoch and message. The work
/// buffers are reused from one group to the next; one instance per thread.
/// </summary>
internal sealed class LeanSigBatchVerifier
{
    public const int Lanes = LeanSigHasher.Lanes;
    private const int H = 8;

    private readonly LeanSigParameters _c;
    private readonly LeanSigHasher _decoder;
    private readonly int _dimension, _pathElements, _m;

    private readonly bool[] _ok = new bool[Lanes];
    private readonly ulong[] _epochs = new ulong[Lanes];
    private readonly uint[] _param = new uint[5 * Lanes];      // internal, element-major
    private readonly uint[] _root = new uint[H * Lanes];       // canonical, root[8 k + i]
    private readonly uint[] _rho;                              // canonical, rho[7 k + i]
    private readonly uint[] _path;                             // canonical, per lane one after another
    private readonly uint[] _chains;                           // internal, job (k, j) at 8 (DIM k + j)
    private readonly byte[] _digits, _starts, _steps;          // per job
    private readonly int[] _order;
    private readonly uint[] _ends;                             // internal, element-major
    private readonly uint[] _hash;                             // canonical, hash[m k + i]
    private readonly uint[] _limbs = new uint[9];
    private readonly uint[] _state = new uint[24 * Lanes], _input = new uint[24 * Lanes];
    private readonly uint[] _node = new uint[H * Lanes];
    private readonly uint[] _laneDigests = new uint[H * Lanes], _laneParam = new uint[5 * Lanes];
    private readonly uint[] _tweakLow = new uint[Lanes], _tweakHigh = new uint[Lanes];
    private readonly int[] _job = new int[Lanes], _left = new int[Lanes];
    private readonly uint[] _tweakCanonical = new uint[Lanes];
    private readonly uint[] _baseLow = new uint[Lanes], _baseHigh = new uint[Lanes], _baseHighNext = new uint[Lanes];
    private readonly byte[] _jobLane;

    [ThreadStatic] private static LeanSigBatchVerifier? t_verifier;

    /// <summary>The verifier of this thread for a configuration, made once and reused (no allocation per call).</summary>
    public static LeanSigBatchVerifier ForThread(LeanSigParameters c)
    {
        LeanSigBatchVerifier? verifier = t_verifier;
        if (verifier is null || !ReferenceEquals(verifier._c, c)) t_verifier = verifier = new LeanSigBatchVerifier(c);
        return verifier;
    }

    private LeanSigBatchVerifier(LeanSigParameters c)
    {
        _c = c;
        _decoder = new LeanSigHasher(c, new uint[c.ParameterLength]);
        _dimension = c.Dimension;
        _pathElements = c.LogLifetime * H;
        _m = c.MessageHashLength;
        _rho = new uint[c.RandomnessLength * Lanes];
        _path = new uint[_pathElements * Lanes];
        _chains = new uint[H * _dimension * Lanes];
        _digits = new byte[_dimension * Lanes];
        _starts = new byte[_dimension * Lanes];
        _steps = new byte[_dimension * Lanes];
        _order = new int[_dimension * Lanes];
        _jobLane = new byte[_dimension * Lanes];
        for (int job = 0; job < _jobLane.Length; job++) _jobLane[job] = (byte)(job / _dimension);
        _ends = new uint[H * _dimension * Lanes];
        _hash = new uint[_m * Lanes];
    }

    /// <summary>
    /// Verifies up to sixteen signatures. Lane k reads its public key, epoch, message and signature at k times
    /// the stride (a stride of zero shares one value); returns a mask with bit k set when signature k is valid.
    /// </summary>
    [SkipLocalsInit]
    public int Verify(int count, ReadOnlySpan<byte> publicKeys, int keyStride, ReadOnlySpan<ulong> epochs, int epochStride,
        ReadOnlySpan<byte> messages, int messageStride, ReadOnlySpan<byte> signatures)
    {
        LeanSigParameters c = _c;
        int pkLength = c.PublicKeyLength, sigLength = c.SignatureLength, rhoLength = c.RandomnessLength;
        Span<uint> key = stackalloc uint[H + 5];
        for (int k = 0; k < Lanes; k++)
        {
            bool ok = k < count;
            ulong epoch = ok ? epochs[k * epochStride] : 0;
            if (ok)
            {
                ok = LeanSigCodec.ReadElements(publicKeys.Slice(k * keyStride, pkLength), key)
                    & LeanSigSignature.TryRead(c, signatures.Slice(k * sigLength, sigLength), _path.AsSpan(_pathElements * k, _pathElements),
                        _rho.AsSpan(rhoLength * k, rhoLength), _chains.AsSpan(H * _dimension * k, H * _dimension))
                    & epoch < c.Lifetime;
            }
            if (!ok) key.Clear();
            _ok[k] = ok;
            _epochs[k] = ok ? epoch : 0;
            for (int i = 0; i < H; i++) _root[H * k + i] = key[i];
            for (int i = 0; i < 5; i++) _param[Lanes * i + k] = ToInternal(key[H + i]);
        }
        // The message hashes: limbs of the message, parameter, epoch tweak, rho, zero.
        if (messageStride == 0) LeanSigHasher.EncodeMessage(messages[..32], _limbs);
        for (int k = 0; k < Lanes; k++)
        {
            if (messageStride != 0)
            {
                if (_ok[k]) LeanSigHasher.EncodeMessage(messages.Slice(k * messageStride, 32), _limbs);
                else Array.Clear(_limbs);
            }
            for (int i = 0; i < 9; i++) _input[Lanes * i + k] = ToInternal(_limbs[i]);
            for (int i = 0; i < 5; i++) _input[Lanes * (9 + i) + k] = _param[Lanes * i + k];
            LeanSigHasher.Tweak((_epochs[k] << 8) | 2, out _input[Lanes * 14 + k], out _input[Lanes * 15 + k]);
            for (int i = 0; i < 7; i++) _input[Lanes * (16 + i) + k] = ToInternal(_rho[rhoLength * k + i]);
            _input[Lanes * 23 + k] = 0;
        }
        _input.CopyTo(_state, 0);
        LeanSigPoseidon.Permute24X16(_state);
        int m = _m, dimension = _dimension;
        for (int k = 0; k < Lanes; k++)
        {
            for (int i = 0; i < m; i++) _hash[m * k + i] = FromInternal(LeanSigField.Add(_state[Lanes * i + k], _input[Lanes * i + k]));
            Span<byte> digits = _digits.AsSpan(dimension * k, dimension);
            if (!_ok[k] || !_decoder.Decode(_hash.AsSpan(m * k, m), digits)) { _ok[k] = false; digits.Clear(); }
        }
        // Every chain of every valid signature from its released value to its end.
        int jobs = 0;
        for (int k = 0; k < Lanes; k++)
        {
            ulong packedEpoch = _epochs[k] << 24;
            _baseLow[k] = (uint)(packedEpoch % LeanSigField.P);
            uint high = (uint)(packedEpoch / LeanSigField.P);
            _baseHigh[k] = ToInternal(high);
            _baseHighNext[k] = ToInternal(high + 1);
            int last = c.Base - 1;
            for (int j = 0; j < dimension; j++)
            {
                int job = dimension * k + j;
                _starts[job] = _digits[job];
                _steps[job] = _ok[k] ? (byte)(last - _digits[job]) : (byte)0;
            }
            if (_ok[k]) LeanSigVectors.MulConstant(_chains.AsSpan(H * dimension * k, H * dimension), ToInternalFactor);
        }
        for (int length = c.Base - 1; length > 0; length--)
            for (int job = 0; job < dimension * Lanes; job++)
                if (_steps[job] == length) _order[jobs++] = job;
        WalkChains(jobs);

        // The leaves: the sponge over parameter, tweak and chain ends, all lanes at once.
        for (int k = 0; k < Lanes; k++)
            for (int e = 0; e < H * dimension; e++) _ends[Lanes * e + k] = _chains[H * dimension * k + e];
        Leaves();

        // The Merkle paths.
        Span<ulong> position = stackalloc ulong[Lanes];
        for (int k = 0; k < Lanes; k++) position[k] = _epochs[k];
        for (int level = 0; level < c.LogLifetime; level++)
        {
            for (int i = 0; i < 5; i++) _param.AsSpan(Lanes * i, Lanes).CopyTo(_input.AsSpan(Lanes * i));
            for (int k = 0; k < Lanes; k++)
            {
                bool isLeft = (position[k] & 1) == 0;
                position[k] >>= 1;
                LeanSigHasher.Tweak(LeanSigHasher.TreeTweak(level + 1, position[k]), out _input[Lanes * 5 + k], out _input[Lanes * 6 + k]);
                int nodeRow = isLeft ? 7 : 7 + H, siblingRow = isLeft ? 7 + H : 7;
                int sibling = _pathElements * k + H * level;
                for (int i = 0; i < H; i++)
                {
                    _input[Lanes * (nodeRow + i) + k] = _node[Lanes * i + k];
                    _input[Lanes * (siblingRow + i) + k] = ToInternal(_path[sibling + i]);
                }
                _input[Lanes * 23 + k] = 0;
            }
            _input.CopyTo(_state, 0);
            LeanSigPoseidon.Permute24X16(_state);
            _state.AsSpan(0, H * Lanes).CopyTo(_node);
            LeanSigVectors.Add(_node, _input);
        }
        int valid = 0;
        for (int k = 0; k < count; k++)
        {
            uint difference = 0;
            for (int i = 0; i < H; i++) difference |= FromInternal(_node[Lanes * i + k]) ^ _root[H * k + i];
            if (_ok[k] && difference == 0) valid |= 1 << k;
        }
        return valid;
    }

    /// <summary>
    /// The chain jobs in <see cref="_order"/>: job (k, j) from step starts[job] for steps[job] steps, in sixteen
    /// lanes refilled as chains finish; each lane carries the parameter and epoch of its own signature.
    /// </summary>
    private void WalkChains(int pending)
    {
        int dimension = _dimension;
        uint[] lanes = _laneDigests, laneParam = _laneParam;
        Array.Fill(_job, -1);
        int taken = 0, active = 0;
        Span<uint> state = _state.AsSpan(0, 16 * Lanes);
        while (true)
        {
            for (int l = 0; l < Lanes && taken < pending; l++)
            {
                if (_job[l] >= 0) continue;
                int job = _order[taken++];
                _job[l] = job;
                _left[l] = _steps[job];
                int k = _jobLane[job];
                // The packed tweak is epoch 2^24 + (chain 2^16 + step 2^8), the second part below p: one wrap at most.
                uint low = _baseLow[k] + (uint)(((job - k * dimension) << 16) | ((_starts[job] + 1) << 8));
                bool wrap = low >= LeanSigField.P;
                if (wrap) low -= LeanSigField.P;
                _tweakCanonical[l] = low;
                _tweakLow[l] = ToInternal(low);
                _tweakHigh[l] = wrap ? _baseHighNext[k] : _baseHigh[k];
                for (int i = 0; i < H; i++) lanes[Lanes * i + l] = _chains[H * job + i];
                for (int i = 0; i < 5; i++) laneParam[Lanes * i + l] = _param[Lanes * i + k];
                active++;
            }
            if (active == 0) break;
            lanes.AsSpan().CopyTo(state);
            laneParam.AsSpan().CopyTo(state[(H * Lanes)..]);
            _tweakLow.AsSpan().CopyTo(state[(13 * Lanes)..]);
            _tweakHigh.AsSpan().CopyTo(state[(14 * Lanes)..]);
            state.Slice(15 * Lanes, Lanes).Clear();
            LeanSigPoseidon.Permute16X16(state);
            LeanSigVectors.Add(lanes, state[..(H * Lanes)]);
            for (int l = 0; l < Lanes; l++)
            {
                if (_job[l] < 0) continue;
                LeanSigHasher.NextChainStep(ref _tweakCanonical[l], ref _tweakLow[l], ref _tweakHigh[l]);
                if (--_left[l] > 0) continue;
                for (int i = 0; i < H; i++) _chains[H * _job[l] + i] = lanes[Lanes * i + l];
                _job[l] = -1;
                active--;
            }
        }
    }

    /// <summary>The leaf of every lane into <see cref="_node"/>: the sponge of LeanSigHasher.LeafX16, per-lane parameter.</summary>
    private void Leaves()
    {
        uint[] capacity = _c.LeafCapacity;
        int cap = capacity.Length, rate = 24 - cap;
        Span<uint> state = _state;
        for (int i = 0; i < cap; i++) state.Slice(i * Lanes, Lanes).Fill(capacity[i]);
        for (int k = 0; k < Lanes; k++) LeanSigHasher.Tweak(LeanSigHasher.TreeTweak(0, _epochs[k]), out _tweakLow[k], out _tweakHigh[k]);
        int total = 7 + H * _dimension;
        for (int offset = 0; offset < total; offset += rate)
        {
            for (int i = 0; i < rate; i++)
            {
                int e = offset + i;
                Span<uint> target = state.Slice((cap + i) * Lanes, Lanes);
                if (e < 5) _param.AsSpan(Lanes * e, Lanes).CopyTo(target);
                else if (e == 5) _tweakLow.CopyTo(target);
                else if (e == 6) _tweakHigh.CopyTo(target);
                else if (e < total) _ends.AsSpan((e - 7) * Lanes, Lanes).CopyTo(target);
                else target.Clear();
            }
            LeanSigPoseidon.Permute24X16(state);
        }
        state.Slice(cap * Lanes, H * Lanes).CopyTo(_node);
    }
}
