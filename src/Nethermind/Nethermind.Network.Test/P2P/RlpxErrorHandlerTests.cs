// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Net.Sockets;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test.Builders;
using Nethermind.Logging;
using Nethermind.Network.P2P;
using Nethermind.Network.Rlpx;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Test.P2P;

[Parallelizable(ParallelScope.All)]
public class RlpxErrorHandlerTests
{
    public enum PeerPrivilege { None, Static, Trusted }

    [TestCaseSource(nameof(ExceptionDisconnectCases))]
    public void When_exception_is_thrown_send_disconnect_message(Exception exception, PeerPrivilege privilege, DisconnectReason? expectedReason)
    {
        ISession session = Substitute.For<ISession>();
        session.Node.Returns(new Node(TestItem.PublicKeyA, "127.0.0.1", 30303)
        {
            IsStatic = privilege == PeerPrivilege.Static,
            IsTrusted = privilege == PeerPrivilege.Trusted,
        });
        bool disconnect = expectedReason is not null && privilege == PeerPrivilege.None;

        bool handled = RlpxErrorHandler.TryHandle(session, exception, LimboLogs.Instance.GetClassLogger<RlpxErrorHandlerTests>());

        Assert.That(handled, Is.EqualTo(expectedReason is null || privilege == PeerPrivilege.None), "a privileged peer's error is passed on");
        if (disconnect)
        {
            session.Received(1).InitiateDisconnect(expectedReason!.Value, Arg.Any<string>());
        }
        else
        {
            session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
        }
    }

    private static IEnumerable<TestCaseData> ExceptionDisconnectCases()
    {
        (string Name, Exception Exception, DisconnectReason? Reason)[] cases =
        [
            ("Generic_exception_uses_generic_reason", new Exception(), DisconnectReason.Exception),
            ("Corrupted_frame_uses_generic_reason", new InvalidFrameException("malformed frame"), DisconnectReason.Exception),
            ("RLP_limit_uses_message_limits_reason", new RlpLimitException("message exceeds decode limits"), DisconnectReason.MessageLimitsBreached),
            ("Connection_reset_uses_connection_reset_reason", new SocketException((int)SocketError.ConnectionReset), DisconnectReason.ConnectionReset),
            ("Internal_exception_does_not_disconnect", new TestInternalNethermindException(), null),
            ("Internal_rlp_exception_does_not_disconnect", new TestInternalRlpReaderException(), null),
        ];

        foreach ((string name, Exception exception, DisconnectReason? reason) in cases)
        {
            foreach (PeerPrivilege privilege in Enum.GetValues<PeerPrivilege>())
            {
                yield return new TestCaseData(exception, privilege, reason).SetArgDisplayNames(name, privilege.ToString());
            }
        }
    }

    private class TestInternalNethermindException : Exception, IInternalNethermindException;

    private class TestInternalRlpReaderException() : RlpReaderException("internal decoder failure"), IInternalNethermindException;
}
