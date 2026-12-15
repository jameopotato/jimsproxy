using Framework.Logging;
using HermesProxy;
using HermesProxy.Enums;
using HermesProxy.World.Enums;
using HermesProxy.World.Objects;
using HermesProxy.World.Server.Packets;
using System;
using System.Collections.Generic;
using System.Globalization;
using static HermesProxy.World.Server.Packets.MailQueryNextTimeResult;

namespace HermesProxy.World.Client;

public partial class WorldClient
{
    // Handlers for SMSG opcodes coming the legacy world server
    [PacketHandler(Opcode.SMSG_NOTIFY_RECEIVED_MAIL)]
    void HandleNotifyReceivedMail(WorldPacket packet)
    {
        uint rawSize = packet.GetSize();
        string rawHex = Convert.ToHexString(packet.GetData(), 0, (int)Math.Min(rawSize, 64));

        NotifyReceivedMail mail = new NotifyReceivedMail();
        mail.Delay = packet.ReadFloat();
        Log.Event("mail.notify.received", new
        {
            delay = mail.Delay,
            legacy_size = rawSize,
            legacy_hex = rawHex
        });
        SendPacketToClient(mail);
    }

    [PacketHandler(Opcode.MSG_QUERY_NEXT_MAIL_TIME)]
    void HandleQueryNextMailTime(WorldPacket packet)
    {
        // JimsProxy (respec cast lock): the fence queued behind MSG_TALENT_WIPE_CONFIRM replies here.
        // The server handles both in order, so by now the wipe ran and every removal it sent is
        // already processed on this thread — whatever is still locked was kept server-side. Matched
        // by ordinal so a reply to the client's own query from before the confirm can't stand down.
        if (GetSession().GameState.NoteMailTimeReplyReachesRespecFence())
        {
            int released = GetSession().GameState.ClearRespecCastLock();
            if (Framework.Settings.DebugOutput)
                Log.Event("spell.respec_lock.cleared", new { reason = "fence_reply", released_count = released });
        }

        // Capture raw payload for diagnostics before any reads consume bytes.
        uint rawSize = packet.GetSize();
        string rawHex = Convert.ToHexString(packet.GetData(), 0, (int)Math.Min(rawSize, 64));

        MailQueryNextTimeResult result = new MailQueryNextTimeResult();
        result.NextMailTime = packet.ReadFloat();
        bool synthesizedEntry = false;
        if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_3_0_7561))
        {
            // 1.12 mangos/Kronos signals "mail available now" with a value at/near zero
            // (Kronos sends a denormal float ~7e-41, not exactly 0) and "no mail" with
            // float(-DAY) = -86400. Real future deliveries are seconds-until-next, e.g.
            // 3600. Treat anything within +/-1s of zero as "have mail now" to drive the
            // modern client's minimap indicator (which keys off Mails.Count > 0).
            if (Math.Abs(result.NextMailTime) < 1.0f)
            {
                MailNextTimeEntry mail = new MailNextTimeEntry();
                mail.SenderGuid = GetSession().GameState.CurrentPlayerGuid;
                mail.AltSenderID = 0;
                mail.AltSenderType = 0;
                mail.StationeryID = 41;
                mail.TimeLeft = 3600;
                result.Mails.Add(mail);
                result.NextMailTime = 0f;
                synthesizedEntry = true;
            }
        }
        else
        {
            var count = packet.ReadUInt32();
            for (var i = 0; i < count; ++i)
            {
                MailNextTimeEntry mail = new MailNextTimeEntry();
                mail.SenderGuid = packet.ReadGuid().To128(GetSession().GameState);
                mail.AltSenderID = packet.ReadInt32();
                mail.AltSenderType = (sbyte)packet.ReadInt32();
                mail.StationeryID = packet.ReadInt32();
                mail.TimeLeft = packet.ReadFloat();
                result.Mails.Add(mail);
            }
        }
        Log.Event("mail.query.next.time", new
        {
            next_mail_time = result.NextMailTime,
            mails_count = result.Mails.Count,
            synthesized = synthesizedEntry,
            legacy_size = rawSize,
            legacy_hex = rawHex
        });
        SendPacketToClient(result);
    }

    [PacketHandler(Opcode.SMSG_MAIL_LIST_RESULT)]
    void HandleMailListResult(WorldPacket packet)
    {
        MailListResult result = new MailListResult();
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_2_0_10192))
            result.TotalNumRecords = packet.ReadInt32();

        var count = packet.ReadUInt8();

        if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V3_2_0_10192))
            result.TotalNumRecords = count;

        for (var i = 0; i < count; ++i)
        {
            MailListEntry mail = new MailListEntry();

            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                packet.ReadUInt16(); // Message Size

            mail.MailID = packet.ReadInt32();
            mail.SenderType = (MailType)packet.ReadUInt8();
            switch (mail.SenderType) // Read GUID if MailType.Normal, int32 (entry) if not
            {
                case MailType.Normal:
                    mail.SenderCharacter = packet.ReadGuid().To128(GetSession().GameState);
                    break;
                case MailType.Item:
                    if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                        mail.AltSenderID = packet.ReadUInt32();
                    break;
                default:
                    mail.AltSenderID = packet.ReadUInt32();
                    break;
            }

            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                mail.Cod = packet.ReadUInt32();
            else
                mail.Subject = packet.ReadCString();

            if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V3_3_0_10958))
            {
                mail.ItemTextId = packet.ReadUInt32();
                if (mail.ItemTextId != 0 && !GetSession().GameState.ItemTexts.ContainsKey(mail.ItemTextId))
                {
                    GetSession().GameState.RequestedItemTextIds.Add(mail.ItemTextId);
                    SendPacket(BuildMailTextQuery(mail.ItemTextId, (uint)mail.MailID, Framework.Settings.ServerType));
                }
            }

            packet.ReadUInt32(); // Package.dbc ID
            mail.StationeryID = packet.ReadInt32(); // Stationary.dbc ID

            if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
            {
                MailAttachedItem mailItem = ReadMailItem(packet);
                if (mailItem.Item.ItemID != 0)
                {
                    mailItem.AttachID = 1;
                    mail.Attachments.Add(mailItem);
                }   
            }

            mail.SentMoney = packet.ReadUInt32();
            if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                mail.Cod = packet.ReadUInt32();

            mail.Flags = packet.ReadUInt32();
            mail.DaysLeft = packet.ReadFloat();
            mail.MailTemplateID = packet.ReadInt32(); // MailTemplate.dbc ID

            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                mail.Subject = packet.ReadCString();

            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_3_0_10958))
                mail.Body = packet.ReadCString();

            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            {
                byte itemsCount = packet.ReadUInt8();
                for (var j = 0; j < itemsCount; ++j)
                {
                    MailAttachedItem mailItem = ReadMailItem(packet);
                    mail.Attachments.Add(mailItem);
                }
            }

            result.Mails.Add(mail);
        }

        if (GetSession().GameState.RequestedItemTextIds.Count == 0)
            SendMailList(result);
        else
            GetSession().GameState.PendingMailListPacket = result;
    }

    // Fills in each mail's body (the fetched text before 3.3) and sends the list to the client.
    void SendMailList(MailListResult result)
    {
        foreach (var mail in result.Mails)
        {
            if (mail.ItemTextId != 0)
                mail.Body = GetSession().GameState.ItemTexts[mail.ItemTextId]!;
            mail.Body = AuctionInvoiceBodyForClient(mail.SenderType, mail.Subject, mail.Body,
                guid => guid.To128(GetSession().GameState));
        }
        SendPacketToClient(result);
    }

    // The body of an auction house invoice mail names the other player and the sums. 1.12 servers
    // (vmangos, Kronos) write the player as a GUID low in hex, right-aligned to 16 characters with
    // spaces, then ":bid:buyout" (won) or ":bid:buyout:deposit:cut" (sold). The modern client wants
    // the player at the start of the body in its own GUID text form, "Player-<realm>-<counter>", as
    // TrinityCore writes it (AuctionHouseMgr::BuildAuction*MailBody). Given the legacy text, the
    // invoice showed no buyer or seller name (#589). Only the player is rewritten; the sums keep the order
    // and form they arrive in. A player missing from the record (GUID 0) becomes the null GUID text.
    internal static string AuctionInvoiceBodyForClient(MailType senderType, string subject, string body,
        Func<WowGuid64, WowGuid128> toModern)
    {
        if (senderType != MailType.Auction || !IsAuctionInvoiceSubject(subject))
            return body;

        int colon = body.IndexOf(':');
        if (colon <= 0 || !ulong.TryParse(body.AsSpan(0, colon).Trim(), NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out ulong legacyGuid))
            return body;

        if (legacyGuid == 0)
            return string.Concat("0000000000000000", body.AsSpan(colon));

        WowGuid128 player = toModern(new WowGuid64(legacyGuid));
        if (player.GetHighType() != HighGuidType.Player)
            return body;

        return string.Concat(player.ToClientGuidString(), body.AsSpan(colon));
    }

    // Auction mail subjects are "<item>:<suffix>:<kind>". The kinds with an invoice in the body:
    // won (1), sold (2), sale pending (6).
    static bool IsAuctionInvoiceSubject(string subject)
    {
        var fields = subject.Split(':');
        return fields.Length >= 3
            && int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out int kind)
            && kind is 1 or 2 or 6;
    }

    [PacketHandler(Opcode.SMSG_QUERY_ITEM_TEXT_RESPONSE)]
    void HandleQueryItemTextResponse(WorldPacket packet)
    {
        uint itemTextId = packet.ReadUInt32();
        string text = packet.ReadCString();

        if (GetSession().GameState.ItemTexts.ContainsKey(itemTextId))
            GetSession().GameState.ItemTexts[itemTextId] = text;
        else
            GetSession().GameState.ItemTexts.Add(itemTextId, text);

        if (GetSession().GameState.RequestedItemTextIds.Contains(itemTextId))
            GetSession().GameState.RequestedItemTextIds.Remove(itemTextId);

        if (GetSession().GameState.PendingMailListPacket != null &&
            GetSession().GameState.RequestedItemTextIds.Count == 0)
            SendMailList(GetSession().GameState.PendingMailListPacket!);
    }

    MailAttachedItem ReadMailItem(WorldPacket packet)
    {
        MailAttachedItem mailItem = new MailAttachedItem();

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            mailItem.Position = packet.ReadUInt8();
            mailItem.AttachID = packet.ReadInt32();
        }

        mailItem.Item.ItemID = packet.ReadUInt32();

        byte enchantmentCount;
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            enchantmentCount = 7;
        else if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            enchantmentCount = 6;
        else
            enchantmentCount = 1;

        for (byte k = 0; k < enchantmentCount; ++k)
        {
            ItemEnchantData enchant = new ItemEnchantData();
            enchant.Slot = k;
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            {
                enchant.Charges = packet.ReadInt32();
                enchant.Expiration = packet.ReadUInt32();
            }
            enchant.ID = packet.ReadUInt32();
            if (enchant.ID != 0)
                mailItem.Enchants.Add(enchant);
        }

        mailItem.Item.RandomPropertiesID = packet.ReadUInt32();
        mailItem.Item.RandomPropertiesSeed = packet.ReadUInt32();

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            mailItem.Count = (byte)packet.ReadUInt32();
        else
            mailItem.Count = (byte)packet.ReadUInt8();

        mailItem.Charges = packet.ReadInt32();
        mailItem.MaxDurability = packet.ReadUInt32();
        mailItem.Durability = packet.ReadUInt32();

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            mailItem.Unlocked = packet.ReadBool();

        return mailItem;
    }

    [PacketHandler(Opcode.SMSG_MAIL_COMMAND_RESULT)]
    void HandleMailCommandResult(WorldPacket packet)
    {
        SendPacketToClient(ParseMailCommandResult(packet, GetSession().GameState));
    }

    // JimsProxy (#508): the legacy SMSG_SEND_MAIL_RESULT -> modern SMSG_MAIL_COMMAND_RESULT
    // translation, split out of the handler so the legacy byte layouts can be driven through it
    // in tests. MailActionType.AttachmentExpired is the (misnamed) value 2 = MAIL_ITEM_TAKEN.
    internal static MailCommandResult ParseMailCommandResult(WorldPacket packet, GameSessionData gameState)
    {
        MailCommandResult mail = new MailCommandResult();
        mail.MailID = packet.ReadUInt32();
        mail.Command = (MailActionType)packet.ReadUInt32();
        mail.ErrorCode = (MailErrorType)packet.ReadUInt32();
        if (mail.ErrorCode == MailErrorType.Equip)
            mail.BagResult = LegacyVersion.ConvertInventoryResult(packet.ReadUInt32());
        else if (mail.Command == MailActionType.AttachmentExpired)
        {
            mail.AttachID = packet.ReadUInt32();
            mail.QtyInInventory = packet.ReadUInt32();

            // not sent in mail list in 1.12 so have to use placeholder
            if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                mail.AttachID = 1;
        }

        if (mail.Command == MailActionType.AttachmentExpired)
        {
            // JimsProxy (#508): on the error path the legacy server writes only the equip error and
            // never the attachment id (vmangos/cmangos SendMailResult). The 1.14 client keys its
            // pending take-command on that id, so AttachID=0 leaves the take stuck for the rest of
            // the session: bag-full, free a slot, take again, nothing happens. Echo the slot the
            // client asked for; a vanilla mail carries exactly one, so slot 1 is the fallback.
            if (mail.AttachID == 0)
            {
                if (gameState.PendingMailTakeAttachId.TryGetValue(mail.MailID, out uint requestedAttachId))
                    mail.AttachID = requestedAttachId;
                else if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                    mail.AttachID = 1;
            }
            gameState.PendingMailTakeAttachId.TryRemove(mail.MailID, out _);
        }
        return mail;
    }

    // High part of a mail GUID on vmangos (HIGHGUID_MAIL). vmangos notes it as the form the
    // 1.12 client uses in CMSG_ITEM_TEXT_QUERY.
    internal const ulong LegacyMailGuidHigh = 0x7000UL << 48;

    // CMSG_ITEM_TEXT_QUERY for a mail's body: the text id, then the GUID of the mail holding it.
    // Since vmangos bc76110 (2026-12-04) the server answers only when that GUID is a mail GUID
    // (high part 0x7000, counter = mail id) for a mail of the player with this text id, an empty
    // GUID, or an item the player holds. Otherwise it sends nothing. The proxy holds the mail list
    // until every text has arrived, so the older form (mail id with a zero high part) left any
    // mailbox holding a mail with text empty (#581). Servers before bc76110 ignore the GUID.
    // Kronos keeps the bytes it has always been sent.
    internal static WorldPacket BuildMailTextQuery(uint itemTextId, uint mailId, Framework.ServerFork serverType)
    {
        WorldPacket query = new WorldPacket(Opcode.CMSG_ITEM_TEXT_QUERY);
        query.WriteUInt32(itemTextId);
        query.WriteUInt64(serverType == Framework.ServerFork.Kronos ? mailId : LegacyMailGuidHigh | mailId);
        return query;
    }
}
