using HermesProxy;
using HermesProxy.World;
using HermesProxy.World.Client;
using HermesProxy.World.Enums;
using Xunit;

namespace HermesProxy.Tests.World;

// JimsProxy (#589): an auction house invoice mail (won / sold) showed no buyer or seller name on the 1.14
// client, on Kronos and on vmangos. 1.12 servers write the other player as a space-padded hex GUID
// low; the modern client wants its own GUID text form, "Player-<realm>-<counter>". The bodies below
// are copied from Kronos captures.
public class AuctionInvoiceBodyTests
{
    static readonly GameSessionData Session = GameSessionData.CreateForTesting();

    static string Rewrite(MailType senderType, string subject, string body)
        => WorldClient.AuctionInvoiceBodyForClient(senderType, subject, body, guid => guid.To128(Session));

    static string PlayerText(ulong counter)
        => WowGuid128.Create(HighGuidType703.Player, counter).ToClientGuidString();

    [Fact]
    public void Won_SellerBecomesPlayerText_SumsUnchanged()
    {
        Assert.Equal("Player-1-0000EB10:84:84",
            Rewrite(MailType.Auction, "2836:0:1", "            eb10:84:84"));
    }

    [Fact]
    public void Sold_BuyerBecomesPlayerText_SumsUnchanged()
    {
        Assert.Equal("Player-1-00008154:44994:44994:200:2249",
            Rewrite(MailType.Auction, "9060:0:2", "            8154:44994:44994:200:2249"));
    }

    // The text must name the same GUID the proxy gives that player everywhere else, or the client's
    // name lookup asks for a GUID the proxy never handed out.
    [Fact]
    public void PlayerText_MatchesTheProxysPlayerGuid()
    {
        Assert.Equal(PlayerText(0x10f48) + ":30000:30000",
            Rewrite(MailType.Auction, "2452:0:1", "           10f48:30000:30000"));
    }

    [Fact]
    public void NoPlayerInRecord_BecomesNullGuidText()
    {
        Assert.Equal("0000000000000000:500:500",
            Rewrite(MailType.Auction, "2836:0:1", "               0:500:500"));
    }

    // Expired (3), cancelled (5), outbid (0): no invoice, nothing to rewrite.
    [Theory]
    [InlineData("4234:0:3", "")]
    [InlineData("11144:0:5", "")]
    [InlineData("16735:0:0", "")]
    public void NonInvoiceKinds_Untouched(string subject, string body)
    {
        Assert.Equal(body, Rewrite(MailType.Auction, subject, body));
    }

    // A player's letter whose text happens to look like an invoice stays as written.
    [Fact]
    public void PlayerMail_Untouched()
    {
        const string body = "            eb10:84:84";
        Assert.Equal(body, Rewrite(MailType.Normal, "2836:0:1", body));
    }

    // A held list can be sent again; a body already in the client's form stays as it is.
    [Fact]
    public void AlreadyRewritten_Untouched()
    {
        const string body = "Player-1-0000EB10:84:84";
        Assert.Equal(body, Rewrite(MailType.Auction, "2836:0:1", body));
    }

    [Fact]
    public void UnreadableRecord_Untouched()
    {
        const string body = "hello:1:2";
        Assert.Equal(body, Rewrite(MailType.Auction, "2836:0:2", body));
    }
}
