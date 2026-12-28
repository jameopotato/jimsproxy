using System;
using HermesProxy.World;
using HermesProxy.World.Enums;
using HermesProxy.World.Objects;
using Xunit;

namespace HermesProxy.Tests.World;

/// <summary>
/// A direction key pressed in the air. The 1.14 client sends the start packet with the direction
/// only marked as pending and applies it on landing. 1.12 movement flags have no pending bits, so
/// the server received, for example, MSG_MOVE_START_STRAFE_RIGHT without STRAFE_RIGHT: a packet a
/// 1.12 client never sends (it reports the direction at once), and one that vmangos's movement
/// anticheat kicks for when it is switched on (MovementAnticheat::CheckMoveStart, BadMoveStart).
///
/// Under ServerType Generic the pending directions now go out as the directions. The proxy does
/// not change the packet's type, so the start arrives as a start with its own flag. Kronos accepts
/// and relays the packets as they are, and its bytes are unchanged.
/// </summary>
[Collection("GameDataStaticState")]
public class MidAirDirectionKeyTests
{
    // Sets the server type for one test and puts the previous one back (test collections do not
    // run in parallel).
    private sealed class ServerTypeScope : IDisposable
    {
        private readonly global::Framework.ServerFork _previous = global::Framework.Settings.ServerType;

        public ServerTypeScope(global::Framework.ServerFork serverType) => global::Framework.Settings.ServerType = serverType;

        public void Dispose() => global::Framework.Settings.ServerType = _previous;
    }

    // The movement block the proxy writes for a 1.12 server. It begins with the flags.
    private static byte[] Written(MovementFlagModern flags)
    {
        var packet = new WorldPacket(Opcode.MSG_MOVE_START_STRAFE_RIGHT);
        new MovementInfo
        {
            Flags = (uint)flags,
            MoveTime = 123456,
            Orientation = 1.5f,
            FallTime = 300,
            JumpVerticalSpeed = -7.95f,
            JumpCosAngle = 1.0f,
            JumpHorizontalSpeed = 7.0f,
        }.WriteMovementInfoLegacy(packet);
        return packet.GetData();
    }

    private static MovementFlagVanilla FlagsWritten(MovementFlagModern flags) =>
        (MovementFlagVanilla)BitConverter.ToUInt32(Written(flags), 0);

    // Running jump, then strafe right in the air: the client's start packet has only the pending bit.
    [Fact]
    public void Generic_AStartWithOnlyThePendingStrafe_GoesOutWithTheStrafeFlag()
    {
        using var scope = new ServerTypeScope(global::Framework.ServerFork.Generic);

        MovementFlagVanilla flags = FlagsWritten(
            MovementFlagModern.Forward | MovementFlagModern.Falling | MovementFlagModern.PendingStrafeRight);

        Assert.Equal(MovementFlagVanilla.Forward | MovementFlagVanilla.StrafeRight | MovementFlagVanilla.Falling, flags);
    }

    [Theory]
    [InlineData(MovementFlagModern.PendingForward, MovementFlagVanilla.Forward)]
    [InlineData(MovementFlagModern.PendingBackward, MovementFlagVanilla.Backward)]
    [InlineData(MovementFlagModern.PendingStrafeLeft, MovementFlagVanilla.StrafeLeft)]
    [InlineData(MovementFlagModern.PendingStrafeRight, MovementFlagVanilla.StrafeRight)]
    public void Generic_EachPendingDirection_GoesOutAsThatDirection(MovementFlagModern pending, MovementFlagVanilla direction)
    {
        using var scope = new ServerTypeScope(global::Framework.ServerFork.Generic);

        Assert.Equal(direction | MovementFlagVanilla.Falling, FlagsWritten(MovementFlagModern.Falling | pending));
    }

    // What follows in a real sequence carries no pending direction and is written as before:
    // the landing with the direction applied, and a stop in the air after the key was released.
    [Theory]
    [InlineData(MovementFlagModern.Forward | MovementFlagModern.StrafeRight)]
    [InlineData(MovementFlagModern.Forward | MovementFlagModern.Falling)]
    [InlineData(MovementFlagModern.None)]
    public void WithoutAPendingDirection_BothServerTypesWriteTheSameBytes(MovementFlagModern flags)
    {
        byte[] generic, kronos;
        using (new ServerTypeScope(global::Framework.ServerFork.Generic))
            generic = Written(flags);
        using (new ServerTypeScope(global::Framework.ServerFork.Kronos))
            kronos = Written(flags);

        Assert.Equal(kronos, generic);
    }

    // Kronos keeps today's bytes: the pending bits are dropped and no direction is added.
    [Fact]
    public void Kronos_APendingDirection_IsStillLeftOut()
    {
        using var scope = new ServerTypeScope(global::Framework.ServerFork.Kronos);

        byte[] withPending = Written(MovementFlagModern.Forward | MovementFlagModern.Falling | MovementFlagModern.PendingStrafeRight);
        byte[] without = Written(MovementFlagModern.Forward | MovementFlagModern.Falling);

        Assert.Equal(without, withPending);
        Assert.Equal(MovementFlagVanilla.Forward | MovementFlagVanilla.Falling,
            (MovementFlagVanilla)BitConverter.ToUInt32(withPending, 0));
    }
}
