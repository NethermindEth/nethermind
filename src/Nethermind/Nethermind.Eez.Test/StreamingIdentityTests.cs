// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Nethermind.Core.Test;
using Nethermind.Logging;
using Nethermind.Eez.Attester;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class StreamingIdentityTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 14, 0, 0, 0, TimeSpan.Zero);
    private TestTls _tls = null!;
    private StreamingIdentity _identity = null!;

    [SetUp]
    public void SetUp()
    {
        _tls = new TestTls();
        _identity = StreamingIdentity.Load(_tls.DirectoryPath, IPEndPoint.Parse("0.0.0.0:50062"), true, LimboLogs.Instance.GetClassLogger<StreamingIdentityTests>());
    }

    [TearDown]
    public void TearDown()
    {
        _identity.Dispose();
        _tls.Dispose();
    }

    [TestCase(0, false, StatusCode.FailedPrecondition)]
    [TestCase(31, false, StatusCode.FailedPrecondition)]
    [TestCase(32, false, StatusCode.FailedPrecondition)]
    [TestCase(32, true, StatusCode.OK)]
    public void Offline_profile_requires_its_exact_validation_identity(int headerLength, bool match, StatusCode expectedStatus)
    {
        byte[] expected = new byte[32];
        expected[0] = 1;
        Metadata headers = [];
        if (headerLength > 0)
            headers.Add(StreamingIdentity.ValidationIdentityHeader, match ? expected : new byte[headerLength]);

        Action validate = () => StreamingIdentity.RequireMatchingValidationIdentity(headers, ByteString.CopyFrom(expected));
        if (expectedStatus is StatusCode.OK)
            Assert.That(validate, Throws.Nothing);
        else
            Assert.That(validate, Throws.TypeOf<RpcException>().With.Property(nameof(RpcException.StatusCode)).EqualTo(expectedStatus));
    }

    [Test]
    public void Historical_profile_accepts_streams_without_validation_identity_metadata() =>
        Assert.That(() => StreamingIdentity.RequireMatchingValidationIdentity([], null), Throws.Nothing);

    [Test]
    public void Authenticate_GrantedLeafOfTheClientCa_UsesItsFingerprintAsOwner([Values] bool second)
    {
        X509Certificate2 client = second ? _tls.ClientB : _tls.ClientA;
        using X509Certificate2 copy = X509CertificateLoader.LoadCertificate(client.RawData);
        Assert.That(_identity.Authenticate(true, copy, Now), Is.EqualTo(TestTls.Fingerprint(client)),
            "grants accept upper or lower case, with or without 0x, and blank lines");
    }

    [TestCase("plaintext", StatusCode.Unauthenticated, TestName = "Authenticate_Plaintext_IsRejected")]
    [TestCase("missing", StatusCode.Unauthenticated, TestName = "Authenticate_MissingCertificate_IsRejected")]
    [TestCase("ungranted", StatusCode.PermissionDenied, TestName = "Authenticate_UngrantedLeafOfTheCa_IsPermissionDenied")]
    [TestCase("foreign", StatusCode.Unauthenticated, TestName = "Authenticate_GrantedFingerprintOutsideTheCa_IsRejected")]
    [TestCase("expired", StatusCode.Unauthenticated, TestName = "Authenticate_ExpiredCertificate_IsRejected")]
    [TestCase("future", StatusCode.Unauthenticated, TestName = "Authenticate_NotYetValidCertificate_IsRejected")]
    public void Authenticate_UnverifiedTransport_RejectsWithoutOwner(string mutation, StatusCode expected)
    {
        using X509Certificate2 ungranted = TestTls.Create("other", _tls.Authority);
        using X509Certificate2 foreign = TestTls.Create("foreign", null);
        using StreamingIdentity identity = mutation == "foreign"
            ? new StreamingIdentity(X509CertificateLoader.LoadCertificate(_tls.Server.RawData), [X509CertificateLoader.LoadCertificate(_tls.Authority.RawData)], [TestTls.Fingerprint(foreign)])
            : new StreamingIdentity();
        X509Certificate2? certificate = mutation switch { "missing" => null, "ungranted" => ungranted, "foreign" => foreign, _ => _tls.ClientA };
        DateTimeOffset now = mutation switch
        {
            "expired" => new DateTimeOffset(_tls.ClientA.NotAfter.ToUniversalTime()).AddDays(1),
            "future" => new DateTimeOffset(_tls.ClientA.NotBefore.ToUniversalTime()).AddDays(-1),
            _ => Now,
        };
        StreamingIdentity selected = mutation == "foreign" ? identity : _identity;
        RpcException exception = Assert.Throws<RpcException>(() => selected.Authenticate(mutation != "plaintext", certificate, now))!;
        Assert.That(exception.StatusCode, Is.EqualTo(expected), "only a granted leaf that chains to the client CA is an owner");
        if (expected == StatusCode.PermissionDenied) Assert.That(exception.Status.Detail, Is.EqualTo("client certificate is not authorized"));
    }

    [TestCase(true, true, true, TestName = "Authenticate_AuthenticatedCallContext_ReturnsGrantedOwner")]
    [TestCase(false, true, false, TestName = "Authenticate_ContextOverPlaintext_IsRejected")]
    [TestCase(true, false, false, TestName = "Authenticate_ContextWithoutPeerAuthentication_IsRejected")]
    public void Authenticate_CallContext_RequiresVerifiedPeer(bool https, bool authenticated, bool accepted)
    {
        DefaultHttpContext http = new();
        http.Request.Scheme = https ? "https" : "http";
        http.Connection.ClientCertificate = _tls.ClientA;
        AttesterCallContext context = new(http: http, authenticated: authenticated);
        context.RequestHeaders.Add("owner", TestTls.Fingerprint(_tls.ClientA));
        if (accepted)
            Assert.That(_identity.Authenticate(context), Is.EqualTo(TestTls.Fingerprint(_tls.ClientA)));
        else
            Assert.That(() => _identity.Authenticate(context), Throws.TypeOf<RpcException>().With.Property(nameof(RpcException.StatusCode)).EqualTo(StatusCode.Unauthenticated),
                "spoofed metadata cannot bypass either transport authentication check");
    }

    [Test]
    public void Authenticate_LoopbackWithoutTls_UsesTheLoopbackOwner()
    {
        using StreamingIdentity loopback = StreamingIdentity.Load(null, IPEndPoint.Parse("127.0.0.1:50062"), true, LimboLogs.Instance.GetClassLogger<StreamingIdentityTests>());
        Assert.That((loopback.Certificate, loopback.Authenticate(new AttesterCallContext())), Is.EqualTo(((X509Certificate2?)null, StreamingIdentity.LoopbackOwner)));
    }

    [TestCase("0.0.0.0:50062", true, false, false, TestName = "Load_NonLoopbackWithoutTls_Rejects")]
    [TestCase("0.0.0.0:50062", false, true, true, TestName = "Load_Rollup0NonLoopbackWithoutTls_AcceptsWithWarning")]
    [TestCase("[::1]:50062", true, true, false, TestName = "Load_Ipv6LoopbackWithoutTls_Accepts")]
    [TestCase("127.0.0.1:50062", false, true, false, TestName = "Load_Rollup0LoopbackWithoutTls_AcceptsSilently")]
    public void Load_WithoutTlsDirectory_FollowsListenerAndSpec(string listen, bool requiresTls, bool accepted, bool warns)
    {
        TestLogger logger = new();
        Action load = () => StreamingIdentity.Load(null, IPEndPoint.Parse(listen), requiresTls, new ILogger(logger)).Dispose();
        if (accepted) Assert.That(load, Throws.Nothing);
        else Assert.That(load, Throws.TypeOf<FormatException>());
        Assert.That(logger.LogList.Exists(static line => line.Contains("binding beyond loopback", StringComparison.Ordinal)), Is.EqualTo(warns),
            "a Rollup0 plaintext listener beyond loopback starts with the upstream operator warning");
    }

    [TestCase("direct", true, TestName = "IsChainTrusted_ClientAuthLeafOfTheCa_IsTrusted")]
    [TestCase("intermediate", true, TestName = "IsChainTrusted_LeafWithPresentedIntermediate_IsTrusted")]
    [TestCase("intermediate-missing", false, TestName = "IsChainTrusted_LeafWithoutItsIntermediate_IsRejected")]
    [TestCase("server-eku", false, TestName = "IsChainTrusted_LeafWithoutClientAuthUsage_IsRejected")]
    public void IsChainTrusted_RequiresClientAuthChainToTheCa(string shape, bool trusted)
    {
        using X509Certificate2 intermediate = TestTls.Create("intermediate", _tls.Authority, authority: true);
        using X509Certificate2 leaf = shape switch
        {
            "direct" => TestTls.Create("direct", _tls.Authority),
            "server-eku" => TestTls.Create("server-eku", _tls.Authority, server: true),
            _ => TestTls.Create("issued", intermediate),
        };
        using X509Chain presented = new();
        if (shape == "intermediate") presented.ChainPolicy.ExtraStore.Add(intermediate);
        Assert.That(_identity.IsChainTrusted(leaf, presented, Now), Is.EqualTo(trusted));
    }

    [TestCase("relative", TestName = "Load_RelativeTlsDirectory_Rejects")]
    [TestCase("no-grants", TestName = "Load_EmptyGrantFile_Rejects")]
    [TestCase("bad-grant", TestName = "Load_MalformedGrant_Rejects")]
    [TestCase("short-grant", TestName = "Load_ShortGrant_Rejects")]
    [TestCase("duplicate-grant", TestName = "Load_DuplicateGrant_Rejects")]
    [TestCase("no-ca", TestName = "Load_MissingClientCa_Rejects")]
    [TestCase("no-key", TestName = "Load_MissingServerKey_Rejects")]
    public void Load_InvalidTlsDirectory_RejectsBeforeListening(string mutation)
    {
        string grants = Path.Combine(_tls.DirectoryPath, "allowed-clients.sha256");
        string fingerprint = TestTls.Fingerprint(_tls.ClientA);
        switch (mutation)
        {
            case "no-grants": File.WriteAllText(grants, "\n"); break;
            case "bad-grant": File.WriteAllText(grants, new string('z', 64)); break;
            case "short-grant": File.WriteAllText(grants, fingerprint[..62]); break;
            case "duplicate-grant": File.WriteAllLines(grants, [fingerprint, "0x" + fingerprint.ToLowerInvariant()]); break;
            case "no-ca": File.Delete(Path.Combine(_tls.DirectoryPath, "ca.pem")); break;
            case "no-key": File.Delete(Path.Combine(_tls.DirectoryPath, "key.pem")); break;
        }
        string directory = mutation == "relative" ? Path.GetFileName(_tls.DirectoryPath) : _tls.DirectoryPath;
        Assert.That(() => StreamingIdentity.Load(directory, IPEndPoint.Parse("0.0.0.0:50062"), true, LimboLogs.Instance.GetClassLogger<StreamingIdentityTests>()).Dispose(),
            Throws.InstanceOf<FormatException>().Or.InstanceOf<IOException>().Or.InstanceOf<CryptographicException>());
    }
}
