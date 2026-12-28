// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Logging;

namespace Nethermind.Network;

/// <summary>Controls discovery, dialing and persistence of non-public peer addresses.</summary>
public sealed class PeerAddressPolicy : IDisposable
{
    private static readonly ConditionalWeakTable<IIPResolver, PeerAddressPolicy> SharedPolicies = [];
    private static readonly Lock SharedPoliciesLock = new();

    private readonly IIPResolver? _resolver;
    private int _allowedAddresses = -1;
    private readonly Lock _snapshotLock = new();
    private bool _receivedSnapshot;
    private int _resolutionGeneration;
    private readonly LocalAddressSource _localAddresses;

    /// <summary>Creates a policy from the node's resolved addresses and local interfaces.</summary>
    public PeerAddressPolicy(IIPResolver resolver, LocalAddressSource localAddresses)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(localAddresses);
        _resolver = resolver;
        _localAddresses = localAddresses;
        _resolver.Resolved += OnResolved;
        _resolver.Changed += OnChanged;
        _ = ObserveResolution(generation: 0, refreshInterfaces: false);
    }

    /// <summary>Creates a policy that never resolves the external address, so it allows only what the local interfaces allow.</summary>
    internal PeerAddressPolicy(LocalAddressSource localAddresses)
    {
        ArgumentNullException.ThrowIfNull(localAddresses);
        _localAddresses = localAddresses;
    }

    /// <summary>Returns the policy shared by every caller that passes the same resolver.</summary>
    /// <remarks>
    /// For callers that do not receive the policy from the container. The policy lives as long as the resolver,
    /// so it is not disposed by the caller.
    /// </remarks>
    public static PeerAddressPolicy GetShared(IIPResolver resolver, ILogManager logManager)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(logManager);
        if (SharedPolicies.TryGetValue(resolver, out PeerAddressPolicy? policy)) return policy;

        // Created under a lock: a policy that lost a race would stay subscribed to the resolver.
        lock (SharedPoliciesLock)
        {
            if (!SharedPolicies.TryGetValue(resolver, out policy))
            {
                policy = new PeerAddressPolicy(resolver, new LocalAddressSource(logManager));
                SharedPolicies.Add(resolver, policy);
            }

            return policy;
        }
    }

    /// <summary>Creates a policy for callers that have no resolver; it allows private addresses only when a local interface is private.</summary>
    internal static PeerAddressPolicy CreateUnresolved(ILogManager logManager) => new(new LocalAddressSource(logManager));

    internal PeerAddressPolicy(IIPResolver.NethermindIp addresses, LocalAddressSource localAddresses)
    {
        ArgumentNullException.ThrowIfNull(localAddresses);
        _allowedAddresses = GetSnapshot(addresses.ExternalIp);
        _localAddresses = localAddresses;
    }

    /// <summary>Address classes reachable on the node's advertised network.</summary>
    /// <remarks>Unresolved external addresses fall back only to private LAN or ULA interfaces.</remarks>
    public PeerAddressPermissions AllowedAddresses
    {
        get
        {
            int permissions = Volatile.Read(ref _allowedAddresses);
            if (permissions >= 0) return (PeerAddressPermissions)permissions;
            return _localAddresses.HasPrivateInterface ? PeerAddressPermissions.Private : PeerAddressPermissions.None;
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_resolver is null) return;
        _resolver.Resolved -= OnResolved;
        _resolver.Changed -= OnChanged;
    }

    /// <remarks>
    /// Observes startup resolution, and changes reported by resolvers that do not raise
    /// <see cref="IIPResolver.Resolved"/>, in the background so policy reads never wait for external lookups.
    /// Only the latest observation is applied, and none once a resolved notification has been received.
    /// </remarks>
    private async Task ObserveResolution(int generation, bool refreshInterfaces)
    {
        try
        {
            IIPResolver.NethermindIp result = await _resolver!.Resolve();
            if (refreshInterfaces) _localAddresses.Refresh();
            int permissions = GetSnapshot(result.ExternalIp);
            lock (_snapshotLock)
            {
                if (!_receivedSnapshot && generation == _resolutionGeneration) Volatile.Write(ref _allowedAddresses, permissions);
            }
        }
        catch (Exception exception)
        {
            _localAddresses.LogResolutionFailure(exception);
        }
    }

    private void OnChanged(object? sender, EventArgs e)
    {
        // A resolver raising Resolved also reports every change through it.
        if (Volatile.Read(ref _receivedSnapshot)) return;
        _ = ObserveResolution(Interlocked.Increment(ref _resolutionGeneration), refreshInterfaces: true);
    }

    private void OnResolved(object? sender, IIPResolver.NethermindIp addresses)
    {
        _localAddresses.Refresh();
        int permissions = GetSnapshot(addresses.ExternalIp);
        lock (_snapshotLock)
        {
            _receivedSnapshot = true;
            Volatile.Write(ref _allowedAddresses, permissions);
        }
    }

    private static int GetSnapshot(IPAddress address)
        => ParsedIPAddress.Parse(address).IsWildcardOrNone ? -1 : (int)GetPermissions(address);

    internal static bool IsPrivateInterface(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out int length);
        return length == 4
            ? bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 || bytes[0] == 192 && bytes[1] == 168
            : (bytes[0] & 0xfe) == 0xfc;
    }

    internal static bool AllowsNonRoutable(IPAddress localAddress)
    {
        ParsedIPAddress parsed = ParsedIPAddress.Parse(localAddress);
        return !parsed.IsWildcardOrNone && parsed.IsLoopbackOrPrivateOrLinkLocal;
    }

    internal static PeerAddressPermissions GetPermissions(IPAddress address)
        => IsPrivateInterface(address) ? PeerAddressPermissions.Private
            : IsLoopbackOrLinkLocal(address) ? PeerAddressPermissions.All : PeerAddressPermissions.None;

    private static bool IsLoopbackOrLinkLocal(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        ParsedIPAddress parsed = ParsedIPAddress.Parse(address);
        return IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal ||
               parsed.Family == IpFamily.IPv4 && (parsed.V4 & 0xffff0000) == 0xa9fe0000;
    }

    internal static bool IsAcceptable(IPAddress address, PeerAddressPermissions permissions)
    {
        ParsedIPAddress parsed = ParsedIPAddress.Parse(address);
        return !parsed.IsWildcardOrNone && !parsed.IsMulticast && !parsed.IsSpecialUseAddress &&
               (!parsed.IsLoopbackOrPrivateOrLinkLocal ||
                (IsPrivateInterface(address)
                    ? (permissions & PeerAddressPermissions.Private) != 0
                    : (permissions & PeerAddressPermissions.LoopbackAndLinkLocal) != 0));
    }

    internal static bool IsSelfEndpoint(IPEndPoint remote, IPAddress localAddress, int localPort)
        => remote.Port == localPort && remote.Address.NormalizeMappedIPv4().Equals(localAddress.NormalizeMappedIPv4());
}

/// <summary>Reads and caches whether the host has a private network interface.</summary>
public sealed class LocalAddressSource
{
    private static readonly TimeSpan FailureRetryDelay = TimeSpan.FromMinutes(1);
    private readonly Func<IEnumerable<IPAddress>> _enumerate;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _lock = new();
    private int _privateInterfaceState;
    private bool _retryPending;
    private long _retryStarted;

    /// <summary>Creates a source backed by the operating system's network interfaces.</summary>
    public LocalAddressSource(ILogManager logManager) : this(logManager, NetworkInterface.GetAllNetworkInterfaces) { }

    internal LocalAddressSource(ILogManager logManager, Func<IEnumerable<NetworkInterface>> enumerateNetworks)
        : this(logManager, () => EnumerateAddresses(enumerateNetworks))
        => ArgumentNullException.ThrowIfNull(enumerateNetworks);

    internal LocalAddressSource(ILogManager logManager, Func<IEnumerable<IPAddress>> enumerate, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(logManager);
        ArgumentNullException.ThrowIfNull(enumerate);
        _enumerate = enumerate;
        _logger = logManager.GetClassLogger<LocalAddressSource>();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    internal bool HasPrivateInterface
    {
        get
        {
            int state = Volatile.Read(ref _privateInterfaceState);
            if (state != 0) return state == 2;
            lock (_lock)
            {
                if (_privateInterfaceState != 0) return _privateInterfaceState == 2;
                if (_retryPending && _timeProvider.GetElapsedTime(_retryStarted) < FailureRetryDelay) return false;
                try
                {
                    bool found = FindPrivateInterface();
                    Volatile.Write(ref _privateInterfaceState, found ? 2 : 1);
                    return found;
                }
                catch (Exception exception) when (exception is NetworkInformationException or PlatformNotSupportedException)
                {
                    _retryStarted = _timeProvider.GetTimestamp();
                    _retryPending = true;
                    if (_logger.IsWarn) _logger.Warn($"Could not enumerate local network interfaces: {exception.Message}");
                    return false;
                }
            }
        }
    }

    internal void Refresh()
    {
        lock (_lock)
        {
            Volatile.Write(ref _privateInterfaceState, 0);
        }
    }

    internal void LogResolutionFailure(Exception exception)
        => _logger.DebugError($"Peer address resolution failed: {exception}");

    private bool FindPrivateInterface()
    {
        foreach (IPAddress address in _enumerate())
            if (PeerAddressPolicy.IsPrivateInterface(address)) return true;
        return false;
    }

    private static IEnumerable<IPAddress> EnumerateAddresses(Func<IEnumerable<NetworkInterface>> enumerateNetworks)
    {
        foreach (NetworkInterface network in enumerateNetworks())
        {
            if (network.OperationalStatus != OperationalStatus.Up || network.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (UnicastIPAddressInformation address in network.GetIPProperties().UnicastAddresses)
                yield return address.Address;
        }
    }
}

/// <summary>Non-public address classes permitted for discovered peers.</summary>
[Flags]
public enum PeerAddressPermissions
{
    /// <summary>Only publicly routable addresses are permitted.</summary>
    None = 0,
    /// <summary>RFC1918 IPv4 and IPv6 unique local addresses are permitted.</summary>
    Private = 1,
    /// <summary>Loopback and link-local addresses are permitted.</summary>
    LoopbackAndLinkLocal = 2,
    /// <summary>All supported non-public address classes are permitted.</summary>
    All = Private | LoopbackAndLinkLocal
}
