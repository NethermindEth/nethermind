// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Nethermind.Core.Extensions;
using NUnit.Framework;

namespace Nethermind.Core.Test;

public class ValueTaskWaitExtensionsTests
{
    public enum Outcome { Pending, Succeeded, Faulted }

    [Test]
    public void ConsumeIsCompleted_consumes_pooled_source_exactly_once([Values] Outcome outcome)
    {
        PooledSource source = new();
        if (outcome is Outcome.Succeeded) source.Complete(null);
        if (outcome is Outcome.Faulted) source.Complete(new InvalidOperationException());

        bool isCompleted = new ValueTask(source, source.Version).ConsumeIsCompleted();
        if (outcome is Outcome.Pending) source.Complete(null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isCompleted, Is.EqualTo(outcome is not Outcome.Pending));
            Assert.That(source.Consumed, Is.EqualTo(1));
        }
    }

    [Test]
    public void Forget_consumes_pooled_source_exactly_once([Values] Outcome outcome)
    {
        PooledSource source = new();
        if (outcome is Outcome.Succeeded) source.Complete(null);
        if (outcome is Outcome.Faulted) source.Complete(new InvalidOperationException());

        new ValueTask<int>(source, source.Version).Forget();
        if (outcome is Outcome.Pending) source.Complete(null);

        Assert.That(source.Consumed, Is.EqualTo(1));
    }

    private sealed class PooledSource : IValueTaskSource, IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _core;

        public short Version => _core.Version;
        public int Consumed { get; private set; }

        public void Complete(Exception? exception)
        {
            if (exception is null) _core.SetResult(0);
            else _core.SetException(exception);
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);

        void IValueTaskSource.GetResult(short token) => ((IValueTaskSource<int>)this).GetResult(token);

        int IValueTaskSource<int>.GetResult(short token)
        {
            Consumed++;
            return _core.GetResult(token);
        }
    }
}
