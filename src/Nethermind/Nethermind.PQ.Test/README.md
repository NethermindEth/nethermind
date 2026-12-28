# Nethermind.PQ.Test

The tests of `Nethermind.PQ` and `Nethermind.PQ.Ethereum`. Tests that take long are explicit, in the category `LongRunning`; the filter `TestCategory=LongRunning` runs them.

## Test vectors

| File | Source | License |
|---|---|---|
| `MlDsa44.txt`, `LmsAcvp.json`, `SlhDsaAcvpSample.json` | excerpts of the [NIST ACVP server](https://github.com/usnistgov/ACVP-Server) vectors at c719d09b | [NIST notice](#nist-notice) |
| `Wycheproof/mldsa_44_verify_test.json` | [C2SP/wycheproof](https://github.com/C2SP/wycheproof) at 20b25694 | Apache-2.0, in the same folder |
| `XmssKat.json` | [post-quantum-cryptography/KAT](https://github.com/post-quantum-cryptography/KAT) at f238e347 | [MIT](#mit-license) |
| `mixed-signatures.json` | EIP-8141 in [ethereum/EIPs](https://github.com/ethereum/EIPs) at 4f04861d | CC0-1.0 |
| `SlhProofs.json` | EIP-8562 in [ethereum/EIPs](https://github.com/ethereum/EIPs) at ea994426 | CC0-1.0 |
| `leanxmss_pop_chain_1.json` | EIP-8483 in [ethereum/execution-specs](https://github.com/ethereum/execution-specs) at 69d2b689 | CC0-1.0 |
| `LeanXmssSolidity.txt` | the `test_python_*` cases of [ethereum/lean-xmss](https://github.com/ethereum/lean-xmss) at 3b90ffe0 | MIT or Apache-2.0 |
| `LeanXmssWrongSums.txt` | generated with `evm/xmss.py` of [ethereum/lean-xmss](https://github.com/ethereum/lean-xmss) at 627950c6 | MIT or Apache-2.0 |
| `LeanSphincsN20Vectors.txt`, `LeanSphincsN20Solidity.bin` | the Lean, Python and Solidity vectors of [ethereum/lean-sphincs](https://github.com/ethereum/lean-sphincs) at d06a1ad1 | MIT or Apache-2.0 |
| `LeanVm*` | proofs generated with [leanVM](https://github.com/leanEthereum/leanVM) at 5693a0f8 | |

The LMS vectors in the code are those of RFC 8554, Appendix F. The leanXMSS vectors in the code come from lean-xmss at 3b90ffe0, and one was generated with `Ethereum.LeanPq` 0.26.0. The leanSig vectors are those of [leanSpec](https://github.com/leanEthereum/leanSpec) (MIT) and an excerpt of the first key of [leansig-test-keys](https://github.com/leanEthereum/leansig-test-keys), which states no license.

### NIST notice

NIST-developed software is provided by NIST as a public service. You may use, copy, and distribute copies of the software in any medium, provided that you keep intact this entire notice. You may improve, modify, and create derivative works of the software or any portion of the software, and you may copy and distribute such modifications or works. Modified works should carry a notice stating that you changed the software and should note the date and nature of any such change. Please explicitly acknowledge the National Institute of Standards and Technology as the source of the software.

NIST-developed software is expressly provided "AS IS." NIST MAKES NO WARRANTY OF ANY KIND, EXPRESS, IMPLIED, IN FACT, OR ARISING BY OPERATION OF LAW, INCLUDING, WITHOUT LIMITATION, THE IMPLIED WARRANTY OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE, NON-INFRINGEMENT, AND DATA ACCURACY. NIST NEITHER REPRESENTS NOR WARRANTS THAT THE OPERATION OF THE SOFTWARE WILL BE UNINTERRUPTED OR ERROR-FREE, OR THAT ANY DEFECTS WILL BE CORRECTED. NIST DOES NOT WARRANT OR MAKE ANY REPRESENTATIONS REGARDING THE USE OF THE SOFTWARE OR THE RESULTS THEREOF, INCLUDING BUT NOT LIMITED TO THE CORRECTNESS, ACCURACY, RELIABILITY, OR USEFULNESS OF THE SOFTWARE.

You are solely responsible for determining the appropriateness of using and distributing the software and you assume all risks associated with its use, including but not limited to the risks and costs of program errors, compliance with applicable laws, damage to or loss of data, programs or equipment, and the unavailability or interruption of operation. This software is not intended to be used in any situation where a failure could cause risk of injury or damage to property. The software developed by NIST employees is not subject to copyright protection within the United States.

The files are excerpts: test groups were selected in December 2026 and stored in the layout the tests read.

### MIT License

Copyright (c) 2024 Krzysztof Kwiatkowski

Copyright (c) 2025 Ethereum Foundation

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
