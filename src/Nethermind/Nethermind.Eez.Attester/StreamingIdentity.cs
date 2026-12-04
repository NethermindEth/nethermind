// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Nethermind.Logging;

namespace Nethermind.Eez.Attester;

internal sealed class StreamingIdentity : IDisposable
{
    internal const string ValidationIdentityHeader = "eez-validation-identity-bin";
    internal const string LoopbackOwner = "loopback";
    private static readonly Oid ClientAuthentication = new("1.3.6.1.5.5.7.3.2");

    private readonly HashSet<string> _allowed = [with(StringComparer.Ordinal)];
    private readonly X509Certificate2Collection _authorities = [];

    internal X509Certificate2? Certificate { get; }

    internal StreamingIdentity() { }

    internal StreamingIdentity(X509Certificate2 certificate, X509Certificate2Collection authorities, IEnumerable<string> allowedFingerprints)
    {
        Certificate = certificate;
        _authorities = authorities;
        foreach (string grant in allowedFingerprints)
        {
            string line = grant.Trim();
            if (line.Length == 0) continue;
            string fingerprint = Convert.ToHexString(Convert.FromHexString(line.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? line.AsSpan(2) : line));
            if (fingerprint.Length != 64 || !_allowed.Add(fingerprint)) throw new FormatException("invalid or duplicate client certificate grant");
        }
        if (_allowed.Count == 0 || authorities.Count == 0) throw new FormatException("TLS requires a client CA and at least one client grant");
    }

    internal static StreamingIdentity Load(string? directory, IPEndPoint listenAddress, bool requiresTlsOffLoopback, ILogger logger)
    {
        if (directory is null)
        {
            if (IPAddress.IsLoopback(listenAddress.Address)) return new StreamingIdentity();
            if (requiresTlsOffLoopback) throw new FormatException("non-loopback prover listener requires EEZ_PROOF_SIGNER_TLS_DIR");
            if (logger.IsWarn) logger.Warn($"Prove is binding beyond loopback on {listenAddress}; restrict this operator endpoint to authorized composers");
            return new StreamingIdentity();
        }
        if (!Path.IsPathFullyQualified(directory)) throw new FormatException("prover TLS directory must be absolute");
        X509Certificate2Collection authorities = [];
        X509Certificate2? certificate = null;
        try
        {
            authorities.ImportFromPemFile(Path.Combine(directory, "ca.pem"));
            using (X509Certificate2 pem = X509Certificate2.CreateFromPemFile(Path.Combine(directory, "cert.pem"), Path.Combine(directory, "key.pem")))
                certificate = X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
            return new StreamingIdentity(certificate, authorities, File.ReadAllLines(Path.Combine(directory, "allowed-clients.sha256")));
        }
        catch
        {
            certificate?.Dispose();
            foreach (X509Certificate2 authority in authorities) authority.Dispose();
            throw;
        }
    }

    internal string Authenticate(ServerCallContext context)
    {
        if (Certificate is null) return LoopbackOwner;
        HttpContext http = context.GetHttpContext();
        if (!http.Request.IsHttps || !context.AuthContext.IsPeerAuthenticated || http.Connection.ClientCertificate is not { } certificate)
            throw Unauthenticated();
        return Grant(certificate);
    }

    internal string Authenticate(bool authenticatedTls, X509Certificate2? certificate, DateTimeOffset now)
    {
        if (!authenticatedTls || !IsChainTrusted(certificate, null, now)) throw Unauthenticated();
        return Grant(certificate!);
    }

    private string Grant(X509Certificate2 certificate)
    {
        string fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        if (!_allowed.Contains(fingerprint))
            throw new RpcException(new Status(StatusCode.PermissionDenied, "client certificate is not authorized"));
        return fingerprint;
    }

    private static RpcException Unauthenticated() => new(new Status(StatusCode.Unauthenticated, "authenticated composer certificate required"));

    internal static void RequireMatchingValidationIdentity(Metadata headers, ByteString? expectedIdentity)
    {
        if (expectedIdentity is null) return;

        Metadata.Entry received = headers.Get(ValidationIdentityHeader)
            ?? throw new RpcException(new Status(StatusCode.FailedPrecondition, "offline validation identity metadata is required"));
        if (!received.ValueBytes.AsSpan().SequenceEqual(expectedIdentity.Span))
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "validation identity mismatch"));
    }

    internal bool IsChainTrusted(X509Certificate2? certificate, X509Chain? presented, DateTimeOffset now)
    {
        if (certificate is null) return false;
        using X509Chain chain = new();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(_authorities);
        if (presented is not null)
        {
            chain.ChainPolicy.ExtraStore.AddRange(presented.ChainPolicy.ExtraStore);
            foreach (X509ChainElement element in presented.ChainElements) chain.ChainPolicy.ExtraStore.Add(element.Certificate);
        }
        chain.ChainPolicy.ApplicationPolicy.Add(ClientAuthentication);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationTime = now.UtcDateTime;
        return chain.Build(certificate);
    }

    public void Dispose()
    {
        Certificate?.Dispose();
        foreach (X509Certificate2 authority in _authorities) authority.Dispose();
    }
}
