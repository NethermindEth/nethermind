// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.Json;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using static Nethermind.Facade.Eth.RpcTransaction.AuthorizationListForRpc;

namespace Nethermind.Facade.Eth.RpcTransaction;

[JsonConverter(typeof(JsonConverter))]
public class AuthorizationListForRpc : IEnumerable<RpcAuthTuple>
{
    private readonly IEnumerable<RpcAuthTuple> _tuples;
    private readonly int? _count;

    public AuthorizationListForRpc()
    {
        _tuples = Array.Empty<RpcAuthTuple>();
        _count = 0;
    }

    private AuthorizationListForRpc(IEnumerable<RpcAuthTuple> tuples, int? count = null)
    {
        _tuples = tuples;
        _count = count;
    }

    public int Count
    {
        get
        {
            if (_count is { } count) return count;
            if (_tuples is ICollection<RpcAuthTuple> collection) return collection.Count;
            int total = 0;
            foreach (RpcAuthTuple _ in _tuples) total++;
            return total;
        }
    }

    public class RpcAuthTuple
    {
        public UInt256 ChainId { get; set; }
        public ulong Nonce { get; set; }
        public Address? Address { get; set; }
        public ulong? YParity { get; set; }
        [JsonConverter(typeof(UInt256Converter))]
        public UInt256 S { get; set; }
        [JsonConverter(typeof(UInt256Converter))]
        public UInt256 R { get; set; }

        public RpcAuthTuple() { }

        public RpcAuthTuple(UInt256 chainId, ulong nonce, Address address, ulong yParity, UInt256 s, UInt256 r)
        {
            ChainId = chainId;
            Nonce = nonce;
            Address = address;
            YParity = yParity;
            S = s;
            R = r;
        }
    }

    public static AuthorizationListForRpc FromAuthorizationList(IEnumerable<AuthorizationTuple>? authorizationList)
    {
        if (authorizationList is null) return new AuthorizationListForRpc([], 0);
        int? count = authorizationList is IReadOnlyCollection<AuthorizationTuple> roc
            ? roc.Count
            : authorizationList is ICollection<AuthorizationTuple> col
                ? col.Count
                : null;
        return new AuthorizationListForRpc(authorizationList.Select(static tuple =>
            new RpcAuthTuple(tuple.ChainId,
                    tuple.Nonce,
                    tuple.CodeAddress,
                    tuple.AuthoritySignature.V - Signature.VOffset,
                    new UInt256(tuple.AuthoritySignature.S.Span, true),
                    new UInt256(tuple.AuthoritySignature.R.Span, true))), count);
    }

    public AuthorizationTuple[] ToAuthorizationList() => _tuples
        .Select(static tuple => new AuthorizationTuple(
            tuple.ChainId,
            tuple.Address!,
            tuple.Nonce,
            new Signature(tuple.R, tuple.S, tuple.YParity.GetValueOrDefault() + Signature.VOffset))
        ).ToArray();

    public IEnumerator<RpcAuthTuple> GetEnumerator() => _tuples.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public class JsonConverter : JsonConverter<AuthorizationListForRpc>
    {
        public override AuthorizationListForRpc? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            List<RpcAuthTuple>? list = TypeInfoJsonSerializer.Deserialize<List<RpcAuthTuple>>(ref reader, options);
            if (list is not null)
            {
                foreach (RpcAuthTuple tuple in list)
                {
                    if (tuple.YParity is null)
                        throw new JsonException("missing yParity");
                }
            }
            return list is null ? null : new AuthorizationListForRpc(list, list.Count);
        }

        public override void Write(Utf8JsonWriter writer, AuthorizationListForRpc value, JsonSerializerOptions options) => TypeInfoJsonSerializer.Serialize(writer, value._tuples, options);
    }
}
