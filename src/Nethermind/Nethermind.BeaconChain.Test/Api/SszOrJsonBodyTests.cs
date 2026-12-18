// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using Microsoft.AspNetCore.Http;
using Nethermind.BeaconChain.Api.Common;
using Nethermind.BeaconChain.Types;

namespace Nethermind.BeaconChain.Test.Api;

public class SszOrJsonBodyTests
{
    private const int ItemLength = 240;
    private const int MaxLength = 2 * ItemLength;

    [TestCase(MaxLength, false, 2, MaxLength, TestName = "A body at the limit")]
    [TestCase(MaxLength, true, 2, MaxLength, TestName = "A body at the limit without a Content-Length")]
    [TestCase(100 * ItemLength, false, null, 0, TestName = "A body declared longer than the limit is not read")]
    [TestCase(100 * ItemLength, true, null, MaxLength + 1, TestName = "A body without a Content-Length is read no further than one byte past the limit")]
    public async Task Ssz_bodies_are_read_up_to_the_limit(int bodyLength, bool chunked, int? expectedItems, int expectedRead)
    {
        using MemoryStream body = new(new byte[bodyLength]);
        DefaultHttpContext context = new() { Request = { Body = body, ContentType = ContentNegotiation.OctetStream, ContentLength = chunked ? null : bodyLength } };
        SszOrJsonBody<object>? requestBody = await SszOrJsonBody<object>.BindAsync(context, null!);

        SingleAttestation[]? items = await requestBody!.ReadSszListAsync<SingleAttestation>(MaxLength, CancellationToken.None);

        Assert.That((items?.Length, body.Position), Is.EqualTo((expectedItems, (long)expectedRead)));
    }
}
