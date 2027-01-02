// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.JsonRpc
{
    public static class ErrorCodes
    {
        public const int None = 0;

        /// <summary>
        /// Execution reverted (Geth compatibility)
        /// </summary>
        public const int ExecutionReverted = 3;

        /// <summary>
        /// Invalid JSON
        /// </summary>
        public const int ParseError = -32700;

        /// <summary>
        /// JSON is not a valid request object
        /// </summary>
        public const int InvalidRequest = -32600;

        /// <summary>
        /// Method does not exist
        /// </summary>
        public const int MethodNotFound = -32601;

        /// <summary>
        /// Invalid method parameters
        /// </summary>
        public const int InvalidParams = -32602;

        /// <summary>
        /// Internal JSON-RPC error
        /// </summary>
        public const int InternalError = -32603;

        /// <summary>
        /// Missing or invalid parameters
        /// </summary>
        public const int InvalidInput = Default;

        /// <summary>
        /// EVM execution error (out of gas, insufficient funds during execution, etc.)
        /// </summary>
        public const int ExecutionError = Default;

        /// <summary>
        /// Requested resource not found
        /// </summary>
        public const int ResourceNotFound = Default;

        /// <summary>
        /// Requested block access list resource not found.
        /// </summary>
        /// <remarks>
        /// The execution-apis block access list methods use a dedicated code while keeping
        /// <c>Resource not found</c> as the error message.
        /// </remarks>
        public const int BlockAccessListResourceNotFound = StandardResourceNotFound;

        /// <summary>
        /// Requested resource not found, with the code EIP-1474 and the execution-apis specification assign
        /// </summary>
        /// <remarks>
        /// <see cref="ResourceNotFound"/> keeps <see cref="Default"/> for the methods that already return it.
        /// </remarks>
        public const int StandardResourceNotFound = -32001;

        /// <summary>
        /// Transaction creation failed
        /// </summary>
        public const int TransactionRejected = Default;

        /// <summary>
        /// Requested resource not available
        /// </summary>
        public const int ResourceUnavailable = -32002;

        /// <summary>
        /// Account locked
        /// </summary>
        public const int AccountLocked = -32020;

        /// <summary>
        /// Request exceeds defined limit
        /// </summary>
        public const int LimitExceeded = -32005;

        /// <summary>
        /// Method is implemented but this node is configured not to serve it
        /// </summary>
        /// <remarks>See <see href="https://eips.ethereum.org/EIPS/eip-1474">EIP-1474</see>.</remarks>
        public const int MethodNotSupported = -32004;

        /// <summary>
        /// Request exceeds defined timeout limit
        /// </summary>
        public const int Timeout = -32016;

        /// <summary>
        /// Transaction was added to the pool but not included before the <c>eth_sendRawTransactionSync</c> timeout
        /// </summary>
        /// <remarks>See <see href="https://eips.ethereum.org/EIPS/eip-7966">EIP-7966</see>.</remarks>
        public const int TxSyncTimeout = 4;

        /// <summary>
        /// Request exceeds defined timeout limit
        /// </summary>
        public const int ModuleTimeout = -32017;

        /// <summary>
        /// Unknown block error
        /// </summary>
        public const int UnknownBlockError = -39001;

        /// <summary>
        /// Invalid RPC simulate call block number out of order
        /// </summary>
        public const int InvalidInputBlocksOutOfOrder = -38020;

        /// <summary>
        /// Invalid RPC simulate call Block timestamp in sequence did not increase
        /// </summary>
        public const int BlockTimestampNotIncreased = -38021;

        /// <summary>
        /// MovePrecompileToAddress referenced itself in replacement
        /// </summary>
        public const int MovePrecompileSelfReference = -38022;

        /// <summary>
        /// Too many blocks or calls — client limit exceeded
        /// </summary>
        public const int ClientLimitExceededError = -38026;

        /// <summary>
        /// Block is not available due to history expiry policy
        /// </summary>
        public const int PrunedHistoryUnavailable = 4444;

        /// <summary>
        /// Data is not available due to eip not being enabled yet
        /// </summary>
        public const int UnavailableBeforeFork = 4445;

        /// <summary>
        /// Default error code
        /// </summary>
        public const int Default = -32000;

        /// <summary>
        /// Transaction nonce is lower than the account's current nonce — eth_simulateV1 spec error
        /// </summary>
        public const int NonceTooLow = -38010;

        /// <summary>
        /// Transaction nonce is higher than the account's current nonce — eth_simulateV1 spec error
        /// </summary>
        public const int NonceTooHigh = -38011;

        /// <summary>
        /// Transaction maxFeePerGas is below the block base fee — eth_simulateV1 spec error
        /// </summary>
        public const int FeeCapBelowBaseFee = -38012;

        /// <summary>
        /// Transaction gas limit is below the intrinsic gas cost — eth_simulateV1 spec error
        /// </summary>
        public const int IntrinsicGas = -38013;

        /// <summary>
        /// Not enough value to cover transaction costs — eth_simulateV1 spec error
        /// </summary>
        public const int InsufficientFunds = -38014;

        /// <summary>
        /// Gas limit reached — eth_simulateV1 spec error
        /// </summary>
        public const int BlockGasLimitReached = -38015;

        /// <summary>
        /// Sender account has deployed code (is not an EOA) — eth_simulateV1 spec error
        /// </summary>
        public const int SenderIsNotEoa = -38024;

        /// <summary>
        /// EIP-3860. Code size is too big — eth_simulateV1 spec error
        /// </summary>
        public const int MaxInitCodeSizeExceeded = -38025;

        /// <summary>
        /// Error during EVM execution
        /// </summary>
        public const int VMError = -32015;

        /// <summary>
        /// True for errors whose volume a single unauthenticated caller controls, and which no operator
        /// action would prevent: the JSON-RPC 2.0 pre-defined request errors
        /// (<see cref="ParseError"/>, <see cref="InvalidRequest"/>, <see cref="MethodNotFound"/>,
        /// <see cref="InvalidParams"/>), the application guard rails (<see cref="ResourceUnavailable"/>,
        /// <see cref="LimitExceeded"/>, <see cref="PrunedHistoryUnavailable"/>), and <see cref="ExecutionReverted"/>,
        /// the outcome of the call the caller asked for.
        /// <para>
        /// The code alone is not always enough: <see cref="MethodNotFound"/> is also returned for a namespace that
        /// is disabled for the requested URL or endpoint, which is a condition of this node. Those errors set
        /// <c>Error.OperatorActionable</c> and callers of this helper must honour it.
        /// </para>
        /// </summary>
        public static bool IsRequestError(int code) =>
            code is ParseError or InvalidRequest or MethodNotFound or InvalidParams
                or ResourceUnavailable or LimitExceeded or PrunedHistoryUnavailable or ExecutionReverted;
    }
}
