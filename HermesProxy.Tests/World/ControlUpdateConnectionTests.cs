using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Framework.Constants;
using HermesProxy.World;
using HermesProxy.World.Client;
using HermesProxy.World.Enums;
using HermesProxy.World.Objects;
using HermesProxy.World.Server;
using HermesProxy.World.Server.Packets;
using Xunit;

namespace HermesProxy.Tests.World;

// JimsProxy (#604, disconnect after a fear that also raises run speed): the control update must
// travel the SAME client connection as the movement packets it is ordered with.
//
// SMSG_CONTROL_UPDATE used to omit its ConnectionType, so the one-argument ServerPacket ctor gave
// it ConnectionType.Realm, while every movement packet around it (forced speed changes, monster
// moves, root and gravity flags, teleports) declares Instance. Those are two separate TCP
// connections. TCP orders bytes within a connection and guarantees nothing between two. A 1.12
// server ends a fear that raises run speed with the control update first and the speed restore
// second, as one ordered stream; split across two connections the client could handle the speed
// packets before the control update, keep the raised speed while the server held the base speed,
// and be disconnected once it moved. Same class as the SMSG_SPELL_PREPARE split
// (CastLifecycleConnectionTests).
//
// Unlike that one this is a deliberate deviation from native, which sends the control update on
// the realm connection: a native server does not rely on this order, a 1.12 server's single
// stream does. These tests pin every place the proxy sends a control update next to a movement
// packet, so the order the code emits is the order the client gets.
public class ControlUpdateConnectionTests
{
    static ControlUpdateConnectionTests()
    {
        if (global::Framework.Settings.ClientBuild == HermesProxy.Enums.ClientVersionBuild.Zero)
            global::Framework.Settings.ClientBuild = HermesProxy.Enums.ClientVersionBuild.V1_14_2_42597;
    }

    private static readonly WowGuid64 LegacyPlayer = new(HighGuidTypeLegacy.Player, 4242);

    private sealed class ClientHarness
    {
        public readonly WorldClient Client = new();
        public readonly GlobalSessionData Session;
        public readonly GameSessionData State = GameSessionData.CreateForTesting();
        private readonly List<ServerPacket> _sent = new();

        public ClientHarness()
        {
            Session = (GlobalSessionData)RuntimeHelpers.GetUninitializedObject(typeof(GlobalSessionData));
            Session.GameState = State;
            Session.WorldClient = Client;
            State.CurrentPlayerGuid = LegacyPlayer.To128(State);
            Client.AttachSessionForTest(Session);
            Client.ClientSendSpyForTest = packet => { lock (_sent) _sent.Add(packet); };
        }

        public WowGuid128 Player => State.CurrentPlayerGuid;

        public List<ServerPacket> Sent
        {
            get { lock (_sent) return new List<ServerPacket>(_sent); }
        }

        public void Dispatch(WorldPacket legacy) => Client.DispatchLegacyPacketForTest(legacy);
    }

    // A legacy (1.12) packet as the WorldClient receive loop hands it to a handler.
    private static WorldPacket Legacy(Opcode opcode, Action<WorldPacket> body)
    {
        var writer = new WorldPacket(opcode);
        body(writer);
        return new WorldPacket(writer.GetOpcode(), writer.GetData());
    }

    private static string Names(IEnumerable<ServerPacket> packets)
        => string.Join(", ", packets.Select(p => p.GetUniversalOpcode().ToString()));

    [Fact]
    public void ControlUpdate_TravelsTheInstanceConnection()
    {
        Assert.Equal(ConnectionType.Instance, new ControlUpdate().GetConnection());
    }

    [Fact]
    public void ControlUpdate_SharesTheConnectionOfTheMovementPacketsItIsOrderedWith()
    {
        var control = new ControlUpdate().GetConnection();

        // The speed restore at the end of a crowd control, in each form a 1.12 server uses,
        // and the proxy's own regain-control re-send.
        Assert.Equal(control, new MoveSetSpeed(Opcode.SMSG_MOVE_SET_RUN_SPEED).GetConnection());
        Assert.Equal(control, new MoveSplineSetSpeed(Opcode.SMSG_MOVE_SPLINE_SET_RUN_SPEED).GetConnection());
        Assert.Equal(control, new MoveUpdateSpeed(Opcode.SMSG_MOVE_UPDATE_RUN_SPEED).GetConnection());
        // The taxi landing restore and a teleport during a flight.
        Assert.Equal(control, new MoveSetFlag(Opcode.SMSG_MOVE_ENABLE_GRAVITY).GetConnection());
        Assert.Equal(control, new MoveSetFlag(Opcode.SMSG_MOVE_UNSET_CAN_FLY).GetConnection());
        Assert.Equal(control, new MoveSetFlag(Opcode.SMSG_MOVE_UNROOT).GetConnection());
        Assert.Equal(control, new MoveTeleport().GetConnection());
    }

    // The reported case through the real handlers: the server's burst at the end of a fear that
    // raised run speed. Everything leaves on one connection, in the server's order.
    [Fact]
    public void FearEnd_ControlUpdateThenSpeedChanges_OneConnection_InOrder()
    {
        var h = new ClientHarness();
        h.State.LastObservedHasControl = false;          // feared
        h.State.LastKnownPlayerRunSpeed = 14.0f;         // the fear's raised speed

        h.Dispatch(Legacy(Opcode.SMSG_CONTROL_UPDATE, w =>
        {
            w.WritePackedGuid(LegacyPlayer);
            w.WriteBool(true);
        }));
        h.Dispatch(Legacy(Opcode.SMSG_FORCE_RUN_SPEED_CHANGE, w =>
        {
            w.WritePackedGuid(LegacyPlayer);
            w.WriteUInt32(0);
            w.WriteFloat(7.0f);
        }));

        var sent = h.Sent;
        Assert.True(sent.Count >= 2, $"sent: {Names(sent)}");
        Assert.Equal(Opcode.SMSG_CONTROL_UPDATE, sent[0].GetUniversalOpcode());
        var speeds = sent.Skip(1).OfType<MoveSetSpeed>().ToList();
        Assert.NotEmpty(speeds);
        Assert.Equal(7.0f, speeds[^1].Speed);            // the server's restore is the last word
        Assert.All(sent, p => Assert.Equal(ConnectionType.Instance, p.GetConnection()));
    }

    // The resumed-taxi landing restore: control, gravity, can-fly, unroot, in that order.
    [Fact]
    public void TaxiLandingRestore_OneConnection_ControlFirst()
    {
        var h = new ClientHarness();

        h.Client.SendTaxiDismountRestore(h.Player);

        var sent = h.Sent;
        Assert.Equal(
            new[] { Opcode.SMSG_CONTROL_UPDATE, Opcode.SMSG_MOVE_ENABLE_GRAVITY, Opcode.SMSG_MOVE_UNSET_CAN_FLY, Opcode.SMSG_MOVE_UNROOT },
            sent.Select(p => p.GetUniversalOpcode()).ToArray());
        Assert.All(sent, p => Assert.Equal(ConnectionType.Instance, p.GetConnection()));
    }

    // Taxi take-off: the proxy sends stop, control loss, stop, control loss, then the flight
    // spline. On two connections that interleaving was lost; on one it is what the client gets.
    [Fact]
    public void TaxiTakeOff_StopsAndControlLosses_OneConnection_Interleaved()
    {
        var h = new ClientHarness();
        h.State.IsWaitingForTaxiStart = true;
        h.Session.InstanceSocket = WorldSocket.CreateForTest(h.Session);   // the landing timer needs one open

        h.Dispatch(Legacy(Opcode.SMSG_ON_MONSTER_MOVE, w =>
        {
            w.WritePackedGuid(LegacyPlayer);
            w.WriteVector3(new Vector3(100f, 200f, 50f));      // start
            w.WriteUInt32(7);                                  // spline id
            w.WriteUInt8((byte)SplineTypeLegacy.Normal);
            w.WriteUInt32((uint)(SplineFlagVanilla.Runmode | SplineFlagVanilla.Flying)); // the taxi shape
            w.WriteUInt32(60000);                              // a long flight: the landing timer stays quiet
            w.WriteUInt32(1);                                  // one point
            w.WriteVector3(new Vector3(110f, 210f, 55f));
        }));
        var sent = h.Sent;
        h.State.CancelTaxiDismount("test over");

        var head = sent.Take(5).Select(p => p.GetUniversalOpcode()).ToArray();
        Assert.Equal(
            new[]
            {
                Opcode.SMSG_ON_MONSTER_MOVE, Opcode.SMSG_CONTROL_UPDATE,
                Opcode.SMSG_ON_MONSTER_MOVE, Opcode.SMSG_CONTROL_UPDATE,
                Opcode.SMSG_ON_MONSTER_MOVE,
            },
            head);
        Assert.All(sent.Take(5), p => Assert.Equal(ConnectionType.Instance, p.GetConnection()));
    }
}
