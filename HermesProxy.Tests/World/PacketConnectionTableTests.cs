using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Framework.Constants;
using HermesProxy.World;
using HermesProxy.World.Enums;
using HermesProxy.World.Objects;
using HermesProxy.World.Server;
using HermesProxy.World.Server.Packets;
using Xunit;

namespace HermesProxy.Tests.World;

// JimsProxy: the connection of every packet the proxy can send to the client, chosen on purpose.
//
// A packet class that passes no ConnectionType to ServerPacket gets the realm connection. That default
// put SMSG_SPELL_PREPARE (#394) and SMSG_CONTROL_UPDATE (#604) on a different connection from the packets
// they are ordered with. This table lists every packet class with the connection it must use, so the
// default can no longer decide for anyone: a new packet class fails here until it is added, with its
// connection chosen.
//
// Choosing: a packet the 1.12 server sends as part of the world's ordered stream, next to instance
// packets of the same family, goes on Instance. Realm is for sign-in, character select, the connection
// handshake, the world transfer and logout packets, and for chat, guild, group, mail, auction and the
// quest-giver windows. Move a family whole or not at all.
public class PacketConnectionTableTests
{
    static PacketConnectionTableTests()
    {
        if (global::Framework.Settings.ClientBuild == HermesProxy.Enums.ClientVersionBuild.Zero)
            global::Framework.Settings.ClientBuild = HermesProxy.Enums.ClientVersionBuild.V1_14_2_42597;
    }

    private static readonly Dictionary<Type, ConnectionType> Table = new()
    {
        [typeof(AccountDataTimes)] = ConnectionType.Realm,                         // SMSG_ACCOUNT_DATA_TIMES
        [typeof(ActivateTaxiReplyPkt)] = ConnectionType.Instance,                  // SMSG_ACTIVATE_TAXI_REPLY
        [typeof(AIReaction)] = ConnectionType.Instance,                            // SMSG_AI_REACTION
        [typeof(AllAccountCriteria)] = ConnectionType.Instance,                    // SMSG_ALL_ACCOUNT_CRITERIA
        [typeof(AreaSpiritHealerTime)] = ConnectionType.Realm,                     // SMSG_AREA_SPIRIT_HEALER_TIME
        [typeof(AreaTriggerMessage)] = ConnectionType.Realm,                       // SMSG_AREA_TRIGGER_MESSAGE
        [typeof(ArenaTeamCommandResult)] = ConnectionType.Realm,                   // SMSG_ARENA_TEAM_COMMAND_RESULT
        [typeof(ArenaTeamEvent)] = ConnectionType.Realm,                           // SMSG_ARENA_TEAM_EVENT
        [typeof(ArenaTeamInvite)] = ConnectionType.Realm,                          // SMSG_ARENA_TEAM_INVITE
        [typeof(ArenaTeamQueryResponse)] = ConnectionType.Realm,                   // SMSG_QUERY_ARENA_TEAM_RESPONSE
        [typeof(ArenaTeamRosterResponse)] = ConnectionType.Realm,                  // SMSG_ARENA_TEAM_ROSTER
        [typeof(AttackerStateUpdate)] = ConnectionType.Instance,                   // SMSG_ATTACKER_STATE_UPDATE
        [typeof(AttackSwingError)] = ConnectionType.Instance,                      // SMSG_ATTACK_SWING_ERROR
        [typeof(AuctionClosedNotification)] = ConnectionType.Realm,                // SMSG_AUCTION_CLOSED_NOTIFICATION
        [typeof(AuctionCommandResult)] = ConnectionType.Realm,                     // SMSG_AUCTION_COMMAND_RESULT
        [typeof(AuctionHelloResponse)] = ConnectionType.Realm,                     // SMSG_AUCTION_HELLO_RESPONSE
        [typeof(AuctionListItemsResult)] = ConnectionType.Realm,                   // SMSG_AUCTION_LIST_ITEMS_RESULT
        [typeof(AuctionListMyItemsResult)] = ConnectionType.Realm,                 // opcode chosen by the caller
        [typeof(AuctionOutbidNotification)] = ConnectionType.Realm,                // SMSG_AUCTION_OUTBID_NOTIFICATION
        [typeof(AuctionOwnerBidNotification)] = ConnectionType.Realm,              // SMSG_AUCTION_OWNER_BID_NOTIFICATION
        [typeof(AuctionReplicateResponse)] = ConnectionType.Realm,                 // SMSG_AUCTION_REPLICATE_RESPONSE
        [typeof(AuctionWonNotification)] = ConnectionType.Realm,                   // SMSG_AUCTION_WON_NOTIFICATION
        [typeof(AuraUpdate)] = ConnectionType.Instance,                            // SMSG_AURA_UPDATE
        [typeof(AuthChallenge)] = ConnectionType.Realm,                            // SMSG_AUTH_CHALLENGE
        [typeof(AuthResponse)] = ConnectionType.Realm,                             // SMSG_AUTH_RESPONSE
        [typeof(AvailableHotfixes)] = ConnectionType.Realm,                        // SMSG_AVAILABLE_HOTFIXES
        [typeof(BattlefieldList)] = ConnectionType.Realm,                          // SMSG_BATTLEFIELD_LIST
        [typeof(BattlefieldStatusActive)] = ConnectionType.Realm,                  // SMSG_BATTLEFIELD_STATUS_ACTIVE
        [typeof(BattlefieldStatusFailed)] = ConnectionType.Realm,                  // SMSG_BATTLEFIELD_STATUS_FAILED
        [typeof(BattlefieldStatusNeedConfirmation)] = ConnectionType.Realm,        // SMSG_BATTLEFIELD_STATUS_NEED_CONFIRMATION
        [typeof(BattlefieldStatusQueued)] = ConnectionType.Realm,                  // SMSG_BATTLEFIELD_STATUS_QUEUED
        [typeof(BattlegroundInit)] = ConnectionType.Realm,                         // SMSG_BATTLEGROUND_INIT
        [typeof(BattlegroundPlayerLeftOrJoined)] = ConnectionType.Instance,        // opcode chosen by the caller
        [typeof(BattlegroundPlayerPositions)] = ConnectionType.Instance,           // SMSG_BATTLEGROUND_PLAYER_POSITIONS
        [typeof(BattlenetNotification)] = ConnectionType.Realm,                    // SMSG_BATTLENET_NOTIFICATION
        [typeof(BattlenetResponse)] = ConnectionType.Realm,                        // SMSG_BATTLENET_RESPONSE
        [typeof(BinderConfirm)] = ConnectionType.Realm,                            // SMSG_BINDER_CONFIRM
        [typeof(BindPointUpdate)] = ConnectionType.Instance,                       // SMSG_BIND_POINT_UPDATE
        [typeof(BuyFailed)] = ConnectionType.Instance,                             // SMSG_BUY_FAILED
        [typeof(BuySucceeded)] = ConnectionType.Instance,                          // SMSG_BUY_SUCCEEDED
        [typeof(CancelAutoRepeat)] = ConnectionType.Instance,                      // SMSG_CANCEL_AUTO_REPEAT
        [typeof(CancelCombat)] = ConnectionType.Instance,                          // SMSG_CANCEL_COMBAT
        [typeof(CancelSpellVisual)] = ConnectionType.Instance,                     // SMSG_CANCEL_SPELL_VISUAL
        [typeof(CancelSpellVisualKit)] = ConnectionType.Instance,                  // SMSG_CANCEL_SPELL_VISUAL_KIT
        [typeof(CanDuelResult)] = ConnectionType.Realm,                            // SMSG_CAN_DUEL_RESULT
        [typeof(CastFailed)] = ConnectionType.Instance,                            // SMSG_CAST_FAILED
        [typeof(ChangeRealmTicketResponse)] = ConnectionType.Realm,                // SMSG_CHANGE_REALM_TICKET_RESPONSE
        [typeof(ChannelListResponse)] = ConnectionType.Realm,                      // SMSG_CHANNEL_LIST
        [typeof(ChannelNotifyJoined)] = ConnectionType.Realm,                      // SMSG_CHANNEL_NOTIFY_JOINED
        [typeof(ChannelNotifyLeft)] = ConnectionType.Realm,                        // SMSG_CHANNEL_NOTIFY_LEFT
        [typeof(CharacterLoginFailed)] = ConnectionType.Realm,                     // SMSG_CHARACTER_LOGIN_FAILED
        [typeof(WorldSocket.CharacterLoginFailed)] = ConnectionType.Realm,         // SMSG_CHARACTER_LOGIN_FAILED
        [typeof(CharacterRenameResult)] = ConnectionType.Realm,                    // SMSG_CHARACTER_RENAME_RESULT
        [typeof(ChatPkt)] = ConnectionType.Realm,                                  // SMSG_CHAT
        [typeof(ChatPlayerNotfound)] = ConnectionType.Realm,                       // SMSG_CHAT_PLAYER_NOTFOUND
        [typeof(ChatServerMessage)] = ConnectionType.Realm,                        // SMSG_CHAT_SERVER_MESSAGE
        [typeof(ClearCooldown)] = ConnectionType.Instance,                         // SMSG_CLEAR_COOLDOWN
        [typeof(ClientCacheVersion)] = ConnectionType.Realm,                       // SMSG_CACHE_VERSION
        [typeof(CoinRemoved)] = ConnectionType.Instance,                           // SMSG_COIN_REMOVED
        [typeof(ConnectionStatus)] = ConnectionType.Realm,                         // SMSG_BATTLE_NET_CONNECTION_STATUS
        [typeof(ConnectTo)] = ConnectionType.Realm,                                // SMSG_CONNECT_TO
        [typeof(ConquestFormulaConstants)] = ConnectionType.Instance,              // SMSG_CONQUEST_FORMULA_CONSTANTS
        [typeof(ContactList)] = ConnectionType.Realm,                              // SMSG_CONTACT_LIST
        [typeof(ControlUpdate)] = ConnectionType.Instance,                         // SMSG_CONTROL_UPDATE
        [typeof(CooldownCheat)] = ConnectionType.Instance,                         // SMSG_COOLDOWN_CHEAT
        [typeof(CooldownEvent)] = ConnectionType.Instance,                         // SMSG_COOLDOWN_EVENT
        [typeof(CorpseLocation)] = ConnectionType.Realm,                           // SMSG_CORPSE_LOCATION
        [typeof(CorpseReclaimDelay)] = ConnectionType.Instance,                    // SMSG_CORPSE_RECLAIM_DELAY
        [typeof(CreateChar)] = ConnectionType.Realm,                               // SMSG_CREATE_CHAR
        [typeof(DBReply)] = ConnectionType.Realm,                                  // SMSG_DB_REPLY
        [typeof(DeathReleaseLoc)] = ConnectionType.Realm,                          // SMSG_DEATH_RELEASE_LOC
        [typeof(DefenseMessage)] = ConnectionType.Realm,                           // SMSG_DEFENSE_MESSAGE
        [typeof(DeleteChar)] = ConnectionType.Realm,                               // SMSG_DELETE_CHAR
        [typeof(DisplayToast)] = ConnectionType.Instance,                          // SMSG_DISPLAY_TOAST
        [typeof(DuelComplete)] = ConnectionType.Instance,                          // SMSG_DUEL_COMPLETE
        [typeof(DuelCountdown)] = ConnectionType.Instance,                         // SMSG_DUEL_COUNTDOWN
        [typeof(DuelInBounds)] = ConnectionType.Instance,                          // SMSG_DUEL_IN_BOUNDS
        [typeof(DuelOutOfBounds)] = ConnectionType.Instance,                       // SMSG_DUEL_OUT_OF_BOUNDS
        [typeof(DuelRequested)] = ConnectionType.Instance,                         // SMSG_DUEL_REQUESTED
        [typeof(DuelWinner)] = ConnectionType.Instance,                            // SMSG_DUEL_WINNER
        [typeof(DungeonDifficultySet)] = ConnectionType.Realm,                     // SMSG_SET_DUNGEON_DIFFICULTY
        [typeof(DurabilityDamageDeath)] = ConnectionType.Instance,                 // SMSG_DURABILITY_DAMAGE_DEATH
        [typeof(EmoteMessage)] = ConnectionType.Instance,                          // SMSG_EMOTE
        [typeof(EnchantmentLog)] = ConnectionType.Instance,                        // SMSG_ENCHANTMENT_LOG
        [typeof(EnterEncryptedMode)] = ConnectionType.Realm,                       // SMSG_ENTER_ENCRYPTED_MODE
        [typeof(EnumCharactersResult)] = ConnectionType.Realm,                     // SMSG_ENUM_CHARACTERS_RESULT
        [typeof(EnvironmentalDamageLog)] = ConnectionType.Instance,                // SMSG_ENVIRONMENTAL_DAMAGE_LOG
        [typeof(ExplorationExperience)] = ConnectionType.Realm,                    // SMSG_EXPLORATION_EXPERIENCE
        [typeof(FeatureSystemStatus)] = ConnectionType.Realm,                      // SMSG_FEATURE_SYSTEM_STATUS
        [typeof(FeatureSystemStatusGlueScreen)] = ConnectionType.Realm,            // SMSG_FEATURE_SYSTEM_STATUS_GLUE_SCREEN
        [typeof(FeignDeathResisted)] = ConnectionType.Instance,                    // SMSG_FEIGN_DEATH_RESISTED
        [typeof(FishEscaped)] = ConnectionType.Realm,                              // SMSG_FISH_ESCAPED
        [typeof(FishNotHooked)] = ConnectionType.Realm,                            // SMSG_FISH_NOT_HOOKED
        [typeof(FriendStatusPkt)] = ConnectionType.Realm,                          // SMSG_FRIEND_STATUS
        [typeof(GameObjectCustomAnim)] = ConnectionType.Instance,                  // SMSG_GAME_OBJECT_CUSTOM_ANIM
        [typeof(GameObjectDespawn)] = ConnectionType.Instance,                     // SMSG_GAME_OBJECT_DESPAWN
        [typeof(GameObjectResetState)] = ConnectionType.Instance,                  // SMSG_GAME_OBJECT_RESET_STATE
        [typeof(GenerateRandomCharacterNameResult)] = ConnectionType.Realm,        // SMSG_GENERATE_RANDOM_CHARACTER_NAME_RESULT
        [typeof(GetAccountCharacterListResult)] = ConnectionType.Realm,            // SMSG_GET_ACCOUNT_CHARACTER_LIST_RESULT
        [typeof(GossipComplete)] = ConnectionType.Realm,                           // SMSG_GOSSIP_COMPLETE
        [typeof(GossipMessagePkt)] = ConnectionType.Realm,                         // SMSG_GOSSIP_MESSAGE
        [typeof(GossipPOI)] = ConnectionType.Realm,                                // SMSG_GOSSIP_POI
        [typeof(GroupDecline)] = ConnectionType.Realm,                             // SMSG_GROUP_DECLINE
        [typeof(GroupNewLeader)] = ConnectionType.Realm,                           // SMSG_GROUP_NEW_LEADER
        [typeof(GroupUninvite)] = ConnectionType.Realm,                            // SMSG_GROUP_UNINVITE
        [typeof(GuildBankLogQueryResults)] = ConnectionType.Realm,                 // SMSG_GUILD_BANK_LOG_QUERY_RESULTS
        [typeof(GuildBankQueryResults)] = ConnectionType.Realm,                    // SMSG_GUILD_BANK_QUERY_RESULTS
        [typeof(GuildBankRemainingWithdrawMoney)] = ConnectionType.Realm,          // SMSG_GUILD_BANK_REMAINING_WITHDRAW_MONEY
        [typeof(GuildBankTextQueryResult)] = ConnectionType.Realm,                 // SMSG_GUILD_BANK_TEXT_QUERY_RESULT
        [typeof(GuildCommandResult)] = ConnectionType.Realm,                       // SMSG_GUILD_COMMAND_RESULT
        [typeof(GuildEventBankMoneyChanged)] = ConnectionType.Realm,               // SMSG_GUILD_EVENT_BANK_MONEY_CHANGED
        [typeof(GuildEventDisbanded)] = ConnectionType.Realm,                      // SMSG_GUILD_EVENT_DISBANDED
        [typeof(GuildEventMotd)] = ConnectionType.Realm,                           // SMSG_GUILD_EVENT_MOTD
        [typeof(GuildEventNewLeader)] = ConnectionType.Realm,                      // SMSG_GUILD_EVENT_NEW_LEADER
        [typeof(GuildEventPlayerJoined)] = ConnectionType.Realm,                   // SMSG_GUILD_EVENT_PLAYER_JOINED
        [typeof(GuildEventPlayerLeft)] = ConnectionType.Realm,                     // SMSG_GUILD_EVENT_PLAYER_LEFT
        [typeof(GuildEventPresenceChange)] = ConnectionType.Realm,                 // SMSG_GUILD_EVENT_PRESENCE_CHANGE
        [typeof(GuildEventRanksUpdated)] = ConnectionType.Realm,                   // SMSG_GUILD_EVENT_RANKS_UPDATED
        [typeof(GuildEventTabAdded)] = ConnectionType.Realm,                       // SMSG_GUILD_EVENT_TAB_ADDED
        [typeof(GuildEventTabModified)] = ConnectionType.Realm,                    // SMSG_GUILD_EVENT_TAB_MODIFIED
        [typeof(GuildEventTabTextChanged)] = ConnectionType.Realm,                 // SMSG_GUILD_EVENT_TAB_TEXT_CHANGED
        [typeof(GuildInvite)] = ConnectionType.Realm,                              // SMSG_GUILD_INVITE
        [typeof(GuildInviteDeclined)] = ConnectionType.Realm,                      // SMSG_GUILD_INVITE_DECLINED
        [typeof(GuildRanks)] = ConnectionType.Realm,                               // SMSG_GUILD_RANKS
        [typeof(GuildRoster)] = ConnectionType.Realm,                              // SMSG_GUILD_ROSTER
        [typeof(GuildSendRankChange)] = ConnectionType.Realm,                      // SMSG_GUILD_SEND_RANK_CHANGE
        [typeof(HighestThreatUpdatePkt)] = ConnectionType.Instance,                // SMSG_HIGHEST_THREAT_UPDATE
        [typeof(HotfixConnect)] = ConnectionType.Realm,                            // SMSG_HOTFIX_CONNECT
        [typeof(HotFixMessage)] = ConnectionType.Realm,                            // SMSG_HOTFIX_MESSAGE
        [typeof(InitializeFactions)] = ConnectionType.Instance,                    // SMSG_INITIALIZE_FACTIONS
        [typeof(InitialSetup)] = ConnectionType.Instance,                          // SMSG_INITIAL_SETUP
        [typeof(InitWorldStates)] = ConnectionType.Instance,                       // SMSG_INIT_WORLD_STATES
        [typeof(InspectHonorStatsResultClassic)] = ConnectionType.Realm,           // SMSG_INSPECT_HONOR_STATS
        [typeof(InspectHonorStatsResultTBC)] = ConnectionType.Realm,               // SMSG_INSPECT_HONOR_STATS
        [typeof(InspectPvP)] = ConnectionType.Realm,                               // SMSG_INSPECT_PVP
        [typeof(InspectResult)] = ConnectionType.Instance,                         // SMSG_INSPECT_RESULT
        [typeof(InstanceEncounterDisengageUnit)] = ConnectionType.Instance,        // SMSG_INSTANCE_ENCOUNTER_DISENGAGE_UNIT
        [typeof(InstanceEncounterEngageUnit)] = ConnectionType.Instance,           // SMSG_INSTANCE_ENCOUNTER_ENGAGE_UNIT
        [typeof(InstanceReset)] = ConnectionType.Realm,                            // SMSG_INSTANCE_RESET
        [typeof(InstanceResetFailed)] = ConnectionType.Realm,                      // SMSG_INSTANCE_RESET_FAILED
        [typeof(InstanceSaveCreated)] = ConnectionType.Realm,                      // SMSG_INSTANCE_SAVE_CREATED
        [typeof(InvalidatePlayer)] = ConnectionType.Realm,                         // SMSG_INVALIDATE_PLAYER
        [typeof(InventoryChangeFailure)] = ConnectionType.Instance,                // SMSG_INVENTORY_CHANGE_FAILURE
        [typeof(ItemCooldown)] = ConnectionType.Instance,                          // SMSG_ITEM_COOLDOWN
        [typeof(ItemEnchantTimeUpdate)] = ConnectionType.Instance,                 // SMSG_ITEM_ENCHANT_TIME_UPDATE
        [typeof(ItemPushResult)] = ConnectionType.Instance,                        // SMSG_ITEM_PUSH_RESULT
        [typeof(ItemTimeUpdate)] = ConnectionType.Instance,                        // SMSG_ITEM_TIME_UPDATE
        [typeof(LearnedSpells)] = ConnectionType.Instance,                         // SMSG_LEARNED_SPELLS
        [typeof(LevelUpInfo)] = ConnectionType.Realm,                              // SMSG_LEVEL_UP_INFO
        [typeof(LFGListUpdateBlacklist)] = ConnectionType.Instance,                // SMSG_LFG_LIST_UPDATE_BLACKLIST
        [typeof(LoadCUFProfiles)] = ConnectionType.Instance,                       // SMSG_LOAD_CUF_PROFILES
        [typeof(LoginSetTimeSpeed)] = ConnectionType.Instance,                     // SMSG_LOGIN_SET_TIME_SPEED
        [typeof(LoginVerifyWorld)] = ConnectionType.Instance,                      // SMSG_LOGIN_VERIFY_WORLD
        [typeof(LogoutCancelAck)] = ConnectionType.Instance,                       // SMSG_LOGOUT_CANCEL_ACK
        [typeof(LogoutComplete)] = ConnectionType.Realm,                           // SMSG_LOGOUT_COMPLETE
        [typeof(LogoutResponse)] = ConnectionType.Instance,                        // SMSG_LOGOUT_RESPONSE
        [typeof(LogXPGain)] = ConnectionType.Realm,                                // SMSG_LOG_XP_GAIN
        [typeof(LootAllPassed)] = ConnectionType.Instance,                         // SMSG_LOOT_ALL_PASSED
        [typeof(LootList)] = ConnectionType.Instance,                              // SMSG_LOOT_LIST
        [typeof(LootMoneyNotify)] = ConnectionType.Instance,                       // SMSG_LOOT_MONEY_NOTIFY
        [typeof(LootReleaseResponse)] = ConnectionType.Instance,                   // SMSG_LOOT_RELEASE
        [typeof(LootRemoved)] = ConnectionType.Instance,                           // SMSG_LOOT_REMOVED
        [typeof(LootResponse)] = ConnectionType.Instance,                          // SMSG_LOOT_RESPONSE
        [typeof(LootRollBroadcast)] = ConnectionType.Instance,                     // SMSG_LOOT_ROLL
        [typeof(LootRollsComplete)] = ConnectionType.Instance,                     // SMSG_LOOT_ROLLS_COMPLETE
        [typeof(LootRollWon)] = ConnectionType.Instance,                           // SMSG_LOOT_ROLL_WON
        [typeof(MailCommandResult)] = ConnectionType.Realm,                        // SMSG_MAIL_COMMAND_RESULT
        [typeof(MailListResult)] = ConnectionType.Realm,                           // SMSG_MAIL_LIST_RESULT
        [typeof(MailQueryNextTimeResult)] = ConnectionType.Realm,                  // SMSG_MAIL_QUERY_NEXT_TIME_RESULT
        [typeof(MasterLootCandidateList)] = ConnectionType.Instance,               // SMSG_LOOT_MASTER_LIST
        [typeof(MinimapPing)] = ConnectionType.Realm,                              // SMSG_MINIMAP_PING
        [typeof(MonsterMove)] = ConnectionType.Instance,                           // SMSG_ON_MONSTER_MOVE
        [typeof(MOTD)] = ConnectionType.Realm,                                     // SMSG_MOTD
        [typeof(MoveKnockBack)] = ConnectionType.Instance,                         // SMSG_MOVE_KNOCK_BACK
        [typeof(MoveSetCollisionHeight)] = ConnectionType.Instance,                // SMSG_MOVE_SET_COLLISION_HEIGHT
        [typeof(MoveSetFlag)] = ConnectionType.Instance,                           // SMSG_MOVE_ENABLE_GRAVITY, SMSG_MOVE_ROOT, SMSG_MOVE_UNROOT, SMSG_MOVE_UNSET_CAN_FLY
        [typeof(MoveSetSpeed)] = ConnectionType.Instance,                          // SMSG_MOVE_SET_RUN_SPEED
        [typeof(MoveSkipTime)] = ConnectionType.Instance,                          // SMSG_MOVE_SKIP_TIME
        [typeof(MoveSplineSetFlag)] = ConnectionType.Instance,                     // opcode chosen by the caller
        [typeof(MoveSplineSetSpeed)] = ConnectionType.Instance,                    // opcode chosen by the caller
        [typeof(MoveTeleport)] = ConnectionType.Instance,                          // SMSG_MOVE_TELEPORT
        [typeof(MoveUpdate)] = ConnectionType.Instance,                            // SMSG_MOVE_UPDATE
        [typeof(MoveUpdateKnockBack)] = ConnectionType.Instance,                   // SMSG_MOVE_UPDATE_KNOCK_BACK
        [typeof(MoveUpdateSpeed)] = ConnectionType.Instance,                       // opcode chosen by the caller
        [typeof(NewTaxiPath)] = ConnectionType.Instance,                           // SMSG_NEW_TAXI_PATH
        [typeof(NewWorld)] = ConnectionType.Realm,                                 // SMSG_NEW_WORLD
        [typeof(NotifyReceivedMail)] = ConnectionType.Realm,                       // SMSG_NOTIFY_RECEIVED_MAIL
        [typeof(PartyCommandResult)] = ConnectionType.Realm,                       // SMSG_PARTY_COMMAND_RESULT
        [typeof(PartyInvite)] = ConnectionType.Realm,                              // SMSG_PARTY_INVITE
        [typeof(PartyKillLog)] = ConnectionType.Instance,                          // SMSG_PARTY_KILL_LOG
        [typeof(PartyMemberFullState)] = ConnectionType.Realm,                     // SMSG_PARTY_MEMBER_FULL_STATE
        [typeof(PartyMemberPartialState)] = ConnectionType.Realm,                  // SMSG_PARTY_MEMBER_PARTIAL_STATE
        [typeof(PartyUpdate)] = ConnectionType.Realm,                              // SMSG_PARTY_UPDATE
        [typeof(PauseMirrorTimer)] = ConnectionType.Realm,                         // SMSG_PAUSE_MIRROR_TIMER
        [typeof(PetActionSound)] = ConnectionType.Instance,                        // SMSG_PET_ACTION_SOUND
        [typeof(PetCastFailed)] = ConnectionType.Instance,                         // SMSG_PET_CAST_FAILED
        [typeof(PetClearSpells)] = ConnectionType.Instance,                        // SMSG_PET_CLEAR_SPELLS
        [typeof(PetDismissSound)] = ConnectionType.Instance,                       // SMSG_PET_DISMISS_SOUND
        [typeof(PetGuids)] = ConnectionType.Instance,                              // SMSG_PET_GUIDS
        [typeof(PetitionRenameGuildResponse)] = ConnectionType.Realm,              // SMSG_PETITION_RENAME_GUILD_RESPONSE
        [typeof(PetitionSignResults)] = ConnectionType.Realm,                      // SMSG_PETITION_SIGN_RESULTS
        [typeof(PetSpells)] = ConnectionType.Instance,                             // SMSG_PET_SPELLS_MESSAGE
        [typeof(PetStableList)] = ConnectionType.Instance,                         // SMSG_PET_STABLE_LIST
        [typeof(PetStableResult)] = ConnectionType.Instance,                       // SMSG_PET_STABLE_RESULT
        [typeof(PetTameFailure)] = ConnectionType.Instance,                        // SMSG_PET_TAME_FAILURE
        [typeof(PlayedTime)] = ConnectionType.Instance,                            // SMSG_PLAYED_TIME
        [typeof(PlayerBound)] = ConnectionType.Realm,                              // SMSG_PLAYER_BOUND
        [typeof(PlayerSaveGuildEmblem)] = ConnectionType.Realm,                    // SMSG_PLAYER_SAVE_GUILD_EMBLEM
        [typeof(PlayerSkinned)] = ConnectionType.Instance,                         // SMSG_PLAYER_SKINNED
        [typeof(PlayerTabardVendorActivate)] = ConnectionType.Realm,               // SMSG_PLAYER_TABARD_VENDOR_ACTIVATE
        [typeof(PlayMusic)] = ConnectionType.Realm,                                // SMSG_PLAY_MUSIC
        [typeof(PlayObjectSound)] = ConnectionType.Realm,                          // SMSG_PLAY_OBJECT_SOUND
        [typeof(PlaySound)] = ConnectionType.Realm,                                // SMSG_PLAY_SOUND
        [typeof(PlaySpellVisualKit)] = ConnectionType.Instance,                    // SMSG_PLAY_SPELL_VISUAL_KIT
        [typeof(Pong)] = ConnectionType.Realm,                                     // SMSG_PONG
        [typeof(PowerUpdate)] = ConnectionType.Instance,                           // SMSG_POWER_UPDATE
        [typeof(PrintNotification)] = ConnectionType.Realm,                        // SMSG_PRINT_NOTIFICATION
        [typeof(ProcResist)] = ConnectionType.Instance,                            // SMSG_PROC_RESIST
        [typeof(PvPCredit)] = ConnectionType.Realm,                                // SMSG_PVP_CREDIT
        [typeof(PVPMatchStatisticsMessage)] = ConnectionType.Instance,             // SMSG_PVP_MATCH_STATISTICS
        [typeof(QueryCreatureResponse)] = ConnectionType.Instance,                 // SMSG_QUERY_CREATURE_RESPONSE
        [typeof(QueryGameObjectResponse)] = ConnectionType.Instance,               // SMSG_QUERY_GAME_OBJECT_RESPONSE
        [typeof(QueryGuildInfoResponse)] = ConnectionType.Realm,                   // SMSG_QUERY_GUILD_INFO_RESPONSE
        [typeof(QueryNPCTextResponse)] = ConnectionType.Instance,                  // SMSG_QUERY_NPC_TEXT_RESPONSE
        [typeof(QueryPageTextResponse)] = ConnectionType.Realm,                    // SMSG_QUERY_PAGE_TEXT_RESPONSE
        [typeof(QueryPetitionResponse)] = ConnectionType.Realm,                    // SMSG_QUERY_PETITION_RESPONSE
        [typeof(QueryPetNameResponse)] = ConnectionType.Instance,                  // SMSG_QUERY_PET_NAME_RESPONSE
        [typeof(QueryPlayerNameResponse)] = ConnectionType.Realm,                  // SMSG_QUERY_PLAYER_NAME_RESPONSE
        [typeof(QueryQuestInfoResponse)] = ConnectionType.Instance,                // SMSG_QUERY_QUEST_INFO_RESPONSE
        [typeof(QueryTimeResponse)] = ConnectionType.Instance,                     // SMSG_QUERY_TIME_RESPONSE
        [typeof(QuestConfirmAccept)] = ConnectionType.Realm,                       // SMSG_QUEST_CONFIRM_ACCEPT
        [typeof(QuestGiverInvalidQuest)] = ConnectionType.Realm,                   // SMSG_QUEST_GIVER_INVALID_QUEST
        [typeof(QuestGiverOfferRewardMessage)] = ConnectionType.Realm,             // SMSG_QUEST_GIVER_OFFER_REWARD_MESSAGE
        [typeof(QuestGiverQuestComplete)] = ConnectionType.Realm,                  // SMSG_QUEST_GIVER_QUEST_COMPLETE
        [typeof(QuestGiverQuestDetails)] = ConnectionType.Realm,                   // SMSG_QUEST_GIVER_QUEST_DETAILS
        [typeof(QuestGiverQuestFailed)] = ConnectionType.Realm,                    // SMSG_QUEST_GIVER_QUEST_FAILED
        [typeof(QuestGiverQuestListMessage)] = ConnectionType.Realm,               // SMSG_QUEST_GIVER_QUEST_LIST_MESSAGE
        [typeof(QuestGiverRequestItems)] = ConnectionType.Realm,                   // SMSG_QUEST_GIVER_REQUEST_ITEMS
        [typeof(QuestGiverStatusMultiple)] = ConnectionType.Instance,              // SMSG_QUEST_GIVER_STATUS_MULTIPLE
        [typeof(QuestGiverStatusPkt)] = ConnectionType.Instance,                   // SMSG_QUEST_GIVER_STATUS
        [typeof(QuestLogFull)] = ConnectionType.Instance,                          // SMSG_QUEST_LOG_FULL
        [typeof(QuestPushResult)] = ConnectionType.Realm,                          // SMSG_QUEST_PUSH_RESULT
        [typeof(QuestUpdateAddCredit)] = ConnectionType.Instance,                  // SMSG_QUEST_UPDATE_ADD_CREDIT
        [typeof(QuestUpdateAddCreditSimple)] = ConnectionType.Instance,            // SMSG_QUEST_UPDATE_ADD_CREDIT_SIMPLE
        [typeof(QuestUpdateStatus)] = ConnectionType.Realm,                        // opcode chosen by the caller
        [typeof(RaidGroupOnly)] = ConnectionType.Realm,                            // SMSG_RAID_GROUP_ONLY
        [typeof(RaidInstanceInfo)] = ConnectionType.Realm,                         // SMSG_RAID_INSTANCE_INFO
        [typeof(RaidInstanceMessage)] = ConnectionType.Realm,                      // SMSG_RAID_INSTANCE_MESSAGE
        [typeof(RandomRoll)] = ConnectionType.Realm,                               // SMSG_RANDOM_ROLL
        [typeof(ReadItemResultFailed)] = ConnectionType.Instance,                  // SMSG_READ_ITEM_RESULT_FAILED
        [typeof(ReadItemResultOK)] = ConnectionType.Instance,                      // SMSG_READ_ITEM_RESULT_OK
        [typeof(ReadyCheckCompleted)] = ConnectionType.Realm,                      // SMSG_READY_CHECK_COMPLETED
        [typeof(ReadyCheckResponse)] = ConnectionType.Realm,                       // SMSG_READY_CHECK_RESPONSE
        [typeof(ReadyCheckStarted)] = ConnectionType.Realm,                        // SMSG_READY_CHECK_STARTED
        [typeof(RealmQueryResponse)] = ConnectionType.Realm,                       // SMSG_REALM_QUERY_RESPONSE
        [typeof(ResetFailedNotify)] = ConnectionType.Realm,                        // SMSG_RESET_FAILED_NOTIFY
        [typeof(RespecWipeConfirm)] = ConnectionType.Instance,                     // SMSG_RESPEC_WIPE_CONFIRM
        [typeof(ResumeToken)] = ConnectionType.Instance,                           // SMSG_RESUME_TOKEN
        [typeof(ResurrectRequest)] = ConnectionType.Realm,                         // SMSG_RESURRECT_REQUEST
        [typeof(SAttackStart)] = ConnectionType.Instance,                          // SMSG_ATTACK_START
        [typeof(SAttackStop)] = ConnectionType.Instance,                           // SMSG_ATTACK_STOP
        [typeof(SeasonInfo)] = ConnectionType.Realm,                               // SMSG_SEASON_INFO
        [typeof(SellResponse)] = ConnectionType.Instance,                          // SMSG_SELL_RESPONSE
        [typeof(SendKnownSpells)] = ConnectionType.Instance,                       // SMSG_SEND_KNOWN_SPELLS
        [typeof(SendRaidTargetUpdateAll)] = ConnectionType.Realm,                  // SMSG_SEND_RAID_TARGET_UPDATE_ALL
        [typeof(SendRaidTargetUpdateSingle)] = ConnectionType.Realm,               // SMSG_SEND_RAID_TARGET_UPDATE_SINGLE
        [typeof(SendSpellCharges)] = ConnectionType.Instance,                      // SMSG_SEND_SPELL_CHARGES
        [typeof(SendSpellHistory)] = ConnectionType.Instance,                      // SMSG_SEND_SPELL_HISTORY
        [typeof(SendUnlearnSpells)] = ConnectionType.Instance,                     // SMSG_SEND_UNLEARN_SPELLS
        [typeof(ServerPetitionShowList)] = ConnectionType.Realm,                   // SMSG_PETITION_SHOW_LIST
        [typeof(ServerPetitionShowSignatures)] = ConnectionType.Realm,             // SMSG_PETITION_SHOW_SIGNATURES
        [typeof(ServerTimeOffset)] = ConnectionType.Realm,                         // SMSG_SERVER_TIME_OFFSET
        [typeof(SetAllTaskProgress)] = ConnectionType.Instance,                    // SMSG_SET_ALL_TASK_PROGRESS
        [typeof(SetFactionStanding)] = ConnectionType.Instance,                    // SMSG_SET_FACTION_STANDING
        [typeof(SetFactionVisible)] = ConnectionType.Instance,                     // opcode chosen by the caller
        [typeof(SetForcedReactions)] = ConnectionType.Instance,                    // SMSG_SET_FORCED_REACTIONS
        [typeof(SetPlayHoverAnim)] = ConnectionType.Instance,                      // SMSG_SET_PLAY_HOVER_ANIM
        [typeof(SetProficiency)] = ConnectionType.Instance,                        // SMSG_SET_PROFICIENCY
        [typeof(SetSpellModifier)] = ConnectionType.Instance,                      // SMSG_SET_FLAT_SPELL_MODIFIER, SMSG_SET_PCT_SPELL_MODIFIER
        [typeof(SetTimeZoneInformation)] = ConnectionType.Realm,                   // SMSG_SET_TIME_ZONE_INFORMATION
        [typeof(SetupCurrency)] = ConnectionType.Instance,                         // SMSG_SETUP_CURRENCY
        [typeof(ShowBank)] = ConnectionType.Instance,                              // SMSG_SHOW_BANK
        [typeof(ShowTaxiNodes)] = ConnectionType.Instance,                         // SMSG_SHOW_TAXI_NODES
        [typeof(SocketGemsSuccess)] = ConnectionType.Instance,                     // SMSG_SOCKET_GEMS_SUCCESS
        [typeof(SpecialMountAnim)] = ConnectionType.Instance,                      // SMSG_SPECIAL_MOUNT_ANIM
        [typeof(SpellChannelStart)] = ConnectionType.Instance,                     // SMSG_SPELL_CHANNEL_START
        [typeof(SpellChannelUpdate)] = ConnectionType.Instance,                    // SMSG_SPELL_CHANNEL_UPDATE
        [typeof(SpellCooldownPkt)] = ConnectionType.Instance,                      // SMSG_SPELL_COOLDOWN
        [typeof(SpellDamageShield)] = ConnectionType.Instance,                     // SMSG_SPELL_DAMAGE_SHIELD
        [typeof(SpellDelayed)] = ConnectionType.Instance,                          // SMSG_SPELL_DELAYED
        [typeof(SpellDispellLog)] = ConnectionType.Instance,                       // SMSG_SPELL_DISPELL_LOG
        [typeof(SpellEnergizeLog)] = ConnectionType.Instance,                      // SMSG_SPELL_ENERGIZE_LOG
        [typeof(SpellFailedOther)] = ConnectionType.Instance,                      // SMSG_SPELL_FAILED_OTHER
        [typeof(SpellFailure)] = ConnectionType.Instance,                          // SMSG_SPELL_FAILURE
        [typeof(SpellGo)] = ConnectionType.Instance,                               // SMSG_SPELL_GO
        [typeof(SpellHealLog)] = ConnectionType.Instance,                          // SMSG_SPELL_HEAL_LOG
        [typeof(SpellInstakillLog)] = ConnectionType.Instance,                     // SMSG_SPELL_INSTAKILL_LOG
        [typeof(SpellInterruptLog)] = ConnectionType.Instance,                     // SMSG_SPELL_INTERRUPT_LOG
        [typeof(SpellMissLog)] = ConnectionType.Instance,                          // SMSG_SPELL_MISS_LOG
        [typeof(SpellNonMeleeDamageLog)] = ConnectionType.Instance,                // SMSG_SPELL_NON_MELEE_DAMAGE_LOG
        [typeof(SpellOrDamageImmune)] = ConnectionType.Instance,                   // SMSG_SPELL_OR_DAMAGE_IMMUNE
        [typeof(SpellPeriodicAuraLog)] = ConnectionType.Instance,                  // SMSG_SPELL_PERIODIC_AURA_LOG
        [typeof(SpellPrepare)] = ConnectionType.Instance,                          // SMSG_SPELL_PREPARE
        [typeof(SpellStart)] = ConnectionType.Instance,                            // SMSG_SPELL_START
        [typeof(SpiritHealerConfirm)] = ConnectionType.Realm,                      // SMSG_SPIRIT_HEALER_CONFIRM
        [typeof(StandStateUpdate)] = ConnectionType.Instance,                      // SMSG_STAND_STATE_UPDATE
        [typeof(StartLightningStorm)] = ConnectionType.Instance,                   // SMSG_START_LIGHTNING_STORM
        [typeof(StartLootRoll)] = ConnectionType.Instance,                         // SMSG_LOOT_START_ROLL
        [typeof(StartMirrorTimer)] = ConnectionType.Realm,                         // SMSG_START_MIRROR_TIMER
        [typeof(STextEmote)] = ConnectionType.Instance,                            // SMSG_TEXT_EMOTE
        [typeof(StopMirrorTimer)] = ConnectionType.Realm,                          // SMSG_STOP_MIRROR_TIMER
        [typeof(SummonRequest)] = ConnectionType.Instance,                         // SMSG_SUMMON_REQUEST
        [typeof(SupercededSpells)] = ConnectionType.Instance,                      // SMSG_SUPERCEDED_SPELLS
        [typeof(SuspendToken)] = ConnectionType.Instance,                          // SMSG_SUSPEND_TOKEN
        [typeof(TaxiNodeStatusPkt)] = ConnectionType.Instance,                     // SMSG_TAXI_NODE_STATUS
        [typeof(ThreatClearPkt)] = ConnectionType.Instance,                        // SMSG_THREAT_CLEAR
        [typeof(ThreatRemovePkt)] = ConnectionType.Instance,                       // SMSG_THREAT_REMOVE
        [typeof(ThreatUpdatePkt)] = ConnectionType.Instance,                       // SMSG_THREAT_UPDATE
        [typeof(TimeSyncRequest)] = ConnectionType.Instance,                       // SMSG_TIME_SYNC_REQUEST
        [typeof(TotemCreated)] = ConnectionType.Instance,                          // SMSG_TOTEM_CREATED
        [typeof(TradeStatusPkt)] = ConnectionType.Instance,                        // SMSG_TRADE_STATUS
        [typeof(TradeUpdated)] = ConnectionType.Instance,                          // SMSG_TRADE_UPDATED
        [typeof(TrainerBuyFailed)] = ConnectionType.Instance,                      // SMSG_TRAINER_BUY_FAILED
        [typeof(TrainerList)] = ConnectionType.Instance,                           // SMSG_TRAINER_LIST
        [typeof(TransferAborted)] = ConnectionType.Realm,                          // SMSG_TRANSFER_ABORTED
        [typeof(TransferPending)] = ConnectionType.Realm,                          // SMSG_TRANSFER_PENDING
        [typeof(TriggerCinematic)] = ConnectionType.Realm,                         // SMSG_TRIGGER_CINEMATIC
        [typeof(TurnInPetitionResult)] = ConnectionType.Realm,                     // SMSG_TURN_IN_PETITION_RESULT
        [typeof(TutorialFlags)] = ConnectionType.Realm,                            // SMSG_TUTORIAL_FLAGS
        [typeof(UnlearnedSpells)] = ConnectionType.Instance,                       // SMSG_UNLEARNED_SPELLS
        [typeof(UpdateAccountData)] = ConnectionType.Realm,                        // SMSG_UPDATE_ACCOUNT_DATA
        [typeof(UpdateInstanceOwnership)] = ConnectionType.Realm,                  // SMSG_UPDATE_INSTANCE_OWNERSHIP
        [typeof(UpdateLastInstance)] = ConnectionType.Realm,                       // SMSG_UPDATE_LAST_INSTANCE
        [typeof(UpdateObject)] = ConnectionType.Instance,                          // SMSG_UPDATE_OBJECT
        [typeof(UpdateWorldState)] = ConnectionType.Instance,                      // SMSG_UPDATE_WORLD_STATE
        [typeof(VendorInventory)] = ConnectionType.Instance,                       // SMSG_VENDOR_INVENTORY
        [typeof(WaitQueueFinish)] = ConnectionType.Realm,                          // SMSG_WAIT_QUEUE_FINISH
        [typeof(WaitQueueUpdate)] = ConnectionType.Realm,                          // SMSG_WAIT_QUEUE_UPDATE
        [typeof(WeatherPkt)] = ConnectionType.Instance,                            // SMSG_WEATHER
        [typeof(WhoResponsePkt)] = ConnectionType.Realm,                           // SMSG_WHO
        [typeof(WorldServerInfo)] = ConnectionType.Instance,                       // SMSG_WORLD_SERVER_INFO
        [typeof(ZoneUnderAttack)] = ConnectionType.Realm,                          // SMSG_ZONE_UNDER_ATTACK
    };

    // SMSG_RESUME_COMMS is sent on whichever connection it resumes; the caller passes it.
    private static readonly HashSet<Type> ConnectionChosenByCaller = new() { typeof(ResumeComms) };

    // Packet classes whose constructor needs arguments.
    private static readonly Dictionary<Type, Func<ServerPacket>> Special = new()
    {
        [typeof(AuctionListMyItemsResult)] = () => new AuctionListMyItemsResult(Opcode.SMSG_AUCTION_LIST_OWNED_ITEMS_RESULT),
        [typeof(AuraUpdate)] = () => new AuraUpdate(default, false),
        [typeof(BattlegroundPlayerLeftOrJoined)] = () => new BattlegroundPlayerLeftOrJoined(Opcode.SMSG_BATTLEGROUND_PLAYER_JOINED),
        [typeof(WorldSocket.CharacterLoginFailed)] = () => new WorldSocket.CharacterLoginFailed(default),
        [typeof(ChatPkt)] = () => new ChatPkt(Session(), ChatMessageTypeModern.Say, ""),
        [typeof(EnterEncryptedMode)] = () => new EnterEncryptedMode(new byte[16], true),
        [typeof(MonsterMove)] = () => new MonsterMove(default, new ServerSideMovement()),
        [typeof(MoveSetFlag)] = () => new MoveSetFlag(Opcode.SMSG_MOVE_ROOT),
        [typeof(MoveSetSpeed)] = () => new MoveSetSpeed(Opcode.SMSG_MOVE_SET_RUN_SPEED),
        [typeof(MoveSplineSetFlag)] = () => new MoveSplineSetFlag(Opcode.SMSG_MOVE_SPLINE_ROOT),
        [typeof(MoveSplineSetSpeed)] = () => new MoveSplineSetSpeed(Opcode.SMSG_MOVE_SPLINE_SET_RUN_SPEED),
        [typeof(MoveUpdateSpeed)] = () => new MoveUpdateSpeed(Opcode.SMSG_MOVE_UPDATE_RUN_SPEED),
        [typeof(Pong)] = () => new Pong(0),
        [typeof(PowerUpdate)] = () => new PowerUpdate(default),
        [typeof(QuestUpdateStatus)] = () => new QuestUpdateStatus(Opcode.SMSG_QUEST_UPDATE_COMPLETE),
        [typeof(SetFactionVisible)] = () => new SetFactionVisible(true),
        [typeof(SetSpellModifier)] = () => new SetSpellModifier(Opcode.SMSG_SET_FLAT_SPELL_MODIFIER),
        [typeof(UpdateAccountData)] = () => new UpdateAccountData(new AccountData()),
        [typeof(UpdateObject)] = () => new UpdateObject(GameSessionData.CreateForTesting()),
    };

    private static GlobalSessionData Session()
    {
        var session = (GlobalSessionData)RuntimeHelpers.GetUninitializedObject(typeof(GlobalSessionData));
        session.GameState = GameSessionData.CreateForTesting();
        return session;
    }

    private static IEnumerable<Type> PacketClasses()
        => typeof(ServerPacket).Assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && typeof(ServerPacket).IsAssignableFrom(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal);

    private static ServerPacket Build(Type type)
    {
        if (Special.TryGetValue(type, out var make))
            return make();
        var ctor = type.GetConstructor(Type.EmptyTypes);
        Assert.True(ctor != null, $"{type.Name} has no parameterless constructor: add it to Special in this test");
        return (ServerPacket)ctor!.Invoke(null);
    }

    // A new packet class must be given a connection here before it can ship.
    [Fact]
    public void EveryPacketClass_IsListedWithAChosenConnection()
    {
        var unlisted = PacketClasses()
            .Where(t => !Table.ContainsKey(t) && !ConnectionChosenByCaller.Contains(t))
            .Select(t => t.Name)
            .ToList();

        Assert.True(unlisted.Count == 0,
            "Choose a connection for these packet classes and add them to the table (see the note at the top): "
            + string.Join(", ", unlisted));
    }

    // No stale rows: every listed class still exists as a packet class.
    [Fact]
    public void EveryListedClass_IsAPacketClass()
    {
        var known = PacketClasses().ToHashSet();
        var stale = Table.Keys.Where(t => !known.Contains(t)).Select(t => t.Name).ToList();

        Assert.True(stale.Count == 0, "Listed but not a packet class: " + string.Join(", ", stale));
    }

    // Each class really uses the connection the table gives it.
    [Fact]
    public void EveryPacketClass_UsesItsListedConnection()
    {
        var wrong = new List<string>();
        foreach (var type in PacketClasses())
        {
            if (!Table.TryGetValue(type, out var expected))
                continue;
            var actual = Build(type).GetConnection();
            if (actual != expected)
                wrong.Add($"{type.Name}: listed {expected}, uses {actual}");
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Fact]
    public void ResumeComms_UsesTheConnectionItIsGiven()
    {
        Assert.Equal(ConnectionType.Realm, new ResumeComms(ConnectionType.Realm).GetConnection());
        Assert.Equal(ConnectionType.Instance, new ResumeComms(ConnectionType.Instance).GetConnection());
    }
}
