using System;
using System.Linq;
using Framework.Constants;
using Framework.Logging;
using HermesProxy.Auth;
using HermesProxy.Enums;
using HermesProxy.World;
using HermesProxy.World.Enums;
using HermesProxy.World.Objects;
using HermesProxy.World.Server.Packets;

namespace HermesProxy.World.Server;

public partial class WorldSocket
{
    // Handlers for CMSG opcodes coming from the modern client
    [PacketHandler(Opcode.CMSG_ENUM_CHARACTERS)]
    void HandleEnumCharacters(EnumCharacters charEnum)
    {
        WorldPacket packet = new WorldPacket(Opcode.CMSG_ENUM_CHARACTERS);
        SendPacketToServer(packet);
    }

    // The order the player dragged the characters into. Nothing is sent to the server: a 1.12
    // server has no such request. The positions are kept per account and realm and stamped on the
    // character list the next time it is sent.
    [PacketHandler(Opcode.CMSG_REORDER_CHARACTERS)]
    void HandleReorderCharacters(ReorderCharacters reorder)
    {
        GetSession().AccountDataMgr?.SaveCharacterListOrder(reorder.Positions);
    }

    [PacketHandler(Opcode.CMSG_GET_ACCOUNT_CHARACTER_LIST)]
    void HandleGetAccountCharacterList(GetAccountCharacterListRequest request)
    {
        // Safely hold the UI back in a background task so we don't freeze the main proxy thread!
        System.Threading.Tasks.Task.Run(async () =>
        {
            int timeout = 0;
            // Wait up to 2 seconds for the server to reply and fill the cache
            while (GetSession().GameState.OwnCharacters.Count == 0 && timeout < 100)
            {
                await System.Threading.Tasks.Task.Delay(20);
                timeout++;
            }

            GetAccountCharacterListResult response = new();
            response.Token = request.Token;

            foreach (var ownCharacter in GetSession().GameState.OwnCharacters)
            {
                response.CharacterList.Add(new AccountCharacterListEntry
                {
                    AccountId = WowGuid128.Create(HighGuidType703.WowAccount, GetSession().GameAccountInfo.Id),
                    CharacterGuid = ownCharacter.CharacterGuid,
                    RealmVirtualAddress = GetSession().RealmId.GetAddress(),
                    RealmName = "",
                    LastLoginUnixSec = ownCharacter.LastLoginUnixSec,
                    Name = ownCharacter.Name ?? string.Empty,
                    Race = ownCharacter.RaceId,
                    Class = ownCharacter.ClassId,
                    Sex = ownCharacter.SexId,
                    Level = ownCharacter.Level,
                });
            }

            SendPacket(response);
        });
    }

    [PacketHandler(Opcode.CMSG_GENERATE_RANDOM_CHARACTER_NAME)]
    void HandleGenerateRandomCharacterNameRequest(GenerateRandomCharacterNameRequest randomCharacterName)
    {
        GenerateRandomCharacterNameResult result = new();

        // The client can generate the name itself
        result.Success = false;

        SendPacket(result);
    }

    [PacketHandler(Opcode.CMSG_CREATE_CHARACTER)]
    void HandleCreateCharacter(CreateCharacter charCreate)
    {
        WorldPacket packet = new WorldPacket(Opcode.CMSG_CREATE_CHARACTER);
        packet.WriteCString(charCreate.CreateInfo.Name);
        packet.WriteUInt8((byte)charCreate.CreateInfo.RaceId);
        packet.WriteUInt8((byte)charCreate.CreateInfo.ClassId);
        packet.WriteUInt8((byte)charCreate.CreateInfo.Sex);

        CharacterCustomizations.ConvertModernCustomizationsToLegacy(charCreate.CreateInfo.Customizations, out byte skin, out byte face, out byte hairStyle, out byte hairColor, out byte facialhair);
        packet.WriteUInt8(skin);
        packet.WriteUInt8(face);
        packet.WriteUInt8(hairStyle);
        packet.WriteUInt8(hairColor);
        packet.WriteUInt8(facialhair);
        packet.WriteUInt8(0); // outfit
        SendPacketToServer(packet);
    }

    [PacketHandler(Opcode.CMSG_CHAR_DELETE)]
    void HandleCharDelete(CharDelete charDelete)
    {
        WorldPacket packet = new WorldPacket(Opcode.CMSG_CHAR_DELETE);
        packet.WriteGuid(charDelete.Guid.To64());
        SendPacketToServer(packet);
    }

    [PacketHandler(Opcode.CMSG_LOADING_SCREEN_NOTIFY)]
    void HandleLoadScreen(LoadingScreenNotify loadingScreenNotify)
    {
        LogWorldEntryClientSignal("loading_screen_notify", new
        {
            showing = loadingScreenNotify.Showing,
            map_id = loadingScreenNotify.MapID,
        });

        // JimsProxy (camp login-eviction merge follow-up): only take the client's
        // word for the map when we have nothing better. The notify echoes the map
        // the client OPENED its loading screen with (char-list map at login), not
        // where the server actually put it — on a merged eviction login (map 36
        // login rewritten to the map 0 destination) this write was clobbering the
        // correct server-derived CurrentMapId with the stale instance map. Server
        // sources (LOGIN_VERIFY_WORLD / NEW_WORLD / INIT_WORLD_STATES) are
        // authoritative and always follow.
        if (loadingScreenNotify.MapID >= 0 && GetSession().GameState.CurrentMapId == null)
            GetSession().GameState.CurrentMapId = loadingScreenNotify.MapID;

        if (loadingScreenNotify.Showing)
            GetSession().GameState.SelfCreatedSinceLoadingScreenShown = false;

        //MIRASU: /reload on the 1.14.2 client fires CMSG_LOADING_SCREEN_NOTIFY(Showing=true)
        //MIRASU: then CMSG_LOADING_SCREEN_NOTIFY(Showing=false) with no client disconnect.
        //MIRASU: During the window the client tears down its UI aura cache and expects the
        //MIRASU: server to re-push via fresh SMSG_AURA_UPDATE. Retail servers honour this;
        //MIRASU: Kronos (1.12) doesn't know what a /reload is (the opcode didn't exist in
        //MIRASU: vanilla) so it never re-sends anything, leaving the player's buff bar empty
        //MIRASU: until some later event re-dirties the aura update-fields. Mob debuffs and
        //MIRASU: party buffs survive because the client rebuilds those from their UnitFrame
        //MIRASU: data on /reload; only self-auras rely on the SMSG_AURA_UPDATE event stream.
        //MIRASU: On Showing==false (reload done), we synthesize a full
        //MIRASU: SMSG_AURA_UPDATE(updateAll=true) for the current player by walking our
        //MIRASU: cached legacy update-fields for their own GUID. Mirrors the relog path
        //MIRASU: (UpdateHandler.cs aura loop around line 2088) including the NoCaster clamp.
        //
        // JimsProxy (an aura's looping animation stuck after a loading screen, 2026-10-21): a
        // full list that re-lists an aura the client already shows, under a new CastID
        // (ReadAuraSlot makes one per emission), leaves that aura's looping animation playing
        // after the aura ends: the Skull of Impending Doom's pose stayed until the next map
        // change after a relog, a BG leave and a /reload with the buff up, while a single add
        // and removal ends it. Two kinds of loading screen:
        //  - login and far teleport: the player's create inside the loading screen has just
        //    listed the auras, so the re-send only repeated them. It is skipped.
        //  - /reload (and any other loading screen with no create): the client still shows the
        //    player's auras. An empty full list goes first, so the full list that follows lists
        //    every aura on empty slots, as a login's create does.
        if (!loadingScreenNotify.Showing)
        {
            var state = GetSession().GameState;
            var playerGuid = state.CurrentPlayerGuid;
            var worldClient = GetSession().WorldClient;
            bool skipAfterCreate = Framework.Settings.AuraResendAfterLoadFix && state.SelfCreatedSinceLoadingScreenShown;
            if (skipAfterCreate && playerGuid != default)
            {
                // Fix-working breadcrumb, once per loading screen: DebugOutput only.
                if (Framework.Settings.DebugOutput)
                    Log.Event("aura.loading_resend.skipped_after_create", new { player_low = playerGuid.GetCounter() });
            }
            else if (playerGuid != default && worldClient != null)
            {
                var cachedFields = state.GetCachedObjectFieldsLegacy(playerGuid);
                if (cachedFields != null)
                {
                    int UNIT_FIELD_AURA = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURA);
                    if (UNIT_FIELD_AURA > 0)
                    {
                        AuraUpdate auraUpdate = new AuraUpdate(playerGuid, true);
                        int aurasCount = LegacyVersion.GetAuraSlotsCount();
                        for (byte i = 0; i < aurasCount; i++)
                        {
                            var auraData = worldClient.ReadAuraSlot(i, playerGuid, cachedFields);
                            if (auraData == null)
                                continue;

                            int durationLeft;
                            int durationFull;
                            state.GetAuraDuration(playerGuid, i, out durationLeft, out durationFull);
                            if (durationLeft > 0 && durationFull > 0)
                            {
                                auraData.Flags |= AuraFlagsModern.Duration;
                                auraData.Duration = durationFull;
                                auraData.Remaining = durationLeft;
                            }

                            var castUnit = state.GetAuraCaster(playerGuid, i, auraData.SpellID);
                            auraData.CastUnit = castUnit;
                            if (castUnit == default)
                                auraData.Flags |= AuraFlagsModern.NoCaster;

                            AuraInfo aura = new AuraInfo();
                            aura.Slot = i;
                            aura.AuraData = auraData;
                            auraUpdate.Auras.Add(aura);
                        }
                        if (Framework.Settings.AuraResendAfterLoadFix && auraUpdate.Auras.Count != 0)
                        {
                            worldClient.SendPacketToClient(new AuraUpdate(playerGuid, true));
                            // Fix-working breadcrumb, once per /reload: DebugOutput only.
                            if (Framework.Settings.DebugOutput)
                                Log.Event("aura.loading_resend.cleared_first", new
                                {
                                    player_low = playerGuid.GetCounter(),
                                    auras = auraUpdate.Auras.Count,
                                });
                        }
                        worldClient.SendPacketToClient(auraUpdate);
                    }
                }
            }
        }
    }

    [PacketHandler(Opcode.CMSG_QUERY_PLAYER_NAME)]
    void HandleNameQueryRequest(QueryPlayerName queryPlayerName)
    {
        WorldPacket packet = new WorldPacket(Opcode.CMSG_NAME_QUERY);
        packet.WriteGuid(queryPlayerName.Player.To64());
        SendPacketToServer(packet, GetSession().GameState.IsInWorld ? Opcode.MSG_NULL_ACTION : Opcode.SMSG_LOGIN_VERIFY_WORLD);
    }

    [PacketHandler(Opcode.CMSG_QUERY_PLAYER_NAMES)]
    void HandleNamesQueryRequest(QueryPlayerNames queryPlayerNames)
    {
        foreach (var guid in queryPlayerNames.Players)
        {
            WorldPacket packet = new WorldPacket(Opcode.CMSG_NAME_QUERY);
            packet.WriteGuid(guid.To64());
            SendPacketToServer(packet, GetSession().GameState.IsInWorld ? Opcode.MSG_NULL_ACTION : Opcode.SMSG_LOGIN_VERIFY_WORLD);
        }
    }

    [PacketHandler(Opcode.CMSG_PLAYER_LOGIN)]
    void HandlePlayerLogin(PlayerLogin playerLogin)
    {
        // JimsProxy (logout-wtf-flush follow-up): recreate WorldClient if
        //   (a) it's null/disconnected (defensive), OR
        //   (b) the prior character's logout marked the session for a fresh
        //       world TCP (WorldClientNeedsRecreateOnNextLogin).
        // Twinstar accepts a second CMSG_PLAYER_LOGIN on the existing world
        // TCP -- the LOGIN_VERIFY_WORLD comes back fine -- but then drops
        // the connection a few seconds into the new character's session,
        // leaving session.WorldClient null mid-game and NRE'ing the next
        // /say at ChatHandler.cs:227. Mirror direct 1.12 client ↔ 1.12
        // server (one world TCP per character). The first login of a
        // session takes neither branch: WorldClient is alive from
        // WorldSocket.HandleAuthSession and the recreate flag isn't set.
        bool needsRecreate = GetSession().WorldClient == null
            || !GetSession().WorldClient!.IsConnected()
            || GetSession().WorldClientNeedsRecreateOnNextLogin;
        if (needsRecreate)
        {
            Log.Event("session.relogin.worldclient_recreate_attempt", new
            {
                had_world_client = GetSession().WorldClient != null,
                was_connected = GetSession().WorldClient?.IsConnected() ?? false,
                was_authenticated = GetSession().WorldClient?.IsAuthenticated() ?? false,
                marked_by_logout = GetSession().WorldClientNeedsRecreateOnNextLogin,
                target_guid_low = playerLogin.Guid.GetCounter(),
            });

            var reloginRealm = GetSession().RealmManager.GetRealm(GetSession().RealmId);
            if (reloginRealm == null)
            {
                Log.Print(LogType.Error, $"HandlePlayerLogin: cannot recreate WorldClient — unknown realm id {GetSession().RealmId}");
                Log.Event("session.relogin.worldclient_recreate_failed", new
                {
                    reason = "unknown_realm",
                    realm_id_index = (int)GetSession().RealmId.Index,
                });
                AbortLogin(LoginFailureReason.NoWorld);
                return;
            }

            // Tear down the existing client (alive or stale) before
            // overwriting the slot, so its receive-loop exit path doesn't
            // race the new client onto session.WorldClient. Disconnect()
            // is idempotent on already-closed sockets.
            var staleWorldClient = GetSession().WorldClient;
            if (staleWorldClient != null)
            {
                try { staleWorldClient.Disconnect(); }
                catch (Exception ex)
                {
                    Log.Event("session.relogin.stale_worldclient_disconnect_error", new
                    {
                        exception_type = ex.GetType().Name,
                        message = ex.Message,
                    });
                }
            }

            var reconnectStopwatch = System.Diagnostics.Stopwatch.StartNew();
            GetSession().WorldClient = new World.Client.WorldClient();
            bool reloginConnected = GetSession().WorldClient!.ConnectToWorldServer(reloginRealm, GetSession());
            Log.Event("session.relogin.worldclient_recreated", new
            {
                realm_name = reloginRealm.Name,
                connected = reloginConnected,
                authenticated = GetSession().WorldClient?.IsAuthenticated() ?? false,
                elapsed_ms = reconnectStopwatch.ElapsedMilliseconds,
            });
            if (!reloginConnected)
            {
                Log.Print(LogType.Error, "HandlePlayerLogin: failed to recreate WorldClient on re-login.");
                GetSession().WorldClient = null;
                AbortLogin(LoginFailureReason.NoWorld);
                return;
            }
            // JimsProxy (relogin name "Unknown"): the new WorldClient starts with empty delayed
            // queues; carry over the old client's queued name queries (queued at char-select
            // delayUntil SMSG_LOGIN_VERIFY_WORLD) so they flush on the new login-verify instead of
            // being dropped — otherwise the player's own name shows "Unknown" in target frames.
            if (staleWorldClient != null)
                GetSession().WorldClient!.AdoptDelayedServerPacketsFrom(staleWorldClient);
            GetSession().WorldClientNeedsRecreateOnNextLogin = false;
        }
        GetSession().IsInCharacterSelect = false;

        if (!GetSession().GameState.CachedPlayers.TryGetValue(playerLogin.Guid, out var selectedChar))
        {
            Log.Print(LogType.Error, $"Player tried to log in with unknown char id: {playerLogin.Guid}");
            return;
        }

        var realm = GetSession().RealmManager.GetRealm(GetSession().RealmId);
        if (realm == null)
        {
            Log.Print(LogType.Error, $"Player tried to log in to unknown realm id: {GetSession().RealmId}");
            return;
        }

        GetSession().AccountMetaDataMgr.SaveLastSelectedCharacter(realm.Name, selectedChar.Name!, playerLogin.Guid.Low, Time.UnixTime);

        if (GetSession().AuthClient != null)
            GetSession().AuthClient.Disconnect();

        // Close lingering instance socket from the previous logout's safety-net
        // hold before sending ConnectTo. The WTF flush is done by now (user spent
        // ≥2s at char select), but the 3s safety-net may not have fired yet. If
        // the old socket is still alive when ConnectTo arrives, the modern client
        // sees two instance connections and disconnects with reason 3.
        var lingering = GetSession().LingeringInstanceSocket;
        if (lingering != null)
        {
            if (lingering.IsOpen())
                lingering.CloseSocket();
            GetSession().LingeringInstanceSocket = null;
        }

        SendConnectToInstance(ConnectToSerial.WorldAttempt1);
        GetSession().GameState.IsConnectedToInstance = true;
        GetSession().GameState.IsFirstEnterWorld = true;
        GetSession().ClearLogoutIntentional();
        // JimsProxy (stuck-logout-stun): fresh world login → fresh one-shot detection.
        GetSession().GameState.StuckStunLoginCheckDone = false;
        GetSession().GameState.StuckStunDetectedThisLogin = false;
        GetSession().GameState.StuckStunCancelArmed = false;
        GetSession().GameState.AwaitingSynthLogoutCancelAck = false;
        // JimsProxy (feared-while-sitting, #479): fresh login → CC-onset edge tracker restarts.
        GetSession().GameState.LastLocalFearConfuseFlags = 0;
        GetSession().GameState.CurrentPlayerGuid = playerLogin.Guid;
        // JimsProxy (chronoboon-chat-link): static global survives char switches — reset so no char inherits the previous char's boon alias; this char's boon re-mints and re-sets it at login item-create.
        GameData.CurrentChronoboonAlias = 0;
        GetSession().GameState.CurrentPlayerInfo = GetSession().GameState.OwnCharacters.Single(x => x.CharacterGuid == playerLogin.Guid);
        GetSession().GameState.CurrentPlayerStorage.LoadCurrentPlayer();

        //MIRASU - eager disk-load of quest item running totals so the dict is hot before the
        //MIRASU   first item pickup of the session. Otherwise, if SMSG_QUEST_UPDATE_ADD_ITEM
        //MIRASU   arrives buffered (template not cached), SMSG_ITEM_PUSH_RESULT processes
        //MIRASU   ~150ms earlier with an empty dict and Kronos's null cache progress -- the
        //MIRASU   over-head quest toast then renders "1/N" until the buffered credit replays
        //MIRASU   and updates it to the correct count. Eager load ensures dict[key]=stored_before
        //MIRASU   at the moment ITEM_PUSH_RESULT fires, eliminating the flicker.
        GetSession().EnsureQuestItemProgressRestored();

        WorldPacket packet = new WorldPacket(Opcode.CMSG_PLAYER_LOGIN);
        packet.WriteGuid(playerLogin.Guid.To64());
        SendPacketToServer(packet);
    }

    [PacketHandler(Opcode.CMSG_LOGOUT_REQUEST)]
    void HandleLogoutRequest(LogoutRequest logoutRequest)
    {
        GetSession().SetLogoutIntentional();
        WorldPacket packet = new WorldPacket(Opcode.CMSG_LOGOUT_REQUEST);
        SendPacketToServer(packet);
    }

    [PacketHandler(Opcode.CMSG_LOGOUT_CANCEL)]
    void HandleLogoutCancel(LogoutCancel logoutCancel)
    {
        WorldPacket packet = new WorldPacket(Opcode.CMSG_LOGOUT_CANCEL);
        SendPacketToServer(packet);
    }

    [PacketHandler(Opcode.CMSG_REQUEST_PLAYED_TIME)]
    void HandleRequestPlayedTime(RequestPlayedTime played)
    {
        WorldPacket packet = new WorldPacket(Opcode.CMSG_REQUEST_PLAYED_TIME);
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            packet.WriteBool(played.TriggerScriptEvent);
        SendPacketToServer(packet);
        GetSession().GameState.ShowPlayedTime = played.TriggerScriptEvent;
    }

    [PacketHandler(Opcode.CMSG_SET_TITLE)]
    void HandleTogglePvP(SetTitle title)
    {
        WorldPacket packet = new WorldPacket(Opcode.CMSG_SET_TITLE);
        packet.WriteInt32(title.TitleID);
        SendPacketToServer(packet);
    }

    [PacketHandler(Opcode.CMSG_TOGGLE_PVP)]
    void HandleTogglePvP(TogglePvP pvp)
    {
        WorldPacket packet = new WorldPacket(Opcode.CMSG_TOGGLE_PVP);
        SendPacketToServer(packet);
    }

    [PacketHandler(Opcode.CMSG_SET_PVP)]
    void HandleTogglePvP(SetPvP pvp)
    {
        WorldPacket packet = new WorldPacket(Opcode.CMSG_TOGGLE_PVP);
        packet.WriteBool(pvp.Enable);
        SendPacketToServer(packet);
    }

    [PacketHandler(Opcode.CMSG_SET_ACTION_BUTTON)]
    void HandleSetActionButton(SetActionButton button)
    {
        WorldPacket packet = new WorldPacket(Opcode.CMSG_SET_ACTION_BUTTON);
        packet.WriteUInt8(button.Index);
        packet.WriteUInt16(button.Action);
        packet.WriteUInt16(button.Type);
        SendPacketToServer(packet);
    }

    [PacketHandler(Opcode.CMSG_SET_ACTION_BAR_TOGGLES)]
    void HandleSetActionBarToggles(SetActionBarToggles bars)
    {
        WorldPacket packet = new WorldPacket(Opcode.CMSG_SET_ACTION_BAR_TOGGLES);
        packet.WriteUInt8(bars.Mask);
        SendPacketToServer(packet);
    }

    [PacketHandler(Opcode.CMSG_UNLEARN_SKILL)]
    void HandleUnlearnSkill(UnlearnSkill skill)
    {
        WorldPacket packet = new WorldPacket(Opcode.CMSG_UNLEARN_SKILL);
        packet.WriteUInt32(skill.SkillLine);
        SendPacketToServer(packet);
    }

    [PacketHandler(Opcode.CMSG_PLAYER_SHOWING_CLOAK)]
    [PacketHandler(Opcode.CMSG_PLAYER_SHOWING_HELM)]
    void HandleShowHelmOrCloak(PlayerShowingHelmOrCloak show)
    {
        WorldPacket packet = new WorldPacket(show.GetUniversalOpcode());
        packet.WriteBool(show.Showing);
        SendPacketToServer(packet);
    }

    [PacketHandler(Opcode.CMSG_INSPECT)]
    void HandleInspect(Inspect inspect)
    {
        WorldPacket packet = new WorldPacket(Opcode.CMSG_INSPECT);
        packet.WriteGuid(inspect.Target.To64());
        SendPacketToServer(packet);
    }

    [PacketHandler(Opcode.CMSG_INSPECT_HONOR_STATS)]
    void HandleInspectHonorStats(Inspect inspect)
    {
        WorldPacket packet = new WorldPacket(Opcode.MSG_INSPECT_HONOR_STATS);
        packet.WriteGuid(inspect.Target.To64());
        SendPacketToServer(packet);
    }

    [PacketHandler(Opcode.CMSG_INSPECT_PVP)]
    void HandleInspectArenaTeams(Inspect inspect)
    {
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            WorldPacket packet = new WorldPacket(Opcode.MSG_INSPECT_ARENA_TEAMS);
            packet.WriteGuid(inspect.Target.To64());
            SendPacketToServer(packet);
        }
        else
        {
            InspectPvP pvp = new InspectPvP();
            pvp.PlayerGUID = inspect.Target;
            pvp.ArenaTeams.Add(new ArenaTeamInspectData());
            pvp.ArenaTeams.Add(new ArenaTeamInspectData());
            pvp.ArenaTeams.Add(new ArenaTeamInspectData());
            SendPacket(pvp);
        }
    }

    [PacketHandler(Opcode.CMSG_CHARACTER_RENAME_REQUEST)]
    void HandleCharacterRenameRequest(CharacterRenameRequest rename)
    {
        WorldPacket packet = new WorldPacket(Opcode.CMSG_CHARACTER_RENAME_REQUEST);
        packet.WriteGuid(rename.Guid.To64());
        packet.WriteCString(rename.NewName);
        SendPacketToServer(packet);
    }
}
