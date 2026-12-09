// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks;

namespace Nethermind.Core.Extensions;

public static class ValueTaskWaitExtensions
{
    /// <summary>Blocks the current thread until <paramref name="valueTask"/> completes.</summary>
    /// <remarks>Can allocate a new <see cref="Task"/> instance in some cases.</remarks>
    /// <param name="valueTask">The value task to wait on. Must not have been consumed yet.</param>
    public static void SafeWait(this ValueTask valueTask)
    {
        if (valueTask.IsCompleted)
        {
            valueTask.GetAwaiter().GetResult();
            return;
        }

        valueTask.AsTask().GetAwaiter().GetResult();
    }

    /// <summary>Blocks the current thread until <paramref name="valueTask"/> completes, discarding its result.</summary>
    /// <remarks>Can allocate a new <see cref="Task"/> instance in some cases.</remarks>
    /// <param name="valueTask">The value task to wait on. Must not have been consumed yet.</param>
    public static void SafeWait<TResult>(this ValueTask<TResult> valueTask) => valueTask.SafeGetResult();

    /// <summary>Blocks the current thread until <paramref name="valueTask"/> completes, then returns its result.</summary>
    /// <remarks>Can allocate a new <see cref="Task"/> instance in some cases.</remarks>
    /// <param name="valueTask">The value task to wait on. Must not have been consumed yet.</param>
    public static TResult SafeGetResult<TResult>(this ValueTask<TResult> valueTask) => valueTask.IsCompleted
        ? valueTask.GetAwaiter().GetResult()
        : valueTask.AsTask().GetAwaiter().GetResult();

    /// <summary>Consumes <paramref name="valueTask"/> without waiting for it.</summary>
    /// <remarks>Allocates only when it has not completed successfully and is not backed by a <see cref="Task"/>. A failure stays unobserved.</remarks>
    /// <param name="valueTask">The value task to let run. Must not have been consumed yet.</param>
    public static void Forget(this ValueTask valueTask)
    {
        if (valueTask.IsCompletedSuccessfully)
        {
            valueTask.GetAwaiter().GetResult();
            return;
        }

        _ = valueTask.AsTask();
    }

    /// <inheritdoc cref="Forget(ValueTask)"/>
    public static void Forget<TResult>(this ValueTask<TResult> valueTask)
    {
        if (valueTask.IsCompletedSuccessfully)
        {
            _ = valueTask.Result;
            return;
        }

        _ = valueTask.AsTask();
    }
}
