// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;

namespace Nethermind.JsonRpc.Modules
{
    public class RpcModuleAttribute(string moduleType) : Attribute
    {
        public string ModuleType { get; } = moduleType;
    }

    [AttributeUsage(AttributeTargets.Interface)]
    internal sealed class ExclusiveRentalExtensionAttribute(Type moduleInterface) : Attribute
    {
        internal Type ModuleInterface { get; } = moduleInterface;
    }
}
