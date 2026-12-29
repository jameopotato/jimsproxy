using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using HermesProxy.World;
using HermesProxy.World.Client;
using HermesProxy.World.Enums;
using HermesProxy.World.Server;
using Xunit;

namespace HermesProxy.Tests.World;

/// <summary>
/// Two things the proxy does for Kronos went to every 1.12 server. Both were built from Kronos
/// evidence alone, and current vmangos handles each differently:
///
/// - After a kill the proxy sends the server the attack stop the 1.14 client no longer sends
///   (Kronos keeps swinging at the corpse without it). vmangos stops the killer's swing itself, and
///   since 94a7aa4d9 (2026-11-14) answers such a stop with one that names no victim.
/// - An auction search ends with a `getAll` byte that Kronos's parser reads. vmangos's reader stops
///   at `usable` and logs an error line for the unread byte on every search.
///
/// Under ServerType Generic neither is sent any more. Kronos keeps both, byte for byte.
/// </summary>
[Collection("GameDataStaticState")]
public class KronosOnlyBehaviourTests
{
    // Sets the server type for one test and puts the previous one back (test collections do not
    // run in parallel).
    private sealed class ServerTypeScope : IDisposable
    {
        private readonly global::Framework.ServerFork _previous = global::Framework.Settings.ServerType;

        public ServerTypeScope(global::Framework.ServerFork serverType) => global::Framework.Settings.ServerType = serverType;

        public void Dispose() => global::Framework.Settings.ServerType = _previous;
    }

    private static readonly WowGuid64 Player = new(HighGuidTypeLegacy.Player, 125262);
    private static readonly WowGuid64 Victim = new(HighGuidTypeLegacy.Creature, 1234, 1);

    // A world client that is connected and authenticated, so a packet for the server is really
    // written to a socket and counted.
    private sealed class Harness : IDisposable
    {
        public readonly WorldClient Client = new();
        public readonly GameSessionData State = GameSessionData.CreateForTesting();
        private readonly Socket _socket;
        private readonly Socket _peer;

        public Harness()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            _socket.Connect(listener.LocalEndpoint);
            _peer = listener.AcceptSocket();
            listener.Stop();

            Client.EnterConnectPendingForTest(_socket);
            Client.MarkAuthenticatedForTest();

            var session = (GlobalSessionData)RuntimeHelpers.GetUninitializedObject(typeof(GlobalSessionData));
            session.GameState = State;
            session.WorldClient = Client;
            session.ThreatTracker = new ThreatTracker(session);
            State.CurrentPlayerGuid = Player.To128(State);
            Client.AttachSessionForTest(session);
            Client.ClientSendSpyForTest = _ => { };
        }

        public void Dispose()
        {
            _socket.Dispose();
            _peer.Dispose();
        }
    }

    private static WorldPacket PartyKillLog(WowGuid64 killer, WowGuid64 victim)
    {
        var writer = new WorldPacket(Opcode.SMSG_PARTY_KILL_LOG);
        writer.WriteGuid(killer);
        writer.WriteGuid(victim);
        return new WorldPacket(writer.GetOpcode(), writer.GetData());
    }

    // Through the real SMSG_PARTY_KILL_LOG handler: the player's settled attack target dies.
    [Theory]
    [InlineData(global::Framework.ServerFork.Kronos, 1)]
    [InlineData(global::Framework.ServerFork.Generic, 0)]
    public void AfterAKill_TheAttackStopForTheServer_IsSentToKronosOnly(global::Framework.ServerFork serverType, int stopsSent)
    {
        using var scope = new ServerTypeScope(serverType);
        using var harness = new Harness();
        harness.State.CurrentAttackTarget = Victim;

        harness.Client.DispatchLegacyPacketForTest(PartyKillLog(Player, Victim));

        // The stop for the client is armed on every server.
        Assert.Equal(default, harness.State.CurrentAttackTarget);
        Assert.Equal(stopsSent, harness.Client.WriteAttemptsForTest);
        // The answer Kronos gives names the corpse and is taken as our echo. Without a stop sent
        // there is no echo to wait for.
        Assert.Equal(stopsSent == 1, harness.State.TryConsumeSyntheticUpstreamStopEcho(Victim));
    }

    // An empty-name search: auctioneer 8, offset 4, name 1, levels 2, slot 4, class 4, subclass 4,
    // quality 4, usable 1 = 32 bytes. Kronos gets the `getAll` byte after them.
    [Theory]
    [InlineData(global::Framework.ServerFork.Kronos, 33u)]
    [InlineData(global::Framework.ServerFork.Generic, 32u)]
    public void AuctionSearch_EndsWithTheGetAllByte_ForKronosOnly(global::Framework.ServerFork serverType, uint size)
    {
        var auctioneer = new WowGuid64(HighGuidTypeLegacy.Creature, 8661, 7);

        WorldPacket search = WorldSocket.BuildAuctionSearch(auctioneer, 0, "", 0, 0, -1, -1, -1, -1, false,
            getAllByte: WorldSocket.SendsAuctionGetAllByte(serverType));

        Assert.Equal(size, search.GetSize());
    }

    [Fact]
    public void AuctionSearch_TheGetAllByte_ChangesNothingBeforeIt()
    {
        var auctioneer = new WowGuid64(HighGuidTypeLegacy.Creature, 8661, 7);

        byte[] without = WorldSocket.BuildAuctionSearch(auctioneer, 50, "Black Lotus", 1, 60, 3, 4, 2, 1, true, getAllByte: false).GetData();
        byte[] with = WorldSocket.BuildAuctionSearch(auctioneer, 50, "Black Lotus", 1, 60, 3, 4, 2, 1, true, getAllByte: true).GetData();

        Assert.Equal(without.Length + 1, with.Length);
        Assert.Equal(without, with.AsSpan(0, without.Length).ToArray());
        Assert.Equal(0, with[^1]);
    }
}
