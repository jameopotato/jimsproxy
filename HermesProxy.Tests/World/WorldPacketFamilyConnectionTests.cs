using Framework.Constants;
using HermesProxy.World;
using HermesProxy.World.Enums;
using HermesProxy.World.Server.Packets;
using Xunit;

namespace HermesProxy.Tests.World;

// JimsProxy (follow-up to #604): a 1.12 server sends one ordered stream. The proxy splits it over the
// client's two connections by each packet class's ConnectionType, and a class that names none gets the
// realm connection. The client does not order one connection against the other, so a realm packet sent
// next to an instance packet of the same family can change places with it. That produced the looping
// cast (#394, SMSG_SPELL_PREPARE) and the disconnect after a fear (#604, SMSG_CONTROL_UPDATE).
//
// These packets were on the realm connection only by that default, while the rest of their family is
// on the instance connection (or the native assignment has them there). Each one now declares the
// instance connection, and each family below is whole: a family is moved whole or not at all, since
// half a family is a new split. Chat, guild, group, mail, auction and the quest-giver windows stay on
// the realm connection on purpose, as do sign-in, character select and the world transfer packets.
public class WorldPacketFamilyConnectionTests
{
    static WorldPacketFamilyConnectionTests()
    {
        if (global::Framework.Settings.ClientBuild == HermesProxy.Enums.ClientVersionBuild.Zero)
            global::Framework.Settings.ClientBuild = HermesProxy.Enums.ClientVersionBuild.V1_14_2_42597;
    }

    private static void OnInstance(params ServerPacket[] packets)
        => Assert.All(packets, p => Assert.True(p.GetConnection() == ConnectionType.Instance,
            $"{p.GetUniversalOpcode()} travels the {p.GetConnection()} connection"));

    // The loot window, its slots and the rolls: one stream, as a 1.12 server sends them.
    [Fact]
    public void Loot_TravelOneConnection()
    {
        OnInstance(
            new LootResponse(),                          // already here: SMSG_LOOT_RESPONSE
            new LootRemoved(),                           // already here: SMSG_LOOT_REMOVED
            new LootList(),                              // already here: SMSG_LOOT_LIST
            new LootReleaseResponse(),                   // SMSG_LOOT_RELEASE
            new LootMoneyNotify(),                       // SMSG_LOOT_MONEY_NOTIFY
            new CoinRemoved(),                           // SMSG_COIN_REMOVED
            new StartLootRoll(),                         // SMSG_LOOT_START_ROLL
            new LootRollBroadcast(),                     // SMSG_LOOT_ROLL
            new LootRollWon(),                           // SMSG_LOOT_ROLL_WON
            new LootRollsComplete(),                     // SMSG_LOOT_ROLLS_COMPLETE
            new LootAllPassed()                          // SMSG_LOOT_ALL_PASSED
        );
    }

    // Swing errors, the combat cancel and the kill line sit between attack start, the hits and attack stop.
    [Fact]
    public void Melee_TravelOneConnection()
    {
        OnInstance(
            new SAttackStart(),                          // already here: SMSG_ATTACK_START
            new SAttackStop(),                           // already here: SMSG_ATTACK_STOP
            new AttackerStateUpdate(),                   // already here: SMSG_ATTACKER_STATE_UPDATE
            new AttackSwingError(),                      // SMSG_ATTACK_SWING_ERROR
            new CancelCombat(),                          // SMSG_CANCEL_COMBAT
            new PartyKillLog()                           // SMSG_PARTY_KILL_LOG
        );
    }

    // A kit is played and cancelled, a shot series is started and cancelled, a totem is created and announced.
    [Fact]
    public void CastVisuals_TravelOneConnection()
    {
        OnInstance(
            new SpellStart(),                            // already here: SMSG_SPELL_START
            new SpellGo(),                               // already here: SMSG_SPELL_GO
            new CancelSpellVisualKit(),                  // already here: SMSG_CANCEL_SPELL_VISUAL_KIT
            new PlaySpellVisualKit(),                    // SMSG_PLAY_SPELL_VISUAL_KIT
            new CancelAutoRepeat(),                      // SMSG_CANCEL_AUTO_REPEAT
            new TotemCreated()                           // SMSG_TOTEM_CREATED
        );
    }

    // Every combat log line in the server's order.
    [Fact]
    public void CombatLog_TravelOneConnection()
    {
        OnInstance(
            new SpellMissLog(),                          // already here: SMSG_SPELL_MISS_LOG
            new SpellNonMeleeDamageLog(),                // already here: SMSG_SPELL_NON_MELEE_DAMAGE_LOG
            new SpellHealLog(),                          // already here: SMSG_SPELL_HEAL_LOG
            new FeignDeathResisted(),                    // SMSG_FEIGN_DEATH_RESISTED
            new ProcResist(),                            // SMSG_PROC_RESIST
            new EnvironmentalDamageLog(),                // SMSG_ENVIRONMENTAL_DAMAGE_LOG
            new EnchantmentLog()                         // SMSG_ENCHANTMENT_LOG
        );
    }

    // Results about an item next to the item's own object update, the vendor list and the cooldowns.
    [Fact]
    public void Items_TravelOneConnection()
    {
        OnInstance(
            new VendorInventory(),                       // already here: SMSG_VENDOR_INVENTORY
            new ItemEnchantTimeUpdate(),                 // already here: SMSG_ITEM_ENCHANT_TIME_UPDATE
            new SpellCooldownPkt(),                      // already here: SMSG_SPELL_COOLDOWN
            new ItemPushResult(),                        // SMSG_ITEM_PUSH_RESULT
            new InventoryChangeFailure(),                // SMSG_INVENTORY_CHANGE_FAILURE
            new ItemCooldown(),                          // SMSG_ITEM_COOLDOWN
            new ItemTimeUpdate(),                        // SMSG_ITEM_TIME_UPDATE
            new BuySucceeded(),                          // SMSG_BUY_SUCCEEDED
            new BuyFailed(),                             // SMSG_BUY_FAILED
            new SellResponse(),                          // SMSG_SELL_RESPONSE
            new ReadItemResultOK(),                      // SMSG_READ_ITEM_RESULT_OK
            new ReadItemResultFailed(),                  // SMSG_READ_ITEM_RESULT_FAILED
            new DurabilityDamageDeath()                  // SMSG_DURABILITY_DAMAGE_DEATH
        );
    }

    // The taxi window and the reply that starts the flight, next to the flight itself.
    [Fact]
    public void Taxi_TravelOneConnection()
    {
        OnInstance(
            new ControlUpdate(),                         // already here: SMSG_CONTROL_UPDATE
            new ActivateTaxiReplyPkt(),                  // SMSG_ACTIVATE_TAXI_REPLY
            new ShowTaxiNodes(),                         // SMSG_SHOW_TAXI_NODES
            new TaxiNodeStatusPkt(),                     // SMSG_TAXI_NODE_STATUS
            new NewTaxiPath()                            // SMSG_NEW_TAXI_PATH
        );
    }

    // The countdown with the rest of the duel.
    [Fact]
    public void Duel_TravelOneConnection()
    {
        OnInstance(
            new DuelRequested(),                         // already here: SMSG_DUEL_REQUESTED
            new DuelComplete(),                          // already here: SMSG_DUEL_COMPLETE
            new DuelWinner(),                            // already here: SMSG_DUEL_WINNER
            new DuelCountdown()                          // SMSG_DUEL_COUNTDOWN
        );
    }

    // A despawn or reset next to the object's own updates.
    [Fact]
    public void GameObjects_TravelOneConnection()
    {
        OnInstance(
            new GameObjectCustomAnim(),                  // already here: SMSG_GAME_OBJECT_CUSTOM_ANIM
            new GameObjectDespawn(),                     // SMSG_GAME_OBJECT_DESPAWN
            new GameObjectResetState()                   // SMSG_GAME_OBJECT_RESET_STATE
        );
    }

    // The pet sounds with the rest of the pet's packets.
    [Fact]
    public void Pet_TravelOneConnection()
    {
        OnInstance(
            new PetSpells(),                             // already here: SMSG_PET_SPELLS_MESSAGE
            new PetClearSpells(),                        // already here: SMSG_PET_CLEAR_SPELLS
            new PetActionSound(),                        // SMSG_PET_ACTION_SOUND
            new PetDismissSound()                        // SMSG_PET_DISMISS_SOUND (new with #605)
        );
    }

    // A failed purchase with the trainer list.
    [Fact]
    public void Trainer_TravelOneConnection()
    {
        OnInstance(
            new TrainerList(),                           // already here: SMSG_TRAINER_LIST
            new TrainerBuyFailed()                       // SMSG_TRAINER_BUY_FAILED
        );
    }

    // Collision height and the knock-back update with every other movement packet (native has both here).
    [Fact]
    public void Movement_TravelOneConnection()
    {
        OnInstance(
            new MoveKnockBack(),                         // already here: SMSG_MOVE_KNOCK_BACK
            new MoveTeleport(),                          // already here: SMSG_MOVE_TELEPORT
            new ControlUpdate(),                         // already here: SMSG_CONTROL_UPDATE
            new MoveSetCollisionHeight(),                // SMSG_MOVE_SET_COLLISION_HEIGHT
            new MoveUpdateKnockBack()                    // SMSG_MOVE_UPDATE_KNOCK_BACK
        );
    }

    // The proxy's own threat list: clear, update and remove in the order it sends them.
    [Fact]
    public void Threat_TravelOneConnection()
    {
        OnInstance(
            new ThreatClearPkt(),                        // SMSG_THREAT_CLEAR
            new ThreatUpdatePkt(),                       // SMSG_THREAT_UPDATE
            new HighestThreatUpdatePkt(),                // SMSG_HIGHEST_THREAT_UPDATE
            new ThreatRemovePkt()                        // SMSG_THREAT_REMOVE
        );
    }

    // The rest: each is on the instance connection in the native assignment, or carries state that also
    // arrives in the unit's own update on the instance connection (stand state, power).
    [Fact]
    public void TheOthers_TravelTheInstanceConnection()
    {
        OnInstance(
            new InspectResult(),                         // SMSG_INSPECT_RESULT
            new PowerUpdate(default),                    // SMSG_POWER_UPDATE
            new RespecWipeConfirm(),                     // SMSG_RESPEC_WIPE_CONFIRM
            new StandStateUpdate()                       // SMSG_STAND_STATE_UPDATE
        );
    }
}
