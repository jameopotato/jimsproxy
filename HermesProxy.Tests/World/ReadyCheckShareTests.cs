using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using HermesProxy.World;
using HermesProxy.World.Client;
using HermesProxy.World.Enums;
using HermesProxy.World.Server.Packets;
using Xunit;

namespace HermesProxy.Tests.World;

// JimsProxy (#588): a 1.12 server sends ready check answers to the raid leader only. The leader's
// proxy passes them on as hidden raid addon messages, and each member's proxy turns them into the
// answer packets its client's raid frames draw.
public class ReadyCheckShareTests
{
    private static readonly WowGuid64 Self = new(HighGuidTypeLegacy.Player, 10);
    private static readonly WowGuid64 MemberA = new(HighGuidTypeLegacy.Player, 11);
    private static readonly WowGuid64 MemberB = new(HighGuidTypeLegacy.Player, 12);

    private sealed class Harness
    {
        public readonly WorldClient Client = new();
        public readonly GameSessionData State = GameSessionData.CreateForTesting();
        public readonly GlobalSessionData Session;
        public readonly List<ServerPacket> Sent = new();
        public readonly List<string> Shared = new();
        public readonly WowGuid128 PartyGuid = WowGuid128.Create(HighGuidType703.Party, 1000);
        public long NowMs = 1_000_000;

        public Harness(WowGuid64 leader)
        {
            Session = (GlobalSessionData)RuntimeHelpers.GetUninitializedObject(typeof(GlobalSessionData));
            Session.GameState = State;
            Session.WorldClient = Client;
            Session.ReadyCheckShare = true;
            State.CurrentPlayerGuid = Self.To128(State);
            Client.AttachSessionForTest(Session);
            Client.ClientSendSpyForTest = packet => Sent.Add(packet);
            Client.ReadyCheck.Now = () => NowMs;
            Client.ReadyCheckTimerSpyForTest = _ => { };
            Client.ReadyCheckShareSpyForTest = text => Shared.Add(text);

            var party = new PartyUpdate();
            party.PartyGUID = PartyGuid;
            party.LeaderGUID = leader.To128(State);
            party.PartyFlags |= GroupFlags.Raid;
            foreach (var guid in new[] { Self, MemberA, MemberB })
                party.PlayerList.Add(new PartyPlayerInfo { GUID = guid.To128(State), Status = GroupMemberOnlineStatus.Online });
            State.CurrentGroups[0] = party;
        }

        private void Legacy(Opcode opcode, System.Action<WorldPacket> body)
        {
            var writer = new WorldPacket(opcode);
            body(writer);
            Client.DispatchLegacyPacketForTest(new WorldPacket(writer.GetOpcode(), writer.GetData()));
        }

        public void StartCheck() => Legacy(Opcode.MSG_RAID_READY_CHECK, _ => { });

        public void ServerAnswer(WowGuid64 member, bool ready) => Legacy(Opcode.MSG_RAID_READY_CHECK, w =>
        {
            w.WriteGuid(member);
            w.WriteBool(ready);
        });

        // A 1.12 SMSG_MESSAGECHAT as the server relays raid chat: type, language, sender, the
        // text with its length (counting the NUL) and the chat tag.
        public void RaidAddonChat(WowGuid64 sender, string text, ChatMessageTypeVanilla type = ChatMessageTypeVanilla.Raid) => Legacy(Opcode.SMSG_CHAT, w =>
        {
            w.WriteUInt8((byte)type);
            w.WriteUInt32((uint)Language.Addon);
            w.WriteGuid(sender);
            if (type == ChatMessageTypeVanilla.Party)
                w.WriteGuid(sender);
            byte[] bytes = Encoding.Latin1.GetBytes(text);
            w.WriteUInt32((uint)bytes.Length + 1);
            w.WriteBytes(bytes);
            w.WriteUInt8(0);
            w.WriteUInt8(0); // chat tag
        });

        public void AdvanceTo(long msAfterStart, long startMs) { NowMs = startMs + msAfterStart; Client.OnReadyCheckTimer(); }

        public List<T> Of<T>() where T : ServerPacket => Sent.OfType<T>().ToList();
    }

    [Fact]
    public void AnAnswerAndTheEnd_RoundTrip()
    {
        Assert.True(ReadyCheckShare.TryDecode(ReadyCheckShare.EncodeAnswer(MemberA, true) + "\0", out var kind, out var player, out bool ready));
        Assert.Equal(ReadyCheckShare.Kind.Answer, kind);
        Assert.Equal(MemberA, player);
        Assert.True(ready);

        Assert.True(ReadyCheckShare.TryDecode(ReadyCheckShare.EncodeEnd(), out kind, out _, out _));
        Assert.Equal(ReadyCheckShare.Kind.End, kind);

        Assert.True(ReadyCheckShare.IsShare("JPRC\tA\tzz\t1"));
        Assert.False(ReadyCheckShare.TryDecode("JPRC\tA\tzz\t1", out _, out _, out _));
        Assert.False(ReadyCheckShare.IsShare("JPRCX\tA"));
        Assert.False(ReadyCheckShare.IsShare("LHC40\tsomething"));
    }

    [Fact]
    public void Leader_SharesEachAnswer_AndTheEndWhenEveryoneHasAnswered()
    {
        var h = new Harness(leader: Self);
        h.StartCheck();

        h.ServerAnswer(MemberA, ready: true);
        h.ServerAnswer(MemberB, ready: false);

        Assert.Equal(new[]
        {
            ReadyCheckShare.EncodeAnswer(MemberA, true),
            ReadyCheckShare.EncodeAnswer(MemberB, false),
            ReadyCheckShare.EncodeEnd(),
        }, h.Shared);
    }

    [Fact]
    public void Leader_WithSharingOff_SharesNothing()
    {
        var h = new Harness(leader: Self);
        h.Session.ReadyCheckShare = false;
        h.StartCheck();

        h.ServerAnswer(MemberA, ready: true);

        Assert.Empty(h.Shared);
    }

    [Fact]
    public void Leader_AnAnswerOutsideACheck_IsNotShared()
    {
        var h = new Harness(leader: Self);

        h.ServerAnswer(MemberA, ready: true);

        Assert.Empty(h.Shared);
    }

    [Fact]
    public void NotTheLeader_SharesNothing()
    {
        var h = new Harness(leader: MemberA);
        h.StartCheck();

        h.ServerAnswer(MemberB, ready: true); // a server that sends answers to assistants too

        Assert.Empty(h.Shared);
    }

    [Fact]
    public void Member_TheLeadersShares_DrawLive_AndItsEndEndsTheCheck()
    {
        var h = new Harness(leader: MemberA);
        long start = h.NowMs;
        h.StartCheck();

        h.RaidAddonChat(MemberA, ReadyCheckShare.EncodeAnswer(MemberB, false));

        var answer = Assert.Single(h.Of<ReadyCheckResponse>());
        Assert.Equal(MemberB.To128(h.State), answer.Player);
        Assert.False(answer.IsReady);
        Assert.Equal(h.PartyGuid, answer.PartyGUID);
        Assert.Empty(h.Of<ChatPkt>());

        h.RaidAddonChat(MemberA, ReadyCheckShare.EncodeEnd());
        Assert.Single(h.Of<ReadyCheckCompleted>());

        h.AdvanceTo(31_000, start);
        Assert.Single(h.Of<ReadyCheckCompleted>());
        Assert.Single(h.Of<ReadyCheckResponse>());
    }

    [Fact]
    public void Member_PartyChatShares_WorkToo()
    {
        var h = new Harness(leader: MemberA);
        h.StartCheck();

        h.RaidAddonChat(MemberA, ReadyCheckShare.EncodeAnswer(MemberB, true), ChatMessageTypeVanilla.Party);

        Assert.True(Assert.Single(h.Of<ReadyCheckResponse>()).IsReady);
    }

    [Fact]
    public void Member_WithSharedAnswers_EndsTheNormalWayAtTheDeadline()
    {
        var h = new Harness(leader: MemberA);
        long start = h.NowMs;
        h.StartCheck();
        h.Client.ReadyCheck.OnOwnAnswerSent();
        h.RaidAddonChat(MemberA, ReadyCheckShare.EncodeAnswer(MemberB, true));

        h.AdvanceTo(31_000, start);

        // No made-up answers: the shared ones are real, so the stock end shows who didn't answer.
        Assert.Single(h.Of<ReadyCheckResponse>());
        Assert.Single(h.Of<ReadyCheckCompleted>());
    }

    [Fact]
    public void ASharesFromSomeoneOtherThanTheLeader_IsDropped()
    {
        var h = new Harness(leader: MemberA);
        h.StartCheck();

        h.RaidAddonChat(MemberB, ReadyCheckShare.EncodeAnswer(MemberA, true));

        Assert.Empty(h.Of<ReadyCheckResponse>());
        Assert.Empty(h.Of<ChatPkt>());
    }

    [Fact]
    public void AShareOutsideACheck_DrawsNothing()
    {
        var h = new Harness(leader: MemberA);

        h.RaidAddonChat(MemberA, ReadyCheckShare.EncodeAnswer(MemberB, true));
        h.RaidAddonChat(MemberA, ReadyCheckShare.EncodeEnd());

        Assert.Empty(h.Sent);
    }

    [Fact]
    public void TheLeadersOwnShare_ComingBackFromTheServer_IsDropped()
    {
        var h = new Harness(leader: Self);
        h.StartCheck();
        int sent = h.Sent.Count;

        h.RaidAddonChat(Self, ReadyCheckShare.EncodeAnswer(MemberA, true));

        Assert.Equal(sent, h.Sent.Count);
    }
}
