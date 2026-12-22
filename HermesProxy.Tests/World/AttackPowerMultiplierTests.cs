using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HermesProxy.World;
using HermesProxy.World.Client;
using HermesProxy.World.Enums;
using HermesProxy.World.Objects;
using HermesProxy.World.Server;
using HermesProxy.World.Server.Packets;
using Xunit;

namespace HermesProxy.Tests.World;

/// <summary>
/// The melee attack power multiplier (UNIT_FIELD_ATTACK_POWER_MULTIPLIER, a percentage effect on
/// attack power). A 1.12 server sends it to the character's owner, and the writer for the 1.14
/// client sends it on when it is set, but the proxy never read it, so the 1.14 client's copy stayed
/// at its default. The ranged multiplier was read all along. Driven through the real
/// SMSG_UPDATE_OBJECT handler.
/// </summary>
public class AttackPowerMultiplierTests
{
    private static readonly WowGuid64 LegacyPlayer = new(HighGuidTypeLegacy.Player, 57);
    // The field is read the same way for any unit. A create for the session's own character also
    // needs the active-player data, which is beside the point here, so the create is for another
    // player.
    private static readonly WowGuid64 LegacyOrc = new(HighGuidTypeLegacy.Player, 4242);

    private sealed class ClientHarness
    {
        public readonly WorldClient Client = new();
        public readonly GameSessionData State = GameSessionData.CreateForTesting();
        private readonly List<ServerPacket> _sent = new();

        public ClientHarness()
        {
            var session = (GlobalSessionData)RuntimeHelpers.GetUninitializedObject(typeof(GlobalSessionData));
            session.GameState = State;
            session.WorldClient = Client;
            session.ThreatTracker = new ThreatTracker(session);
            session.HealCommBridge = new HealCommBridge(session);
            State.CurrentPlayerGuid = LegacyPlayer.To128(State);
            State.CurrentPlayerStorage = new CurrentPlayerStorage(session);
            typeof(CurrentPlayerStorage).GetProperty(nameof(CurrentPlayerStorage.Settings))!
                .SetValue(State.CurrentPlayerStorage, new PlayerSettings(session));
            Client.AttachSessionForTest(session);
            Client.ClientSendSpyForTest = packet => { lock (_sent) _sent.Add(packet); };
        }

        public UnitData UnitDataSent(WorldPacket legacy)
        {
            Client.DispatchLegacyPacketForTest(legacy);
            lock (_sent)
                return _sent.OfType<UpdateObject>().SelectMany(p => p.ObjectUpdates).Single().UnitData!;
        }
    }

    private static int PlayerMaskBlocks => (LegacyVersion.GetUpdateField(PlayerField.PLAYER_END) + 31) / 32;

    private static void WriteValues(WorldPacket w, SortedDictionary<int, uint> fields)
    {
        var mask = new uint[PlayerMaskBlocks];
        foreach (int field in fields.Keys)
            mask[field / 32] |= 1u << (field % 32);
        w.WriteUInt8((byte)mask.Length);
        foreach (uint block in mask)
            w.WriteUInt32(block);
        foreach (uint value in fields.Values)
            w.WriteUInt32(value);
    }

    // A 1.12 create for a player (an orc warrior), with the attack power fields given.
    private static WorldPacket PlayerCreate(WowGuid64 guid, SortedDictionary<int, uint> attackPowerFields)
    {
        var writer = new WorldPacket(Opcode.SMSG_UPDATE_OBJECT);
        writer.WriteUInt32(1);
        writer.WriteUInt8(0);
        writer.WriteUInt8((byte)UpdateTypeLegacy.CreateObject1);
        writer.WritePackedGuid(guid);
        writer.WriteUInt8((byte)ObjectTypeLegacy.Player);
        writer.WriteUInt8((byte)UpdateFlag.Living);
        writer.WriteUInt32(0);
        writer.WriteUInt32(0);
        writer.WriteVector3(new Vector3(-618.52f, -4251.67f, 38.72f));
        writer.WriteFloat(0f);
        writer.WriteUInt32(0);
        writer.WriteFloat(2.5f);
        writer.WriteFloat(7.0f);
        writer.WriteFloat(4.5f);
        writer.WriteFloat(4.722222f);
        writer.WriteFloat(2.5f);
        writer.WriteFloat(3.141594f);
        var fields = new SortedDictionary<int, uint>(attackPowerFields)
        {
            [LegacyVersion.GetUpdateField(ObjectField.OBJECT_FIELD_SCALE_X)] = BitConverter.SingleToUInt32Bits(1.0f),
            [LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_BYTES_0)] = (uint)Race.Orc | ((uint)Class.Warrior << 8),
            [LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_DISPLAYID)] = 51,
            [LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_NATIVEDISPLAYID)] = 51,
        };
        WriteValues(writer, fields);
        return new WorldPacket(writer.GetOpcode(), writer.GetData());
    }

    [Fact]
    public void MeleeAttackPowerMultiplier_IsPassedOn()
    {
        var h = new ClientHarness();

        UnitData unit = h.UnitDataSent(PlayerCreate(LegacyOrc, new SortedDictionary<int, uint>
        {
            [LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_ATTACK_POWER)] = 300,
            [LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_ATTACK_POWER_MULTIPLIER)] = BitConverter.SingleToUInt32Bits(0.25f),
        }));

        Assert.Equal(300, unit.AttackPower);
        Assert.Equal(0.25f, unit.AttackPowerMultiplier);
    }

    // The ranged multiplier keeps its own field: the two are not mixed up.
    [Fact]
    public void MeleeAndRangedMultipliers_EachGoToTheirOwnField()
    {
        var h = new ClientHarness();

        UnitData unit = h.UnitDataSent(PlayerCreate(LegacyOrc, new SortedDictionary<int, uint>
        {
            [LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_ATTACK_POWER_MULTIPLIER)] = BitConverter.SingleToUInt32Bits(0.25f),
            [LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_RANGED_ATTACK_POWER_MULTIPLIER)] = BitConverter.SingleToUInt32Bits(0.1f),
        }));

        Assert.Equal(0.25f, unit.AttackPowerMultiplier);
        Assert.Equal(0.1f, unit.RangedAttackPowerMultiplier);
    }

    // A server that does not send the field leaves the client's value alone.
    [Fact]
    public void WithoutTheField_NothingIsSent()
    {
        var h = new ClientHarness();

        UnitData unit = h.UnitDataSent(PlayerCreate(LegacyOrc, new SortedDictionary<int, uint>
        {
            [LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_ATTACK_POWER)] = 300,
        }));

        Assert.Null(unit.AttackPowerMultiplier);
    }
}
