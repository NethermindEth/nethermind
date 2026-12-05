// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api;
using Nethermind.Api.Steps;
using Nethermind.Config;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.Precompiles;
using Nethermind.Logging;

namespace Nethermind.Init.Steps;

public class InitializePrecompiles(ISpecProvider specProvider, IInitConfig initConfig, ILogManager logManager, IProcessExitSource processExitSource) : IStep
{
    private static SemaphoreSlim _setupLock = new(1);
    private static bool _wasSetup = false;

    internal IReadOnlyList<NativeLibraryProbe> NativeLibraryProbes { get; init; } = NativeLibraryProbe.DefaultProbes;

    public async Task Execute(CancellationToken cancellationToken)
    {
        IReleaseSpec finalSpec = specProvider!.GetFinalSpec();
        ILogger logger = logManager.GetClassLogger<InitializePrecompiles>();

        // Before the first await, so the probes run while the steps are still being started, ahead of the EVM
        // warm-up: it exits without a message when a library is missing.
        if (!TryLoadNativeLibraries(finalSpec, logger))
            throw ExitOnMissingPrecompile();

        if (finalSpec.IsEip4844Enabled)
        {
            await _setupLock.WaitAsync(cancellationToken);
            try
            {
                if (!_wasSetup)
                {
                    await KzgPolynomialCommitments.InitializeAsync(logger, initConfig.KzgSetupPath);
                    _wasSetup = true;
                }
            }
            catch (KzgSetupUnavailableException e)
            {
                if (logger.IsError)
                    logger.Error($"Cannot start: {e.Message} Restore kzg_trusted_setup.txt from the Nethermind distribution " +
                        "or correct Init.KzgSetupPath, check file permissions, and restart the node.");
                processExitSource.Exit(ExitCodes.MissingPrecompile);
                // Cancel dependent steps without the step manager logging the failure again.
                throw new OperationCanceledException(processExitSource.Token);
            }
            catch (Exception e) when (VirtualMachineStatics.FindNativeLoadFailure(e) is { } failure)
            {
                if (logger.IsError)
                    logger.Error(DescribeLoadFailure("c-kzg", "the point evaluation precompile", failure));
                throw ExitOnMissingPrecompile();
            }
            catch (Exception e)
            {
                if (logger.IsError)
                    logger.Error($"Couldn't initialize {nameof(KzgPolynomialCommitments)} precompile", e);
                throw;
            }
            finally
            {
                _setupLock.Release();
            }
        }
    }

    /// <summary>Runs the probe of every native library that the spec needs and logs each library that cannot be loaded.</summary>
    /// <returns><c>false</c> if at least one library cannot be loaded.</returns>
    /// <remarks>Any other exception from a probe propagates: a valid call that fails means the precompile cannot run.</remarks>
    private bool TryLoadNativeLibraries(IReleaseSpec spec, ILogger logger) =>
        NativeLibraryProbe.TryLoadAll(NativeLibraryProbes, spec, (probe, failure) =>
        {
            if (logger.IsError)
                logger.Error(DescribeLoadFailure(probe.Library, probe.UsedBy, failure));
        });

    private OperationCanceledException ExitOnMissingPrecompile()
    {
        processExitSource.Exit(ExitCodes.MissingPrecompile);
        // Cancel dependent steps without the step manager logging the failure again.
        return new OperationCanceledException(processExitSource.Token);
    }

    // The loader's message comes last: on Linux it lists every path that was tried, one per line.
    private static string DescribeLoadFailure(string library, string usedBy, Exception failure) =>
        $"Cannot start: the {library} native library, required by {usedBy}, cannot be loaded on {RuntimeInformation.RuntimeIdentifier}. " +
        $"Reinstall Nethermind from the package for this platform and restart the node. Details: {failure.Message}";
}
