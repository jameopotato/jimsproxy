using Framework.Logging;
using HermesProxy.Enums;
using HermesProxy.World.Enums;
using HermesProxy.World.Objects;
using HermesProxy.World.Server.Packets;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace HermesProxy.World.Server;

public partial class WorldSocket
{
    // Handlers for CMSG opcodes coming from the modern client
    [PacketHandler(Opcode.CMSG_CHAT_JOIN_CHANNEL)]
    void HandleChatJoinChannel(JoinChannel join)
    {
        if (GetSession().WorldClient != null)
            GetSession().WorldClient!.SendChatJoinChannel(join.ChatChannelId, join.ChannelName, join.Password);
    }

    [PacketHandler(Opcode.CMSG_CHAT_LEAVE_CHANNEL)]
    void HandleChatLeaveChannel(LeaveChannel leave)
    {
        if (GetSession().WorldClient != null)
        {
            GetSession().GameState.LeftChannelName = leave.ChannelName;
            GetSession().WorldClient!.SendChatLeaveChannel(leave.ZoneChannelID, leave.ChannelName);
        }
    }

    [PacketHandler(Opcode.CMSG_CHAT_CHANNEL_OWNER)]
    [PacketHandler(Opcode.CMSG_CHAT_CHANNEL_ANNOUNCEMENTS)]

    void HandleChatChannelCommand(ChannelCommand command)
    {
        WorldPacket packet = new WorldPacket(command.GetUniversalOpcode());
        packet.WriteCString(command.ChannelName);
        SendPacketToServer(packet);
    }

    [PacketHandler(Opcode.CMSG_CHAT_CHANNEL_LIST)]
    void HandleChatChannelList(ChannelCommand command)
    {
        WorldPacket packet = new WorldPacket(Opcode.CMSG_CHAT_CHANNEL_LIST);
        packet.WriteCString(command.ChannelName);
        SendPacketToServer(packet);
        GetSession().GameState.ChannelDisplayList = false;
    }

    [PacketHandler(Opcode.CMSG_CHAT_CHANNEL_DISPLAY_LIST)]
    void HandleChatChannelDisplayList(ChannelCommand command)
    {
        if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            WorldPacket packet = new WorldPacket(Opcode.CMSG_CHAT_CHANNEL_LIST);
            packet.WriteCString(command.ChannelName);
            SendPacketToServer(packet);
        }
        else
        {
            WorldPacket packet = new WorldPacket(Opcode.CMSG_CHAT_CHANNEL_DISPLAY_LIST);
            packet.WriteCString(command.ChannelName);
            SendPacketToServer(packet);
        }
        GetSession().GameState.ChannelDisplayList = true;
    }

    [PacketHandler(Opcode.CMSG_CHAT_CHANNEL_DECLINE_INVITE)]
    void HandleChatChannelDeclineInvite(ChannelCommand command)
    {
        if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
            return;

        WorldPacket packet = new WorldPacket(Opcode.CMSG_CHAT_CHANNEL_DECLINE_INVITE);
        packet.WriteCString(command.ChannelName);
        SendPacketToServer(packet);
    }

    [PacketHandler(Opcode.CMSG_CHAT_MESSAGE_AFK)]
    void HandleChatMessageAFK(ChatMessageAFK afk)
    {
        var toBeSentTextParts = ConvertTextMessageIntoMaxLengthParts(afk.Text);
        if (toBeSentTextParts.Count < 1)
            return;

        var worldClient = GetSession().WorldClient;
        if (worldClient == null)
            return;

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            worldClient.SendMessageChatWotLK(ChatMessageTypeWotLK.Afk, 0, toBeSentTextParts[0], "", "");
        else
            worldClient.SendMessageChatVanilla(ChatMessageTypeVanilla.Afk, 0, toBeSentTextParts[0], "", "");
    }

    [PacketHandler(Opcode.CMSG_CHAT_MESSAGE_DND)]
    void HandleChatMessageDND(ChatMessageDND dnd)
    {
        var toBeSentTextParts = ConvertTextMessageIntoMaxLengthParts(dnd.Text);
        if (toBeSentTextParts.Count < 1)
            return;

        var worldClient = GetSession().WorldClient;
        if (worldClient == null)
            return;

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            worldClient.SendMessageChatWotLK(ChatMessageTypeWotLK.Dnd, 0, toBeSentTextParts[0], "", "");
        else
            worldClient.SendMessageChatVanilla(ChatMessageTypeVanilla.Dnd, 0, toBeSentTextParts[0], "", "");
    }

    [PacketHandler(Opcode.CMSG_CHAT_MESSAGE_CHANNEL)]
    void HandleChatMessageChannel(ChatMessageChannel channel)
    {
        var worldClient = GetSession().WorldClient;
        if (worldClient == null)
            return;

        var toBeSentTextParts = ConvertTextMessageIntoMaxLengthParts(channel.Text);
        foreach (string text in toBeSentTextParts)
        {
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                worldClient.SendMessageChatWotLK(ChatMessageTypeWotLK.Channel, channel.Language, text, channel.Target, "");
            else
                worldClient.SendMessageChatVanilla(ChatMessageTypeVanilla.Channel, channel.Language, text, channel.Target, "");
        }
    }

    [PacketHandler(Opcode.CMSG_CHAT_MESSAGE_WHISPER)]
    void HandleChatMessageWhisper(ChatMessageWhisper whisper)
    {
        var worldClient = GetSession().WorldClient;
        if (worldClient == null)
            return;

        var toBeSentTextParts = ConvertTextMessageIntoMaxLengthParts(whisper.Text);
        foreach (string text in toBeSentTextParts)
        {
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                worldClient.SendMessageChatWotLK(ChatMessageTypeWotLK.Whisper, whisper.Language, text, "", whisper.Target);
            else
                worldClient.SendMessageChatVanilla(ChatMessageTypeVanilla.Whisper, whisper.Language, text, "", whisper.Target);
        }
    }

    [PacketHandler(Opcode.CMSG_CHAT_MESSAGE_EMOTE)]
    void HandleChatMessageEmote(ChatMessageEmote emote)
    {
        var toBeSentTextParts = ConvertTextMessageIntoMaxLengthParts(emote.Text);
        if (toBeSentTextParts.Count < 1)
            return;

        var worldClient = GetSession().WorldClient;
        if (worldClient == null)
            return;

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            worldClient.SendMessageChatWotLK(ChatMessageTypeWotLK.Emote, 0, toBeSentTextParts[0], "", "");
        else
            worldClient.SendMessageChatVanilla(ChatMessageTypeVanilla.Emote, 0, toBeSentTextParts[0], "", "");
    }

    [PacketHandler(Opcode.CMSG_CHAT_MESSAGE_GUILD)]
    [PacketHandler(Opcode.CMSG_CHAT_MESSAGE_OFFICER)]
    [PacketHandler(Opcode.CMSG_CHAT_MESSAGE_PARTY)]
    [PacketHandler(Opcode.CMSG_CHAT_MESSAGE_RAID)]
    [PacketHandler(Opcode.CMSG_CHAT_MESSAGE_RAID_WARNING)]
    [PacketHandler(Opcode.CMSG_CHAT_MESSAGE_SAY)]
    [PacketHandler(Opcode.CMSG_CHAT_MESSAGE_YELL)]
    [PacketHandler(Opcode.CMSG_CHAT_MESSAGE_INSTANCE_CHAT)]
    void HandleChatMessage(ChatMessage packet)
    {
        // JimsProxy threat-translation Phase 1 smoke test. The 1.12 vanilla server
        // does not broadcast threat data; we plan to calculate threat client-side
        // (port of LibThreatClassic2) and synthesize SMSG_THREAT_UPDATE for the
        // modern client. Before committing to the full engine port, prove the
        // client accepts synthesized threat opcodes by firing a hardcoded threat
        // value when the player /says one of these debug commands:
        //   "jpthreattest"  -> emit SMSG_THREAT_UPDATE on current target
        //   "jpthreatclear" -> emit SMSG_THREAT_CLEAR  on current target
        // Doesn't forward the chat to the legacy server. Drop these handlers
        // (and the SMSG packet writers stay) once the engine port lands.
        string chatText = packet.Text ?? string.Empty;
        string trimmed = chatText.Trim();
        if (trimmed.Equals("jpthreattest", StringComparison.OrdinalIgnoreCase))
        {
            FireThreatSmokeTest(clear: false);
            return;
        }
        if (trimmed.Equals("jpthreatclear", StringComparison.OrdinalIgnoreCase))
        {
            FireThreatSmokeTest(clear: true);
            return;
        }

        ChatMessageTypeModern type;

        switch (packet.GetUniversalOpcode())
        {
            case Opcode.CMSG_CHAT_MESSAGE_SAY:
                type = ChatMessageTypeModern.Say;
                break;
            case Opcode.CMSG_CHAT_MESSAGE_YELL:
                type = ChatMessageTypeModern.Yell;
                break;
            case Opcode.CMSG_CHAT_MESSAGE_GUILD:
                type = ChatMessageTypeModern.Guild;
                break;
            case Opcode.CMSG_CHAT_MESSAGE_OFFICER:
                type = ChatMessageTypeModern.Officer;
                break;
            case Opcode.CMSG_CHAT_MESSAGE_PARTY:
                type = ChatMessageTypeModern.Party;
                break;
            case Opcode.CMSG_CHAT_MESSAGE_RAID:
                type = ChatMessageTypeModern.Raid;
                break;
            case Opcode.CMSG_CHAT_MESSAGE_RAID_WARNING:
                type = ChatMessageTypeModern.RaidWarning;
                break;
            case Opcode.CMSG_CHAT_MESSAGE_INSTANCE_CHAT:
                if (GetSession().GameState.IsInBattleground())
                    type = ChatMessageTypeModern.Battleground;
                else
                    type = ChatMessageTypeModern.Party;
                break;
            default:
                Log.Print(LogType.Error, $"HandleMessagechatOpcode : Unknown chat opcode ({packet.GetOpcode()})");
                return;
        }

        var worldClient = GetSession().WorldClient;
        if (worldClient == null)
            return;

        var toBeSentTextParts = ConvertTextMessageIntoMaxLengthParts(chatText);
        foreach (string text in toBeSentTextParts)
        {
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            {
                ChatMessageTypeWotLK chatMsg = type.CastEnum<ChatMessageTypeWotLK>();
                worldClient.SendMessageChatWotLK(chatMsg, packet.Language, text, "", "");
            }
            else
            {
                ChatMessageTypeVanilla chatMsg = type.CastEnum<ChatMessageTypeVanilla>();
                worldClient.SendMessageChatVanilla(chatMsg, packet.Language, text, "", "");
            }
        }
    }

    [PacketHandler(Opcode.CMSG_CHAT_ADDON_MESSAGE)]
    void HandleAddonMessage(ChatAddonMessage packet)
    {
        if (packet.Params.Prefix == "JP")
        {
            HandleJimsPlusSideband(packet.Params.Text);
            return;
        }

        uint language = (uint)Language.Addon;
        string prefix = packet.Params.Prefix;
        string body = packet.Params.Text;

        // JimsProxy HealComm bridge: rewrite outbound LibHealComm-4.0 addon
        // messages into HealComm-1.0 wire format so 1.12-native Luna users
        // in the same raid see our heal predictions on their unit frames.
        GetSession().HealCommBridge.TryTranslateOutboundAddon(ref prefix, ref body);

        // JimsProxy PallyPower: rewrite outbound PLPWR class/skill fields from
        // modern numbering to legacy. Pass-through for non-PallyPower prefixes.
        body = AddonInteropTranslator.TranslateOutbound(prefix, body);

        // JimsProxy KTM threat bridge: when our threat engine is active, replace
        // the local client's outbound KTM (KLHTM) "t <n>" broadcast with our
        // computed threat so 1.12 KLHThreatMeter raiders see our number, not the
        // addon's LTC2 estimate. Only compute our threat for KLHTM traffic; every
        // other addon prefix skips the lookup and passes straight through.
        if (prefix == KtmThreatBridge.KtmPrefix)
        {
            // The local client is sending its own KLHTM → note it so our origination
            // suppresses (that rewritten stream already carries our number), then
            // rewrite the addon's value to ours.
            GetSession().KtmThreatOriginator.NoteClientKtmActivity();
            body = KtmThreatBridge.RewriteOutbound(prefix, body, GetSession().ThreatTracker.GetKtmBroadcastThreat());
        }

        if (string.IsNullOrEmpty(body)) return;
        string text = prefix + '\t' + body;

        var worldClient = GetSession().WorldClient;
        if (worldClient == null)
            return;

        // JimsProxy (addon say/yell carrier): a say or yell addon message forwarded as 1.12 chat
        // makes every 1.12 client in range play the shout or talk animation on this player (see
        // World/AddonSayYellCarrier.cs). Send it on the proxy-only channel with the type and this
        // player's position; the receiving proxies re-deliver it as say or yell within range.
        // AddonSayYellCarrier=false in HermesProxy.config restores the forward as 1.12 chat.
        if (Framework.Settings.AddonSayYellCarrier && AddonSayYellCarrier.IsCarrierType(packet.Params.Type))
        {
            var state = GetSession().GameState;
            bool yell = packet.Params.Type == ChatMessageTypeModern.Yell;
            string carried = AddonSayYellCarrier.Encode(yell, state.CurrentMapId ?? 0, state.OwnPosition.X, state.OwnPosition.Y, prefix, body);
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                worldClient.SendMessageChatWotLK(ChatMessageTypeWotLK.Channel, language, carried, AddonSayYellCarrier.ChannelName, "");
            else
                worldClient.SendMessageChatVanilla(ChatMessageTypeVanilla.Channel, language, carried, AddonSayYellCarrier.ChannelName, "");
            // Per addon message: DebugOutput only.
            if (Framework.Settings.DebugOutput)
                Log.Event("addon.say_yell.carried", new
                {
                    type = yell ? "YELL" : "SAY",
                    prefix,
                    length = carried.Length,
                    has_position = state.HasOwnPosition,
                });
            return;
        }

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            ChatMessageTypeWotLK chatMsg = packet.Params.Type.CastEnum<ChatMessageTypeWotLK>();
            worldClient.SendMessageChatWotLK(chatMsg, language, text, "", "");
        }
        else
        {
            ChatMessageTypeVanilla chatMsg = packet.Params.Type.CastEnum<ChatMessageTypeVanilla>();
            worldClient.SendMessageChatVanilla(chatMsg, language, text, "", "");
        }
    }

    [PacketHandler(Opcode.CMSG_CHAT_ADDON_MESSAGE_TARGETED)]
    void HandleAddonMessageTargeted(ChatAddonMessageTargeted packet)
    {
        if (packet.Params.Prefix == "JP")
        {
            HandleJimsPlusSideband(packet.Params.Text);
            return;
        }

        uint language = (uint)Language.Addon;
        string prefix = packet.Params.Prefix;
        string body = packet.Params.Text;

        // JimsProxy HealComm bridge: see HandleAddonMessage above.
        GetSession().HealCommBridge.TryTranslateOutboundAddon(ref prefix, ref body);

        // JimsProxy PallyPower: see HandleAddonMessage above.
        body = AddonInteropTranslator.TranslateOutbound(prefix, body);

        // JimsProxy KTM threat bridge: see HandleAddonMessage above.
        if (prefix == KtmThreatBridge.KtmPrefix)
        {
            // The local client is sending its own KLHTM → note it so our origination
            // suppresses (that rewritten stream already carries our number), then
            // rewrite the addon's value to ours.
            GetSession().KtmThreatOriginator.NoteClientKtmActivity();
            body = KtmThreatBridge.RewriteOutbound(prefix, body, GetSession().ThreatTracker.GetKtmBroadcastThreat());
        }

        if (string.IsNullOrEmpty(body)) return;
        string text = prefix + '\t' + body;
        string channelName = packet.ChannelGuid.IsEmpty() ? "" :
            GetSession().GameState.GetChannelName((int)packet.ChannelGuid.GetCounter());

        var worldClient = GetSession().WorldClient;
        if (worldClient == null)
            return;

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            ChatMessageTypeWotLK chatMsg = packet.Params.Type.CastEnum<ChatMessageTypeWotLK>();
            worldClient.SendMessageChatWotLK(chatMsg, language, text, channelName, packet.Target);
        }
        else
        {
            ChatMessageTypeVanilla chatMsg = packet.Params.Type.CastEnum<ChatMessageTypeVanilla>();
            worldClient.SendMessageChatVanilla(chatMsg, language, text, channelName, packet.Target);
        }
    }

    const int TEXTEMOTE_SPIT = 89;

    [PacketHandler(Opcode.CMSG_SEND_TEXT_EMOTE)]
    void HandleSendTextEmote(CTextEmote emote)
    {
        // JimsProxy (#244): vanilla HandleTextEmoteOpcode interrupts channels
        // and strips auras flagged ANIM_CANCELS for every anim-bearing text
        // emote (vmangos ChatHandler.cpp — only sleep/sit/kneel/none are
        // exempt). The 1.14 client happily sends /clap mid-channel; forwarding
        // it cancels bandage-class channels on Kronos (wire-verified: channel
        // dies one RTT after the emote). Drop text emotes while our channel
        // window is open — the proxy can't tell anim-bearing from chat-only
        // (no EmotesText anim mapping loaded), and a few seconds of silence
        // beats a canceled channel. NOTE: silently DROPPED, not queued — the
        // emote never fires, even after the channel ends. Whether true 1.14
        // behavior wants queue-and-release instead is an open question on
        // #244 (awaiting a Blizzard Classic Era test); revisit if answered.
        if (GetSession().GameState.IsLocalChannelWindowOpen())
        {
            Log.Event("emote.text.dropped_channeling", new
            {
                text_emote_id = emote.EmoteID,
                channel_spell = GetSession().GameState.LocalChannelSpellId,
            });
            return;
        }

        var target = emote.Target;

        if (emote.EmoteID == TEXTEMOTE_SPIT && target.IsEmpty())
        {
            var selection = GetSession().GameState.CurrentSelection;
            if (!selection.IsEmpty())
                target = selection;
        }

        WorldPacket packet = new WorldPacket(Opcode.CMSG_SEND_TEXT_EMOTE);
        packet.WriteInt32(emote.EmoteID);
        packet.WriteInt32(emote.SoundIndex);
        packet.WriteGuid(target.To64());
        SendPacketToServer(packet);
    }

    [PacketHandler(Opcode.CMSG_CHAT_REGISTER_ADDON_PREFIXES)]
    void HandleChatRegisterAddonPrefixes(ChatRegisterAddonPrefixes addons)
    {
        foreach (var prefix in addons.Prefixes)
            GetSession().GameState.AddonPrefixes.Add(prefix);
    }

    [PacketHandler(Opcode.CMSG_CHAT_UNREGISTER_ALL_ADDON_PREFIXES)]
    void HandleChatUnregisterAllAddonPrefixes(EmptyClientPacket addons)
    {
        GetSession().GameState.AddonPrefixes.Clear();
    }

    private static List<string> ConvertTextMessageIntoMaxLengthParts(string originalTextMessage)
    {
        List<string> toBeSendTextParts = new List<string>();
        const int maxAllowedTextLength = 255;
        if (originalTextMessage.Length <= maxAllowedTextLength)
        {
            // We fit in a single packet
            toBeSendTextParts.Add(originalTextMessage);
        }
        else
        {
            // We must split the text into chunks of max length 255
            // Since we dont want to break item links, we first split the text by links
            var linkBegin = @"(?=\|c[a-f0-9]{8}\|H)";
            var linkEnd = @"(?<=\|h\|r)";
            var splitted = Regex.Split(originalTextMessage, $"{linkBegin}|{linkEnd}");
            var splittedAndSlicedToMaxLength = splitted.SelectMany(x => x.Chunk(maxAllowedTextLength));

            var strBuilder = new StringBuilder();
            foreach (var part in splittedAndSlicedToMaxLength)
            {
                if ((strBuilder.Length + part.Length) > maxAllowedTextLength)
                { // Flush now
                    toBeSendTextParts.Add(strBuilder.ToString());
                    strBuilder.Clear();
                }
                strBuilder.Append(part);
            }

            // Flush last part of the message
            toBeSendTextParts.Add(strBuilder.ToString());
        }

        return toBeSendTextParts;
    }

    private void FireThreatSmokeTest(bool clear)
    {
        var session = GetSession();
        if (session?.WorldClient == null)
        {
            Log.Print(LogType.Warn, "jpthreat smoke test: no WorldClient yet");
            return;
        }

        var gameState = session.GameState;
        var playerGuid = gameState.CurrentPlayerGuid;
        if (playerGuid.GetCounter() == 0)
        {
            SendDebugChat("jpthreat: no player GUID yet");
            return;
        }

        // Resolve the player's current target via UNIT_FIELD_TARGET on the cached
        // legacy fields. This is the entity the WoW client considers "target" — the
        // mob the player has selected and is hopefully attacking.
        var fields = gameState.GetCachedObjectFieldsLegacy(playerGuid);
        if (fields == null)
        {
            SendDebugChat("jpthreat: no cached fields for player");
            return;
        }

        int targetFieldIdx = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_TARGET);
        if (targetFieldIdx < 0)
        {
            SendDebugChat("jpthreat: UNIT_FIELD_TARGET not mapped");
            return;
        }

        WowGuid64 targetGuid64 = fields.GetGuidValue(targetFieldIdx);
        if (targetGuid64 == WowGuid64.Empty)
        {
            SendDebugChat("jpthreat: no target selected");
            return;
        }

        WowGuid128 targetGuid128 = targetGuid64.To128(gameState);

        if (clear)
        {
            var pkt = new ThreatClearPkt
            {
                UnitGUID = targetGuid128,
            };
            session.WorldClient.SendPacketToClient(pkt);
            SendDebugChat($"jpthreat: sent SMSG_THREAT_CLEAR for {targetGuid128}");
            return;
        }

        // Synthesize a threat list with just the player at 12345 raw threat.
        // Modern wire format packs threat × 100, so emitting 1234500 should
        // surface as 12345 in the addons that divide by 100. Useful sanity
        // signal: the number 12345 is recognizable in TinyThreat / Skada.
        var update = new ThreatUpdatePkt
        {
            UnitGUID = targetGuid128,
        };
        update.ThreatList.Add(new ThreatInfo
        {
            ThreaterGUID = playerGuid,
            Threat = 1234500L,
        });
        session.WorldClient.SendPacketToClient(update);

        // Also emit HIGHEST_THREAT_UPDATE so any addon that listens specifically
        // for "you are top threat" sees it. The player is the only threater so
        // they're necessarily highest.
        var highest = new HighestThreatUpdatePkt
        {
            UnitGUID = targetGuid128,
            HighestThreatGUID = playerGuid,
        };
        highest.ThreatList.Add(new ThreatInfo
        {
            ThreaterGUID = playerGuid,
            Threat = 1234500L,
        });
        session.WorldClient.SendPacketToClient(highest);

        SendDebugChat($"jpthreat: sent SMSG_THREAT_UPDATE + HIGHEST for {targetGuid128} (12345 raw / 1234500 wire)");
    }

    private void SendDebugChat(string text)
    {
        var session = GetSession();
        if (session?.WorldClient == null) return;
        var msg = new ChatPkt(session, ChatMessageTypeModern.System, text);
        session.WorldClient.SendPacketToClient(msg);
    }

    // JimsProxy sideband: addon-driven commands the 1.14 modern client wire
    // protocol no longer carries. Body grammar:
    //   "1" / "0"          — handshake on/off (legacy castbar/HC interop)
    //   "<cmd>\t<args>..." — structured command, e.g. "Z\tStormwind City", "P\tLOCK\t1",
    //                        "H\tAMOUNT\t1", "BOSS\tHELLO"
    private void HandleJimsPlusSideband(string body)
    {
        if (string.IsNullOrEmpty(body)) return;

        if (body == "0" || body == "1")
        {
            var gs = GetSession().GameState;
            gs.JimsPlusSideband = body == "1";
            if (body == "1")
                gs.JimsPlusSidebandAffirmedMs = Environment.TickCount64;
            return;
        }

        int tab = body.IndexOf('\t');
        if (tab <= 0) return;

        string cmd = body.Substring(0, tab);
        string args = body.Substring(tab + 1);

        switch (cmd)
        {
            case "Z":
                HandleZoneSideband(args);
                break;
            case "P":
                HandlePetSideband(args);
                break;
            case "H":
                HandleHealCommSideband(args);
                break;
            case "R":
                HandleReadyCheckSideband(args);
                break;
            case "BOSS":
                HandleBossSlotSideband(args);
                break;
        }
    }

    // Boss slot sideband: the client can target boss1 to boss5 exactly, also among mobs with the same
    // name, so an addon can put a mob there and have a secure button target it.
    //   "HELLO"               answers "BOSS\tOK" (hidden addon message, prefix "JP"); changes no slot
    //   "SET\t<slot>\t<guid>" puts that mob (UnitGUID text) in the slot; anything but a mob empties it
    //   "CLEAR\t<slot>"       empties the slot
    // Client side only: nothing goes to the server.
    private void HandleBossSlotSideband(string args)
    {
        string[] parts = args.Split('\t');
        var session = GetSession();

        switch (parts[0])
        {
            case "HELLO" when parts.Length == 1:
                var player = session.GameState.CurrentPlayerGuid;
                if (player.IsEmpty()) return;
                session.WorldClient?.SendPacketToClient(new ChatPkt(session, ChatMessageTypeModern.Whisper,
                    "BOSS\tOK", (uint)Language.AddonBfA,
                    player, "", player, "", "", ChatFlags.None, "JP"));
                break;
            case "SET" when parts.Length == 3 && BossSlots.TryParseSlot(parts[1], out int slot):
                BossSlots.TryParseMob(parts[2], out var mob);
                session.GameState.BossSlots.Set(session, slot, mob);
                break;
            case "CLEAR" when parts.Length == 2 && BossSlots.TryParseSlot(parts[1], out int slot):
                session.GameState.BossSlots.Set(session, slot, WowGuid128.Empty);
                break;
            default:
                // Any addon can send this, and a faulty one can repeat it: DebugOutput only.
                if (Framework.Settings.DebugOutput)
                    Log.Event("chat.boss_slot_sideband.unknown", new { args });
                break;
        }
    }

    // Ready check sideband (#588, JimsPlus "Ready Check" page): "SHARE\t1|0" passes the answers
    // this player receives as raid leader on to the other proxies in the raid. On by default;
    // JimsPlus sends it at every loading screen.
    private void HandleReadyCheckSideband(string args)
    {
        if (args == null) return;

        int tab = args.IndexOf('\t');
        string verb = (tab >= 0 ? args.Substring(0, tab) : args).Trim().ToUpperInvariant();
        string rest = tab >= 0 ? args.Substring(tab + 1).Trim() : string.Empty;
        if (rest != "0" && rest != "1")
        {
            Log.Event("chat.readycheck_sideband.unknown", new { args });
            return;
        }

        bool on = rest == "1";
        switch (verb)
        {
            case "SHARE":
                GetSession().ReadyCheckShare = on;
                break;
            default:
                Log.Event("chat.readycheck_sideband.unknown", new { args });
                break;
        }
    }

    // HealComm sideband (JimsPlus checkbox "Show other healers' incoming heals on Blizzard
    // frames", account-wide, off by default): "AMOUNT\t1" turns the in-range amount on for this
    // player, "AMOUNT\t0" off (HealCommBridge.SetNativeAmountEnabled). JimsPlus sends its setting
    // at every loading screen. Receive-only, like the other letters: nothing goes to the server.
    private void HandleHealCommSideband(string args)
    {
        if (args == null) return;

        int tab = args.IndexOf('\t');
        string verb = (tab >= 0 ? args.Substring(0, tab) : args).Trim().ToUpperInvariant();
        string rest = tab >= 0 ? args.Substring(tab + 1).Trim() : string.Empty;

        if (verb == "AMOUNT" && (rest == "0" || rest == "1"))
        {
            bool on = rest == "1";
            // Logged when the choice changes only, not on every loading screen's repeat.
            if (GetSession().HealCommBridge.SetNativeAmountEnabled(on))
                Log.Event("healcomm.native_amount.set", new { on });
            return;
        }

        Log.Event("chat.healcomm_sideband.unknown", new { args });
    }

    // Pet sideband (JimsPlus pet-bar lock, opt-in): "LOCK\t1"/"LOCK\t0" turns the command/stance
    // lock on or off for this session; "RESET" repaints the current pet's bar once. See
    // SetPetControlLock / ResetPetBarNow in PetHandler.cs. Receive-only: nothing here is
    // forwarded to the server as chat, and only JimsPlus emits it.
    private void HandlePetSideband(string args)
    {
        if (args == null) return;

        int tab = args.IndexOf('\t');
        string verb = (tab >= 0 ? args.Substring(0, tab) : args).Trim().ToUpperInvariant();
        string rest = tab >= 0 ? args.Substring(tab + 1).Trim() : string.Empty;

        switch (verb)
        {
            case "LOCK":
                SetPetControlLock(rest == "1");
                break;
            case "RESET":
                ResetPetBarNow();
                break;
            default:
                Log.Event("chat.pet_sideband.unknown", new { args });
                break;
        }
    }

    // Zone sideband: addon's ZONE_CHANGED_NEW_AREA hook reports the player's
    // new zone name (GetRealZoneText). vmangos's Player::UpdateLocalChannels
    // is a server-side no-op — the 1.12 native client drives zone-channel
    // rejoin itself via CMSG_LEAVE/JOIN, but the 1.14 modern client doesn't.
    // We synthesize that behavior here so General/Trade/LocalDefense flip
    // to the new zone without a relog.
    private void HandleZoneSideband(string zoneName)
    {
        if (string.IsNullOrWhiteSpace(zoneName)) return;
        zoneName = zoneName.Trim();

        if (!GameData.AreaIdsByName.TryGetValue(zoneName, out uint newZoneId))
        {
            Log.Event("chat.zone_sideband.unknown_name", new { zone_name = zoneName });
            return;
        }

        var gs = GetSession().GameState;
        uint oldZoneId = gs.CurrentZoneId;
        if (oldZoneId == newZoneId) return;

        var worldClient = GetSession().WorldClient;
        Log.Event("chat.zone_sideband", new
        {
            zone_name = zoneName,
            old_zone_id = oldZoneId,
            new_zone_id = newZoneId,
            world_client_alive = worldClient != null,
        });

        gs.CurrentZoneId = newZoneId;
        worldClient?.SyncZoneChannels(oldZoneId, newZoneId);
    }
}
