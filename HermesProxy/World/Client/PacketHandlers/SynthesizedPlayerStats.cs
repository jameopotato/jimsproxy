using Framework;
using HermesProxy.World.Enums;
using HermesProxy.World.Objects;
using HermesProxy.World.Server.Packets;
using System;

namespace HermesProxy.World.Client;

public partial class WorldClient
{
    // JimsProxy: the character-sheet stats vanilla 1.12 has no field for (Spell Healing, per-school
    // Spell Crit, melee/ranged Hit, Spell Hit), computed from the active player's equipped items,
    // visible auras, spellbook and item set bonuses. Called from the player field parse for every
    // update of the active player, and from ResendSynthesizedPlayerStatsForItemTemplate.
    //
    // fillDamageGaps: per-school +damage is normally pushed by the legacy server, but Kronos drops
    // fields whose values are zero from the update mask, so a healing-focused class gets null
    // entries; the parse path fills those from the synthesis and never overwrites a server value.
    // The re-emit path has no server values to compare against and leaves +damage alone.
    void SynthesizeVanillaPlayerStats(ActivePlayerData data, bool fillDamageGaps)
    {
        var gs = GetSession().GameState;
        var setBonusSpellIds = GameData.GetActiveItemSetBonusSpells(gs.CurrentEquippedItemIds, gs.GetPlayerSkillRank);

        var (healingDone, damageDone) = GameData.ComputeEquipmentSpellStats(
            gs.CurrentEquippedItemIds, gs.CurrentPlayerAuraSpellIds, setBonusSpellIds,
            gs.GetEquippedItemEnchantIds());
        if (healingDone.HasValue)
            data.ModHealingDonePos = healingDone;
        if (fillDamageGaps)
        {
            for (int i = 0; i < 7; i++)
            {
                if (data.ModDamageDonePos[i] == null && damageDone[i].HasValue)
                    data.ModDamageDonePos[i] = damageDone[i];
            }
        }

        // Vanilla 1.12 has no PLAYER_SPELL_CRIT_PERCENTAGE1 field. Base + INT/rate + aura
        // contributions per school, overriding the modern client's per-school crit array
        // (nothing the legacy server pushes can land in it, so overwriting is safe).
        float[] critBySchool = GameData.ComputeSpellCritChance(
            gs.CurrentPlayerClass, gs.CurrentPlayerLevel, gs.CurrentPlayerIntellect,
            gs.CurrentEquippedItemIds, gs.CurrentPlayerAuraSpellIds, gs.CurrentPlayerKnownSpells,
            setBonusSpellIds);
        for (int i = 0; i < 7; i++)
            data.SpellCritPercentage[i] = critBySchool[i];

        // Vanilla 1.12 has no UiHitModifier-equivalent field — Kronos can't push a value the
        // modern client recognises — so the Ranged/Melee "Hit Chance" row reads 0% until we
        // compute it from aura type 54 contributions on equipment, active auras, talent
        // passives and set bonuses.
        data.UiHitModifier = GameData.ComputeMeleeRangedHitModifier(
            gs.CurrentEquippedItemIds, gs.CurrentPlayerAuraSpellIds, gs.CurrentPlayerKnownSpells,
            setBonusSpellIds);

        // Spell hit is a plain percentage, like the melee/ranged value above. Addons read this
        // field through GetSpellHitModifier and show it as a percentage. The proxy used to send
        // seven times the percentage. That factor was tuned against CharacterStatsClassic 3.8.3,
        // which divides the value by seven itself (versions 3.8.3 to 3.8.7 do): sending 40 read
        // 5.7% there, which is 40 / 7, so the client passes the value on as it is. Every other
        // reader (that addon before 3.8.3 and from 3.9.0, ExtendedCharacterStats, WeakAuras)
        // showed an item with +1% spell hit as 7%. With the plain percentage, versions 3.8.3 to
        // 3.8.7 of that addon show a seventh of the value.
        data.UiSpellHitModifier = GameData.ComputeSpellHitModifier(
            gs.CurrentEquippedItemIds, gs.CurrentPlayerAuraSpellIds, gs.CurrentPlayerKnownSpells,
            setBonusSpellIds);
    }

    // JimsProxy: re-emit the synthesized stats once an equipped item's template is known.
    // GameData.ItemTemplates is filled only by SMSG_ITEM_QUERY_SINGLE_RESPONSE, and the proxy
    // queries the templates it is missing after it has parsed the SMSG_UPDATE_OBJECT that
    // showed it the items. So on the first login of a proxy process the player's create block
    // was synthesized with no equipped template cached: hit, spell hit, spell crit and
    // +healing went out as if the gear had no equip auras, and they stayed that way until
    // the next server-side player values update, which for an idle level 60 was the next
    // equip (a warrior with +1% hit bracers saw 0% until swapping shoulders). A values
    // update carrying just these fields corrects the sheet as each equipped template lands.
    internal void ResendSynthesizedPlayerStatsForItemTemplate(uint itemEntry)
    {
        if (LegacyVersion.ExpansionVersion != 1)
            return;

        var gs = GetSession().GameState;
        if (gs.CurrentPlayerGuid.IsEmpty() || gs.IsWaitingForNewWorld)
            return;
        if (Array.IndexOf(gs.CurrentEquippedItemIds, (int)itemEntry) < 0)
            return;

        UpdateObject updateObject = new UpdateObject(gs);
        ObjectUpdate update = new ObjectUpdate(gs.CurrentPlayerGuid, UpdateTypeModern.Values, GetSession());
        SynthesizeVanillaPlayerStats(update.ActivePlayerData, fillDamageGaps: false);
        updateObject.ObjectUpdates.Add(update);
        SendPacketToClient(updateObject);

        if (Settings.DebugOutput)
        {
            Framework.Logging.Log.Event("stats.synth.resent_after_item_template", new
            {
                item = itemEntry,
                hit = update.ActivePlayerData.UiHitModifier,
                spell_hit = update.ActivePlayerData.UiSpellHitModifier,
                healing = update.ActivePlayerData.ModHealingDonePos,
            });
        }
    }
}
