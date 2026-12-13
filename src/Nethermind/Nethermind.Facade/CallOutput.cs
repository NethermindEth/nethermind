// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Eip2930;

namespace Nethermind.Facade;

public class CallOutput
{
    public string? Error { get; set; }

    public byte[] OutputData { get; set; } = [];

    public ulong GasSpent { get; set; }
    public ulong OperationGas { get; set; }

    internal bool MissingState { get; init; }

    public bool InputError { get; set; }

    public bool ExecutionReverted { get; set; }

    public AccessList? AccessList { get; set; }
}
