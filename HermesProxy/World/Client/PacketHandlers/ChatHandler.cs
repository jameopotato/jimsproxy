using Framework;
using HermesProxy.Enums;
using HermesProxy.World.Enums;
using HermesProxy.World.Objects;
using HermesProxy.World.Server;
using HermesProxy.World.Server.Packets;
using System;
using System.Globalization;
using System.Text;
using Framework.Logging;
using static HermesProxy.World.Server.Packets.ChannelListResponse;

namespace HermesProxy.World.Client;

public partial class WorldClient
{
    // Handlers for SMSG opcodes coming the legacy world server
    [PacketHandler(Opcode.SMSG_CHANNEL_NOTIFY)]
    void HandleChannelNotify(WorldPacket packet)
    {
        ChatNotify type = (ChatNotify)packet.ReadUInt8();

        if (type == ChatNotify.InvalidName)           // hack, because of some silly reason this type
            packet.ReadBytes(3);                      // has 3 null bytes before the invalid channel name

        string channelName = packet.ReadCString();

        // JimsProxy (addon say/yell carrier): the proxy-only channel is never shown to the client.
        if (AddonSayYellCarrier.IsCarrierChannel(channelName))
        {
            OnAddonCarrierChannelNotify(type);
            return;
        }

        switch (type)
        {
            case ChatNotify.PlayerAlreadyMember:
            case ChatNotify.Invite:
            case ChatNotify.ModerationOn:
            case ChatNotify.ModerationOff:
            case ChatNotify.AnnouncementsOn:
            case ChatNotify.AnnouncementsOff:
            case ChatNotify.PasswordChanged:
            case ChatNotify.OwnerChanged:
            case ChatNotify.Joined:
            case ChatNotify.Left:
            case ChatNotify.VoiceOn:
            case ChatNotify.VoiceOff:
            {
                packet.ReadGuid();
                break;
            }
            case ChatNotify.YouJoined:
            {
                ChannelFlags flags;
                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                    flags = (ChannelFlags)packet.ReadUInt8();
                else
                    flags = (ChannelFlags)packet.ReadUInt32();
                int channelId = packet.ReadInt32();
                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                    packet.ReadInt32(); // unk

                if (channelId == 0)
                    channelId = (int)GameData.GetChatChannelIdFromName(channelName);

                GetSession().GameState.SetChannelId(channelName, channelId);

                ChannelNotifyJoined joined = new ChannelNotifyJoined();
                joined.Channel = channelName;
                joined.ChannelFlags = flags;
                joined.ChatChannelID = channelId;
                joined.ChannelGUID = WowGuid128.Create(HighGuidType703.ChatChannel, (uint)GetSession().GameState.CurrentMapId!, (uint)GetSession().GameState.CurrentZoneId!, (ulong)channelId);
                SendPacketToClient(joined);

                break;
            }
            case ChatNotify.YouLeft:
            {
                ChannelNotifyLeft left = new ChannelNotifyLeft();
                left.Channel = channelName;
                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                {
                    left.ChatChannelID = packet.ReadInt32();
                    left.Suspended = packet.ReadBool(); // Banned?
                }
                else
                {
                    left.ChatChannelID = GetSession().GameState.ChannelIds[channelName];
                    left.Suspended = false;
                }

                // do not send leave notification for default channels when changing zones
                if (String.Equals(GetSession().GameState.LeftChannelName, channelName) ||
                    GameData.GetChatChannelIdFromName(channelName) == 0)
                    SendPacketToClient(left);
                break;
            }
            case ChatNotify.PlayerNotFound:
            case ChatNotify.ChannelOwner:
            case ChatNotify.PlayerNotBanned:
            case ChatNotify.PlayerInvited:
            case ChatNotify.PlayerInviteBanned:
            {
                packet.ReadCString(); // Player Name
                break;
            }
            case ChatNotify.ModeChange:
            {
                packet.ReadGuid();
                packet.ReadUInt8(); // Old ChannelMemberFlag
                packet.ReadUInt8(); // New ChannelMemberFlag
                break;
            }
            case ChatNotify.PlayerKicked:
            case ChatNotify.PlayerBanned:
            case ChatNotify.PlayerUnbanned:
            {
                packet.ReadGuid(); // Bad
                packet.ReadGuid(); // Good
                break;
            }
            case ChatNotify.TrialRestricted:
            {
                packet.ReadGuid();
                break;
            }
            case ChatNotify.WrongPassword:
            case ChatNotify.NotMember:
            case ChatNotify.NotModerator:
            case ChatNotify.NotOwner:
            case ChatNotify.Muted:
            case ChatNotify.Banned:
            case ChatNotify.InviteWrongFaction:
            case ChatNotify.WrongFaction:
            case ChatNotify.InvalidName:
            case ChatNotify.NotModerated:
            case ChatNotify.Throttled:
            case ChatNotify.NotInArea:
            case ChatNotify.NotInLfg:
                break;
        }
    }

    [PacketHandler(Opcode.SMSG_CHANNEL_LIST)]
    void HandleChannelList(WorldPacket packet)
    {
        ChannelListResponse list = new ChannelListResponse();
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            list.Display = packet.ReadBool();
        else
            list.Display = GetSession().GameState.ChannelDisplayList;
        list.ChannelName = packet.ReadCString();
        list.ChannelFlags = (ChannelFlags)packet.ReadUInt8();
        int count = packet.ReadInt32();
        for (int i = 0; i < count; i++)
        {
            ChannelPlayer member = new ChannelPlayer();
            member.Guid = packet.ReadGuid().To128(GetSession().GameState);
            member.VirtualRealmAddress = GetSession().RealmId.GetAddress();
            member.Flags = packet.ReadUInt8();
            list.Members.Add(member);
        }
        SendPacketToClient(list);
    }

    [PacketHandler(Opcode.SMSG_CHAT, ClientVersionBuild.Zero, ClientVersionBuild.V2_0_1_6180)]
    void HandleServerChatMessageVanilla(WorldPacket packet)
    {
        ChatMessageTypeVanilla chatType = (ChatMessageTypeVanilla)packet.ReadUInt8();
        uint language = packet.ReadUInt32();
        string senderName = "";
        WowGuid128 sender = default;
        WowGuid128 receiver = default;
        string channelName = "";

        switch (chatType)
        {
            case ChatMessageTypeVanilla.MonsterWhisper:
            //case CHAT_MSG_RAID_BOSS_WHISPER:
            case ChatMessageTypeVanilla.RaidBossEmote:
            case ChatMessageTypeVanilla.MonsterEmote:
                packet.ReadUInt32(); // Sender Name Length
                senderName = packet.ReadCString();
                receiver = packet.ReadGuid().To128(GetSession().GameState);
                break;
            case ChatMessageTypeVanilla.Say:
            case ChatMessageTypeVanilla.Party:
            case ChatMessageTypeVanilla.Yell:
                sender = packet.ReadGuid().To128(GetSession().GameState);
                packet.ReadGuid(); // Sender Guid again
                break;
            case ChatMessageTypeVanilla.MonsterSay:
            case ChatMessageTypeVanilla.MonsterYell:
                sender = packet.ReadGuid().To128(GetSession().GameState);
                packet.ReadUInt32(); // Sender Name Length
                senderName = packet.ReadCString();
                receiver = packet.ReadGuid().To128(GetSession().GameState);
                break;

            case ChatMessageTypeVanilla.Channel:
                channelName = packet.ReadCString();
                packet.ReadUInt32(); // Player Rank
                sender = packet.ReadGuid().To128(GetSession().GameState);
                break;
            default:
                sender = packet.ReadGuid().To128(GetSession().GameState);
                break;
        }

        switch (chatType)
        {
            case ChatMessageTypeVanilla.BattlegroundAlliance:
            case ChatMessageTypeVanilla.BattlegroundHorde:
                Utility.Swap(ref sender, ref receiver);
                break;
        }

        bool carrierChannel = chatType == ChatMessageTypeVanilla.Channel && AddonSayYellCarrier.IsCarrierChannel(channelName);
        uint textLength = packet.ReadUInt32();
        // Addon bodies are binary (DEFLATE etc.); read 1:1 (Latin1) so bytes >= 0x80 survive.
        string text = packet.ReadString(textLength, language == (uint)Language.Addon || carrierChannel ? Encoding.Latin1 : null);
        var chatTag = (ChatTag)packet.ReadUInt8();
        var chatFlags = chatTag.CastEnum<ChatFlags>();

        // JimsProxy (addon say/yell carrier): a message on the proxy-only channel is another
        // proxied player's say or yell addon message; within listen range it goes on as that
        // message, through the same path as a real one. Anything else on the channel is dropped.
        if (carrierChannel)
        {
            if (!TryUnwrapAddonCarrier(sender, language, ref text, out bool carriedYell))
                return;
            chatType = carriedYell ? ChatMessageTypeVanilla.Yell : ChatMessageTypeVanilla.Say;
            language = (uint)Language.Addon;
            channelName = "";
        }

        if (Session.GameState.IgnoredPlayers.Contains(sender) && !chatFlags.HasFlag(ChatFlags.GM) && chatType != ChatMessageTypeVanilla.Ignored)
        {
            if (chatType == ChatMessageTypeVanilla.Whisper)
            { // In legacy versions the client handled the ignore itself and also sends a "You are ignored" message back.
                WorldPacket ignoreResponsePacket = new WorldPacket(Opcode.CMSG_CHAT_REPORT_IGNORED);
                ignoreResponsePacket.WriteGuid(sender!.To64());
                SendPacketToServer(ignoreResponsePacket);
            }
            return;
        }

        // JimsProxy: never forward the server's echo of our own addon whisper — it carries the TARGET's guid, so addons (and the HealComm bridge below) would parse our message as if the target sent it.
        if (chatType == ChatMessageTypeVanilla.WhisperInform && DropAddonWhisperInformEcho(language, text))
            return;

        // JimsProxy (#588): the raid leader's proxy sharing a ready check answer. Never chat.
        if (language == (uint)Language.Addon && TryHandleReadyCheckShare(sender, chatType, text))
            return;

        // JimsProxy HealComm bridge: rewrite inbound HealComm-1.0 addon
        // messages from 1.12-native players into LibHealComm-4.0 form so
        // the modern client's LHC40 prefix consumes them. Must run before
        // CheckAddonPrefix because "HealComm" is never registered with
        // the modern client (LHC40 is the registered prefix).
        TryHealCommInboundTranslate(sender, senderName, language, ref text);

        string addonPrefix = "";
        if (!ChatPkt.CheckAddonPrefix(GetSession().GameState.AddonPrefixes, ref language, ref text, ref addonPrefix))
            return;

        if (!string.IsNullOrEmpty(addonPrefix))
        {
            // JimsProxy (cross-version addon interop): translate addon-comm
            // bodies (PallyPower etc.) between vanilla and modern wire formats.
            // Must run before MaybeScrambleForeignLanguage and BEFORE chat-link
            // expansion below — addon bodies are binary-encoded, not chat text.
            text = AddonInteropTranslator.TranslateInbound(addonPrefix, text);
            if (string.IsNullOrEmpty(text))
                return;
        }
        else
        {
            // JimsProxy (chat-link-suffix 2026-05-07): expand vanilla 4-field item links back into
            // modern Classic 1.14 12-field format on the way to the modern client. The legacy server
            // requires the vanilla format for its anti-spam validation (name match against signed
            // randomProperty in ItemRandomSuffix.dbc), but the modern client parses the chat-link
            // positionally as modern format — without expansion the suffix ID lands in a gem slot
            // and the tooltip renders the base item without "of the X" stats.
            // Skip for addon messages — those carry binary payloads that look nothing like
            // item links and must not be passed through the link parser.
            // JimsProxy (chronoboon-chat-link): the boon alias rewrite must only touch the echo of OUR OWN link — others' boon links must resolve to the sender's boon, not our alias.
            bool selfMessage = !sender.IsEmpty() && sender == GetSession().GameState.CurrentPlayerGuid;
            text = ExpandVanillaItemLinkToModern(text, selfMessage);
        }

        text = MaybeScrambleForeignLanguage(text, language);

        ChatMessageTypeModern chatTypeModern = chatType.CastEnum<ChatMessageTypeModern>();
        ChatPkt chat = new ChatPkt(GetSession(), chatTypeModern, text, language, sender, senderName, receiver, "", channelName, chatFlags, addonPrefix);
        SendPacketToClient(chat);
    }

    /// <summary>
    /// JimsProxy: rewrites vanilla 4-field item hyperlinks into modern Classic 1.14 12-field
    /// format. Vanilla format <c>|Hitem:itemID:enchantID:randomProperty:creator|h</c> becomes
    /// <c>|Hitem:itemID:enchantID:0:0:0:0:suffixID:0:linkLevel:0:0:0|h</c> with suffix at modern
    /// position 5 (always positive — modern client uses sign-agnostic positive lookup at this
    /// position). randomProperty &lt; 0 means ItemRandomSuffix.dbc; the absolute value is the
    /// DBC ID. Items with no suffix (randomProperty == 0) still get expanded so the modern
    /// client always sees a consistent format.
    /// </summary>
    private static string ExpandVanillaItemLinkToModern(string text, bool selfMessage)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains("|Hitem:"))
            return text;
        return System.Text.RegularExpressions.Regex.Replace(text,
            @"\|Hitem:(\d+):(-?\d+):(-?\d+):(-?\d+)\|h(\[[^\]]*\])?",
            match =>
            {
                string itemId = match.Groups[1].Value;
                int enchant = int.TryParse(match.Groups[2].Value, out var e) ? e : 0;
                int randomProp = int.TryParse(match.Groups[3].Value, out var r) ? r : 0;
                int suffixModern = randomProp < 0 ? -randomProp : randomProp;
                string nameTag = match.Groups[5].Value; // the [name] after |h, if present (else "")
                // JimsProxy (chronoboon-chat-link): the client never re-queries 25007 (renders stale login-pushed data = dead link) — rewrite our echoed boon link to the already-resolved alias.
                if (selfMessage &&
                    uint.TryParse(itemId, out var incomingId) && incomingId == GameData.KronosChronoboonEntry &&
                    GameData.CurrentChronoboonAlias != 0 &&
                    GameData.GetItemTemplate(GameData.CurrentChronoboonAlias) is { } aliasTemplate)
                {
                    itemId = GameData.CurrentChronoboonAlias.ToString();
                    // JimsProxy (chronoboon-chat-link): outbound carried the static base name for anti-hack; restore the real filled/empty display name from the alias template.
                    if (aliasTemplate.Name != null && aliasTemplate.Name.Length > 0 && !string.IsNullOrEmpty(aliasTemplate.Name[0]))
                        nameTag = $"[{aliasTemplate.Name[0]}]";
                    if (Framework.Settings.DebugOutput)
                    {
                        Framework.Logging.Log.Event("chat.item_link.chronoboon_to_alias", new
                        {
                            real_entry = incomingId,
                            alias = GameData.CurrentChronoboonAlias,
                            display_name = nameTag,
                        });
                    }
                }
                Framework.Logging.Log.Event("chat.item_link.expanded", new
                {
                    item_id = itemId,
                    enchant_id = enchant,
                    random_property_signed = randomProp,
                    suffix_modern_positive = suffixModern,
                });
                return $"|Hitem:{itemId}:{enchant}:0:0:0:0:{suffixModern}:0:60:0:0:0|h{nameTag}";
            });
    }

    // JimsProxy: a native modern client never receives its own addon whispers back; returns true when the message is an addon-language whisper-inform echo to discard.
    private static bool DropAddonWhisperInformEcho(uint language, string text)
    {
        if (language != (uint)Language.Addon)
            return false;
        int tabIdx = string.IsNullOrEmpty(text) ? -1 : text.IndexOf('\t');
        string prefix = tabIdx > 0 ? text.Substring(0, tabIdx) : "";
        // Bodies can be binary and bursty (AceComm-style sync); only log PLPWR bodies, which are the diagnostic target.
        Log.Event("addon.whisper_inform.dropped", new
        {
            prefix,
            body = prefix == "PLPWR" ? text.Substring(tabIdx + 1) : null,
        });
        return true;
    }

    private void TryHealCommInboundTranslate(WowGuid128 sender, string senderName, uint language, ref string text)
    {
        if (language != (uint)Language.Addon || string.IsNullOrEmpty(text))
            return;
        int tabIdx = text.IndexOf('\t');
        if (tabIdx <= 0)
            return;
        string prefix = text.Substring(0, tabIdx);
        string body = text.Substring(tabIdx + 1);
        if (GetSession().HealCommBridge.TryTranslateInboundAddon(sender, senderName, ref prefix, ref body))
        {
            text = prefix + '\t' + body;
        }
    }

    // JimsProxy (addon say/yell carrier): decode a carrier-channel message and decide whether this
    // player would have heard the say or yell. On success `text` is the addon message as a 1.12
    // say or yell would carry it ("prefix\tbody").
    private bool TryUnwrapAddonCarrier(WowGuid128 sender, uint language, ref string text, out bool yell)
    {
        yell = false;
        // A proxy sends the carrier in the addon language and the server relays it as such
        // (Kronos, 2026-10-29). A 1.12 client cannot send the addon language, so anything else
        // on the channel did not come from a proxy: dropped, with a DebugOutput breadcrumb.
        if (language != (uint)Language.Addon)
        {
            if (Framework.Settings.DebugOutput)
                Log.Event("addon.say_yell.received", new
                {
                    sender_low = sender.GetCounter(),
                    dropped = "language",
                    language,
                    length = text.Length,
                });
            return false;
        }
        if (!AddonSayYellCarrier.TryDecode(text, out var message))
            return false;

        var state = GetSession().GameState;
        bool inRange = AddonSayYellCarrier.InRange(message, state.CurrentMapId, state.HasOwnPosition, state.OwnPosition.X, state.OwnPosition.Y);
        // Per carried message: DebugOutput only.
        if (Framework.Settings.DebugOutput)
            Log.Event("addon.say_yell.received", new
            {
                sender_low = sender.GetCounter(),
                type = message.Yell ? "YELL" : "SAY",
                prefix = message.Prefix,
                in_range = inRange,
            });
        if (!inRange)
            return false;

        yell = message.Yell;
        text = message.Prefix + '\t' + message.Body;
        return true;
    }

    // JimsProxy (addon say/yell carrier): the carrier channel's notifications never reach the
    // client. A refusal means no proxied player hears this player's say or yell addon messages
    // (an edge nobody can reproduce on request, so it is logged always).
    private void OnAddonCarrierChannelNotify(ChatNotify type)
    {
        switch (type)
        {
            case ChatNotify.YouJoined:
            case ChatNotify.PlayerAlreadyMember:
                if (Framework.Settings.DebugOutput)
                    Log.Event("addon.say_yell.channel_joined", new { notify = type.ToString() });
                break;
            case ChatNotify.InvalidName:
            case ChatNotify.WrongPassword:
            case ChatNotify.WrongFaction:
            case ChatNotify.Banned:
            case ChatNotify.Muted:
            case ChatNotify.NotMember:
            case ChatNotify.NotModerator:
            case ChatNotify.Throttled:
                Log.Event("addon.say_yell.channel_refused", new { notify = type.ToString() });
                break;
        }
    }

    [PacketHandler(Opcode.SMSG_CHAT, ClientVersionBuild.V2_0_1_6180)]
    [PacketHandler(Opcode.SMSG_GM_MESSAGECHAT, ClientVersionBuild.V2_0_1_6180)]
    void HandleServerChatMessageWotLK(WorldPacket packet)
    {
        ChatMessageTypeWotLK chatType = (ChatMessageTypeWotLK)packet.ReadUInt8();
        uint language = packet.ReadUInt32();
        WowGuid128 sender = packet.ReadGuid().To128(GetSession().GameState);
        string senderName = "";
        WowGuid128 receiver;
        string receiverName = "";
        string channelName = "";

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_1_0_6692))
            packet.ReadInt32(); // Constant time

        switch (chatType)
        {
            case ChatMessageTypeWotLK.Achievement:
            case ChatMessageTypeWotLK.GuildAchievement:
            {
                receiver = packet.ReadGuid().To128(GetSession().GameState);
                break;
            }
            case ChatMessageTypeWotLK.WhisperForeign:
            {
                uint senderNameLength = packet.ReadUInt32();
                senderName = packet.ReadString(senderNameLength);
                receiver = packet.ReadGuid().To128(GetSession().GameState);
                break;
            }
            case ChatMessageTypeWotLK.BattlegroundNeutral:
            case ChatMessageTypeWotLK.BattlegroundAlliance:
            case ChatMessageTypeWotLK.BattlegroundHorde:
            {
                receiver = packet.ReadGuid().To128(GetSession().GameState);
                switch (receiver.GetHighType())
                {
                    case HighGuidType.Creature:
                    case HighGuidType.Vehicle:
                    case HighGuidType.GameObject:
                    case HighGuidType.Transport:
                    case HighGuidType.Pet:
                        uint senderNameLength = packet.ReadUInt32();
                        senderName = packet.ReadString(senderNameLength);
                        break;
                }
                break;
            }
            case ChatMessageTypeWotLK.MonsterSay:
            case ChatMessageTypeWotLK.MonsterYell:
            case ChatMessageTypeWotLK.MonsterParty:
            case ChatMessageTypeWotLK.MonsterEmote:
            case ChatMessageTypeWotLK.MonsterWhisper:
            case ChatMessageTypeWotLK.RaidBossEmote:
            case ChatMessageTypeWotLK.RaidBossWhisper:
            case ChatMessageTypeWotLK.BattleNet:
            {
                uint senderNameLength = packet.ReadUInt32();
                senderName = packet.ReadString(senderNameLength);
                receiver = packet.ReadGuid().To128(GetSession().GameState);
                switch (receiver.GetHighType())
                {
                    case HighGuidType.Creature:
                    case HighGuidType.Vehicle:
                    case HighGuidType.GameObject:
                    case HighGuidType.Transport:
                        uint receiverNameLength = packet.ReadUInt32();
                        receiverName = packet.ReadString(receiverNameLength);
                        break;
                }
                break;
            }
            default:
            {
                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056) &&
                    packet.GetUniversalOpcode(false) == Opcode.SMSG_GM_MESSAGECHAT)
                {
                    uint gmNameLength = packet.ReadUInt32();
                    packet.ReadString(gmNameLength);
                }

                if (chatType == ChatMessageTypeWotLK.Channel)
                    channelName = packet.ReadCString();

                receiver = packet.ReadGuid().To128(GetSession().GameState);
                break;
            }
        }

        switch (chatType)
        {
            case ChatMessageTypeWotLK.BattlegroundAlliance:
            case ChatMessageTypeWotLK.BattlegroundHorde:
                Utility.Swap(ref sender, ref receiver);
                break;
        }

        bool carrierChannel = chatType == ChatMessageTypeWotLK.Channel && AddonSayYellCarrier.IsCarrierChannel(channelName);
        uint textLength = packet.ReadUInt32();
        // Addon bodies are binary (DEFLATE etc.); read 1:1 (Latin1) so bytes >= 0x80 survive.
        string text = packet.ReadString(textLength, language == (uint)Language.Addon || carrierChannel ? Encoding.Latin1 : null);
        var chatFlags = (ChatFlags)packet.ReadUInt8();

        // JimsProxy (addon say/yell carrier): see HandleServerChatMessageVanilla.
        if (carrierChannel)
        {
            if (!TryUnwrapAddonCarrier(sender, language, ref text, out bool carriedYell))
                return;
            chatType = carriedYell ? ChatMessageTypeWotLK.Yell : ChatMessageTypeWotLK.Say;
            language = (uint)Language.Addon;
            channelName = "";
        }

        if (LegacyVersion.InVersion(ClientVersionBuild.V2_0_1_6180, ClientVersionBuild.V3_0_2_9056) &&
            packet.GetUniversalOpcode(false) == Opcode.SMSG_GM_MESSAGECHAT)
        {
            uint gmNameLength = packet.ReadUInt32();
            packet.ReadString(gmNameLength);
        }

        uint achievementId = 0;
        if (chatType == ChatMessageTypeWotLK.Achievement || chatType == ChatMessageTypeWotLK.GuildAchievement)
            achievementId = packet.ReadUInt32();

        if (Session.GameState.IgnoredPlayers.Contains(sender) && !chatFlags.HasFlag(ChatFlags.GM) && chatType != ChatMessageTypeWotLK.Ignored)
        {
            if (chatType == ChatMessageTypeWotLK.Whisper)
            { // In legacy versions the client handled the ignore itself and also sends a "You are ignored" message back.
                WorldPacket ignoreResponsePacket = new WorldPacket(Opcode.CMSG_CHAT_REPORT_IGNORED);
                ignoreResponsePacket.WriteGuid(sender!.To64());
                ignoreResponsePacket.WriteUInt8(0); // unk
                SendPacketToServer(ignoreResponsePacket);
            }
            return;
        }

        // JimsProxy: see HandleServerChatMessageVanilla — never forward addon whisper-inform echoes.
        if (chatType == ChatMessageTypeWotLK.WhisperInform && DropAddonWhisperInformEcho(language, text))
            return;

        // JimsProxy HealComm bridge: see HandleServerChatMessageVanilla above.
        TryHealCommInboundTranslate(sender, senderName, language, ref text);

        string addonPrefix = "";
        if (!ChatPkt.CheckAddonPrefix(GetSession().GameState.AddonPrefixes, ref language, ref text, ref addonPrefix))
            return;

        if (!string.IsNullOrEmpty(addonPrefix))
        {
            text = AddonInteropTranslator.TranslateInbound(addonPrefix, text);
            if (string.IsNullOrEmpty(text))
                return;
        }

        text = MaybeScrambleForeignLanguage(text, language);

        ChatMessageTypeModern chatTypeModern = chatType.CastEnum<ChatMessageTypeModern>();
        ChatPkt chat = new ChatPkt(GetSession(), chatTypeModern, text, language, sender, senderName, receiver, receiverName, channelName, chatFlags, addonPrefix, achievementId);
        SendPacketToClient(chat);
    }

    //MIRASU - Resolves the local player's racial language list and scrambles the chat body when
    //MIRASU   the language being broadcast isn't one the receiver should be able to read. Vanilla
    //MIRASU   1.12 emulators ship plain text + language ID and depend on the legacy 1.12 client
    //MIRASU   to scramble; the modern 1.14 client doesn't honour that for legacy IDs, so without
    //MIRASU   this hook foreign-faction speech leaks through unobfuscated. See HermesProxy issues
    //MIRASU   #100 (cross-faction comprehension) and #213 (unknown languages plain).
    private string MaybeScrambleForeignLanguage(string text, uint language)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        var localPlayer = GetSession().GameState.CurrentPlayerInfo;
        if (localPlayer == null)
            return text;

        if (LanguageScrambler.CanUnderstand(localPlayer.RaceId, localPlayer.ClassId, language))
            return text;

        if (!LanguageScrambler.HasSyllabary(language))
        {
            Log.Event("chat.scramble.skipped", new
            {
                reason = "no_syllabary",
                language,
                receiverRace = localPlayer.RaceId.ToString(),
                receiverClass = localPlayer.ClassId.ToString(),
            });
            return text;
        }

        return LanguageScrambler.Scramble(text, language);
    }

    public void SendMessageChatVanilla(ChatMessageTypeVanilla type, uint lang, string msg, string channel, string to)
    {
        // Addon-language bodies are binary (DEFLATE): skip the text transforms below and write
        // the body 1:1 (Latin1) so bytes >= 0x80 survive. Normal chat keeps UTF-8 + transforms.
        bool isAddon = lang == (uint)Language.Addon;
        Encoding? msgEnc = isAddon ? Encoding.Latin1 : null;
        if (!isAddon && HandleHermesInternalChatCommand(msg))
        {
            return; // was handled by us
        }
        // Don't log `msg` here — it's whisper bodies verbatim, and addon bodies are raw
        // DEFLATE bytes. Trace specific concerns with Log.Event instead (see below).
        // JimsProxy (chat-link-suffix 2026-05-07): preserve enchant + random-suffix when
        // collapsing modern item-link inner fields to vanilla format. The original fix
        // (f667118) replaced everything between :itemID and |h with :0:0:0, dropping the
        // suffixID at position 5 — so "Sword of the Eagle" arrived at the legacy server as a
        // plain "Sword" link, and the broadcast SMSG_CHAT either silently dropped the suffix
        // or got rejected entirely.
        //
        // Modern WoW Classic 1.14 itemString fields after itemID:
        //   [0] enchantID, [1-4] gem1-4, [5] suffixID, [6] uniqueID, [7] linkLevel, ...
        // Vanilla 1.12 itemString fields after itemID:
        //   [0] enchantID, [1] randomProperty (signed; matches modern suffixID), [2] creator
        bool hadChronoboonLink = false;
        string? lastChronoboonLink = null; // gated diagnostic below logs the LINK only, never the message body (#463 privacy class)
        if (!isAddon) msg = System.Text.RegularExpressions.Regex.Replace(msg, @"\|Hitem:(\d+)([^|]*)\|h(\[[^\]]*\])?", match =>
        {
            string itemId = match.Groups[1].Value;
            string raw = match.Groups[2].Value;
            string nameTag = match.Groups[3].Value;
            uint.TryParse(itemId, out uint idNum); // 0 if non-numeric; updated below if the alias is resolved
            // JimsProxy (chronoboon-chat-link): rewrite the proxy's throwaway alias entry back to real 25007 the legacy server knows (range check so even an evicted alias resolves).
            if (idNum != 0 && GameData.IsItemEntryAlias(idNum))
            {
                if (Framework.Settings.DebugOutput)
                {
                    Framework.Logging.Log.Event("chat.item_link.alias_resolved", new
                    {
                        alias_id = itemId,
                        real_entry = GameData.KronosChronoboonEntry,
                    });
                }
                itemId = GameData.KronosChronoboonEntry.ToString();
                idNum = GameData.KronosChronoboonEntry;
            }
            // JimsProxy (chronoboon-chat-link): force the static base name on any boon link — Kronos V's anti-hack silently drops the whole message when [name] mismatches the proto name; the s2c echo path restores the state-correct display name.
            if (idNum == GameData.KronosChronoboonEntry)
            {
                nameTag = $"[{GameData.KronosChronoboonBaseName}]";
                hadChronoboonLink = true;
            }
            // The captured group starts with ':' (the separator after itemID). Substring(1)
            // skips that leading separator so Split(':') preserves empty positions correctly
            // — earlier TrimStart(':') was eating leading-empty fields and shifting indices.
            string[] inner = raw.Length > 0 && raw[0] == ':'
                ? raw.Substring(1).Split(':')
                : raw.Split(':');
            // 1.14 itemString fields after itemID: [0] enchantID, [1-4] gems, [5] suffixID.
            int enchant = inner.Length > 0 && int.TryParse(inner[0], out var e) ? e : 0;
            int suffix  = inner.Length > 5 && int.TryParse(inner[5], out var s) ? s : 0;
            // JimsProxy (chat-link-suffix-vanilla 2026-05-19): vanilla 1.12 servers only have
            // ItemRandomProperties.dbc — there is no ItemRandomSuffix.dbc in 1.12 (that table
            // was added in TBC/WotLK). All vanilla item suffixes ("of Power", "of Strength",
            // "of Stamina", etc.) are ItemRandomProperties rows referenced by POSITIVE IDs on
            // the wire. The earlier 2026-05-07 version of this code unconditionally negated
            // the modern client's positive suffix at position 5, on the assumption that
            // ItemRandomSuffix was the dominant case — but that assumption is inverted: in
            // vanilla content, every linkable random-suffix item is ItemRandomProperty, and
            // sending vmangos/Twinstar a negative ID makes them look up a non-existent
            // ItemRandomSuffix row → suffix dropped from the broadcast → 1.12 client viewers
            // see "Notched Shortsword" instead of "Notched Shortsword of Power".
            //
            // Pass the suffix through with its sign preserved. Modern Classic 1.14 only ever
            // emits positive at position 5 for vanilla-content items, so this is effectively
            // "no transform" for the common case. The negative branch is left undisturbed
            // for forward compatibility — if a future Twinstar build adds ItemRandomSuffix
            // backports and the modern client somehow encodes it negatively, we already pass
            // it through correctly.
            Framework.Logging.Log.Event("chat.item_link.translated", new
            {
                item_id = itemId,
                inner_raw = raw,
                inner_fields = inner,
                inner_field_count = inner.Length,
                enchant_id = enchant,
                suffix_id = suffix,
                display_name = nameTag,
            });
            string rewritten = $"|Hitem:{itemId}:{enchant}:{suffix}:0|h{nameTag}";
            if (idNum == GameData.KronosChronoboonEntry)
                lastChronoboonLink = rewritten;
            return rewritten;
        });
        // JimsProxy (chronoboon-chat-link): boon-links-only diagnostic — the exact outbound link Kronos's validation must accept.
        // Gated at merge (diagnostics policy) and trimmed to the LINK substring — the full outbound
        // message is player chat and must never reach the JSONL that Export Diagnostics ships (#463).
        if (hadChronoboonLink && Framework.Settings.DebugOutput)
        {
            var baseTemplate = GameData.GetItemTemplate(GameData.KronosChronoboonEntry);
            Framework.Logging.Log.Event("chat.item_link.chronoboon_outbound", new
            {
                outbound_link = lastChronoboonLink,
                kronos_25007_name = baseTemplate?.Name != null && baseTemplate.Name.Length > 0 ? baseTemplate.Name[0] : null,
                kronos_25007_quality = baseTemplate?.Quality,
            });
        }
        WorldPacket packet = new WorldPacket(Opcode.CMSG_MESSAGECHAT);
        packet.WriteUInt32((uint)type);
        packet.WriteUInt32(lang);

        switch (type)
        {
            case ChatMessageTypeVanilla.Channel:
                packet.WriteCString(channel);
                packet.WriteCString(msg, msgEnc);
                break;
            case ChatMessageTypeVanilla.Whisper:
                packet.WriteCString(NormalizeLegacyWhisperTarget(to));
                packet.WriteCString(msg, msgEnc);
                break;
            case ChatMessageTypeVanilla.Say:
            case ChatMessageTypeVanilla.Emote:
            case ChatMessageTypeVanilla.Yell:
            case ChatMessageTypeVanilla.Party:
            case ChatMessageTypeVanilla.Guild:
            case ChatMessageTypeVanilla.Officer:
            case ChatMessageTypeVanilla.Raid:
            case ChatMessageTypeVanilla.RaidLeader:
            case ChatMessageTypeVanilla.RaidWarning:
            case ChatMessageTypeVanilla.Battleground:
            case ChatMessageTypeVanilla.BattlegroundLeader:
            case ChatMessageTypeVanilla.Afk:
            case ChatMessageTypeVanilla.Dnd:
                packet.WriteCString(msg, msgEnc);
                break;
        }

        SendPacket(packet);
    }

    // TODO: make all of these available via HTML ingame support menu (as soon as we can influence the page)
    private bool HandleHermesInternalChatCommand(string msg)
    {
        // Marks a quest as completed
        // Useful for /run print(C_QuestLog.IsQuestFlaggedCompleted($questId))
        // !qcomplete <questId>
        if (msg.StartsWith("!qcomplete"))
        {
            var questIdStr = msg.Remove(0, "!qcomplete".Length);
            if (!uint.TryParse(questIdStr, NumberStyles.Integer, NumberFormatInfo.InvariantInfo, out var questId))
            {
                GetSession().SendHermesTextMessage($"Chat command invalid questId format '{questIdStr}'");
                return true;
            }
            GetSession().GameState.CurrentPlayerStorage.CompletedQuests.MarkQuestAsCompleted(questId);
            return true;
        }

        // Marks a quest as uncompleted
        // !quncomplete <questId>
        if (msg.StartsWith("!quncomplete"))
        {
            var questIdStr = msg.Remove(0, "!quncomplete".Length);
            if (!uint.TryParse(questIdStr, NumberStyles.Integer, NumberFormatInfo.InvariantInfo, out var questId))
            {
                GetSession().SendHermesTextMessage($"Chat command invalid questId format '{questIdStr}'");
                return true;
            }
            GetSession().GameState.CurrentPlayerStorage.CompletedQuests.MarkQuestAsNotCompleted(questId);
            return true;
        }

        return false;
    }

    public void SendMessageChatWotLK(ChatMessageTypeWotLK type, uint lang, string msg, string channel, string to)
    {
        bool isAddon = lang == (uint)Language.Addon;
        Encoding? msgEnc = isAddon ? Encoding.Latin1 : null;
        if (!isAddon && HandleHermesInternalChatCommand(msg))
        {
            return; // was handled by us
        }

        WorldPacket packet = new WorldPacket(Opcode.CMSG_MESSAGECHAT);
        packet.WriteUInt32((uint)type);
        packet.WriteUInt32(lang);

        switch (type)
        {
            case ChatMessageTypeWotLK.Channel:
                packet.WriteCString(channel);
                packet.WriteCString(msg, msgEnc);
                break;
            case ChatMessageTypeWotLK.Whisper:
                packet.WriteCString(NormalizeLegacyWhisperTarget(to));
                packet.WriteCString(msg, msgEnc);
                break;
            case ChatMessageTypeWotLK.Say:
            case ChatMessageTypeWotLK.Emote:
            case ChatMessageTypeWotLK.Yell:
            case ChatMessageTypeWotLK.Party:
            case ChatMessageTypeWotLK.PartyLeader:
            case ChatMessageTypeWotLK.Guild:
            case ChatMessageTypeWotLK.Officer:
            case ChatMessageTypeWotLK.Raid:
            case ChatMessageTypeWotLK.RaidLeader:
            case ChatMessageTypeWotLK.RaidWarning:
            case ChatMessageTypeWotLK.Battleground:
            case ChatMessageTypeWotLK.BattlegroundLeader:
            case ChatMessageTypeWotLK.Afk:
            case ChatMessageTypeWotLK.Dnd:
                packet.WriteCString(msg, msgEnc);
                break;
        }

        SendPacket(packet);
    }

    private static string NormalizeLegacyWhisperTarget(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
            return target;

        target = target.Trim();
        int realmSeparator = target.IndexOf('-');
        return realmSeparator >= 0 ? target.Substring(0, realmSeparator) : target;
    }

    [PacketHandler(Opcode.SMSG_EMOTE)]
    void HandleEmote(WorldPacket packet)
    {
        EmoteMessage emote = new EmoteMessage();
        emote.EmoteID = packet.ReadUInt32();
        emote.Guid = packet.ReadGuid().To128(GetSession().GameState);
        // JimsProxy (emote-state-diag 2026-05-07): capture emote broadcasts so we can pair them
        // with subsequent emote.state.update events when triaging stuck-dance bugs.
        Framework.Logging.Log.Event("emote.broadcast", new
        {
            emote_id = emote.EmoteID,
            target_low = emote.Guid.GetCounter(),
            is_player_target = emote.Guid == GetSession().GameState.CurrentPlayerGuid,
        });
        // JimsProxy (dance-stuck-on-movement 2026-05-07): track the player's last looping
        // emote. EMOTE_ONESHOT_DANCE (10) is the known case — Classic 1.14 client loops it
        // until another SMSG_EMOTE arrives, and Kronos/Twinstar don't broadcast one on move.
        // Any new SMSG_EMOTE for the player overrides/clears the tracker (matches the actual
        // client-side behavior — a new emote replaces the active loop).
        if (emote.Guid == GetSession().GameState.CurrentPlayerGuid)
        {
            if (IsClientLoopingEmote(emote.EmoteID))
            {
                GetSession().GameState.LastLoopingEmoteId = emote.EmoteID;
                GetSession().GameState.LastLoopingEmoteTickMs = Environment.TickCount64;
            }
            else
            {
                // Non-looping emote breaks any active loop on the client side; mirror that.
                GetSession().GameState.LastLoopingEmoteId = 0;
            }
        }
        else if (!emote.Guid.IsEmpty())
        {
            // JimsProxy (another player stuck dancing): on the client another unit's dance keeps playing
            // through that unit's movement, sitting, combat and one-off emotes (eat). Remember it so the
            // unit's next move start can end it (HandleMovementMessages); a server emote 0 ends it already.
            if (IsClientLoopingEmote(emote.EmoteID))
                GetSession().GameState.ObservedLoopingEmotes[emote.Guid] = emote.EmoteID;
            else if (emote.EmoteID == 0)
                GetSession().GameState.ObservedLoopingEmotes.Remove(emote.Guid);
        }
        SendPacketToClient(emote);
    }

    /// <summary>
    /// JimsProxy: returns true if the given EMOTE_ONESHOT_* ID is one that the modern
    /// Classic 1.14 client treats as a looping animation client-side (continues until a
    /// new SMSG_EMOTE arrives). Currently just EMOTE_ONESHOT_DANCE (10). Add others here
    /// if reports surface for /sleep, /kneel, etc.
    /// </summary>
    private static bool IsClientLoopingEmote(uint emoteId)
    {
        return emoteId == 10; // EMOTE_ONESHOT_DANCE
    }

    [PacketHandler(Opcode.SMSG_TEXT_EMOTE)]
    void HandleTextEmote(WorldPacket packet)
    {
        STextEmote emote = new STextEmote();
        emote.SourceGUID = packet.ReadGuid().To128(GetSession().GameState);
        emote.SourceAccountGUID = GetSession().GetGameAccountGuidForPlayer(emote.SourceGUID);
        emote.EmoteID = packet.ReadInt32();
        emote.SoundIndex = packet.ReadInt32();
        uint nameLength = packet.ReadUInt32();
        string targetName = packet.ReadString(nameLength);
        emote.TargetGUID = GetSession().GameState.GetPlayerGuidByName(targetName);
        // JimsProxy (spit-npc-target): the legacy server sends the emote target as a name,
        // and GetPlayerGuidByName only resolves players. For the local player's own targeted
        // emote at an NPC (e.g. /spit), fall back to the current selection so the modern client
        // renders the targeted text instead of the untargeted "on the ground" row.
        if (emote.TargetGUID.IsEmpty()
            && !string.IsNullOrEmpty(targetName)
            && emote.SourceGUID == GetSession().GameState.CurrentPlayerGuid)
        {
            emote.TargetGUID = GetSession().GameState.CurrentSelection;
        }
        SendPacketToClient(emote);
    }

    [PacketHandler(Opcode.SMSG_PRINT_NOTIFICATION)]
    void HandlePrintNotification(WorldPacket packet)
    {
        PrintNotification notify = new PrintNotification();
        notify.NotifyText = packet.ReadCString();
        SendPacketToClient(notify);
    }

    [PacketHandler(Opcode.SMSG_CHAT_PLAYER_NOTFOUND)]
    void HandleChatPlayerNotFound(WorldPacket packet)
    {
        ChatPlayerNotfound error = new ChatPlayerNotfound();
        error.Name = packet.ReadCString();
        SendPacketToClient(error);
    }

    [PacketHandler(Opcode.SMSG_DEFENSE_MESSAGE)]
    void HandleDefenseMessage(WorldPacket packet)
    {
        DefenseMessage message = new DefenseMessage();
        message.ZoneID = packet.ReadUInt32();
        packet.ReadUInt32(); // message length
        message.MessageText = packet.ReadCString();
        SendPacketToClient(message);
    }

    [PacketHandler(Opcode.SMSG_CHAT_SERVER_MESSAGE)]
    void HandleChatServerMessage(WorldPacket packet)
    {
        ChatServerMessage message = new ChatServerMessage();
        message.MessageID = packet.ReadInt32();
        message.StringParam = packet.ReadCString();
        SendPacketToClient(message);
    }

    public void SendChatJoinChannel(int channelId, string channelName, string password)
    {
        WorldPacket packet = new WorldPacket(Opcode.CMSG_CHAT_JOIN_CHANNEL);
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            packet.WriteInt32(channelId);
            packet.WriteUInt8(0); // Has Voice
            packet.WriteUInt8(0); // Joined by zone update
        }
        packet.WriteCString(channelName);
        packet.WriteCString(password);
        SendPacketToServer(packet);
    }

    public void SendChatLeaveChannel(int channelId, string channelName)
    {
        WorldPacket packet = new WorldPacket(Opcode.CMSG_CHAT_LEAVE_CHANNEL);
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            packet.WriteInt32(channelId);
        packet.WriteCString(channelName);
        SendPacketToServer(packet);
    }

    // JimsProxy: vmangos's Player::UpdateLocalChannels is empty (comment:
    // "Updated client-side") — the 1.12 native client drives zone-based chat
    // channel rejoin itself by sending CMSG_LEAVE/JOIN with zone-suffixed
    // names on every zone change. The 1.14 modern client doesn't do this, so
    // the proxy has to. Called from SMSG_INIT_WORLD_STATES (capitals/BGs/
    // instances) and from the JimsPlus JP zone sideband (overland transitions).
    public void SyncZoneChannels(uint oldZoneId, uint newZoneId)
    {
        string oldZoneName = GameData.GetAreaName(oldZoneId);
        string newZoneName = GameData.GetAreaName(newZoneId);
        var channels = GameData.GetChatChannelsWithFlags(ChannelFlags.AutoJoin | ChannelFlags.ZoneBased);

        Log.Event("chat.zone_sync.enter", new
        {
            old_zone_id = oldZoneId,
            new_zone_id = newZoneId,
            old_zone_name = oldZoneName,
            new_zone_name = newZoneName,
            channel_count = channels.Count,
        });

        // Skip first-login init (oldZoneId==0). The 1.14 modern client auto-joins
        // default channels itself ~1.7s after login with its own zone-suffix
        // strings (General/LocalDefense use the current zone name, Trade uses
        // the literal "City"). Pre-empting with proxy JOINs races the client:
        // server YouJoined arrives before the client has allocated a slot,
        // gets orphaned, and the client's own JOIN then gets PlayerAlreadyMember.
        // Net result: slot binds to no live channel — user sees echoes but
        // can't send (greyed). Trade survives by accident because proxy used
        // "Trade - <zone>" while client used "Trade - City" (two different
        // server-side channels, no race on the client-driven one).
        if (oldZoneId == 0) return;

        if (string.IsNullOrEmpty(newZoneName)) return;

        foreach (var channel in channels)
        {
            // Skip OnlyInCities channels (Trade, GuildRecruitment, LFG). The
            // modern client manages these as "<Name> - City" (literal) across
            // all cities and never sends LEAVE/JOIN on zone changes. If the
            // proxy LEAVEs/JOINs them as "<Name> - <ZoneName>", the server
            // creates ad-hoc custom channels per zone and the matching
            // YouJoined re-binds the modern client's slot to a stale name —
            // slot greys out on subsequent zone transitions.
            if ((channel.Flags & ChannelFlags.OnlyInCities) != 0) continue;

            string newName = channel.Name + " - " + newZoneName;
            if (!string.IsNullOrEmpty(oldZoneName))
            {
                string oldName = channel.Name + " - " + oldZoneName;
                Log.Event("chat.zone_sync.leave", new { channel = oldName });
                SendChatLeaveChannel(1, oldName);
            }
            Log.Event("chat.zone_sync.join", new { channel = newName });
            SendChatJoinChannel(1, newName, "");
        }
    }
}
