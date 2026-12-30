using System;
using System.Collections.Frozen;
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
/// Spell hit on the character sheet. A 1.12 server has no field for it, so the proxy adds it up
/// from the player's gear and auras and sends it in the 1.14 client's spell hit field. Addons read
/// that field through GetSpellHitModifier and show it as a percentage. The proxy used to send
/// seven times the percentage, which only suits the CharacterStatsClassic versions that divide the
/// value by seven themselves (3.8.3 to 3.8.7). Every other reader showed an item with +1% spell
/// hit as 7%. Driven through the values update the proxy sends when an equipped item's template
/// arrives.
/// </summary>
[Collection("GameDataStaticState")]
public class SpellHitPlainPercentTests : IDisposable
{
    private static readonly WowGuid64 LegacyPlayer = new(HighGuidTypeLegacy.Player, 57);

    private const uint SpellHitOnePercent = 23727;  // "Increased Spell Hit Chance 1", aura 55
    private const uint SpellHitTwoPercent = 23729;  // "Increased Spell Hit Chance 2", aura 55
    private const uint MeleeHitOnePercent = 15464;  // "Increased Hit Chance 1", aura 54

    // Test-only item entries (no real item uses them).
    private const int NeckWithOnePercentSpellHit = 9_997_101;
    private const int BeltWithOnePercentSpellHit = 9_997_102;
    private const int RingWithTwoPercentSpellHit = 9_997_103;
    private const int BracersWithOnePercentMeleeHit = 9_997_104;

    private readonly FrozenDictionary<uint, GameData.SpellAuraEffect[]> _auraEffectsBefore = GameData.SpellAuraEffects;

    public SpellHitPlainPercentTests()
    {
        // BasePoints as the loader stores them: the percentage itself.
        GameData.SpellAuraEffects = new Dictionary<uint, GameData.SpellAuraEffect[]>
        {
            [SpellHitOnePercent] = new[] { new GameData.SpellAuraEffect(0, 55, 1, 0) },
            [SpellHitTwoPercent] = new[] { new GameData.SpellAuraEffect(0, 55, 2, 0) },
            [MeleeHitOnePercent] = new[] { new GameData.SpellAuraEffect(0, 54, 1, 0) },
        }.ToFrozenDictionary();
        GameData.StoreItemTemplate(NeckWithOnePercentSpellHit, ItemWithEquipSpell(SpellHitOnePercent));
        GameData.StoreItemTemplate(BeltWithOnePercentSpellHit, ItemWithEquipSpell(SpellHitOnePercent));
        GameData.StoreItemTemplate(RingWithTwoPercentSpellHit, ItemWithEquipSpell(SpellHitTwoPercent));
        GameData.StoreItemTemplate(BracersWithOnePercentMeleeHit, ItemWithEquipSpell(MeleeHitOnePercent));
    }

    public void Dispose()
    {
        GameData.SpellAuraEffects = _auraEffectsBefore;
        GameData.ItemTemplates.Remove(NeckWithOnePercentSpellHit);
        GameData.ItemTemplates.Remove(BeltWithOnePercentSpellHit);
        GameData.ItemTemplates.Remove(RingWithTwoPercentSpellHit);
        GameData.ItemTemplates.Remove(BracersWithOnePercentMeleeHit);
    }

    private static ItemTemplate ItemWithEquipSpell(uint spellId)
    {
        var template = new ItemTemplate();
        template.TriggeredSpellIds[0] = (int)spellId;
        template.TriggeredSpellTypes[0] = 1;            // on equip
        return template;
    }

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
            State.CurrentPlayerGuid = LegacyPlayer.To128(State);
            State.CurrentPlayerStorage = new CurrentPlayerStorage(session);
            typeof(CurrentPlayerStorage).GetProperty(nameof(CurrentPlayerStorage.Settings))!
                .SetValue(State.CurrentPlayerStorage, new PlayerSettings(session));
            Client.AttachSessionForTest(session);
            Client.ClientSendSpyForTest = packet => { lock (_sent) _sent.Add(packet); };
        }

        // The character-sheet stats the proxy sends the client with these items equipped.
        public ActivePlayerData StatsSentWith(params int[] equipped)
        {
            for (int slot = 0; slot < equipped.Length; slot++)
                State.CurrentEquippedItemIds[slot] = equipped[slot];
            Client.ResendSynthesizedPlayerStatsForItemTemplate((uint)equipped[0]);
            lock (_sent)
                return _sent.OfType<UpdateObject>().SelectMany(p => p.ObjectUpdates).Single().ActivePlayerData;
        }
    }

    [Fact]
    public void OnePercentSpellHitItem_IsSentAsOne()
    {
        var stats = new ClientHarness().StatsSentWith(NeckWithOnePercentSpellHit);

        Assert.Equal(1f, stats.UiSpellHitModifier);
    }

    // The report: two items with +1% spell hit each.
    [Fact]
    public void TwoOnePercentSpellHitItems_AreSentAsTwo()
    {
        var stats = new ClientHarness().StatsSentWith(NeckWithOnePercentSpellHit, BeltWithOnePercentSpellHit);

        Assert.Equal(2f, stats.UiSpellHitModifier);
    }

    [Fact]
    public void SpellHitItems_AddUp()
    {
        var stats = new ClientHarness().StatsSentWith(NeckWithOnePercentSpellHit, RingWithTwoPercentSpellHit);

        Assert.Equal(3f, stats.UiSpellHitModifier);
    }

    // Melee and ranged hit was a plain percentage all along and stays one. It does not count as spell hit.
    [Fact]
    public void MeleeHitItem_IsSentAsOneAndAddsNoSpellHit()
    {
        var stats = new ClientHarness().StatsSentWith(BracersWithOnePercentMeleeHit);

        Assert.Equal(1f, stats.UiHitModifier);
        Assert.Equal(0f, stats.UiSpellHitModifier);
    }

    // The melee and the spell value use the same unit: one item of each kind gives 1 and 1.
    [Fact]
    public void MeleeAndSpellHit_UseTheSameUnit()
    {
        var stats = new ClientHarness().StatsSentWith(BracersWithOnePercentMeleeHit, NeckWithOnePercentSpellHit);

        Assert.Equal(stats.UiHitModifier, stats.UiSpellHitModifier);
    }
}
