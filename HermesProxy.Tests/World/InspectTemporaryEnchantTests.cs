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
/// The inspect window. The proxy builds the 1.14 inspect answer from the other player's visible
/// item fields. It passed the item, its random property and the permanent enchant, but not the
/// temporary one (a poison, an oil, a sharpening stone), which is the visible item's third field.
/// It now goes in as enchant 1 beside the permanent one at 0. Driven through the real
/// SMSG_UPDATE_OBJECT and inspect handlers.
/// </summary>
public class InspectTemporaryEnchantTests
{
    private const uint Dagger = 2092;
    private const uint Crusader = 1900;
    private const uint InstantPoison = 323;

    private static readonly WowGuid64 LegacyPlayer = new(HighGuidTypeLegacy.Player, 57);
    private static readonly WowGuid64 LegacyRogue = new(HighGuidTypeLegacy.Player, 4242);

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

        public void Dispatch(WorldPacket legacy) => Client.DispatchLegacyPacketForTest(legacy);

        public InspectItemData InspectedMainHand()
        {
            lock (_sent)
                return _sent.OfType<InspectResult>().Single().DisplayInfo.Items.Single(item => item.Index == EquipmentSlot.MainHand);
        }
    }

    private static WorldPacket Legacy(Opcode opcode, Action<WorldPacket> body)
    {
        var writer = new WorldPacket(opcode);
        body(writer);
        return new WorldPacket(writer.GetOpcode(), writer.GetData());
    }

    private static int PlayerMaskBlocks => (LegacyVersion.GetUpdateField(PlayerField.PLAYER_END) + 31) / 32;

    // A 1.12 create for another player (a rogue) with a main-hand weapon. A visible item is 12
    // fields: the item, the permanent enchant, the temporary enchant, and more.
    private static WorldPacket RogueCreate(uint permanentEnchant, uint temporaryEnchant) => Legacy(Opcode.SMSG_UPDATE_OBJECT, w =>
    {
        w.WriteUInt32(1);
        w.WriteUInt8(0);
        w.WriteUInt8((byte)UpdateTypeLegacy.CreateObject1);
        w.WritePackedGuid(LegacyRogue);
        w.WriteUInt8((byte)ObjectTypeLegacy.Player);
        w.WriteUInt8((byte)UpdateFlag.Living);
        w.WriteUInt32(0);
        w.WriteUInt32(0);
        w.WriteVector3(new Vector3(-8913.23f, 554.63f, 93.79f));
        w.WriteFloat(0f);
        w.WriteUInt32(0);
        w.WriteFloat(2.5f);
        w.WriteFloat(7.0f);
        w.WriteFloat(4.5f);
        w.WriteFloat(4.722222f);
        w.WriteFloat(2.5f);
        w.WriteFloat(3.141594f);

        int mainHand = LegacyVersion.GetUpdateField(PlayerField.PLAYER_VISIBLE_ITEM_1_0) + EquipmentSlot.MainHand * 12;
        var fields = new SortedDictionary<int, uint>
        {
            [LegacyVersion.GetUpdateField(ObjectField.OBJECT_FIELD_SCALE_X)] = BitConverter.SingleToUInt32Bits(1.0f),
            [LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_BYTES_0)] = (uint)Race.Human | ((uint)Class.Rogue << 8),
            [LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_DISPLAYID)] = 49,
            [LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_NATIVEDISPLAYID)] = 49,
            [mainHand] = Dagger,
        };
        if (permanentEnchant != 0)
            fields[mainHand + 1] = permanentEnchant;
        if (temporaryEnchant != 0)
            fields[mainHand + 2] = temporaryEnchant;

        var mask = new uint[PlayerMaskBlocks];
        foreach (int field in fields.Keys)
            mask[field / 32] |= 1u << (field % 32);
        w.WriteUInt8((byte)mask.Length);
        foreach (uint block in mask)
            w.WriteUInt32(block);
        foreach (uint value in fields.Values)
            w.WriteUInt32(value);
    });

    // The 1.12 inspect answer is the inspected player's GUID alone.
    private static WorldPacket InspectAnswer() => Legacy(Opcode.SMSG_INSPECT_RESULT, w => w.WriteGuid(LegacyRogue));

    [Fact]
    public void WeaponWithBothEnchants_IsInspectedWithBoth()
    {
        var h = new ClientHarness();
        h.Dispatch(RogueCreate(Crusader, InstantPoison));

        h.Dispatch(InspectAnswer());

        InspectItemData weapon = h.InspectedMainHand();
        Assert.Equal(Dagger, weapon.Item.ItemID);
        Assert.Equal(2, weapon.Enchants.Count);
        Assert.Contains(weapon.Enchants, e => e.Index == 0 && e.Id == Crusader);
        Assert.Contains(weapon.Enchants, e => e.Index == 1 && e.Id == InstantPoison);
    }

    [Fact]
    public void WeaponWithOnlyATemporaryEnchant_IsInspectedWithIt()
    {
        var h = new ClientHarness();
        h.Dispatch(RogueCreate(0, InstantPoison));

        h.Dispatch(InspectAnswer());

        InspectEnchantData enchant = Assert.Single(h.InspectedMainHand().Enchants);
        Assert.Equal(1, enchant.Index);
        Assert.Equal(InstantPoison, enchant.Id);
    }

    // Unchanged: no temporary enchant, no second entry.
    [Fact]
    public void WeaponWithOnlyAPermanentEnchant_HasThatOneEntry()
    {
        var h = new ClientHarness();
        h.Dispatch(RogueCreate(Crusader, 0));

        h.Dispatch(InspectAnswer());

        InspectEnchantData enchant = Assert.Single(h.InspectedMainHand().Enchants);
        Assert.Equal(0, enchant.Index);
        Assert.Equal(Crusader, enchant.Id);
    }
}
