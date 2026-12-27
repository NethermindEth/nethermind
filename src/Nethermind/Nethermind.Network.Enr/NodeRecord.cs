// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Crypto;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Network.Enr;

/// <summary>
/// Represents an Ethereum Node Record (ENR) as defined in https://eips.ethereum.org/EIPS/eip-778
/// </summary>
public class NodeRecord
{
    // EIP-778 limits an encoded ENR to 300 bytes (400 Base64Url chars + 4-char "enr:" prefix).
    private const int MaxRecordSize = 300;
    private const string EnrPrefix = "enr:";
    private const int MaxEnrStringLength = 404;

    private static readonly IEcdsa DefaultEcdsa = new Ecdsa();

    private ulong _enrSequence;

    private string? _enrString;

    private Hash256? _contentHash;

    private Signature? _signature;

    private SortedList<string, EnrContentEntry> Entries { get; } = new(8, StringComparer.Ordinal);

    internal byte[]? OriginalRlp { get; set; }

    /// <summary>
    /// Represents the version / id / sequence of the node record data. It should be increased by one with each
    /// update to the node data. Setting sequence on this class wipes out <see cref="ToString"/> and
    /// <see cref="ContentHash"/>.
    /// </summary>
    public ulong EnrSequence
    {
        get => _enrSequence;
        set
        {
            if (_enrSequence != value)
            {
                _enrSequence = value;
                _enrString = null;
                _contentHash = null;
                Signature = null;
            }
        }
    }

    /// <summary>
    /// Returns a base64 string representing a signed node record with the <c>enr:</c> prefix.
    /// </summary>
    public override string ToString() => _enrString ??= CreateEnrString();

    /// <summary>
    /// Hash of the content, i.e. Keccak([seq, k, v, ...]) as defined in https://eips.ethereum.org/EIPS/eip-778
    /// </summary>
    public Hash256 ContentHash
    {
        get
        {
            return _contentHash ??= CalculateContentHash();
        }
    }

    private Hash256 CalculateContentHash()
    {
        int length = Rlp.LengthOfSequence(GetContentLengthWithoutSignature());
        using ArrayPoolSpan<byte> buffer = new(length);
        RlpWriter writer = RlpWriter.ContentWriter(buffer);
        EncodeContent(ref writer);
        Rlp.CheckLength(in writer, length);
        return Keccak.Compute(buffer);
    }

    /// <summary>
    /// A signature resulting from a secp256k1 signing of the [seq, k, v, ...] content.
    /// </summary>
    public Signature? Signature
    {
        get => _signature;
        set
        {
            _signature = value;
            OriginalRlp = null;
            _enrString = null;
            _contentHash = null;
        }
    }

    public bool Snap { get; set; }

    public NodeRecord() => SetEntry(IdEntry.Instance);

    /// <summary>
    /// Gets the IP address advertised for node traffic.
    /// </summary>
    public IPAddress? Ip =>
        TryGetTcpEndpoint(out IPEndPoint? tcpEndpoint) ? tcpEndpoint.Address :
        TryGetDiscoveryEndpoint(out IPEndPoint? discoveryEndpoint) ? discoveryEndpoint.Address :
        GetObj<IPAddress>(EnrContentKey.Ip) ?? GetObj<IPAddress>(EnrContentKey.Ip6);

    /// <summary>
    /// Gets the UDP port advertised for discovery traffic.
    /// </summary>
    /// <remarks>
    /// For IPv6, <c>udp6</c> is preferred and <c>udp</c> is used as the EIP-778 fallback.
    /// </remarks>
    public int? DiscoveryPort => TryGetDiscoveryEndpoint(out IPEndPoint? endpoint) ? endpoint.Port : null;

    /// <summary>
    /// Gets the TCP port advertised for RLPx traffic.
    /// </summary>
    /// <remarks>
    /// For IPv6, <c>tcp6</c> is preferred and <c>tcp</c> is used as the EIP-778 fallback.
    /// </remarks>
    public int? TcpPort => TryGetTcpEndpoint(out IPEndPoint? endpoint) ? endpoint.Port : null;

    /// <summary>
    /// Tries to get the UDP discovery endpoint from matching ENR address and port entries.
    /// </summary>
    /// <param name="endpoint">The discovery endpoint when the ENR contains a usable UDP endpoint.</param>
    /// <returns><see langword="true"/> when a usable discovery endpoint is present; otherwise <see langword="false"/>.</returns>
    public bool TryGetDiscoveryEndpoint([MaybeNullWhen(false)] out IPEndPoint endpoint)
        => TryGetEndpoint(EnrContentKey.Udp, EnrContentKey.Udp6, out endpoint);

    /// <summary>
    /// Tries to get the UDP discovery endpoint for an address family from matching ENR address and port entries.
    /// </summary>
    /// <param name="addressFamily">The IPv4 or IPv6 address family to select.</param>
    /// <param name="endpoint">The discovery endpoint when the ENR contains a usable UDP endpoint for the family.</param>
    /// <returns><see langword="true"/> when a usable discovery endpoint is present; otherwise <see langword="false"/>.</returns>
    public bool TryGetDiscoveryEndpoint(AddressFamily addressFamily, [MaybeNullWhen(false)] out IPEndPoint endpoint)
        => TryGetEndpoint(EnrContentKey.Udp, EnrContentKey.Udp6, addressFamily, out endpoint);

    /// <summary>
    /// Tries to get the TCP RLPx endpoint from matching ENR address and port entries.
    /// </summary>
    /// <param name="endpoint">The TCP endpoint when the ENR contains a usable RLPx endpoint.</param>
    /// <returns><see langword="true"/> when a usable TCP endpoint is present; otherwise <see langword="false"/>.</returns>
    public bool TryGetTcpEndpoint([MaybeNullWhen(false)] out IPEndPoint endpoint)
        => TryGetEndpoint(EnrContentKey.Tcp, EnrContentKey.Tcp6, out endpoint);

    /// <summary>
    /// Tries to get the TCP RLPx endpoint for an address family from matching ENR address and port entries.
    /// </summary>
    /// <param name="addressFamily">The IPv4 or IPv6 address family to select.</param>
    /// <param name="endpoint">The TCP endpoint when the ENR contains a usable RLPx endpoint for the family.</param>
    /// <returns><see langword="true"/> when a usable TCP endpoint is present; otherwise <see langword="false"/>.</returns>
    public bool TryGetTcpEndpoint(AddressFamily addressFamily, [MaybeNullWhen(false)] out IPEndPoint endpoint)
        => TryGetEndpoint(EnrContentKey.Tcp, EnrContentKey.Tcp6, addressFamily, out endpoint);

    /// <summary>Tries to get a libp2p QUIC endpoint for an address family.</summary>
    public bool TryGetQuicEndpoint(AddressFamily addressFamily, [MaybeNullWhen(false)] out IPEndPoint endpoint)
        => TryGetEndpoint(EnrContentKey.Quic, EnrContentKey.Quic6, addressFamily, out endpoint, allowIpv4PortFallback: false);

    private bool TryGetEndpoint(string ipv4PortKey, string ipv6PortKey, [MaybeNullWhen(false)] out IPEndPoint endpoint)
    {
        if (TryGetEndpoint(ipv4PortKey, ipv6PortKey, AddressFamily.InterNetwork, out endpoint))
        {
            return true;
        }

        return TryGetEndpoint(ipv4PortKey, ipv6PortKey, AddressFamily.InterNetworkV6, out endpoint);
    }

    private bool TryGetEndpoint(
        string ipv4PortKey,
        string ipv6PortKey,
        AddressFamily addressFamily,
        [MaybeNullWhen(false)] out IPEndPoint endpoint,
        bool allowIpv4PortFallback = true)
    {
        string? addressKey = addressFamily switch
        {
            AddressFamily.InterNetwork => EnrContentKey.Ip,
            AddressFamily.InterNetworkV6 => EnrContentKey.Ip6,
            _ => null
        };
        if (addressKey is null)
        {
            endpoint = null;
            return false;
        }

        IPAddress? address = GetObj<IPAddress>(addressKey);
        bool hasExpectedFamily = addressFamily == AddressFamily.InterNetwork
            ? address?.AddressFamily == AddressFamily.InterNetwork
            : address?.AddressFamily == AddressFamily.InterNetworkV6 &&
              !address.IsIPv4MappedToIPv6;
        if (!hasExpectedFamily)
        {
            endpoint = null;
            return false;
        }

        bool hasPort = addressFamily == AddressFamily.InterNetwork
            ? TryGetPort(ipv4PortKey, out int port)
            : TryGetPort(ipv6PortKey, out port) || allowIpv4PortFallback && TryGetPort(ipv4PortKey, out port);

        if (hasPort)
        {
            endpoint = new IPEndPoint(address!, port);
            return true;
        }

        endpoint = null;
        return false;
    }

    private bool TryGetPort(string portKey, out int port)
    {
        int? value = GetValue<int>(portKey);
        if (value is null || value.Value == 0 || (uint)value.Value > ushort.MaxValue)
        {
            port = 0;
            return false;
        }

        port = value.Value;
        return true;
    }

    [SkipLocalsInit]
    public static NodeRecord FromEnrString(string enrString)
    {
        ArgumentNullException.ThrowIfNull(enrString);
        if (!enrString.StartsWith(EnrPrefix, StringComparison.Ordinal))
        {
            throw new ArgumentException("ENR must start with the 'enr:' prefix.", nameof(enrString));
        }

        Unsafe.SkipInit(out EnrByteBuffer buffer);
        Span<byte> rlp = buffer;
        OperationStatus status = Base64Url.DecodeFromChars(enrString.AsSpan(EnrPrefix.Length), rlp, out _, out int bytesWritten);
        if (status == OperationStatus.DestinationTooSmall)
        {
            throw new RlpReaderException("RLP received for ENR is bigger than 300 bytes");
        }

        if (status != OperationStatus.Done)
        {
            throw new FormatException("ENR contains invalid Base64Url data.");
        }

        NodeRecord nodeRecord = FromBytes(rlp[..bytesWritten]);
        nodeRecord._enrString = enrString;
        return nodeRecord;
    }

    public static NodeRecord FromBytes(ReadOnlySpan<byte> bytes)
        => FromBytes(bytes, DefaultEcdsa);

    public static NodeRecord FromBytes(ReadOnlySpan<byte> bytes, IEcdsa ecdsa)
    {
        ArgumentNullException.ThrowIfNull(ecdsa);

        NodeRecordSigner signer = new(ecdsa);
        RlpReader reader = new(bytes);
        NodeRecord nodeRecord = signer.Deserialize(ref reader);
        if (reader.HasNext)
        {
            throw new RlpReaderException("Unexpected trailing bytes in ENR.");
        }

        if (!signer.Verify(nodeRecord))
        {
            throw new RlpReaderException("Invalid ENR signature.");
        }

        return nodeRecord;
    }

    /// <summary>
    /// Sets one of the record entries. Entries are then automatically sorted by keys.
    /// </summary>
    /// <param name="entry"></param>
    public void SetEntry(EnrContentEntry entry)
    {
        string sortKey = entry.SortKey;
        if (Entries.ContainsKey(sortKey))
        {
            EnrSequence++;
        }

        Entries[sortKey] = entry;
        OriginalRlp = null;
        _enrString = null;
        _contentHash = null;
        _signature = null;
    }

    /// <summary>
    /// Checks whether an ENR entry with the specified key is present.
    /// </summary>
    /// <param name="entryKey">Key of the entry to check.</param>
    /// <returns><see langword="true"/> when the entry is present; otherwise <see langword="false"/>.</returns>
    public bool HasEntry(string entryKey) => Entries.ContainsKey(EnrContentEntry.GetSortKey(entryKey));

    /// <summary>
    /// Gets a record entry value (in case of the value types). Use <see cref="GetObj{TValue}"/> for reference types./>
    /// </summary>
    /// <param name="entryKey">Key of the entry to retrieve.</param>
    /// <typeparam name="TValue">Type of the entry value.</typeparam>
    /// <returns>Value of the entry or <value>null</value> if the entry is missing.</returns>
    public TValue? GetValue<TValue>(string entryKey) where TValue : struct
    {
        if (Entries.TryGetValue(EnrContentEntry.GetSortKey(entryKey), out EnrContentEntry? value))
        {
            EnrContentEntry<TValue> entry = (EnrContentEntry<TValue>)value;
            return entry.Value;
        }

        return null;
    }

    /// <summary>
    /// Gets a record entry value (in case of the ref types). Use <see cref="GetValue{TValue}"/> for value types./>
    /// </summary>
    /// <param name="entryKey">Key of the entry to retrieve.</param>
    /// <typeparam name="TValue">Type of the entry value.</typeparam>
    /// <returns>Value of the entry or <value>null</value> if the entry is missing.</returns>
    public TValue? GetObj<TValue>(string entryKey) where TValue : class
    {
        if (Entries.TryGetValue(EnrContentEntry.GetSortKey(entryKey), out EnrContentEntry? value))
        {
            EnrContentEntry<TValue> entry = (EnrContentEntry<TValue>)value;
            return entry.Value;
        }

        return null;
    }

    /// <summary>
    /// Needed for an optimized content serialization. We serialize content to calculate signatures.
    /// </summary>
    /// <returns>Length of the Rlp([seq, k, v, ...]) when calculated without the RLP sequence prefix.</returns>
    private int GetContentLengthWithoutSignature()
    {
        int contentLength =
            Rlp.LengthOf(EnrSequence); // this is a different meaning of a sequence than the RLP sequence
        for (int i = 0; i < Entries.Count; i++)
        {
            contentLength += Entries.GetValueAtIndex(i).GetRlpLength();
        }

        return contentLength;
    }

    /// <summary>
    /// Needed for optimized RLP serialization.
    /// </summary>
    /// <returns>Length of the Rlp([signature, seq, k, v, ...]) when calculated without the RLP sequence prefix.</returns>
    private int GetContentLengthWithSignature() => GetContentLengthWithoutSignature() + 64 + 2;

    /// <summary>
    /// Needed for optimized RLP serialization when a proper length byte array has to be allocated upfront.
    /// </summary>
    /// <returns>Length of the Rlp([signature, seq, k, v, ...])</returns>
    public int GetRlpLengthWithSignature() => OriginalRlp?.Length ?? Rlp.LengthOfSequence(
        GetContentLengthWithSignature());

    /// <summary>
    /// Applies Rlp([seq, k, v, ...]]).
    /// </summary>
    /// <param name="writer">An RLP writer to encode the content to.</param>
    private void EncodeContent(ref RlpWriter writer)
    {
        if (OriginalRlp is not null)
        {
            RlpReader fields = new RlpReader(OriginalRlp).EnterSequence(out _);
            fields.SkipItem();
            ReadOnlySpan<byte> content = fields.ReadRaw(fields.Remaining);
            RlpSequence original = writer.StartSequence(content.Length);
            writer.WriteEncoded(content);
            writer.EndSequence(original);
            return;
        }

        int contentLength = GetContentLengthWithoutSignature();
        RlpSequence sequence = writer.StartSequence(contentLength);
        writer.Encode(EnrSequence);
        for (int i = 0; i < Entries.Count; i++)
        {
            Entries.GetValueAtIndex(i).Encode(ref writer);
        }

        writer.EndSequence(sequence);
    }

    /// <summary>
    /// Added here for diagnostic purposes - hes is easier to read and compare.
    /// </summary>
    /// <returns>Rlp([signature, seq, k, v, ...]) as a hex string</returns>
    public string GetHex() => ToRlpBytes().AsSpan().ToHexString();

    public byte[] ToRlpBytes()
    {
        if (OriginalRlp is not null)
        {
            return OriginalRlp.ToArray();
        }

        int rlpLength = GetRlpLengthWithSignature();
        byte[] bytes = GC.AllocateUninitializedArray<byte>(rlpLength);
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        Encode(ref writer);
        Rlp.CheckLength(in writer, rlpLength);
        return bytes;
    }

    /// <summary>
    /// Applies Rlp([signature, seq, k, v, ...]]).
    /// </summary>
    /// <param name="writer">An RLP writer to encode the content to.</param>
    public void Encode(ref RlpWriter writer)
    {
        if (OriginalRlp is not null)
        {
            writer.WriteEncoded(OriginalRlp);
            return;
        }

        RequireSignature();

        int contentLength = GetContentLengthWithSignature();
        RlpSequence sequence = writer.StartSequence(contentLength);
        writer.Encode(Signature!.Bytes);
        writer.Encode(EnrSequence);
        for (int i = 0; i < Entries.Count; i++)
        {
            Entries.GetValueAtIndex(i).Encode(ref writer);
        }

        writer.EndSequence(sequence);
    }

    [SkipLocalsInit]
    private string CreateEnrString()
    {
        RequireSignature();

        if (OriginalRlp is not null)
        {
            return EncodeEnrString(OriginalRlp);
        }

        int rlpLength = GetRlpLengthWithSignature();
        if (rlpLength <= MaxRecordSize)
        {
            Unsafe.SkipInit(out EnrByteBuffer buffer);
            Span<byte> rlp = ((Span<byte>)buffer)[..rlpLength];
            EncodeToSpan(rlp);
            return EncodeEnrString(rlp);
        }

        using ArrayPoolSpan<byte> bytes = new(rlpLength);
        EncodeToSpan(bytes);
        return EncodeEnrString(bytes);
    }

    private void EncodeToSpan(Span<byte> destination)
    {
        RlpWriter writer = RlpWriter.ContentWriter(destination);
        Encode(ref writer);
        Rlp.CheckLength(in writer, destination.Length);
    }

    [SkipLocalsInit]
    private static string EncodeEnrString(ReadOnlySpan<byte> rlp)
    {
        if (rlp.Length <= MaxRecordSize)
        {
            Unsafe.SkipInit(out EnrCharBuffer buffer);
            Span<char> chars = buffer;
            EnrPrefix.CopyTo(chars);
            int written = Base64Url.EncodeToChars(rlp, chars[EnrPrefix.Length..]);
            return new string(chars[..(EnrPrefix.Length + written)]);
        }

        return string.Concat(EnrPrefix, Base64Url.EncodeToString(rlp));
    }

    private void RequireSignature()
    {
        if (Signature is null)
        {
            throw new Exception("Cannot encode a node record with an empty signature.");
        }
    }

    [InlineArray(MaxRecordSize)]
    private struct EnrByteBuffer
    {
        private byte _element0;
    }

    [InlineArray(MaxEnrStringLength)]
    private struct EnrCharBuffer
    {
        private char _element0;
    }
}
