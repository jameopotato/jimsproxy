using System;
using System.Buffers.Binary;
using Framework;
using HermesProxy.World.Client;
using Xunit;

namespace HermesProxy.Tests.World;

// JimsProxy (#581): the proxy fetches each mail's body itself with CMSG_ITEM_TEXT_QUERY and holds
// the mail list until every text has arrived. vmangos bc76110 (2026-12-04) reads the query as
// [text id][GUID] and stays silent unless the GUID is a mail GUID (high part 0x7000, counter =
// mail id), empty, or an item the player holds. The proxy's old [text id][mail id][0] is none of
// those, so the server never answered and the mailbox stayed empty.
public class MailTextQueryGuidTests
{
    const uint TextId = 4321;
    const uint MailId = 98765;

    static (uint TextId, ulong Guid) Read(byte[] data)
    {
        Assert.Equal(12, data.Length);
        return (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0, 4)),
                BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(4, 8)));
    }

    // Generic (current vmangos, Stonetavern): the GUID names the mail, so the server's check
    // GetMail(counter) with a matching text id passes.
    [Fact]
    public void Generic_SendsMailGuid()
    {
        var (textId, guid) = Read(WorldClient.BuildMailTextQuery(TextId, MailId, ServerFork.Generic).GetData()!);

        Assert.Equal(TextId, textId);
        Assert.Equal(0x7000UL, guid >> 48);
        Assert.Equal(MailId, (uint)guid);
        Assert.Equal(0x7000_0000_0001_81CDUL, guid);
    }

    // Kronos: the same 12 bytes the proxy has always sent (text id, mail id, 0).
    [Fact]
    public void Kronos_KeepsTheOldBytes()
    {
        byte[] data = WorldClient.BuildMailTextQuery(TextId, MailId, ServerFork.Kronos).GetData()!;

        var expected = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(0, 4), TextId);
        BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(4, 4), (int)MailId);
        BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(8, 4), 0);
        Assert.Equal(expected, data);
    }

    // A mail id with the top bit set (the list reads it as int32) keeps all 32 bits in the low half
    // and never spills into the high part.
    [Fact]
    public void Generic_LargeMailId_StaysInLowHalf()
    {
        var (_, guid) = Read(WorldClient.BuildMailTextQuery(TextId, 0x8000_0001u, ServerFork.Generic).GetData()!);

        Assert.Equal(0x7000_0000_8000_0001UL, guid);
    }
}
