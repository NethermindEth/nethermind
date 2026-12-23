// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Nethermind.Eez.Compose;

/// <summary>One side's mutual TLS for the link: its certificate chain and key, and the CA the other side's certificate must chain to.</summary>
/// <remarks>
/// A certificate that lists extended key usages must include <c>serverAuth</c> on the sequencer and <c>clientAuth</c> on a composer;
/// revocation is not checked, as upstream does not check it either.
/// </remarks>
public sealed class ComposeTls : IDisposable
{
    public static readonly Oid ServerAuthentication = new("1.3.6.1.5.5.7.3.1");
    public static readonly Oid ClientAuthentication = new("1.3.6.1.5.5.7.3.2");

    private readonly X509Certificate2Collection _authorities;

    private ComposeTls(X509Certificate2 certificate, X509Certificate2Collection intermediates, X509Certificate2Collection authorities)
    {
        Certificate = certificate;
        Intermediates = intermediates;
        _authorities = authorities;
    }

    /// <summary>This side's certificate, with its private key.</summary>
    public X509Certificate2 Certificate { get; }

    /// <summary>The rest of this side's chain, sent with its certificate.</summary>
    public X509Certificate2Collection Intermediates { get; }

    /// <returns><see langword="null"/> for plaintext, when none of the three files is set.</returns>
    /// <exception cref="InvalidDataException">Some but not all of the files are set, or one cannot be read, holds no certificate or no
    /// key, or a key that is not its certificate's; the message names the file.</exception>
    public static ComposeTls? Load(string? caFile, string? certificateFile, string? keyFile)
    {
        bool ca = !string.IsNullOrEmpty(caFile), certificate = !string.IsNullOrEmpty(certificateFile), key = !string.IsNullOrEmpty(keyFile);
        if (!ca && !certificate && !key) return null;
        if (!ca || !certificate || !key) throw new InvalidDataException("mutual TLS needs its CA, certificate and key files together");

        X509Certificate2Collection authorities = Read(caFile!, "CA");
        X509Certificate2Collection chain = [];
        X509Certificate2? own = null;
        try
        {
            chain = Read(certificateFile!, "certificate");
            using (X509Certificate2 pem = X509Certificate2.CreateFromPemFile(certificateFile!, keyFile!))
                own = X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
            chain[0].Dispose();
            chain.RemoveAt(0);
            return new ComposeTls(own, chain, authorities);
        }
        catch (Exception e)
        {
            own?.Dispose();
            Dispose(chain);
            Dispose(authorities);
            if (e is CryptographicException or ArgumentException)
                throw new InvalidDataException($"{keyFile} holds no key of the certificate in {certificateFile}: {e.Message}", e);
            throw;
        }
    }

    /// <summary>The context this side presents its certificate and chain in.</summary>
    public SslStreamCertificateContext Context() => SslStreamCertificateContext.Create(Certificate, Intermediates, offline: true);

    /// <summary>Whether <paramref name="certificate"/> chains to the CA and allows <paramref name="usage"/>.</summary>
    public bool Trusts(X509Certificate2? certificate, X509Chain? presented, Oid usage)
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
        chain.ChainPolicy.ApplicationPolicy.Add(usage);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(certificate);
    }

    public void Dispose()
    {
        Certificate.Dispose();
        Dispose(Intermediates);
        Dispose(_authorities);
    }

    private static X509Certificate2Collection Read(string file, string what)
    {
        X509Certificate2Collection certificates = [];
        try
        {
            certificates.ImportFromPemFile(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Dispose(certificates);
            throw new InvalidDataException($"The {what} file {file} cannot be read: {e.Message}", e);
        }

        return certificates.Count != 0 ? certificates : throw new InvalidDataException($"The {what} file {file} holds no certificate.");
    }

    private static void Dispose(X509Certificate2Collection certificates)
    {
        foreach (X509Certificate2 certificate in certificates) certificate.Dispose();
    }
}
