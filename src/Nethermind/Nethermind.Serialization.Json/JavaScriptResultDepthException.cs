// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json;

namespace Nethermind.Serialization.Json;

/// <summary>A tracer result exceeds the depth limit, contains a cycle, or nests a script value inside too many host values.</summary>
public sealed class JavaScriptResultDepthException(int maxDepth, bool inHostValues = false)
    : JsonException(inHostValues
        ? $"JavaScript tracer result holds a script value inside more than {maxDepth} nested host values (possibly cyclic)"
        : $"JavaScript tracer result exceeds the maximum depth of {maxDepth} (possibly cyclic)");
