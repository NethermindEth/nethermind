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

namespace Nethermind.Eez.Attester;

internal sealed class StreamingIdentity : IDisposable
{
    internal const string ValidationIdentityHeader = "eez-validation-identity-bin";
    internal const string LoopbackOwner = "loopback";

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

    internal static StreamingIdentity Load(string? directory, IPEndPoint listenAddress, bool requiresTlsOffLoopback = true)
    {
        if (directory is null)
            return !requiresTlsOffLoopback || IPAddress.IsLoopback(listenAddress.Address) ? new StreamingIdentity()
                : throw new FormatException("non-loopback prover listener requires EEZ_PROOF_SIGNER_TLS_DIR");
        if (!Path.IsPathFullyQualified(directory)) throw new FormatException("prover TLS directory must be absolute");
        X509Certificate2Collection authorities = [];
        authorities.ImportFromPemFile(Path.Combine(directory, "ca.pem"));
        using X509Certificate2 pem = X509Certificate2.CreateFromPemFile(Path.Combine(directory, "cert.pem"), Path.Combine(directory, "key.pem"));
        X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
        return new StreamingIdentity(certificate, authorities, File.ReadAllLines(Path.Combine(directory, "allowed-clients.sha256")));
    }

    internal string Authenticate(ServerCallContext context)
    {
        if (Certificate is null) return LoopbackOwner;
        HttpContext http = context.GetHttpContext();
        return Authenticate(http.Request.IsHttps && context.AuthContext.IsPeerAuthenticated, http.Connection.ClientCertificate, DateTimeOffset.UtcNow);
    }

    internal string Authenticate(bool authenticatedTls, X509Certificate2? certificate, DateTimeOffset now)
    {
        if (!authenticatedTls || !IsTrusted(certificate, now))
            throw new RpcException(new Status(StatusCode.Unauthenticated, "authenticated composer certificate required"));
        return certificate!.GetCertHashString(HashAlgorithmName.SHA256);
    }

    internal static void RequireMatchingValidationIdentity(Metadata headers, ByteString? expectedIdentity)
    {
        if (expectedIdentity is null) return;

        Metadata.Entry received = headers.Get(ValidationIdentityHeader)
            ?? throw new RpcException(new Status(StatusCode.FailedPrecondition, "offline validation identity metadata is required"));
        if (!received.ValueBytes.AsSpan().SequenceEqual(expectedIdentity.Span))
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "validation identity mismatch"));
    }

    internal bool IsTrusted(X509Certificate2? certificate, DateTimeOffset now)
    {
        if (certificate is null || !_allowed.Contains(certificate.GetCertHashString(HashAlgorithmName.SHA256))) return false;
        using X509Chain chain = new();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(_authorities);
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
