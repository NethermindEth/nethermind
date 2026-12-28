using BenchmarkDotNet.Attributes;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using System;
using System.Collections.Generic;
using Nethermind.Consensus.Processing;
using System.Linq;
using System.Threading.Tasks;

namespace Nethermind.Benchmarks.Core
{
    [MemoryDiagnoser]
    public class RecoverSignaturesBenchmark
    {
        private ISpecProvider _specProvider = MainnetSpecProvider.Instance;

        private static EthereumEcdsa _ethereumEcdsa = null!;
        private static RecoverSignatures _sut = null!;

        private Block _block100TxWith100AuthSigs = null!;
        private Block _block100TxWith10AuthSigs = null!;
        private Block _block100TxWith1AuthSigs = null!;
        private Block _block3TxWith1AuthSigs = null!;
        private Block _block10TxWith0AuthSigs = null!;
        private Block _block10TxWith10AuthSigs = null!;

        private static PrivateKey[] _privateKeys = Enumerable.Range(0, 1000)
            .Select(i => Build.A.PrivateKey.TestObject)
            .ToArray();

        [GlobalSetup]
        public void GlobalSetup()
        {
            _ethereumEcdsa = new(_specProvider.ChainId);
            _sut = new(_ethereumEcdsa, _specProvider, NullLogManager.Instance);

            Random rnd = new();

            _block100TxWith100AuthSigs = Build.A.Block
                .WithHeader(new BlockHeader()
                {
                    Timestamp = ulong.MaxValue,
                    Number = long.MaxValue
                })
                .WithTransactions(CreateTransactions(100, 100))
                .TestObject;
            _block100TxWith10AuthSigs = Build.A.Block
                .WithHeader(new BlockHeader()
                {
                    Timestamp = ulong.MaxValue,
                    Number = long.MaxValue
                })
                .WithTransactions(CreateTransactions(100, 10))
                .TestObject;

            _block100TxWith1AuthSigs = Build.A.Block
                .WithHeader(new BlockHeader()
                {
                    Timestamp = ulong.MaxValue,
                    Number = long.MaxValue
                })
                .WithTransactions(CreateTransactions(100, 1))
                .TestObject;

            _block10TxWith10AuthSigs = Build.A.Block
                .WithHeader(new BlockHeader()
                {
                    Timestamp = ulong.MaxValue,
                    Number = long.MaxValue
                })
                .WithTransactions(CreateTransactions(10, 10))
                .TestObject;

            _block3TxWith1AuthSigs = Build.A.Block
                .WithHeader(new BlockHeader()
                {
                    Timestamp = ulong.MaxValue,
                    Number = long.MaxValue
                })
                .WithTransactions(CreateTransactions(3, 1))
                .TestObject;

            _block10TxWith0AuthSigs = Build.A.Block
                .WithHeader(new BlockHeader()
                {
                    Timestamp = ulong.MaxValue,
                    Number = long.MaxValue
                })
                .WithTransactions(CreateTransactions(10, 0))
                .TestObject;

            Transaction[] CreateTransactions(int txCount, int authPerTx)
            {
                List<Transaction> list = [];
                for (int i = 0; i < txCount; i++)
                {
                    PrivateKey signer = _privateKeys[i];

                    Transaction tx = Build.A.Transaction
                        .WithType(TxType.SetCode)
                        .WithAuthorizationCode(
                        Enumerable.Range(0, authPerTx).Select(y =>
                        {
                            PrivateKey authority = _privateKeys[i + y + _privateKeys.Length / 2];
                            return CreateAuthorizationTuple(
                            authority,
                            rnd.NextUInt64(),
                            Address.Zero,
                            rnd.NextUInt64());
                        }).ToArray()
                        )
                        .SignedAndResolved(signer)
                        .WithSenderAddress(null)
                        .TestObject;
                    list.Add(tx);
                }
                return list.ToArray();
            }

            static AuthorizationTuple CreateAuthorizationTuple(PrivateKey signer, ulong chainId, Address codeAddress, ulong nonce)
            {
                byte[] payload = new byte[AuthorizationTupleDecoder.GetSignaturePayloadLength(chainId, codeAddress, nonce)];
                RlpWriter writer = RlpWriter.ContentWriter(payload);
                AuthorizationTupleDecoder.EncodeSignaturePayload(ref writer, chainId, codeAddress, nonce);
                Signature sig = _ethereumEcdsa.Sign(signer, ValueKeccak.Compute(payload));

                return new AuthorizationTuple(chainId, codeAddress, nonce, sig);
            }
        }

        [IterationCleanup]
        public void IterationCleanup()
        {
            ResetSigs(_block100TxWith100AuthSigs);
            ResetSigs(_block100TxWith10AuthSigs);
            ResetSigs(_block100TxWith1AuthSigs);
            ResetSigs(_block10TxWith10AuthSigs);
            ResetSigs(_block10TxWith0AuthSigs);
            ResetSigs(_block3TxWith1AuthSigs);
            // Every iteration recovers again rather than reading the senders the previous one cached.
            EthereumEcdsaExtensions.ClearSenderCache();

            static void ResetSigs(Block block) => Parallel.ForEach(block.Transactions, (t) =>
            {
                t.SenderAddress = null;
                t.Hash = null;
                Parallel.ForEach(t.AuthorizationList!, (tuple) =>
                {
                    tuple.Authority = null;
                });
            });
        }

        [Benchmark]
        public void Recover100TxSignaturesWith100AuthoritySignatures() => _sut.RecoverData(_block100TxWith100AuthSigs);

        [Benchmark]
        public void Recover100TxSignaturesWith10AuthoritySignatures() => _sut.RecoverData(_block100TxWith10AuthSigs);

        [Benchmark]
        public void Recover100TxSignaturesWith1AuthoritySignatures() => _sut.RecoverData(_block100TxWith1AuthSigs);

        [Benchmark]
        public void Recover10TxSignaturesWith10AuthoritySignatures() => _sut.RecoverData(_block10TxWith10AuthSigs);

        [Benchmark]
        public void Recover3TxSignaturesWith1AuthoritySignatures() => _sut.RecoverData(_block3TxWith1AuthSigs);

        [Benchmark]
        public void Recover10TxSignaturesWith0AuthoritySignatures() => _sut.RecoverData(_block10TxWith0AuthSigs);
    }
}
