// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;

namespace Ethereum.Test.Base
{
    public class FileTestsSource(string fileName, string? wildcard = null)
    {
        private readonly string _fileName = fileName ?? throw new ArgumentNullException(nameof(fileName));

        public IEnumerable<EthereumTest> LoadTests(TestType testType)
        {
            try
            {
                if (Path.GetFileName(_fileName).StartsWith('.'))
                {
                    return [];
                }

                if (wildcard is not null && !_fileName.Contains(wildcard))
                {
                    return [];
                }

                byte[] json = File.ReadAllBytes(_fileName);

                return LoadTests(json, testType);
            }
            catch (Exception e)
            {
                return [new FailedToLoadTest { Name = _fileName, LoadFailure = $"Failed to load: {e}" }];
            }
        }

        /// <summary>Converts a JSON fixture and applies the same exclusions as <see cref="LoadTests(TestType)"/>.</summary>
        /// <remarks>The file-name filters of <see cref="LoadTests(TestType)"/>, hidden files and the constructor's wildcard, do not apply.</remarks>
        public IEnumerable<EthereumTest> LoadTests(ReadOnlySpan<byte> json, TestType testType)
            => LoadTests(json, testType, FrozenDictionary<string, string>.Empty);

        public IEnumerable<EthereumTest> LoadTests(ReadOnlySpan<byte> json, TestType testType, FrozenDictionary<string, string> forkAliases)
        {
            IEnumerable<EthereumTest> tests = testType switch
            {
                TestType.State => JsonToEthereumTest.ConvertStateTest(json),
                TestType.Transaction => JsonToEthereumTest.ConvertTransactionTests(json),
                TestType.EngineReorg => JsonToEthereumTest.ConvertToEngineReorgTests(json, forkAliases),
                _ => JsonToEthereumTest.ConvertToBlockchainTests(json, forkAliases)
            };

            return FixtureExclusions.Filter(tests, _fileName);
        }
    }
}
