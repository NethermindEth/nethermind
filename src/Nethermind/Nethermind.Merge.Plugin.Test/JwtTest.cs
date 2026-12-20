// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Authentication;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Logging;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test;

public class JwtTest
{
    private const string HexSecret = "5166546A576E5A7234753778214125442A472D4A614E645267556B5870327335";
    private const long TestIat = 1644994971;

    [Test]
    [TestCase("Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJpYXQiOjE2NDQ5OTQ5NzF9.RmIbZajyYGF9fhAq7A9YrTetdf15ebHIJiSdAhX7PME", "true")]
    [TestCase("Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJpYXQiOjE2NDQ5OTQ5NzV9.HfWy49SIyB12PBB_xEpy6IAiIan5mIqD6Jzeh_J1QNw", "true")]
    [TestCase("Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJpYXQiOjE2NDQ5OTQ5Njd9.YGA0v88qMS7lp41wJQv9Msru6dwrNOHXHYiDsuhuScU", "true")]
    [TestCase("Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJleHAiOjE2NDQ5OTQ5NzMsImlhdCI6MTY0NDk5NDk3MX0.ADc_b_tCac2uRHcNCekHvHV-qQ8hNyUjdxCVPETd3Os", "true")]
    [TestCase("Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJiYXIiOiJiYXoiLCJpYXQiOjE2NDQ5OTQ5NzF9.UZmoAYPGvKoWvz3KcXuxkDnVIF4Fn7QT7z9RwZgSREo", "true")]
    [TestCase("Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJpYXQiOjE2NDQ5OTUwMzJ9.21Oqg-Q5Ug3HfxL0JmuOV_Caer7PtgwUhKkiLAQsBCI", "false")]
    [TestCase("Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJpYXQiOjE2NDQ5OTQ5MTB9.o6H-ep8T3wI79OoCbs6QIK62BDoFMCg_jq75noyWbbI", "false")]
    [TestCase("Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJpYXQiOjE2NDQ5OTQ5NzF9.RmIbZajyYGF9fhAq7A9YrTetdf15ebHIJiSdAhX7PMe", "false")]
    [TestCase("Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJpYXQiOjE2NDQ5OTQ5NzF9.RmIbZajyYGF9fhAq7A9YrTetdf15ebHIJiSdAhX7PMEe", "false")]
    [TestCase("Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJpYXQiOjE2NDQ5OTQ5NzF8.RmIbZajyYGF9fhAq7A9YrTetdf15ebHIJiSdAhX7PME", "false")]
    [TestCase("Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.e30.d88KZjmZ_nL0JTnsF6SR1BRBCjus4U3M-390HDDDNRc", "false")]
    [TestCase("Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJleHAiOjE2NDQ5OTQ5NzEsImlhdCI6MTY0NDk5NDk3MX0.wU4z8ROPW-HaOgrUBG0FqTEutt7rWVsWMqXLvdEl_wI", "false")]
    [TestCase("Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJpYXQiOjE2NDQ5OTUwMzF9.fI6IzcITJKC5HJfsrnMc2kxKmi6kZEVcEjFcRzL6UGs", "true")]
    [TestCase("Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJpYXQiOjE2NDQ5OTQ5NjF9.huhtaE1cUU2JuhqKmeTrHC3wgl2Tp_1pVh7DuYkKrQo", "true")]
    public async Task long_key_tests(string token, bool expected)
    {
        ManualTimestamper manualTimestamper = new() { UtcNow = DateTimeOffset.FromUnixTimeSeconds(TestIat).UtcDateTime };
        IRpcAuthentication authentication = JwtAuthentication.FromSecret(HexSecret, manualTimestamper, LimboTraceLogger.Instance);
        IRpcAuthentication authenticationWithPrefix = JwtAuthentication.FromSecret("0x" + HexSecret, manualTimestamper, LimboTraceLogger.Instance);
        bool actual = await authentication.Authenticate(token);
        Assert.That(actual, Is.EqualTo(expected));
        actual = await authenticationWithPrefix.Authenticate(token);
        Assert.That(expected, Is.EqualTo(actual));
    }

    // --- Guard clause tests (Authenticate entry) ---

    [Test]
    public async Task Null_token_returns_false() =>
        Assert.That(await CreateAuth().Authenticate(null!), Is.False);

    [Test]
    public async Task Empty_token_returns_false() =>
        Assert.That(await CreateAuth().Authenticate(""), Is.False);

    [Test]
    public async Task Missing_bearer_prefix_returns_false()
    {
        // Valid JWT but without "Bearer " prefix
        string jwt = CreateJwt("{\"alg\":\"HS256\",\"typ\":\"JWT\"}", $"{{\"iat\":{TestIat}}}");
        Assert.That(await CreateAuth().Authenticate(jwt["Bearer ".Length..]), Is.False);
    }

    // --- Alternate header format tests (TryValidateManual branches) ---

    [Test]
    public async Task HeaderTypAlg_valid_token_returns_true()
    {
        // {"typ":"JWT","alg":"HS256"} — reversed field order, 36-char Base64Url header
        string token = CreateJwt("{\"typ\":\"JWT\",\"alg\":\"HS256\"}", $"{{\"iat\":{TestIat}}}");
        Assert.That(await CreateAuth().Authenticate(token), Is.True);
    }

    [Test]
    public async Task HeaderAlgOnly_valid_token_returns_true()
    {
        // {"alg":"HS256"} — no typ field, 20-char Base64Url header
        string token = CreateJwt("{\"alg\":\"HS256\"}", $"{{\"iat\":{TestIat}}}");
        Assert.That(await CreateAuth().Authenticate(token), Is.True);
    }

    [Test]
    public async Task HeaderAlgOnly_expired_iat_returns_false()
    {
        string token = CreateJwt("{\"alg\":\"HS256\"}", $"{{\"iat\":{TestIat - 200}}}");
        Assert.That(await CreateAuth().Authenticate(token), Is.False);
    }

    // --- AuthenticateCore fallback (unrecognized header → library path) ---

    [Test]
    public async Task Unrecognized_header_valid_token_falls_to_library()
    {
        // Extra "kid" field makes the Base64Url header unrecognized → AuthenticateCore path
        string token = CreateJwt("{\"alg\":\"HS256\",\"typ\":\"JWT\",\"kid\":\"1\"}", $"{{\"iat\":{TestIat}}}");
        Assert.That(await CreateAuth().Authenticate(token), Is.True);
    }

    [Test]
    public async Task Unrecognized_header_expired_iat_returns_false()
    {
        string token = CreateJwt("{\"alg\":\"HS256\",\"typ\":\"JWT\",\"kid\":\"1\"}", $"{{\"iat\":{TestIat - 200}}}");
        Assert.That(await CreateAuth().Authenticate(token), Is.False);
    }

    // --- Cache path tests (TryLastValidationFromCache) ---

    [Test]
    public async Task Cache_hit_returns_true_on_repeated_call()
    {
        IRpcAuthentication auth = CreateAuth();
        string token = CreateJwt("{\"alg\":\"HS256\",\"typ\":\"JWT\"}", $"{{\"iat\":{TestIat}}}");

        Assert.That(await auth.Authenticate(token), Is.True);
        // Second call with same token should hit cache and still return true
        Assert.That(await auth.Authenticate(token), Is.True);
    }

    [Test]
    public async Task Cached_token_respects_iat_window(
        [Values] bool useLibraryFallback,
        [Values(null, 2, 60, 120)] int? expirationAfterIssue,
        [Values(-61, -60, 2, 60, 61)] int secondsAfterIssue)
    {
        ManualTimestamper ts = new() { UtcNow = DateTimeOffset.FromUnixTimeSeconds(TestIat).UtcDateTime };
        IRpcAuthentication auth = JwtAuthentication.FromSecret(HexSecret, ts, LimboTraceLogger.Instance);
        string payload = expirationAfterIssue.HasValue
            ? $"{{\"iat\":{TestIat},\"exp\":{TestIat + expirationAfterIssue.Value}}}"
            : $"{{\"iat\":{TestIat}}}";
        string token = CreateJwt(CreateHeader(useLibraryFallback), payload);

        Assert.That(await auth.Authenticate(token), Is.True);

        ts.UtcNow = DateTimeOffset.FromUnixTimeSeconds(TestIat + secondsAfterIssue).UtcDateTime;
        IRpcAuthentication uncached = JwtAuthentication.FromSecret(HexSecret, ts, LimboTraceLogger.Instance);
        bool expected = Math.Abs(secondsAfterIssue) <= 60
            && (!expirationAfterIssue.HasValue || secondsAfterIssue < expirationAfterIssue.Value);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await uncached.Authenticate(token), Is.EqualTo(expected));
            Assert.That(await auth.Authenticate(token), Is.EqualTo(expected));
        }
    }

    [Test]
    public async Task Cache_miss_different_token_revalidates()
    {
        IRpcAuthentication auth = CreateAuth();
        string token1 = CreateJwt("{\"alg\":\"HS256\",\"typ\":\"JWT\"}", $"{{\"iat\":{TestIat}}}");
        string token2 = CreateJwt("{\"alg\":\"HS256\",\"typ\":\"JWT\"}", $"{{\"iat\":{TestIat + 1}}}");

#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That(await auth.Authenticate(token1), Is.True);
#pragma warning restore NUnit2045
        // Different token — cache miss, must revalidate
        Assert.That(await auth.Authenticate(token2), Is.True);
    }

    [Test]
    public async Task Cached_token_skips_library_validation([Values(null, 2, 120)] int? expirationAfterIssue)
    {
        ManualTimestamper ts = new() { UtcNow = DateTimeOffset.FromUnixTimeSeconds(TestIat).UtcDateTime };
        TestLogger logger = new();
        IRpcAuthentication auth = JwtAuthentication.FromSecret(HexSecret, ts, new ILogger(logger));
        string payload = expirationAfterIssue.HasValue
            ? $"{{\"iat\":{TestIat},\"exp\":{TestIat + expirationAfterIssue.Value}}}"
            : $"{{\"iat\":{TestIat}}}";
        string token = CreateJwt(CreateHeader(useLibraryFallback: true), payload);

#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That(await auth.Authenticate(token), Is.True);
#pragma warning restore NUnit2045
        Assert.That(logger.LogList, Has.Count.EqualTo(1));

        ts.UtcNow = DateTimeOffset.FromUnixTimeSeconds(TestIat + 1).UtcDateTime;
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That(await auth.Authenticate(token), Is.True);
#pragma warning restore NUnit2045
        Assert.That(logger.LogList, Has.Count.EqualTo(1), "A cache hit must skip library validation and its trace log");
    }

    [Test]
    public async Task Compact_header_defers_escaped_claim_names_to_library([Values] bool escapeClaimName)
    {
        ManualTimestamper ts = new() { UtcNow = DateTimeOffset.FromUnixTimeSeconds(TestIat).UtcDateTime };
        TestLogger logger = new();
        IRpcAuthentication auth = JwtAuthentication.FromSecret(HexSecret, ts, new ILogger(logger));
        string expClaimName = escapeClaimName ? """\u0065xp""" : "exp";
        string payload = $"{{\"iat\":{TestIat},\"{expClaimName}\":{TestIat + 2}}}";
        string token = CreateJwt(CreateHeader(useLibraryFallback: false), payload);

        bool accepted = await auth.Authenticate(token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(accepted, Is.True);
            Assert.That(logger.LogList, Has.Count.EqualTo(escapeClaimName ? 1 : 0),
                "Only the library path logs successful validation");
        }
    }

    [Test]
    public async Task Expired_exp_claim_is_rejected(
        [Values] bool useLibraryFallback,
        [Values("0", "-1", "1644994970")] string exp)
    {
        // RFC 7519 §4.1.4: exp is a NumericDate; a token whose exp is in the past MUST NOT be accepted.
        // 0 (1970-01-01) and -1 (1969-12-31) are as expired as TestIat - 1.
        string token = CreateJwt(CreateHeader(useLibraryFallback), $"{{\"iat\":{TestIat},\"exp\":{exp}}}");
        Assert.That(await CreateAuth().Authenticate(token), Is.False);
    }

    // TestIat = 1644994971; 18446744075354546587 = 2^64 + TestIat.
    [TestCase("{\"iat\":1644994971,\"exp\":0}")]
    [TestCase("{\"iat\":1644994971,\"exp\":-1}")]
    [TestCase("{\"iat\":1644994971,\"exp\":1644994970}")]
    [TestCase("{\"iat\":1644994971,\"exp\":1644994972}")]
    [TestCase("{\"iat\":1644994971,\"exp\":null}")]
    [TestCase("{\"iat\":1644994971,\"exp\":\"1644994970\"}")]
    [TestCase("{\"iat\":1644994971,\"exp\":\"1644994972\"}")]
    [TestCase("{\"iat\":1644994971,\"exp\":1e10}")]
    [TestCase("{\"iat\":1644994971,\"exp\":1644994972.5}")]
    [TestCase("{\"iat\":1644994971,\"exp\":99999999999999999999}")]
    [TestCase("{\"iat\":1644994971,\"exp\":\"x\",\"exp\":1644994972}")]
    [TestCase("{\"iat\":1644994971,\"exp\":null,\"exp\":1644994972}")]
    [TestCase("{\"iat\":1644994971,\"sub\":\"exp\"}")]
    [TestCase("{\"iat\":1644994971,\"ctx\":{\"exp\":1}}")]
    [TestCase("{\"iat\":1.644994971e9}")]
    [TestCase("{\"iat\":1.644994971e9,\"iat\":1644994971}", false)]
    [TestCase("{\"iat\":1644994910,\"iat\":1644994971}", true)]
    [TestCase("{\"iat\":1644994971.9}")]
    [TestCase("{\"iat\":18446744075354546587}")]
    [TestCase("{\"iat\":01644994971}")]
    [TestCase("{\"iat\":1644994971 x}")]
    [TestCase("{\"iat\":1644994971")]
    [TestCase("{\"iat\":1644994971,\"exp\":1644994972\n}", true)]
    [TestCase("{\"iat\"\t:\r\n1644994971 \t,\r\n\"exp\": 1644994972\r\n}", true)]
    public async Task Fast_path_agrees_with_library_path(string payload, bool? expectFastPath = null)
    {
        bool library = await CreateAuth().Authenticate(CreateJwt(CreateHeader(useLibraryFallback: true), payload));
        TestLogger logger = new();
        bool fast = await CreateAuth(logger: new ILogger(logger))
            .Authenticate(CreateJwt(CreateHeader(useLibraryFallback: false), payload));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fast, Is.EqualTo(library), $"library: {library}, fast: {fast}");
            if (expectFastPath is bool useFastPath)
            {
                Assert.That(fast, Is.True);
                Assert.That(logger.LogList, Has.Count.EqualTo(useFastPath ? 0 : 1),
                    "Only the library path logs successful validation");
            }
        }
    }

    // --- Helpers ---

    private static string CreateHeader(bool useLibraryFallback) => useLibraryFallback
        ? "{\"alg\":\"HS256\",\"typ\":\"JWT\",\"kid\":\"1\"}"
        : "{\"alg\":\"HS256\",\"typ\":\"JWT\"}";

    private static IRpcAuthentication CreateAuth(long nowUnixSeconds = TestIat, ILogger? logger = null)
    {
        ManualTimestamper ts = new() { UtcNow = DateTimeOffset.FromUnixTimeSeconds(nowUnixSeconds).UtcDateTime };
        return JwtAuthentication.FromSecret(HexSecret, ts, logger ?? LimboTraceLogger.Instance);
    }

    private static string CreateJwt(string headerJson, string payloadJson)
    {
        byte[] secret = Bytes.FromHexString(HexSecret);
        string header = Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson));
        string payload = Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson));
        byte[] sig = HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes($"{header}.{payload}"));
        return $"Bearer {header}.{payload}.{Base64UrlEncode(sig)}";
    }

    private static string Base64UrlEncode(byte[] data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
