// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api;
using Nethermind.Api.Steps;
using Nethermind.Core.Extensions;
using Nethermind.Core.Memory;
using Nethermind.Logging;

namespace Nethermind.Init.Steps;

public sealed class ConfigureMemoryAllocators(
    IInitConfig initConfig,
    ILogManager logManager,
    MallocHelper? mallocHelper = null)
    : IStep
{
    private readonly ILogger _logger = logManager.GetClassLogger<ConfigureMemoryAllocators>();
    private readonly MallocHelper _mallocHelper = mallocHelper ?? MallocHelper.Instance;

    public Task Execute(CancellationToken _)
    {
        SetupMallocOpts();

        return Task.CompletedTask;
    }

    private void SetupMallocOpts()
    {
        if (initConfig.DisableMallocOpts) return;

        // A fixed threshold stops glibc from raising it dynamically up to 32 MB, which fragments the heap
        // (about 7 GB less memory on 16C/32T). Lower values cost more system CPU time.
        bool success = _mallocHelper.MallOpt(MallocHelper.Option.M_MMAP_THRESHOLD, (int)64UL.KiB);
        if (!success && _logger.IsDebug) _logger.Debug("Unable to set M_MAP_THRESHOLD");
    }
}
