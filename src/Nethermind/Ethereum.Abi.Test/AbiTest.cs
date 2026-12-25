// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ethereum.Abi.Test
{
    public class AbiTest
    {
        [JsonPropertyName("args")]
        public JsonElement[] Args { get; set; } = null!;

        [JsonPropertyName("result")]
        public string Result { get; set; } = null!;

        [JsonPropertyName("types")]
        public string[] Types { get; set; } = null!;
    }
}
