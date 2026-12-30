// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Nethermind.Core.Test.IO;

namespace Nethermind.Eez.Test;

internal sealed class TestTls : IDisposable
{
    private static readonly DateTimeOffset NotBefore = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset NotAfter = new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly TempPath _directory = TempPath.GetTempDirectory();

    internal TestTls(IPAddress? serverAddress = null)
    {
        Directory.CreateDirectory(_directory.Path);
        Authority = Create("client-ca", null, authority: true);
        Server = Create("server", null, server: true, address: serverAddress);
        ClientA = Create("composer-a", Authority);
        ClientB = Create("composer-b", Authority);
        File.WriteAllText(Path.Combine(DirectoryPath, "ca.pem"), Authority.ExportCertificatePem());
        File.WriteAllText(Path.Combine(DirectoryPath, "cert.pem"), Server.ExportCertificatePem());
        using ECDsa key = Server.GetECDsaPrivateKey()!;
        File.WriteAllText(Path.Combine(DirectoryPath, "key.pem"), key.ExportPkcs8PrivateKeyPem());
        File.WriteAllLines(Path.Combine(DirectoryPath, "allowed-clients.sha256"), [Fingerprint(ClientA), "", "0x" + Fingerprint(ClientB).ToLowerInvariant()]);
    }

    internal string DirectoryPath => _directory.Path;
    internal X509Certificate2 Authority { get; }
    internal X509Certificate2 Server { get; }
    internal X509Certificate2 ClientA { get; }
    internal X509Certificate2 ClientB { get; }

    internal static string Fingerprint(X509Certificate2 certificate) => certificate.GetCertHashString(HashAlgorithmName.SHA256);

    internal static X509Certificate2 Create(string name, X509Certificate2? issuer, bool server = false, bool authority = false,
        DateTimeOffset? notBefore = null, DateTimeOffset? notAfter = null, IPAddress? address = null)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new($"CN={name}", key, HashAlgorithmName.SHA256);
        if (authority)
        {
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        }
        else
        {
            SubjectAlternativeNameBuilder names = new();
            names.AddIpAddress(address ?? IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2")], true));
        }
        DateTimeOffset from = notBefore ?? NotBefore, to = notAfter ?? NotAfter;
        using X509Certificate2 created = issuer is null
            ? request.CreateSelfSigned(from, to)
            : request.Create(issuer, from, to, RandomNumberGenerator.GetBytes(8)).CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }

    public void Dispose()
    {
        Authority.Dispose();
        Server.Dispose();
        ClientA.Dispose();
        ClientB.Dispose();
        _directory.Dispose();
    }
}
