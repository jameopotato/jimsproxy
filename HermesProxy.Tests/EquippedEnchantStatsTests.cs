using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HermesProxy.World;
using HermesProxy.World.Client;
using HermesProxy.World.Enums;
using Xunit;

namespace HermesProxy.Tests;

/// <summary>
/// Enchants on the synthesized character-sheet stats (#580). A 1.12 server has no field for the
/// healing value, so the proxy works it out from the player's gear and auras. It counted each
/// item's own equip effects, the visible auras and the set bonuses, but not the enchants on the
/// items: the server applies an enchant as a passive aura with no visible slot, and no item
/// template lists it. A "+55 healing" weapon enchant was therefore missing from the value the
/// 1.14 client shows, while the 1.12 client counts it. The enchant's spells come from the 1.12.1
/// SpellItemEnchantment data (CSV/ItemEnchantSpells1.csv).
/// </summary>
[Collection("GameDataStaticState")]
public class EquippedEnchantStatsTests : IDisposable
{
    private const uint HealingPowerEnchant = 2505;     // "Healing Spells +55", weapon
    private const uint HealingPowerSpell = 22748;
    private const uint SpellPowerEnchant = 2504;       // "Spell Damage +30", weapon: damage and healing
    private const uint SpellPowerSpell = 22747;
    private const uint OfHealingEnchant = 2316;        // "+22 Healing Spells", a random property
    private const uint OfHealingSpell = 9408;

    private static readonly int[] NoItems = new int[19];
    private static readonly uint[] NoAuras = new uint[56];

    private readonly FrozenDictionary<uint, GameData.SpellAuraEffect[]> _auraEffectsBefore = GameData.SpellAuraEffects;
    private readonly FrozenDictionary<uint, uint[]> _enchantSpellsBefore = GameData.ItemEnchantSpells;

    public EquippedEnchantStatsTests()
    {
        // Aura 135 = healing done, aura 13 = damage done with a school mask (126 = every magic school).
        GameData.SpellAuraEffects = new Dictionary<uint, GameData.SpellAuraEffect[]>
        {
            [HealingPowerSpell] = new[] { new GameData.SpellAuraEffect(0, 135, 55, 126) },
            [SpellPowerSpell] = new[]
            {
                new GameData.SpellAuraEffect(0, 13, 30, 126),
                new GameData.SpellAuraEffect(1, 135, 30, 126),
            },
            [OfHealingSpell] = new[] { new GameData.SpellAuraEffect(0, 135, 22, 126) },
        }.ToFrozenDictionary();
        GameData.ItemEnchantSpells = new Dictionary<uint, uint[]>
        {
            [HealingPowerEnchant] = new[] { HealingPowerSpell },
            [SpellPowerEnchant] = new[] { SpellPowerSpell },
            [OfHealingEnchant] = new[] { OfHealingSpell },
        }.ToFrozenDictionary();
    }

    public void Dispose()
    {
        GameData.SpellAuraEffects = _auraEffectsBefore;
        GameData.ItemEnchantSpells = _enchantSpellsBefore;
    }

    [Fact]
    public void WeaponHealingEnchant_IsCountedInTheHealingValue()
    {
        var (healing, _) = GameData.ComputeEquipmentSpellStats(NoItems, NoAuras, null, new uint[] { HealingPowerEnchant });

        Assert.Equal(55, healing);
    }

    // A random property ("of Healing") is an enchant too, and adds up with the weapon enchant.
    [Fact]
    public void SeveralEnchants_AddUp()
    {
        var (healing, _) = GameData.ComputeEquipmentSpellStats(NoItems, NoAuras, null,
            new uint[] { HealingPowerEnchant, OfHealingEnchant, OfHealingEnchant });

        Assert.Equal(55 + 22 + 22, healing);
    }

    // The weapon spell power enchant raises damage and healing alike, as its 1.12 tooltip says.
    [Fact]
    public void SpellPowerEnchant_IsCountedForHealingAndEveryMagicSchool()
    {
        var (healing, damage) = GameData.ComputeEquipmentSpellStats(NoItems, NoAuras, null, new uint[] { SpellPowerEnchant });

        Assert.Equal(30, healing);
        Assert.Equal(0, damage[0]);                     // physical
        for (int school = 1; school < 7; school++)
            Assert.Equal(30, damage[school]);
    }

    // If the server did show the enchant's spell as an aura, it is counted once.
    [Fact]
    public void EnchantSpellThatIsAlsoAVisibleAura_IsCountedOnce()
    {
        var auras = new uint[56];
        auras[3] = HealingPowerSpell;

        var (healing, _) = GameData.ComputeEquipmentSpellStats(NoItems, auras, null, new uint[] { HealingPowerEnchant });

        Assert.Equal(55, healing);
    }

    [Fact]
    public void WithoutEnchants_NothingChanges()
    {
        var (healing, damage) = GameData.ComputeEquipmentSpellStats(NoItems, NoAuras, null, Array.Empty<uint>());
        var (healingBefore, damageBefore) = GameData.ComputeEquipmentSpellStats(NoItems, NoAuras);

        Assert.Equal(healingBefore, healing);
        Assert.Equal(damageBefore, damage);
        Assert.Null(healing);
    }

    [Fact]
    public void AnEnchantThatIsNotInTheTable_AddsNothing()
    {
        var (healing, _) = GameData.ComputeEquipmentSpellStats(NoItems, NoAuras, null, new uint[] { 999999 });

        Assert.Null(healing);
    }

    // Where the enchant ids come from: the player's visible item fields for the permanent and the
    // temporary enchant, and the item object's remaining enchantment slots for a random property.
    [Fact]
    public void EquippedEnchantIds_ComeFromTheVisibleItemFieldsAndTheItemObjects()
    {
        var state = GameSessionData.CreateForTesting();
        var player = new WowGuid64(HighGuidTypeLegacy.Player, 57).To128(state);
        state.CurrentPlayerGuid = player;

        const int mainHand = 15, chest = 4;
        var ring = new WowGuid64(HighGuidTypeLegacy.Item, 4242);
        int visibleItem = LegacyVersion.GetUpdateField(PlayerField.PLAYER_VISIBLE_ITEM_1_0);
        int inventory = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_INV_SLOT_HEAD);
        int itemEnchantment = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_ENCHANTMENT);

        state.ObjectCacheLegacy[player] = new Dictionary<int, UpdateField>
        {
            [visibleItem + mainHand * 12 + 1] = new UpdateField(HealingPowerEnchant),   // permanent
            [visibleItem + mainHand * 12 + 2] = new UpdateField(2628u),                 // temporary (an oil)
            [inventory + chest * 2] = new UpdateField((uint)(ring.Low & 0xFFFFFFFF)),
            [inventory + chest * 2 + 1] = new UpdateField((uint)(ring.Low >> 32)),
        };
        state.ObjectCacheLegacy[ring.To128(state)] = new Dictionary<int, UpdateField>
        {
            [itemEnchantment + 3 * 3] = new UpdateField(OfHealingEnchant),              // first random property slot
        };

        List<uint> ids = state.GetEquippedItemEnchantIds();

        Assert.Equal(new uint[] { OfHealingEnchant, HealingPowerEnchant, 2628 }, ids.ToArray());
    }

    // The shipped table, from the 1.12.1 client's SpellItemEnchantment data.
    [Fact]
    public void ShippedTable_HasTheWeaponHealingEnchant()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "CSV", "ItemEnchantSpells1.csv");
        Assert.True(File.Exists(path), "CSV/ItemEnchantSpells1.csv is not in the test output directory");

        var rows = File.ReadAllLines(path).Skip(1).Where(l => l.Length > 0).ToList();
        Assert.Equal(1390, rows.Count);
        Assert.Contains("2505,22748", rows);    // Healing Spells +55
        Assert.Contains("2504,22747", rows);    // Spell Damage +30
        Assert.Contains("2316,9408", rows);     // +22 Healing Spells
    }
}
