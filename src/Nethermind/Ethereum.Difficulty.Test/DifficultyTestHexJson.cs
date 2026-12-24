// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Ethereum.Difficulty.Test
{
    public class DifficultyTestHexJson
    {
        public string ParentTimestamp { get; set; } = null!;
        public string ParentDifficulty { get; set; } = null!;
        public string ParentUncles { get; set; } = null!;
        public string CurrentTimestamp { get; set; } = null!;
        public string CurrentBlockNumber { get; set; } = null!;
        public string CurrentDifficulty { get; set; } = null!;
    }
}
