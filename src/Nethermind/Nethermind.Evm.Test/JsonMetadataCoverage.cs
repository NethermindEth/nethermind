// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core.Test;
using NUnit.Framework;

/// <inheritdoc cref="JsonMetadataCoverageBase"/>
/// <remarks>Outside any namespace, so it covers every fixture in the assembly.</remarks>
[SetUpFixture]
internal class JsonMetadataCoverage() : JsonMetadataCoverageBase(TestOnly)
{
    /// <summary>Host values the JavaScript tracer tests return from a script as the result root.</summary>
    private static readonly Dictionary<Type, string> TestOnly = new()
    {
        [new Exception().Data.GetType()] = "Exception.Data returned by a tracer script as a host result",
    };
}
