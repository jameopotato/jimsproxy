using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Framework.Constants;
using HermesProxy.World;
using HermesProxy.World.Client;
using HermesProxy.World.Enums;
using HermesProxy.World.Server;
using HermesProxy.World.Server.Packets;
using Xunit;

namespace HermesProxy.Tests.World;

public class BossSlotsTests
{
    // Two spawns of entry 12099, written out by hand so the expected bytes below are independent.
    private static readonly WowGuid128 MobA = new(0x000000000001A2B3, 0x20000400000BD0C0);
    private const string TextA = "Creature-0-1-0-0-12099-000001A2B3";
    private const string TextB = "Creature-0-1-0-0-12099-000001A2B4";
    private const string EngageA = "07" + "A7" + "B3A201" + "C0D00B0420" + "01";
    private const string EngageB = "07" + "A7" + "B4A201" + "C0D00B0420" + "01";
    private const string EngageAIn2 = "07" + "A7" + "B3A201" + "C0D00B0420" + "02";
    private const string DisengageA = "07" + "A7" + "B3A201" + "C0D00B0420";
    private const string DisengageB = "07" + "A7" + "B4A201" + "C0D00B0420";

    private sealed class Harness : IDisposable
    {
        private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        public readonly WorldClient Legacy = new();
        private readonly WorldSocket _worldSocket;
        public readonly List<ServerPacket> Sent = new();

        public Harness()
        {
            Legacy.EnterConnectPendingForTest(_socket);
            Legacy.MarkAuthenticatedForTest();
            Legacy.ClientSendSpyForTest = Sent.Add;
            var session = (GlobalSessionData)RuntimeHelpers.GetUninitializedObject(typeof(GlobalSessionData));
            session.GameState = GameSessionData.CreateForTesting();
            session.GameState.CurrentPlayerGuid = WowGuid128.Create(HighGuidType703.Player, 7);
            session.WorldClient = Legacy;
            _worldSocket = WorldSocket.CreateForTest(session);
        }

        // What C_ChatInfo.SendAddonMessage("JP", body, "WHISPER", name) puts on the wire.
        public void Command(string body)
        {
            const Opcode opcode = Opcode.CMSG_CHAT_ADDON_MESSAGE_TARGETED;
            var w = new WorldPacket(ModernVersion.GetCurrentOpcode(opcode));
            w.WriteBits(5, 9);
            w.FlushBits();
            w.WriteBits(2, 5);
            w.WriteBits(body.Length, 8);
            w.WriteBit(false);
            w.FlushBits();
            w.WriteInt32((int)ChatMessageTypeModern.Whisper);
            w.WriteBytes(Encoding.ASCII.GetBytes("JP" + body));
            w.WritePackedGuid128(WowGuid128.Empty);
            w.WriteBytes(Encoding.ASCII.GetBytes("Tests"));
            var packet = new WorldPacket(w.GetOpcode(), w.GetData());
            var method = typeof(WorldSocket).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
                .Single(m => m.GetCustomAttributes<PacketHandlerAttribute>().Any(a => a.Opcode == opcode));
            new WorldSocket.PacketHandler(method, method.GetParameters()[0].ParameterType).Invoke(_worldSocket, packet);
        }

        // The packets since the last call: opcode and bytes.
        public List<string> Take()
        {
            var taken = Sent.Select(p =>
            {
                p.WritePacketData();
                return $"{p.GetOpcode():X4} {Convert.ToHexString(p.GetData()!)}";
            }).ToList();
            Sent.Clear();
            return taken;
        }

        public void Dispose() => _socket.Dispose();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void Set_SwapRepeatAndClear_WritesTheExactBytes_AndNothingToTheServer(int slot)
    {
        using var h = new Harness();
        string engageA = DisengageA + "0" + slot;
        string engageB = DisengageB + "0" + slot;

        h.Command($"BOSS\tCLEAR\t{slot}");
        Assert.Empty(h.Take());

        h.Command($"BOSS\tSET\t{slot}\t{TextA}");
        Assert.All(h.Sent, p => Assert.Equal(ConnectionType.Instance, p.GetConnection()));
        Assert.Equal(new[] { "27A8 " + engageA }, h.Take());

        h.Command($"BOSS\tSET\t{slot}\t{TextB}");
        Assert.All(h.Sent, p => Assert.Equal(ConnectionType.Instance, p.GetConnection()));
        Assert.Equal(new[] { "27A9 " + DisengageA, "27A8 " + engageB }, h.Take());

        h.Command($"BOSS\tSET\t{slot}\t{TextB}");
        Assert.Equal(new[] { "27A9 " + DisengageB, "27A8 " + engageB }, h.Take());

        h.Command($"BOSS\tCLEAR\t{slot}");
        Assert.Equal(new[] { "27A9 " + DisengageB }, h.Take());
        h.Command($"BOSS\tCLEAR\t{slot}");
        Assert.Empty(h.Take());

        Assert.Equal(0, h.Legacy.WriteAttemptsForTest);
    }

    [Fact]
    public void Slots_AreSetAndClearedOnTheirOwn()
    {
        using var h = new Harness();
        h.Command("BOSS\tSET\t1\t" + TextA);
        h.Command("BOSS\tSET\t5\t" + TextB);
        Assert.Equal(new[] { "27A8 " + EngageA, "27A8 " + DisengageB + "05" }, h.Take());

        h.Command("BOSS\tCLEAR\t1");
        Assert.Equal(new[] { "27A9 " + DisengageA }, h.Take());

        h.Command("BOSS\tCLEAR\t5");
        Assert.Equal(new[] { "27A9 " + DisengageB }, h.Take());
    }

    [Fact]
    public void SameMobInTwoSlots_LeavingOneKeepsTheOther()
    {
        using var h = new Harness();
        h.Command("BOSS\tSET\t2\t" + TextA);
        h.Command("BOSS\tSET\t1\t" + TextA);
        Assert.Equal(new[] { "27A8 " + EngageAIn2, "27A8 " + EngageA }, h.Take());

        h.Command("BOSS\tSET\t1\t" + TextB);
        Assert.Equal(new[] { "27A9 " + DisengageA, "27A8 " + EngageAIn2, "27A8 " + EngageB }, h.Take());

        h.Command("BOSS\tCLEAR\t1");
        Assert.Equal(new[] { "27A9 " + DisengageB }, h.Take());
        h.Command("BOSS\tCLEAR\t2");
        Assert.Equal(new[] { "27A9 " + DisengageA }, h.Take());
    }

    [Theory]
    [InlineData("Player-1-00000007")]
    [InlineData("")]
    public void Set_NotAMob_EmptiesOnlyThatSlot(string guid)
    {
        using var h = new Harness();
        h.Command("BOSS\tSET\t1\t" + TextA);
        h.Command("BOSS\tSET\t2\t" + TextB);
        h.Take();

        h.Command("BOSS\tSET\t1\t" + guid);

        Assert.Equal(new[] { "27A9 " + DisengageA }, h.Take());
    }

    [Fact]
    public void Hello_AnswersOnlyTheClient_AndChangesNoSlot()
    {
        using var h = new Harness();
        h.Command("BOSS\tSET\t2\t" + TextA);
        h.Sent.Clear();

        h.Command("BOSS\tHELLO");

        var answer = Assert.IsType<ChatPkt>(Assert.Single(h.Sent));
        Assert.Equal("BOSS\tOK", answer.ChatText);
        Assert.Equal("JP", answer.Prefix);
        Assert.Equal((uint)Language.AddonBfA, (uint)answer._Language);
        Assert.Equal(ChatMessageTypeModern.Whisper, answer.SlashCmd);
        h.Sent.Clear();

        h.Command("BOSS\tCLEAR\t2"); // still filled: this is what empties it
        Assert.Equal(new[] { "27A9 " + DisengageA }, h.Take());
        Assert.Equal(0, h.Legacy.WriteAttemptsForTest);
    }

    [Theory]
    [InlineData("BOSS")]
    [InlineData("BOSS\t")]
    [InlineData("BOSS\tOTHER")]
    [InlineData("BOSS\tSET")]
    [InlineData("BOSS\tSET\t1")]
    [InlineData("BOSS\tSET\t" + TextB)]
    [InlineData("BOSS\tSET\t0\t" + TextB)]
    [InlineData("BOSS\tSET\t6\t" + TextB)]
    [InlineData("BOSS\tSET\t-1\t" + TextB)]
    [InlineData("BOSS\tSET\t01\t" + TextB)]
    [InlineData("BOSS\tSET\t\t" + TextB)]
    [InlineData("BOSS\tSET\t1\t" + TextB + "\tmore")]
    [InlineData("BOSS\tCLEAR")]
    [InlineData("BOSS\tCLEAR\t")]
    [InlineData("BOSS\tCLEAR\t0")]
    [InlineData("BOSS\tCLEAR\t6")]
    public void MalformedCommand_ChangesNothing(string command)
    {
        using var h = new Harness();
        h.Command("BOSS\tSET\t1\t" + TextA);
        h.Take();

        h.Command(command);

        Assert.Empty(h.Sent);
        Assert.Equal(0, h.Legacy.WriteAttemptsForTest);
    }

    [Fact]
    public void TryParseMob_ClientText_GivesTheProxysGuid()
    {
        Assert.True(BossSlots.TryParseMob(TextA, out var mob));
        Assert.Equal(MobA, mob);

        // As a real client wrote them in its combat log.
        Assert.True(BossSlots.TryParseMob("Creature-0-1-0-0-11469-000001906C", out mob));
        Assert.Equal(WowGuid128.Create(HighGuidType703.Creature, 0, 11469, 0x1906C), mob);
        Assert.True(BossSlots.TryParseMob("Pet-0-1-0-0-10443-0000007A1B", out mob));
        Assert.Equal(WowGuid128.Create(HighGuidType703.Pet, 0, 10443, 0x7A1B), mob);

        // The map field holds the proxy's spawn counter: kept.
        Assert.True(BossSlots.TryParseMob("Creature-0-1-3-0-12099-000001A2B3", out mob));
        Assert.Equal(WowGuid128.Create(HighGuidType703.Creature, 3, 12099, 0x1A2B3), mob);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Player-1-00000007")]
    [InlineData("GameObject-0-1-0-0-12099-000001A2B3")]
    [InlineData("Creature-0-2-0-0-12099-000001A2B3")]
    [InlineData("Creature-0-1-0-5-12099-000001A2B3")]
    [InlineData("Creature-0-1-0-0-99999999999-000001A2B3")]
    [InlineData("Creature-0-1-0-0-9999999-000001A2B3")]
    [InlineData("Creature-0-1-0-0-12099-00000001A2B3")]
    [InlineData("Creature-0-1-0-0-12099-000001A2BZ")]
    [InlineData("Creature-0-1-0-0--5-000001A2B3")]
    [InlineData("Creature-0-1-8192-0-12099-000001A2B3")]   // map field one past its 13 bits
    [InlineData("Creature-0-1-70000-0-12099-000001A2B3")]  // map field past 16 bits: refused, not wrapped to 4464
    [InlineData("Creature-0-1-0-0-012099-000001A2B3")]     // a leading zero the client never writes
    [InlineData("Creature-0-1-0-0-12099-000001a2b3")]      // lower case hex the client never writes
    [InlineData("Creature-5-1-0-0-12099-000001A2B3")]
    [InlineData("Vehicle-0-1-0-0-12099-000001A2B3")]
    public void TryParseMob_AnythingElse_IsRefused(string text)
    {
        Assert.False(BossSlots.TryParseMob(text, out var mob));
        Assert.True(mob.IsEmpty());
    }
}
