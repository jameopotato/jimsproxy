using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using HermesProxy.World;
using HermesProxy.World.Client;
using HermesProxy.World.Enums;
using HermesProxy.World.Server.Packets;
using Xunit;

namespace HermesProxy.Tests.World;

/// <summary>
/// A character that has never entered the world is listed at level 0 by current vmangos
/// (a16dd8a5e, 2026-11-14). The 1.12 client shows that as level 1; through the proxy the 1.14
/// character list showed "Level 0" until the first login (seen on a vmangos realm). Under
/// ServerType Generic the list now carries 1. Kronos sends the real level and is left alone.
/// These run the real SMSG_CHAR_ENUM handler.
/// </summary>
[Collection("GameDataStaticState")]
public class CharacterListLevelTests
{
    // Sets the server type for one test and puts the previous one back (test collections do not
    // run in parallel).
    private sealed class ServerTypeScope : IDisposable
    {
        private readonly global::Framework.ServerFork _previous = global::Framework.Settings.ServerType;

        public ServerTypeScope(global::Framework.ServerFork serverType) => global::Framework.Settings.ServerType = serverType;

        public void Dispose() => global::Framework.Settings.ServerType = _previous;
    }

    private sealed class Harness
    {
        public readonly WorldClient Client = new();
        public readonly GameSessionData State = GameSessionData.CreateForTesting();
        private readonly List<ServerPacket> _sent = new();

        public Harness()
        {
            var session = (GlobalSessionData)RuntimeHelpers.GetUninitializedObject(typeof(GlobalSessionData));
            session.GameState = State;
            session.WorldClient = Client;
            session.RealmManager = new global::RealmManager();
            session.GameAccountInfo = (global::BNetServer.Networking.GameAccountInfo)RuntimeHelpers.GetUninitializedObject(
                typeof(global::BNetServer.Networking.GameAccountInfo));
            Client.AttachSessionForTest(session);
            Client.ClientSendSpyForTest = packet => { lock (_sent) _sent.Add(packet); };
        }

        public EnumCharactersResult.CharacterInfo ListedCharacter(WorldPacket legacy)
        {
            Client.DispatchLegacyPacketForTest(legacy);
            lock (_sent)
                return _sent.OfType<EnumCharactersResult>().Single().Characters.Single();
        }
    }

    // One character in the 1.12 SMSG_CHAR_ENUM layout.
    private static WorldPacket CharEnum(byte level)
    {
        var w = new WorldPacket(Opcode.SMSG_ENUM_CHARACTERS_RESULT);
        w.WriteUInt8(1);                                                // characters
        w.WriteGuid(new WowGuid64(HighGuidTypeLegacy.Player, 4242));
        w.WriteCString("Newcomer");
        w.WriteUInt8(1);                                                // race: human
        w.WriteUInt8(1);                                                // class: warrior
        w.WriteUInt8(0);                                                // sex
        for (int i = 0; i < 5; i++)
            w.WriteUInt8(0);                                            // skin, face, hair style, hair colour, facial hair
        w.WriteUInt8(level);
        w.WriteUInt32(12);                                              // zone
        w.WriteUInt32(0);                                               // map
        w.WriteVector3(new Vector3(-8949.95f, -132.49f, 83.53f));
        w.WriteUInt32(0);                                               // guild
        w.WriteUInt32(0);                                               // flags
        w.WriteUInt8(1);                                                // first login
        w.WriteUInt32(0);                                               // pet display
        w.WriteUInt32(0);                                               // pet level
        w.WriteUInt32(0);                                               // pet family
        for (int slot = EquipmentSlot.Start; slot < EquipmentSlot.End; slot++)
        {
            w.WriteUInt32(0);                                           // display
            w.WriteUInt8(0);                                            // inventory type
        }
        w.WriteUInt32(0);                                               // first bag: display
        w.WriteUInt8(0);                                                // first bag: inventory type
        return new WorldPacket(w.GetOpcode(), w.GetData());
    }

    [Theory]
    [InlineData(global::Framework.ServerFork.Generic, 0, 1)]   // vmangos: never entered the world
    [InlineData(global::Framework.ServerFork.Generic, 1, 1)]
    [InlineData(global::Framework.ServerFork.Generic, 60, 60)]
    [InlineData(global::Framework.ServerFork.Kronos, 0, 0)]    // Kronos keeps what it sends
    [InlineData(global::Framework.ServerFork.Kronos, 60, 60)]
    public void CharacterList_LevelZero_IsShownAsOne_OnGenericOnly(global::Framework.ServerFork serverType, byte sent, byte shown)
    {
        using var scope = new ServerTypeScope(serverType);
        var harness = new Harness();

        EnumCharactersResult.CharacterInfo listed = harness.ListedCharacter(CharEnum(sent));

        Assert.Equal(shown, listed.ExperienceLevel);
        Assert.True(listed.FirstLogin);
        // The account character list and the player cache take the level from the same read.
        Assert.Equal(shown, harness.State.OwnCharacters.Single().Level);
        Assert.Equal(shown, harness.State.CachedPlayers[listed.Guid].Level);
    }
}
