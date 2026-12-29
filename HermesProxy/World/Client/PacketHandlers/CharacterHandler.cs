using Framework.Logging;
using HermesProxy.Enums;
using HermesProxy.World.Enums;
using HermesProxy.World.Objects;
using HermesProxy.World.Server.Packets;
using System;
using System.Collections.Generic;

namespace HermesProxy.World.Client;

public partial class WorldClient
{
    // The level of a character on the character list. vmangos (a16dd8a5e, 2026-11-14, "Player:
    // List characters that never entered the world at level 0") sends 0 for a character that has
    // not logged in yet; the 1.12 client shows that as level 1, the 1.14 client as "Level 0".
    // The list has its own first-login flag, so nothing is lost by sending 1. Kronos sends the
    // real level and keeps what it sends. The account character list and the player cache take
    // their level from this same read.
    internal static byte CharacterListLevel(byte level, Framework.ServerFork serverType) =>
        level == 0 && serverType != Framework.ServerFork.Kronos ? (byte)1 : level;

    // Handlers for SMSG opcodes coming the legacy world server
    [PacketHandler(Opcode.SMSG_ENUM_CHARACTERS_RESULT)]
    void HandleEnumCharactersResult(WorldPacket packet)
    {
        EnumCharactersResult charEnum = new();
        charEnum.Success = true;
        charEnum.IsDeletedCharacters = false;
        charEnum.IsNewPlayerRestrictionSkipped = false;
        charEnum.IsNewPlayerRestricted = false;
        charEnum.IsNewPlayer = true;
        charEnum.IsAlliedRacesCreationAllowed = false;

        GetSession().GameState.OwnCharacters.Clear();

        byte count = packet.ReadUInt8();
        for (byte i = 0; i < count; i++)
        {
            EnumCharactersResult.CharacterInfo char1 = new EnumCharactersResult.CharacterInfo();
            PlayerCache cache = new PlayerCache();
            char1.Guid = packet.ReadGuid().To128(GetSession().GameState);
            char1.Name = cache.Name = packet.ReadCString();
            char1.RaceId = cache.RaceId = (Race)packet.ReadUInt8();
            char1.ClassId = cache.ClassId = (Class)packet.ReadUInt8();
            char1.SexId = cache.SexId = (Gender)packet.ReadUInt8();

            byte skin = packet.ReadUInt8();
            byte face = packet.ReadUInt8();
            byte hairStyle = packet.ReadUInt8();
            byte hairColor = packet.ReadUInt8();
            byte facialHair = packet.ReadUInt8();
            char1.Customizations = CharacterCustomizations.ConvertLegacyCustomizationsToModern((Race)char1.RaceId, (Gender)char1.SexId, skin, face, hairStyle, hairColor, facialHair);

            char1.ExperienceLevel = cache.Level = CharacterListLevel(packet.ReadUInt8(), Framework.Settings.ServerType);
            if (char1.ExperienceLevel > charEnum.MaxCharacterLevel)
                charEnum.MaxCharacterLevel = char1.ExperienceLevel;

            GetSession().GameState.UpdatePlayerCache(char1.Guid, cache);

            char1.ZoneId = packet.ReadUInt32();
            char1.MapId = packet.ReadUInt32();
            char1.PreloadPos = packet.ReadVector3();
            uint guildId = packet.ReadUInt32();
            GetSession().GameState.StorePlayerGuildId(char1.Guid, guildId);
            char1.GuildGuid = WowGuid128.Create(HighGuidType703.Guild, guildId);
            char1.Flags = (CharacterFlags)packet.ReadUInt32();

            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
                char1.Flags2 = packet.ReadUInt32(); // Customization Flags

            char1.FirstLogin = packet.ReadUInt8() != 0;
            char1.PetCreatureDisplayId = packet.ReadUInt32();
            char1.PetExperienceLevel = packet.ReadUInt32();
            char1.PetCreatureFamilyId = packet.ReadUInt32();

            for (int j = EquipmentSlot.Start; j < EquipmentSlot.End; j++)
            {
                char1.VisualItems[j].DisplayId = packet.ReadUInt32();
                char1.VisualItems[j].InvType = packet.ReadUInt8();

                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                    char1.VisualItems[j].DisplayEnchantId = packet.ReadUInt32();

                // JimsProxy: Kronos 1.12 ships some DisplayIDs that have no matching
                // ItemAppearance row in modern reference data, which the 1.14 char-select
                // renderer requires. Substitute via the override map so affected slots
                // render. See GameData.KronosDisplayIdOverrides.
                if (char1.VisualItems[j].DisplayId != 0 &&
                    GameData.TryGetKronosDisplayIdOverride(char1.VisualItems[j].DisplayId, out uint overrideDisplayId))
                {
                    char1.VisualItems[j].DisplayId = overrideDisplayId;
                }
            }

            int bagCount = LegacyVersion.AddedInVersion(ClientVersionBuild.V3_3_3_11685) ? 4 : 1;
            for (int j = 0; j < bagCount; j++)
            {
                char1.VisualItems[EquipmentSlot.Bag1 + j].DisplayId = packet.ReadUInt32();
                char1.VisualItems[EquipmentSlot.Bag1 + j].InvType = packet.ReadUInt8();

                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                    char1.VisualItems[EquipmentSlot.Bag1 + j].DisplayEnchantId = packet.ReadUInt32();
            }

            // placeholders
            char1.Flags2 = 402685956;
            char1.Flags3 = 855688192;
            char1.Flags4 = 0;
            char1.ProfessionIds[0] = 0;
            char1.ProfessionIds[1] = 0;
            char1.LastPlayedTime = (ulong) Time.UnixTime;
            char1.SpecID = 0;
            char1.Unknown703 = 55;
            char1.LastLoginVersion = 11400;
            char1.OverrideSelectScreenFileDataID = 0;
            char1.BoostInProgress = false;
            char1.unkWod61x = 0;
            char1.ExpansionChosen = true;
            charEnum.Characters.Add(char1);

            GetSession().GameState.OwnCharacters.Add(new OwnCharacterInfo
            {
                AccountId = GetSession().GameAccountInfo.WoWAccountGuid,
                CharacterGuid = char1.Guid,
                Realm = GetSession().Realm!,
                LastLoginUnixSec = char1.LastPlayedTime,
                FirstLogin = char1.FirstLogin,
                Name = char1.Name,
                RaceId = char1.RaceId,
                ClassId = char1.ClassId,
                SexId = char1.SexId,
                Level = char1.ExperienceLevel,
            });
        }

        charEnum.RaceUnlockData.Add(new EnumCharactersResult.RaceUnlock(1, true, false, false));
        charEnum.RaceUnlockData.Add(new EnumCharactersResult.RaceUnlock(2, true, false, false));
        charEnum.RaceUnlockData.Add(new EnumCharactersResult.RaceUnlock(3, true, false, false));
        charEnum.RaceUnlockData.Add(new EnumCharactersResult.RaceUnlock(4, true, false, false));
        charEnum.RaceUnlockData.Add(new EnumCharactersResult.RaceUnlock(5, true, false, false));
        charEnum.RaceUnlockData.Add(new EnumCharactersResult.RaceUnlock(6, true, false, false));
        charEnum.RaceUnlockData.Add(new EnumCharactersResult.RaceUnlock(7, true, false, false));
        charEnum.RaceUnlockData.Add(new EnumCharactersResult.RaceUnlock(8, true, false, false));
        if (ModernVersion.ExpansionVersion >= 2 &&
            LegacyVersion.ExpansionVersion >= 2)
        {
            charEnum.RaceUnlockData.Add(new EnumCharactersResult.RaceUnlock(10, true, false, false));
            charEnum.RaceUnlockData.Add(new EnumCharactersResult.RaceUnlock(11, true, false, false));
        }
        // The order the player dragged the characters into, if one is saved.
        GetSession().AccountDataMgr?.StampCharacterListOrder(charEnum.Characters);
        SendPacketToClient(charEnum);
    }

    [PacketHandler(Opcode.SMSG_CREATE_CHAR)]
    void HandleCreateChar(WorldPacket packet)
    {
        byte result = packet.ReadUInt8();

        CreateChar createChar = new CreateChar();
        createChar.Guid = new WowGuid128();
        createChar.Code = ModernVersion.ConvertResponseCodesValue(result);
        SendPacketToClient(createChar);
    }

    [PacketHandler(Opcode.SMSG_DELETE_CHAR)]
    void HandleDeleteChar(WorldPacket packet)
    {
        byte result = packet.ReadUInt8();

        DeleteChar deleteChar = new DeleteChar();
        deleteChar.Code = ModernVersion.ConvertResponseCodesValue(result);
        SendPacketToClient(deleteChar);
    }

    [PacketHandler(Opcode.SMSG_QUERY_PLAYER_NAME_RESPONSE)]
    void HandleQueryPlayerNameResponse(WorldPacket packet)
    {
        QueryPlayerNameResponse response = new QueryPlayerNameResponse();
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_1_0_9767))
        {
            response.Player = response.Data.GuidActual = packet.ReadPackedGuid().To128(GetSession().GameState);
            var fail = packet.ReadBool();
            if (fail)
            {
                response.Result = (byte)Enums.V2_5_2_39570.ResponseCodes.Failure;
                SendPacketToClient(response);
                return;
            }
        }
        else
            response.Player = response.Data.GuidActual = packet.ReadGuid().To128(GetSession().GameState);

        PlayerCache cache = new PlayerCache();
        response.Data.Name = cache.Name = packet.ReadCString();
        packet.ReadCString(); // realm name

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_1_0_9767))
        {
            response.Data.RaceID = cache.RaceId = (Race)packet.ReadUInt8();
            response.Data.Sex = cache.SexId = (Gender)packet.ReadUInt8();
            response.Data.ClassID = cache.ClassId =(Class)packet.ReadUInt8();
        }
        else
        {
            response.Data.RaceID = cache.RaceId = (Race)packet.ReadUInt32();
            response.Data.Sex = cache.SexId = (Gender)packet.ReadUInt32();
            response.Data.ClassID = cache.ClassId = (Class)packet.ReadInt32();
        }

        if (GetSession().GameState.CachedPlayers.ContainsKey(response.Player))
            response.Data.Level = GetSession().GameState.CachedPlayers[response.Player].Level;
        if (response.Data.Level == 0)
            response.Data.Level = 1;

        GetSession().GameState.UpdatePlayerCache(response.Player, cache);

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            if (packet.ReadBool())
            {
                for (var i = 0; i < 5; i++)
                    response.Data.DeclinedNames.name[i] = packet.ReadCString();
            }
        }

        response.Data.IsDeleted = false;
        response.Data.AccountID = GetSession().GetGameAccountGuidForPlayer(response.Player);
        response.Data.BnetAccountID = GetSession().GetBnetAccountGuidForPlayer(response.Player);
        response.Data.VirtualRealmAddress = GetSession().RealmId.GetAddress();
        SendPacketToClient(response);

        //MIRASU: If the resolved player is a current party member, re-send SMSG_PARTY_UPDATE
        //MIRASU: with their corrected ClassId so the modern client repaints the party frame.
        //MIRASU: Without this, a member whose name/class resolves AFTER the initial PartyUpdate
        //MIRASU: stays rendered as "Unknown" because the 1.14 client updates nameplates from
        //MIRASU: name-query responses but doesn't refresh party-frame entries. This is the
        //MIRASU: 2-box cross-continent case where session B never saw session A's character
        //MIRASU: before joining the party. See jsonl trace L1507 vs L1553 @ 2026-04-23T16:54:28.
        for (int partyIndexM = 0; partyIndexM < 2; partyIndexM++) //MIRASU
        { //MIRASU
            var groupM = GetSession().GameState.CurrentGroups[partyIndexM]; //MIRASU
            if (groupM == null) continue; //MIRASU
            bool dirtyM = false; //MIRASU
            for (int pM = 0; pM < groupM.PlayerList.Count; pM++) //MIRASU
            { //MIRASU
                if (groupM.PlayerList[pM].GUID == response.Player && //MIRASU
                    groupM.PlayerList[pM].ClassId != cache.ClassId) //MIRASU
                { //MIRASU
                    var fixedM = groupM.PlayerList[pM]; //MIRASU
                    fixedM.ClassId = cache.ClassId; //MIRASU
                    fixedM.Name = cache.Name ?? fixedM.Name; //MIRASU
                    groupM.PlayerList[pM] = fixedM; //MIRASU
                    dirtyM = true; //MIRASU
                } //MIRASU
            } //MIRASU
            if (dirtyM) //MIRASU
            { //MIRASU
                groupM.SequenceNum = GetSession().GameState.GroupUpdateCounter++; //MIRASU
                SendPacketToClient(groupM); //MIRASU
            } //MIRASU
        } //MIRASU
    }

    [PacketHandler(Opcode.SMSG_LOGIN_VERIFY_WORLD)]
    void HandleLoginVerifyWorld(WorldPacket packet)
    {
        LoginVerifyWorld verify = new LoginVerifyWorld();
        verify.MapID = packet.ReadUInt32();
        GetSession().GameState.CurrentMapId = verify.MapID;
        verify.Pos.X = packet.ReadFloat();
        verify.Pos.Y = packet.ReadFloat();
        verify.Pos.Z = packet.ReadFloat();
        verify.Pos.Orientation = packet.ReadFloat();
        GetSession().GameState.SetOwnPosition(new Vector3(verify.Pos.X, verify.Pos.Y, verify.Pos.Z));

        // JimsProxy (camp stun lock, step 2): arm the pre-create self-op hold for
        // this login — self control ops (root/unroot/control-update/teleport) that
        // arrive before the first self create block are held and released right
        // after it forwards, restoring the healthy creates-before-ops order the
        // wedge login violates (its create is server-stalled; the client otherwise
        // constructs the player input-locked). Map-agnostic: direct wedge logins
        // land on continents too. Read IsInWorld before the assignment below so a
        // seamless-reconnect verify never arms this.
        if (PreCreateOpHold.ShouldArm(Framework.Settings.LoginPreCreateOpHold,
                GetSession().GameState.IsInWorld))
        {
            GetSession().GameState.PreCreateOpHold.Arm(Environment.TickCount64);
        }

        // JimsProxy (camp login-eviction merge): an instanced-map login can be the
        // doomed half of Kronos's over-cap eviction two-step — LOGIN_VERIFY into the
        // instance, then TRANSFER_PENDING + NEW_WORLD out to the continent ~10ms
        // later — which permanently hangs the 1.14 client's loading screen. Arm the
        // hold BEFORE forwarding the verify so it heads the queue: the transfer
        // arriving merges into it (MovementHandler.HandleNewWorld rewrites this
        // packet's destination in place), the first UPDATE_OBJECT releases it as a
        // healthy login. IsInWorld is read before the assignment below, so a
        // seamless-reconnect verify (client already in world) never arms this.
        var evictionHold = GetSession().GameState.LoginEvictionHold;
        if (LoginEvictionHold.ShouldBegin(Framework.Settings.LoginEvictionMerge,
                GetSession().GameState.IsInWorld, verify.MapID))
        {
            evictionHold.Begin(verify, Environment.TickCount64);
            if (Framework.Settings.DebugOutput)
            {
                Framework.Logging.Log.Event("login.eviction_hold.started", new
                {
                    map_id = verify.MapID,
                });
            }
        }
        SendPacketToClient(verify);

        // JimsProxy (zep-relog-diag 2026-05-15): emit the server-issued login
        // position so a bundle can be cross-referenced with the subsequent
        // player UpdateObject's transport state. Fires once per login —
        // negligible volume, persistent diagnostic for transport/login bugs.
        Framework.Logging.Log.Event("world.login_verify.pos", new
        {
            map_id = verify.MapID,
            x = verify.Pos.X,
            y = verify.Pos.Y,
            z = verify.Pos.Z,
            orientation = verify.Pos.Orientation,
        });

        GetSession().GameState.IsInWorld = true;

        // JimsProxy (addon say/yell carrier): join the proxy-only channel at every login (and
        // again after each world port, Server MovementHandler.HandleWorldPortResponse). An
        // existing membership is answered with PlayerAlreadyMember, which the notify filter
        // keeps from the client.
        if (Framework.Settings.AddonSayYellCarrier)
            SendChatJoinChannel(0, AddonSayYellCarrier.ChannelName, "");

        // JimsProxy (worldentry root-ceremony breadcrumb 2026-08-03): logins get the
        // same arrival ROOT/UNROOT ceremony as world transfers (wire-verified, incl.
        // the stuck-stun golden capture where the broken login shows the missing
        // root-ack fingerprint). Flush any stale accounting, then open the login
        // ceremony and arm the init-mover phase marker.
        FlushWorldEntryCeremony("login_verify");
        GetSession().GameState.WorldEntryCeremony.Begin("login", System.Environment.TickCount64);

        WorldServerInfo info = new();
        if (verify.MapID > 1)
        {
            info.DifficultyID = 1;
            info.InstanceGroupSize = 5;
        }
        // JimsProxy (camp login-eviction merge): a merge rewrites these difficulty
        // fields to match the eviction destination. No-op when the hold isn't armed.
        evictionHold.RegisterWorldServerInfo(info);
        SendPacketToClient(info);

        SetAllTaskProgress tasks = new();
        SendPacketToClient(tasks);

        InitialSetup setup = new();
        setup.ServerExpansionLevel = (byte)(LegacyVersion.ExpansionVersion - 1);
        SendPacketToClient(setup);

        // Proactively push corrected ItemEffect hotfixes for items whose modern
        // DB2 LegacySlotIndex doesn't match where the vanilla 1.12 server actually
        // places the use-spell (warlock healthstones currently — 5509-5513, 9421).
        foreach (var hotfix in GameData.PushKnownItemEffectFixes())
            SendPacketToClient(hotfix);

        // Clear any stale "is auto-repeating" flag the modern 1.14 client may have
        // entered the world with.
        var cancelStaleRepeat = new CancelAutoRepeat();
        cancelStaleRepeat.Guid = GetSession().GameState.CurrentPlayerGuid;
        SendPacketToClient(cancelStaleRepeat);
        Framework.Logging.Log.Event("ranged.auto_repeat.cleared_at_login", new
        {
            player_guid_low = GetSession().GameState.CurrentPlayerGuid.GetCounter(),
            map_id = verify.MapID,
        });

        LoadCUFProfiles cuf = new();
        cuf.Data = GetSession().AccountDataMgr.LoadCUFProfiles();
        SendPacketToClient(cuf);
    }

    [PacketHandler(Opcode.SMSG_CHARACTER_LOGIN_FAILED)]
    void HandleCharacterLoginFailed(WorldPacket packet)
    {
        CharacterLoginFailed failed = new CharacterLoginFailed();
        failed.Code = (Framework.Constants.LoginFailureReason)packet.ReadUInt8();
        SendPacketToClient(failed);

        GetSession().GameState.IsInWorld = false;

        // JimsProxy (camp stun lock, step 2): the login died — there is no world for
        // held control ops to land in. Discard rather than flush.
        var discardedOps = GetSession().GameState.PreCreateOpHold.ReleaseAll();
        if (discardedOps != null && discardedOps.Count > 0)
        {
            Framework.Logging.Log.Event("login.precreate_op_hold.discarded_login_failed", new
            {
                op_count = discardedOps.Count,
            });
        }
    }

    [PacketHandler(Opcode.SMSG_UPDATE_ACTION_BUTTONS)]
    void HandleUpdateActionButtons(WorldPacket packet)
    {
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_1_0_9767))
        {
            byte type = packet.ReadUInt8();
            if (type == 2)
                return;
        }

        List<int> buttons = new List<int>();

        int buttonCount = 120;
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_2_0_10192))
            buttonCount = 144;
        else if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            buttonCount = 132;

        for (int i = 0; i < buttonCount; i++)
        {
            int packed = packet.ReadInt32();
            buttons.Add(packed);
        }

        while (buttons.Count < 132)
            buttons.Add(0);

        GetSession().GameState.ActionButtons = buttons;
    }

    [PacketHandler(Opcode.SMSG_LOGOUT_RESPONSE)]
    void HandleLogoutResponse(WorldPacket packet)
    {
        LogoutResponse logout = new LogoutResponse();
        logout.LogoutResult = packet.ReadInt32();
        logout.Instant = packet.ReadBool();
        SendPacketToClient(logout);
    }

    // JimsProxy: how long to leave the InstanceSocket open after sending
    // SMSG_LOGOUT_COMPLETE before the proxy force-closes it as a safety net.
    // The 1.14 client flushes WTF (keybinds / macros / account / cache) as
    // part of its char-select transition; if we slam the TCP socket within
    // microseconds of LOGOUT_COMPLETE the client takes an error-disconnect
    // code path that skips the flush, wiping settings. Symptom is most
    // common on instant-logout flows (Exit Game, in-town logout) where
    // there's no 20s countdown to widen the window. A direct 1.12 client
    // ↔ 1.12 server connection never sees this because the legacy server
    // doesn't proactively kill the client socket on logout-complete; we
    // mirror that and let WoW close its end first. The safety-net timer
    // bounds how long a buggy / never-closing client can leak the socket.
    private const int LogoutCompleteSocketHoldMs = 3_000;
    private const int LogoutCompletePollIntervalMs = 100;

    [PacketHandler(Opcode.SMSG_LOGOUT_COMPLETE)]
    void HandleLogoutComplete(WorldPacket packet)
    {
        LogoutComplete logout = new LogoutComplete();
        SendPacketToClient(logout);

        // JimsProxy (issue #43): dispose the outgoing GameState's GCD hold timer before
        // replacing the reference. Otherwise a still-armed timer would fire into the fresh
        // GameState, leaking a ClientCastRequest into the new PendingNormalCasts and sending
        // a ghost CMSG_CAST_SPELL to the server after logout. Mirrors OnDisconnect.
        GetSession().GameState.CancelGcdHold();
        //MIRASU - capture quest item running totals before the GameState reset so they can be
        //MIRASU   restored on re-login (logout-to-charselect-relog flow). Must run BEFORE the
        //MIRASU   reassignment because we read CurrentPlayerGuid + QuestItemObjectiveProgress
        //MIRASU   off the outgoing GameState.
        GetSession().SnapshotQuestItemProgressForRestore();
        GetSession().FlushQuestItemProgressToDisk();
        GetSession().GameState = GameSessionData.CreateNewGameSessionData(GetSession(), GetSession().GameState);
        // Threat lists were keyed off the outgoing character's GUIDs; wipe so
        // the next character (or the same one re-logging in) starts clean.
        GetSession().ThreatTracker.Reset();

        // JimsProxy (logout-wtf-flush follow-up): mark the session so the next
        // CMSG_PLAYER_LOGIN tears down and recreates WorldClient. Twinstar
        // accepts a second CMSG_PLAYER_LOGIN on the existing world TCP (the
        // LOGIN_VERIFY_WORLD comes back fine) but then drops the connection
        // a few seconds into the new character's session, leaving
        // session.WorldClient null mid-game. The first observed symptom was
        // an NRE at ChatHandler.cs:227 the moment the player /said; the
        // second was WOW51900309 at "Enter World" if the legacy socket died
        // before HandlePlayerLogin could forward CMSG_PLAYER_LOGIN.
        //
        // We do NOT null WorldClient here: the modern client transitions to
        // char-select during the InstanceSocket hold below, and char-select
        // forwards CMSG_ENUM_CHARACTERS / CMSG_QUERY_PLAYER_NAME / etc.
        // through the same WorldClient. Nulling here means those queries
        // get silently dropped, the modern client never receives
        // SMSG_ENUM_CHARACTERS_RESULT, and after ~12s of waiting it sends
        // CMSG_LOG_DISCONNECT and quits to the login screen. Bundle
        // 20260505-130649 reproduced exactly that regression. The flag is
        // cleared in WorldSocket.HandlePlayerLogin after the recreate.
        GetSession().WorldClientNeedsRecreateOnNextLogin = true;
        GetSession().IsInCharacterSelect = true;
        Log.Event("session.logout_complete.worldclient_recreate_marked", new
        {
            had_world_client = GetSession().WorldClient != null,
            was_connected = GetSession().WorldClient?.IsConnected() ?? false,
            was_authenticated = GetSession().WorldClient?.IsAuthenticated() ?? false,
        });

        // JimsProxy WTF-flush fix: capture the InstanceSocket reference and
        // hand it to a delayed safety-net close. Drop the session's reference
        // immediately so any subsequent send-on-this-socket path nulls out
        // cleanly via the existing send-on-closed handling. Do NOT call
        // CloseSocket() synchronously -- the modern client's WTF flush is
        // gated on a clean socket lifetime through the char-select transition.
        var lingeringSocket = GetSession().InstanceSocket;
        GetSession().InstanceSocket = null!;
        GetSession().LingeringInstanceSocket = lingeringSocket;
        var holdStart = DateTime.UtcNow;
        Log.Event("session.logout_complete.socket_hold_started", new
        {
            hold_ms = LogoutCompleteSocketHoldMs,
            poll_interval_ms = LogoutCompletePollIntervalMs,
        });
        // Poll the socket so the JSONL captures *when* the client closed
        // its end (the WTF flush gate). On fast paths (Exit Game / in-town
        // instant logout) we expect this to land well under 3s; on the
        // 20s-countdown path the client may already have closed by the
        // time LOGOUT_COMPLETE arrives. If 3s elapses without the client
        // closing, the safety net fires and the same elapsed_ms tells us
        // the buffer was actually load-bearing this session.
        System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                while ((DateTime.UtcNow - holdStart).TotalMilliseconds < LogoutCompleteSocketHoldMs)
                {
                    if (lingeringSocket == null || !lingeringSocket.IsOpen())
                    {
                        GetSession().LingeringInstanceSocket = null;
                        var elapsed = (long)(DateTime.UtcNow - holdStart).TotalMilliseconds;
                        Log.Event("session.logout_complete.client_closed_first", new
                        {
                            elapsed_ms = elapsed,
                        });
                        return;
                    }
                    await System.Threading.Tasks.Task.Delay(LogoutCompletePollIntervalMs);
                }
                // 3s elapsed and the client still hasn't closed -- safety net.
                if (lingeringSocket != null && lingeringSocket.IsOpen())
                {
                    lingeringSocket.CloseSocket();
                    GetSession().LingeringInstanceSocket = null;
                    Log.Event("session.logout_complete.safety_net_closed", new
                    {
                        elapsed_ms = LogoutCompleteSocketHoldMs,
                    });
                }
                else
                {
                    // Tight race: client closed between the last poll and the
                    // window expiring. Treat as client-closed-first.
                    Log.Event("session.logout_complete.client_closed_first", new
                    {
                        elapsed_ms = LogoutCompleteSocketHoldMs,
                        late_race = true,
                    });
                }
            }
            catch (Exception ex)
            {
                Log.Event("session.logout_complete.safety_net_error", new { message = ex.Message });
            }
        });
    }

    [PacketHandler(Opcode.SMSG_LOGOUT_CANCEL_ACK)]
    void HandleLogoutCancelAck(WorldPacket packet)
    {
        GetSession().ClearLogoutIntentional();
        // JimsProxy (stuck-logout-stun): this ack answers OUR synthesized CMSG_LOGOUT_CANCEL —
        // the modern client never asked to cancel a logout, so don't surface the unsolicited ack.
        if (GetSession().GameState.AwaitingSynthLogoutCancelAck)
        {
            GetSession().GameState.AwaitingSynthLogoutCancelAck = false;
            Log.Event("login.stuck_stun.cancel_ack", null);
            return;
        }
        LogoutCancelAck logout = new LogoutCancelAck();
        SendPacketToClient(logout);
    }

    [PacketHandler(Opcode.SMSG_LOG_XP_GAIN)]
    void HandleLogXPGain(WorldPacket packet)
    {
        LogXPGain log = new();
        log.Victim = packet.ReadGuid().To128(GetSession().GameState);
        log.Original = packet.ReadInt32();
        log.Reason = (PlayerLogXPReason)packet.ReadUInt8();
        if (log.Reason == PlayerLogXPReason.Kill)
        {
            log.Amount = packet.ReadInt32();
            log.GroupBonus = packet.ReadFloat();
        }
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_4_0_8089) && packet.CanRead())
            log.RAFBonus = packet.ReadUInt8();
        SendPacketToClient(log);
    }

    [PacketHandler(Opcode.SMSG_PLAYED_TIME)]
    void HandlePlayedTime(WorldPacket packet)
    {
        PlayedTime played = new();
        played.TotalTime = packet.ReadUInt32();
        played.LevelTime = packet.ReadUInt32();
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            played.TriggerEvent = packet.ReadBool();
        else
            played.TriggerEvent = GetSession().GameState.ShowPlayedTime;
        SendPacketToClient(played);
    }

    [PacketHandler(Opcode.SMSG_LEVEL_UP_INFO)]
    void HandleLevelUpInfo(WorldPacket packet)
    {
        LevelUpInfo info = new LevelUpInfo();
        info.Level = packet.ReadInt32();
        info.HealthDelta = packet.ReadInt32();

        for (var i = 0; i < LegacyVersion.GetPowersCount(); i++)
            info.PowerDelta[i] = packet.ReadInt32();

        for (var i = 0; i < 5; i++)
            info.StatDelta[i] = packet.ReadInt32();

        SendPacketToClient(info);
    }

    [PacketHandler(Opcode.SMSG_UPDATE_COMBO_POINTS)]
    void HandleUpdateComboPoints(WorldPacket packet)
    {
        ObjectUpdate updateData = new ObjectUpdate(GetSession().GameState.CurrentPlayerGuid, UpdateTypeModern.Values, GetSession());
        WowGuid128 comboTarget = packet.ReadPackedGuid().To128(GetSession().GameState);
        updateData.ActivePlayerData.ComboTarget = comboTarget;
        byte comboPoints = packet.ReadUInt8();
        sbyte powerSlot = ClassPowerTypes.GetPowerSlotForClass(GetSession().GameState.GetUnitClass(GetSession().GameState.CurrentPlayerGuid), PowerType.ComboPoints);
        if (powerSlot >= 0)
            updateData.UnitData.Power[powerSlot] = comboPoints;

        // JimsProxy (Rupture-DoT-Lingering-Icon): cache CP + target so the CMSG_CAST_SPELL
        // handler can snapshot the value before the server consumes it on the next finisher.
        GetSession().GameState.CurrentComboPoints = comboPoints;
        GetSession().GameState.CurrentComboTarget = comboTarget;

        UpdateObject updatePacket = new UpdateObject(GetSession().GameState);
        updatePacket.ObjectUpdates.Add(updateData);
        SendPacketToClient(updatePacket);
    }

    [PacketHandler(Opcode.SMSG_INSPECT_RESULT)]
    [PacketHandler(Opcode.SMSG_INSPECT_TALENT)]
    void HandleInspectResult(WorldPacket packet)
    {
        InspectResult inspect = new InspectResult();
        if (packet.GetUniversalOpcode(false) == Opcode.SMSG_INSPECT_RESULT)
            inspect.DisplayInfo.GUID = packet.ReadGuid().To128(GetSession().GameState);
        else
            inspect.DisplayInfo.GUID = packet.ReadPackedGuid().To128(GetSession().GameState);

        PlayerCache? cache;
        if (!GetSession().GameState.CachedPlayers.TryGetValue(inspect.DisplayInfo.GUID, out cache) || cache == null)
            return;

        inspect.DisplayInfo.Name = cache.Name ?? string.Empty;
        inspect.DisplayInfo.ClassId = cache.ClassId;
        inspect.DisplayInfo.RaceId = cache.RaceId;
        inspect.DisplayInfo.SexId = cache.SexId;

        var updates = GetSession().GameState.GetCachedObjectFieldsLegacy(inspect.DisplayInfo.GUID);
        if (updates != null)
        {
            int PLAYER_VISIBLE_ITEM_1_0 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_VISIBLE_ITEM_1_0);
            if (PLAYER_VISIBLE_ITEM_1_0 >= 0) // vanilla and tbc
            {
                byte offset = (byte)(LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180) ? 16 : 12);
                for (byte i = 0; i < 19; i++)
                {
                    if (updates.ContainsKey(PLAYER_VISIBLE_ITEM_1_0 + i * offset))
                    {
                        uint rawItemValue = updates[PLAYER_VISIBLE_ITEM_1_0 + i * offset].UInt32Value;
                        if (rawItemValue != 0)
                        {
                            // Vanilla packs Item ID (lower 16 bits) and Enchant ID (upper 16 bits)
                            uint realItemId = rawItemValue & 0xFFFF;
                            uint packedEnchantId = (rawItemValue >> 16) & 0xFFFF;

                            InspectItemData itemData = new InspectItemData();
                            itemData.Index = i;
                            itemData.Item.ItemID = realItemId;

                            // PLAYER_VISIBLE_ITEM_X_PROPERTIES holds the random property/suffix ID
                            // (signed int32 stored in uint32 — negative = ItemRandomSuffix.dbc, positive = ItemRandomProperties.dbc).
                            // Without it, green "of the Bear/Owl/..." gear renders without its suffix on inspect.
                            int propertiesIndex = PLAYER_VISIBLE_ITEM_1_0 + (offset - 4) + i * offset;
                            if (updates.ContainsKey(propertiesIndex))
                                itemData.Item.RandomPropertiesID = updates[propertiesIndex].UInt32Value;

                            uint finalEnchantId = packedEnchantId;
                            if (finalEnchantId == 0 &&
                                GetSession().GameState.CachedPlayerEnchants.TryGetValue(inspect.DisplayInfo.GUID, out var cachedEnchants))
                            {
                                finalEnchantId = cachedEnchants[i];
                            }

                            if (finalEnchantId != 0)
                                itemData.Enchants.Add(new InspectEnchantData(finalEnchantId, 0));

                            // The temporary enchant (a poison, an oil, a sharpening stone) is the
                            // visible item's third field. It goes in as enchant 1, beside the
                            // permanent one at 0. It was left out, so an inspected weapon showed
                            // its permanent enchant only.
                            int tempEnchantIndex = PLAYER_VISIBLE_ITEM_1_0 + 2 + i * offset;
                            uint tempEnchantId = updates.ContainsKey(tempEnchantIndex) ? updates[tempEnchantIndex].UInt32Value : 0;
                            if (tempEnchantId != 0)
                                itemData.Enchants.Add(new InspectEnchantData(tempEnchantId, 1));

                            Log.Event("inspect.item", new
                            {
                                target = inspect.DisplayInfo.GUID.ToString(),
                                slot = i,
                                item_id = realItemId,
                                random_property_id = (int)itemData.Item.RandomPropertiesID,
                                enchant = finalEnchantId,
                                temp_enchant = tempEnchantId
                            });

                            inspect.DisplayInfo.Items.Add(itemData);
                        }
                    }
                }
            }
            int PLAYER_VISIBLE_ITEM_1_ENTRYID = LegacyVersion.GetUpdateField(PlayerField.PLAYER_VISIBLE_ITEM_1_ENTRYID);
            if (PLAYER_VISIBLE_ITEM_1_ENTRYID >= 0) // wotlk
            {
                int offset = 2;
                for (byte i = 0; i < 19; i++)
                {
                    if (updates.ContainsKey(PLAYER_VISIBLE_ITEM_1_ENTRYID + i * offset))
                    {
                        uint itemId = updates[PLAYER_VISIBLE_ITEM_1_ENTRYID + i * offset].UInt32Value;
                        if (itemId != 0)
                        {
                            InspectItemData itemData = new InspectItemData();
                            itemData.Index = i;
                            itemData.Item.ItemID = itemId;
                            inspect.DisplayInfo.Items.Add(itemData);
                        }
                    }
                }
            }
            int PLAYER_GUILDID = LegacyVersion.GetUpdateField(PlayerField.PLAYER_GUILDID);
            if (PLAYER_GUILDID >= 0 && updates.ContainsKey(PLAYER_GUILDID))
            {
                inspect.GuildData = new InspectGuildData();
                inspect.GuildData.GuildGUID = WowGuid128.Create(HighGuidType703.Guild, updates[PLAYER_GUILDID].UInt32Value);
            }
            int PLAYER_FIELD_BYTES = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_BYTES);
            if (PLAYER_FIELD_BYTES >= 0 && updates.ContainsKey(PLAYER_FIELD_BYTES))
            {
                inspect.LifetimeMaxRank = (byte)((updates[PLAYER_FIELD_BYTES].UInt32Value >> 24) & 0xFF);
            }
        }

        // TODO: format seems to be different in new client
        if (packet.GetUniversalOpcode(false) == Opcode.SMSG_INSPECT_TALENT)
        {
            uint talentsCount = packet.ReadUInt32();
            for (uint i = 0; i < talentsCount; i++)
            {
                byte talent = packet.ReadUInt8();
                if (i < 25)
                    inspect.Talents.Add(talent);
            }
        }

        SendPacketToClient(inspect);
    }

    [PacketHandler(Opcode.MSG_INSPECT_HONOR_STATS, ClientVersionBuild.Zero, ClientVersionBuild.V2_0_1_6180)]
    void HandleInspectHonorStatsVanilla(WorldPacket packet)
    {
        WowGuid128 playerGuid = packet.ReadGuid().To128(GetSession().GameState);
        byte lifetimeHighestRank = packet.ReadUInt8();
        ushort todayHonorableKills = packet.ReadUInt16();
        ushort todayDishonorableKills = packet.ReadUInt16();
        ushort yesterdayHonorableKills = packet.ReadUInt16();
        ushort yesterdayDishonorableKills = packet.ReadUInt16();
        ushort lastWeekHonorableKills = packet.ReadUInt16();
        ushort lastWeekDishonorableKills = packet.ReadUInt16();
        ushort thisWeekHonorableKills = packet.ReadUInt16();
        ushort thisWeekDishonorableKills = packet.ReadUInt16();
        uint lifetimeHonorableKills = packet.ReadUInt32();
        uint lifetimeDishonorableKills = packet.ReadUInt32();
        uint yesterdayHonor = packet.ReadUInt32();
        uint lastWeekHonor = packet.ReadUInt32();
        uint thisWeekHonor = packet.ReadUInt32();
        uint standing = packet.ReadUInt32();
        byte rankProgress = packet.ReadUInt8();

        if (ModernVersion.ExpansionVersion == 1)
        {
            InspectHonorStatsResultClassic inspect = new InspectHonorStatsResultClassic();
            inspect.PlayerGUID = playerGuid;
            inspect.LifetimeHighestRank = lifetimeHighestRank;
            inspect.TodayHonorableKills = todayHonorableKills;
            inspect.TodayDishonorableKills = todayDishonorableKills;
            inspect.YesterdayHonorableKills = yesterdayHonorableKills;
            inspect.YesterdayDishonorableKills = yesterdayDishonorableKills;
            inspect.LastWeekHonorableKills = lastWeekHonorableKills;
            inspect.LastWeekDishonorableKills = lastWeekDishonorableKills;
            inspect.ThisWeekHonorableKills = thisWeekHonorableKills;
            inspect.ThisWeekDishonorableKills = thisWeekDishonorableKills;
            inspect.LifetimeHonorableKills = lifetimeHonorableKills;
            inspect.LifetimeDishonorableKills = lifetimeDishonorableKills;
            inspect.YesterdayHonor = yesterdayHonor;
            inspect.LastWeekHonor = lastWeekHonor;
            inspect.ThisWeekHonor = thisWeekHonor;
            inspect.Standing = standing;
            inspect.RankProgress = rankProgress;
            SendPacketToClient(inspect);
        }
        else
        {
            InspectHonorStatsResultTBC inspect = new InspectHonorStatsResultTBC();
            inspect.PlayerGUID = playerGuid;
            inspect.LifetimeHighestRank = lifetimeHighestRank;
            inspect.YesterdayHonorableKills = yesterdayHonorableKills;
            inspect.LifetimeHonorableKills = (ushort)lifetimeHonorableKills;
            SendPacketToClient(inspect);
        }
    }

    [PacketHandler(Opcode.MSG_INSPECT_HONOR_STATS, ClientVersionBuild.V2_0_1_6180)]
    void HandleInspectHonorStatsTBC(WorldPacket packet)
    {
        WowGuid128 playerGuid = packet.ReadGuid().To128(GetSession().GameState);
        byte lifetimeHighestRank = packet.ReadUInt8();
        ushort todayHonorableKills = packet.ReadUInt16();
        ushort yesterdayHonorableKills = packet.ReadUInt16();
        uint todayHonor = packet.ReadUInt32();
        uint yesterdayHonor = packet.ReadUInt32();
        uint lifetimeHonorableKills = packet.ReadUInt32();

        if (ModernVersion.ExpansionVersion == 1)
        {
            InspectHonorStatsResultClassic inspect = new InspectHonorStatsResultClassic();
            inspect.PlayerGUID = playerGuid;
            inspect.LifetimeHighestRank = lifetimeHighestRank;
            inspect.TodayHonorableKills = todayHonorableKills;
            inspect.YesterdayHonorableKills = yesterdayHonorableKills;
            inspect.LifetimeHonorableKills = lifetimeHonorableKills;
            inspect.YesterdayHonor = yesterdayHonor;
            inspect.LastWeekHonor = todayHonor;
            SendPacketToClient(inspect);
        }
        else
        {
            InspectHonorStatsResultTBC inspect = new InspectHonorStatsResultTBC();
            inspect.PlayerGUID = playerGuid;
            inspect.LifetimeHighestRank = lifetimeHighestRank;
            inspect.YesterdayHonorableKills = yesterdayHonorableKills;
            inspect.LifetimeHonorableKills = (ushort)lifetimeHonorableKills;
            SendPacketToClient(inspect);
        }
    }

    [PacketHandler(Opcode.MSG_INSPECT_ARENA_TEAMS)]
    void HandleInspectArenaTeams(WorldPacket packet)
    {
        InspectPvP inspect = new InspectPvP();
        inspect.PlayerGUID = packet.ReadGuid().To128(GetSession().GameState);
        ArenaTeamInspectData team = new ArenaTeamInspectData();
        byte slot = packet.ReadUInt8();
        uint teamId = packet.ReadUInt32();
        team.TeamGuid = WowGuid128.Create(HighGuidType703.ArenaTeam, teamId);
        team.TeamRating = packet.ReadInt32();
        team.TeamGamesPlayed = packet.ReadInt32();
        team.TeamGamesWon = packet.ReadInt32();
        team.PersonalGamesPlayed = packet.ReadInt32();
        team.PersonalRating = packet.ReadInt32();
        GetSession().GameState.StoreArenaTeamDataForPlayer(inspect.PlayerGUID, slot, team);
        for (byte i = 0; i < ArenaTeamConst.MaxArenaSlot; i++)
            inspect.ArenaTeams.Add(GetSession().GameState.GetArenaTeamDataForPlayer(inspect.PlayerGUID, slot));
        SendPacketToClient(inspect);
    }

    [PacketHandler(Opcode.SMSG_CHARACTER_RENAME_RESULT)]
    void HandleCharacterRenameResult(WorldPacket packet)
    {
        byte result = packet.ReadUInt8();

        CharacterRenameResult rename = new();
        rename.Result = ModernVersion.ConvertResponseCodesValue(result);
        if (rename.Result == (byte)Enums.V1_12_1_5875.ResponseCodes.Success)
        {
            rename.Guid = packet.ReadGuid().To128(GetSession().GameState);
            rename.Name = packet.ReadCString();
        }
        SendPacketToClient(rename);
    }
}
