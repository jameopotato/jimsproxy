using System;
using System.Collections.Generic;
using System.Threading;

namespace HermesProxy.World.Client;

// JimsProxy (#586): one 1.12 ready check as the modern client sees it.
//
// A 1.12 server never ends a ready check, and it forwards each answer to the raid leader only
// (vmangos HandleRaidReadyCheckOpcode). The modern client keeps its ready check icons, and the
// Yes/No popup, until it is told the check is over. Without an end, a member is left with a
// pending icon on every raid frame until /reload, and a leader is left the same way for anyone
// who never answered. So the proxy keeps the check's deadline and ends it.
//
// Three threads call in: the server packet thread (start, answers), the client socket thread
// (the player's own start and answer) and the deadline timer. Checks are rare, so a lock covers
// the state.
internal sealed class ReadyCheckTracker
{
    // A 1.12 client gives a check 30 s: the member's popup, and the window in which the leader
    // tallies answers. Giving the modern client the same keeps a modern answer inside it.
    public const ulong LegacyDurationMs = 30_000;

    // End a second after the 30 s the client was given, so its own check is already over.
    public const long EndMarginMs = 1_000;

    public enum EndAction
    {
        None,
        // This proxy saw the real answers (the leader, or a member the leader shared them
        // with): end the check the normal way, which shows anyone who never answered as not ready.
        Complete,
        // No answers ever reached this proxy: once the client's 30 s are up, mark every member
        // ready, which clears each icon without a chat line.
        Clear,
        // As Clear, and the player's own popup is still open, so end the check to close it.
        ClearAndComplete,
    }

    private readonly object _lock = new();
    private readonly HashSet<WowGuid128> _answered = new();
    private long _deadline; // Now() in ms; 0 = no check to end
    private bool _ownStartPending;
    private bool _ownPopupOpen;
    private int _serverAnswers;
    private int _sharedAnswers; // #588: answers the leader's proxy shared with this one

    internal Func<long> Now = static () => Environment.TickCount64;

    // The player's own client asked for a check (CMSG_DO_READY_CHECK). The 1.12 start that comes
    // back does not say who started it, so remember it here. The next start consumes it.
    public void OnOwnStartSent()
    {
        lock (_lock)
            _ownStartPending = true;
    }

    // An empty MSG_RAID_READY_CHECK arrived: a new check, which replaces any check still running.
    // The starter is the player when the player's own client asked for it, otherwise the leader
    // (on 1.12 only the leader can start one).
    public WowGuid128 Start(WowGuid128 player, WowGuid128 leader)
    {
        lock (_lock)
        {
            WowGuid128 starter = _ownStartPending ? player : leader;
            _ownStartPending = false;
            _answered.Clear();
            _serverAnswers = 0;
            _sharedAnswers = 0;
            // The modern client gives no popup to the player it is told started the check.
            _ownPopupOpen = starter != player;
            Volatile.Write(ref _deadline, Now() + (long)LegacyDurationMs + EndMarginMs);
            return starter;
        }
    }

    // The server forwarded a member's answer (only the leader receives these). Returns true when
    // every member the check waits for has now answered, so it ends here.
    public bool OnServerAnswer(WowGuid128 member, int expected)
    {
        lock (_lock)
        {
            if (_deadline == 0)
                return false; // the check is already over; a late answer ends nothing

            _serverAnswers++;
            _answered.Add(member);
            if (_answered.Count < expected)
                return false;

            Volatile.Write(ref _deadline, 0);
            return true;
        }
    }

    public bool IsRunning() => Volatile.Read(ref _deadline) != 0;

    // #588: the leader's proxy shared a member's answer. Returns false when no check is running
    // here, so a share that arrives late draws nothing.
    public bool OnSharedAnswer()
    {
        lock (_lock)
        {
            if (_deadline == 0)
                return false;
            _sharedAnswers++;
            return true;
        }
    }

    // #588: the leader's check ended. Returns true when that ends the check running here.
    public bool TakeSharedEnd()
    {
        lock (_lock)
        {
            if (_deadline == 0)
                return false;
            Volatile.Write(ref _deadline, 0);
            return true;
        }
    }

    // The player answered their own popup (CMSG_READY_CHECK_RESPONSE), which closes it.
    public void OnOwnAnswerSent()
    {
        lock (_lock)
            _ownPopupOpen = false;
    }

    public bool IsDue()
    {
        long deadline = Volatile.Read(ref _deadline);
        return deadline != 0 && Now() >= deadline;
    }

    // Milliseconds until the end is due (0 or less once it is), or null when no check is waiting to end.
    public long? MsUntilDue()
    {
        long deadline = Volatile.Read(ref _deadline);
        return deadline == 0 ? null : deadline - Now();
    }

    // Once the deadline has passed, says how to end the check, exactly once.
    public EndAction TakeExpired(bool playerIsLeader)
    {
        lock (_lock)
        {
            if (_deadline == 0 || Now() < _deadline)
                return EndAction.None;

            Volatile.Write(ref _deadline, 0);
            if (playerIsLeader || _serverAnswers > 0 || _sharedAnswers > 0)
                return EndAction.Complete;
            return _ownPopupOpen ? EndAction.ClearAndComplete : EndAction.Clear;
        }
    }
}
