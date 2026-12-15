using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HermesProxy.World;
using HermesProxy.World.Client;
using HermesProxy.World.Enums;
using HermesProxy.World.Server.Packets;
using Xunit;
using ServerFork = global::Framework.ServerFork;

namespace HermesProxy.Tests.World;

// JimsProxy (#586): a 1.12 server never ends a ready check and sends each answer to the raid
// leader only. The proxy ends the check for the modern client once its 30 s have run out: the
// normal end on the leader, a quiet clear on everyone else, plus the end when the player's own
// popup is still open.
public class ReadyCheckEndTests
{
    private static readonly WowGuid64 Self = new(HighGuidTypeLegacy.Player, 10);
    private static readonly WowGuid64 MemberA = new(HighGuidTypeLegacy.Player, 11);
    private static readonly WowGuid64 MemberB = new(HighGuidTypeLegacy.Player, 12);
    private static readonly WowGuid64 OfflineC = new(HighGuidTypeLegacy.Player, 13);

    private sealed class Harness
    {
        public readonly WorldClient Client = new();
        public readonly GameSessionData State = GameSessionData.CreateForTesting();
        public readonly List<ServerPacket> Sent = new();
        public readonly List<long> TimerDueMs = new();
        public readonly GlobalSessionData Session;
        public readonly WowGuid128 PartyGuid = WowGuid128.Create(HighGuidType703.Party, 1000);
        public long NowMs = 1_000_000;

        public Harness(WowGuid64 leader)
        {
            Session = (GlobalSessionData)RuntimeHelpers.GetUninitializedObject(typeof(GlobalSessionData));
            Session.GameState = State;
            Session.WorldClient = Client;
            State.CurrentPlayerGuid = Self.To128(State);
            Client.AttachSessionForTest(Session);
            Client.ClientSendSpyForTest = packet => Sent.Add(packet);
            Client.ReadyCheck.Now = () => NowMs;
            Client.ReadyCheckTimerSpyForTest = due => TimerDueMs.Add(due);

            var party = new PartyUpdate();
            party.PartyGUID = PartyGuid;
            party.LeaderGUID = leader.To128(State);
            party.PlayerList.Add(Member(Self, GroupMemberOnlineStatus.Online));
            party.PlayerList.Add(Member(MemberA, GroupMemberOnlineStatus.Online));
            party.PlayerList.Add(Member(MemberB, GroupMemberOnlineStatus.Online));
            party.PlayerList.Add(Member(OfflineC, GroupMemberOnlineStatus.Offline));
            State.CurrentGroups[0] = party;
        }

        private PartyPlayerInfo Member(WowGuid64 guid, GroupMemberOnlineStatus status)
            => new() { GUID = guid.To128(State), Status = status };

        // The 1.12 start is an empty MSG_RAID_READY_CHECK; an answer the server forwards to the
        // leader carries the member's guid and a uint8 state.
        public void StartCheck() => Dispatch(_ => { });

        public void ServerAnswer(WowGuid64 member, bool ready) => Dispatch(w =>
        {
            w.WriteGuid(member);
            w.WriteBool(ready);
        });

        private void Dispatch(System.Action<WorldPacket> body)
        {
            var writer = new WorldPacket(Opcode.MSG_RAID_READY_CHECK);
            body(writer);
            Client.DispatchLegacyPacketForTest(new WorldPacket(writer.GetOpcode(), writer.GetData()));
        }

        // Moves the clock and fires the deadline timer, as the real one would at that time.
        public void AdvanceTo(long msAfterStart, long startMs) { NowMs = startMs + msAfterStart; Client.OnReadyCheckTimer(); }

        public List<T> Of<T>() where T : ServerPacket => Sent.OfType<T>().ToList();
    }

    [Fact]
    public void Start_NamesTheLeader_AndGivesTheClient30Seconds()
    {
        var h = new Harness(leader: MemberA);

        h.StartCheck();

        var started = Assert.Single(h.Of<ReadyCheckStarted>());
        Assert.Equal(MemberA.To128(h.State), started.InitiatorGUID);
        Assert.Equal(30_000UL, started.Duration);
        Assert.Equal(h.PartyGuid, started.PartyGUID);
    }

    // vmangos (Generic) sends the start back to the player who asked, and lets an assistant start one.
    [Fact]
    public void Generic_StartThePlayersOwnClientAskedFor_NamesThePlayer_OnlyOnce()
    {
        var h = new Harness(leader: MemberA);

        Assert.Null(h.Client.BeginOwnReadyCheck(ServerFork.Generic));
        h.StartCheck();
        h.StartCheck();

        var started = h.Of<ReadyCheckStarted>();
        Assert.Equal(h.State.CurrentPlayerGuid, started[0].InitiatorGUID);
        Assert.Equal(MemberA.To128(h.State), started[1].InitiatorGUID);
    }

    [Fact]
    public void Leader_EveryOnlineMemberAnswers_EndsAtOnce_WithoutWaitingForTheOfflineOne()
    {
        var h = new Harness(leader: Self);
        long start = h.NowMs;
        h.StartCheck();

        h.ServerAnswer(MemberA, ready: true);
        Assert.Empty(h.Of<ReadyCheckCompleted>());
        h.ServerAnswer(MemberB, ready: false);
        Assert.Single(h.Of<ReadyCheckCompleted>());

        h.AdvanceTo(60_000, start);
        Assert.Single(h.Of<ReadyCheckCompleted>());
        Assert.Equal(2, h.Of<ReadyCheckResponse>().Count);
    }

    [Fact]
    public void Leader_AMemberNeverAnswers_EndsTheNormalWay_OnlyAfterTheDeadline()
    {
        var h = new Harness(leader: Self);
        long start = h.NowMs;
        h.StartCheck();
        h.ServerAnswer(MemberA, ready: true);

        h.AdvanceTo(30_999, start);
        Assert.Empty(h.Of<ReadyCheckCompleted>());

        h.AdvanceTo(31_000, start);
        Assert.Single(h.Of<ReadyCheckCompleted>());
        // The leader saw the real answers: no made-up ones.
        Assert.Single(h.Of<ReadyCheckResponse>());
    }

    [Fact]
    public void Leader_AnAnswerMissingFromOneCheck_DoesNotEndTheNextCheckEarly()
    {
        var h = new Harness(leader: Self);
        h.State.CurrentGroups[0]!.PlayerList.RemoveAll(p => p.Status == GroupMemberOnlineStatus.Offline);
        h.StartCheck();
        h.ServerAnswer(MemberA, ready: true);

        // The other member answers the second check: an answer left over from the first one
        // would make two and end it.
        h.StartCheck();
        h.ServerAnswer(MemberB, ready: true);

        Assert.Empty(h.Of<ReadyCheckCompleted>());
    }

    [Fact]
    public void Leader_ALateAnswerAfterTheEnd_IsShownButEndsNothing()
    {
        var h = new Harness(leader: Self);
        long start = h.NowMs;
        h.StartCheck();
        h.AdvanceTo(31_000, start);
        Assert.Single(h.Of<ReadyCheckCompleted>());

        h.ServerAnswer(MemberA, ready: true);
        h.ServerAnswer(MemberB, ready: true);

        Assert.Single(h.Of<ReadyCheckCompleted>());
        Assert.Equal(2, h.Of<ReadyCheckResponse>().Count);
    }

    [Fact]
    public void Member_WhoAnswered_IsClearedQuietly_EveryMemberIncludingItself()
    {
        var h = new Harness(leader: MemberA);
        long start = h.NowMs;
        h.StartCheck();
        h.Client.ReadyCheck.OnOwnAnswerSent();

        h.AdvanceTo(31_000, start);

        var clears = h.Of<ReadyCheckResponse>();
        Assert.Equal(4, clears.Count);
        Assert.All(clears, c => Assert.True(c.IsReady));
        Assert.All(clears, c => Assert.Equal(h.PartyGuid, c.PartyGUID));
        Assert.Contains(clears, c => c.Player == h.State.CurrentPlayerGuid);
        Assert.Empty(h.Of<ReadyCheckCompleted>());
    }

    [Fact]
    public void Member_WhosePopupIsStillOpen_IsClearedThenEnded()
    {
        var h = new Harness(leader: MemberA);
        long start = h.NowMs;
        h.StartCheck();

        h.AdvanceTo(31_000, start);

        Assert.Equal(4, h.Of<ReadyCheckResponse>().Count);
        Assert.IsType<ReadyCheckCompleted>(h.Sent[^1]);
        Assert.Single(h.Of<ReadyCheckCompleted>());
    }

    [Fact]
    public void Generic_AssistantWhoStartedTheCheck_HasNoPopup_AndIsClearedQuietly()
    {
        var h = new Harness(leader: MemberA);
        long start = h.NowMs;
        Assert.Null(h.Client.BeginOwnReadyCheck(ServerFork.Generic));
        h.StartCheck();

        h.AdvanceTo(31_000, start);

        Assert.Equal(4, h.Of<ReadyCheckResponse>().Count);
        Assert.Empty(h.Of<ReadyCheckCompleted>());
    }

    [Fact]
    public void TheEnd_HappensOnce()
    {
        var h = new Harness(leader: MemberA);
        long start = h.NowMs;
        h.StartCheck();

        h.AdvanceTo(31_000, start);
        int sent = h.Sent.Count;
        h.AdvanceTo(90_000, start);

        Assert.Equal(sent, h.Sent.Count);
    }

    // Kronos does not send the start back to the player who asked (seen 2026-12-13), so the
    // leader's own client never had a check and drew none of the answers.
    [Fact]
    public void Kronos_TheLeadersOwnStart_StartsTheCheckOnItsClient_AndAnswersEndIt()
    {
        var h = new Harness(leader: Self);

        var started = h.Client.BeginOwnReadyCheck(ServerFork.Kronos);

        Assert.NotNull(started);
        Assert.Equal(h.State.CurrentPlayerGuid, started!.InitiatorGUID);
        Assert.Equal(30_000UL, started.Duration);
        Assert.Equal(h.PartyGuid, started.PartyGUID);
        h.ServerAnswer(MemberA, ready: true);
        h.ServerAnswer(MemberB, ready: true);
        Assert.Single(h.Of<ReadyCheckCompleted>());
    }

    [Fact]
    public void Kronos_TheLeadersOwnStart_AMemberNeverAnswers_EndsAtTheDeadline()
    {
        var h = new Harness(leader: Self);
        long start = h.NowMs;
        h.Client.BeginOwnReadyCheck(ServerFork.Kronos);
        h.ServerAnswer(MemberA, ready: true);

        h.AdvanceTo(30_999, start);
        Assert.Empty(h.Of<ReadyCheckCompleted>());
        h.AdvanceTo(31_000, start);
        Assert.Single(h.Of<ReadyCheckCompleted>());
    }

    // Kronos ignores a start from an assistant. The leader's next check must still reach this
    // player as the leader's, with a popup (2026-12-13: it came through naming the player).
    [Fact]
    public void Kronos_AnAssistantsOwnStart_StartsNothing_AndTheLeadersNextCheckIsTheLeaders()
    {
        var h = new Harness(leader: MemberA);

        Assert.Null(h.Client.BeginOwnReadyCheck(ServerFork.Kronos));
        Assert.Null(h.Client.BeginOwnReadyCheck(ServerFork.Kronos));
        Assert.Empty(h.Sent);
        h.StartCheck();

        Assert.Equal(MemberA.To128(h.State), Assert.Single(h.Of<ReadyCheckStarted>()).InitiatorGUID);
    }

    [Fact]
    public void EveryStart_ArmsTheTimerForTheDeadline_31SecondsOut()
    {
        var h = new Harness(leader: MemberA);
        h.StartCheck();

        var k = new Harness(leader: Self);
        k.Client.BeginOwnReadyCheck(ServerFork.Kronos);

        Assert.Equal(new long[] { 31_000 }, h.TimerDueMs);
        Assert.Equal(new long[] { 31_000 }, k.TimerDueMs);
    }

    [Fact]
    public void ATimerThatFiresEarly_WaitsOutTheRest_ThenEnds()
    {
        var h = new Harness(leader: MemberA);
        long start = h.NowMs;
        h.StartCheck();
        int sent = h.Sent.Count;

        h.AdvanceTo(30_990, start);
        Assert.Equal(sent, h.Sent.Count);
        Assert.Equal(10, h.TimerDueMs[^1]);

        h.AdvanceTo(31_000, start);
        Assert.True(h.Sent.Count > sent);
    }

    [Fact]
    public void TheTimerAfterADisconnect_SendsNothing()
    {
        var h = new Harness(leader: MemberA);
        long start = h.NowMs;
        h.StartCheck();
        int sent = h.Sent.Count;
        h.Session.WorldClient = null;

        h.AdvanceTo(31_000, start);

        Assert.Equal(sent, h.Sent.Count);
    }

    [Fact]
    public void LeavingTheGroupBeforeTheDeadline_SendsNothing()
    {
        var h = new Harness(leader: MemberA);
        long start = h.NowMs;
        h.StartCheck();
        int sent = h.Sent.Count;
        h.State.CurrentGroups[0] = null;

        h.AdvanceTo(31_000, start);

        Assert.Equal(sent, h.Sent.Count);
    }
}
