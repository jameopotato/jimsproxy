using Framework;
using Framework.Logging;
using HermesProxy.Enums;
using HermesProxy.World.Enums;
using HermesProxy.World.Objects;
using HermesProxy.World.Server.Packets;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HermesProxy.World.Client;

public partial class WorldClient
{
    // JimsProxy (PR #161 follow-up): how long after HandleSpellFailure peeks a
    // pending cast we wait for the trailing SMSG_CAST_FAILED before assuming
    // the legacy server isn't sending one. 2.5s is comfortably longer than
    // any observed CAST_FAILED arrival on vmangos/Twinstar (~1ms after FAILURE)
    // and shorter than feels-laggy to the user when the pathological Kronos
    // case kicks in (target-dies-mid-cast, no trailing CAST_FAILED).
    private const long WatchdogWindowMs = 2500;
    private const int AutoRepeatRetryFallbackDelayMs = 1500;
    private const int AutoRepeatRetryMinDelayMs = 500;
    private const int AutoRepeatRetryMaxDelayMs = 3500;

    // JimsProxy (Spell Success Kit Reset): the duplicate-GO defer now lives in Settings.RefireSpellGoDeferMs (frame-clearing, was a fixed 8ms = under one frame = same-frame as the original, defeating the point).

    // JimsProxy (observed-refire): HandleSpellStartOrGo sets this when an observed caster's SPELL_GO paired with a seen START; HandleSpellGo reads it once to schedule the clean-frame refire (single-threaded WC thread).
    private bool _observedGoStartPaired;

    // JimsProxy (dup-failure frame hold): deliver a batch of held dup failures, in hold order.
    // Runs on the WorldClient receive thread at a release site — always AFTER the started
    // cast's terminal event forwarded (or when the anchor entry is gone), never between a
    // START and its GO.
    private void DeliverHeldDupFailures(List<GameSessionData.HeldDupFailure> held, string release)
    {
        foreach (var item in held)
        {
            if (item.SuppressAck != null)
            {
                // Stale releases can land in a transfer window where the client-facing
                // socket is already gone — the client is resetting its own state then,
                // so dropping the ack is correct, and an NRE here would DC the session.
                GetSession().InstanceSocket?.SendCastRequestFailed(item.SuppressAck, false, SpellCastResultClassic.DontReport);
            }
            else
                foreach (var pkt in item.Packets)
                    SendPacketToClient(pkt);
            if (Framework.Settings.DebugOutput)
                Log.Event("cast.fail.dup_flushed", new
                {
                    spell_id = item.SpellId,
                    reason_id = item.ReasonId,
                    held_ms = Environment.TickCount64 - item.HeldAtMs,
                    release,
                });
        }
    }

    // JimsProxy (dup-failure frame hold): self-healing release for held dup failures whose
    // started anchor cast left PendingNormalCasts through a path other than its GO / real
    // CAST_FAILED (watchdog eviction, parse-failure drain, destroy eviction, world-transfer
    // clear). They must still be DELIVERED — an unanswered dup press strands the client's
    // action button lit. Run on every local cast event, mirroring RunWatchdogEviction.
    private void ReleaseStaleHeldDupFailures()
    {
        var gameState = GetSession().GameState;
        if (gameState.HeldDupFailureCount == 0)
            return;
        var stale = gameState.TakeStaleHeldDupFailures();
        if (stale != null)
            DeliverHeldDupFailures(stale, "stale");
    }

    // Handlers for SMSG opcodes coming the legacy world server
    [PacketHandler(Opcode.SMSG_SEND_KNOWN_SPELLS)]
    void HandleSendKnownSpells(WorldPacket packet)
    {
        SendKnownSpells spells = new SendKnownSpells();
        spells.InitialLogin = packet.ReadBool();
        ushort spellCount = packet.ReadUInt16();
        // JimsProxy (vanilla synthesized spell crit): rebuild the known-spells set on every
        // SMSG_SEND_KNOWN_SPELLS so the synthesis path can walk talent passive auras (Holy
        // Power, Critical Mass, Tidal Mastery, etc.) that the legacy server doesn't surface
        // as visible auras. InitialLogin == true sends the full list; subsequent updates may
        // be deltas, so we don't clear unconditionally.
        if (spells.InitialLogin)
        {
            GetSession().GameState.CurrentPlayerKnownSpells.Clear();
            GetSession().GameState.SynthesizedTalentRanks.Clear();
            // JimsProxy (respec cast lock): a fresh spellbook is authoritative — nothing pending.
            GetSession().GameState.ClearRespecCastLock();
        }
        for (ushort i = 0; i < spellCount; i++)
        {
            uint spellId;
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_1_0_9767))
                spellId = packet.ReadUInt32();
            else
                spellId = packet.ReadUInt16();
            spells.KnownSpells.Add(spellId);
            GetSession().GameState.CurrentPlayerKnownSpells.Add(spellId);
            packet.ReadInt16();
        }
        // Talent-passive-rank injection (LibClassicDurations etc. break without this).
        // Inline into the initial SendKnownSpells list so the modern client treats every
        // synthesized predecessor as already-known at login — no spell-learned toast spam,
        // no separate SMSG_LEARNED_SPELLS round-trip. Reconcile after building the list so
        // SynthesizedTalentRanks reflects the same state we're about to emit.
        var realKnown = GetSession().GameState.CurrentPlayerKnownSpells;
        var synthesizedSet = GetSession().GameState.SynthesizedTalentRanks;
        foreach (var sid in realKnown)
        {
            if (!GameData.TalentRankPredecessors.TryGetValue(sid, out var preds))
                continue;
            foreach (var pred in preds)
            {
                if (realKnown.Contains(pred))
                    continue;
                if (synthesizedSet.Add(pred))
                    spells.KnownSpells.Add(pred);
            }
        }
        SendPacketToClient(spells);

        ushort cooldownCount = packet.ReadUInt16();
        if (cooldownCount != 0)
        {
            SendSpellHistory histories = new SendSpellHistory();
            for (ushort i = 0; i < cooldownCount; i++)
            {
                SpellHistoryEntry history = new SpellHistoryEntry();

                uint spellId;
                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_1_0_9767))
                    spellId = packet.ReadUInt32();
                else
                    spellId = packet.ReadUInt16();
                history.SpellID = spellId;

                uint itemId;
                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V4_2_2_14545))
                    itemId = packet.ReadUInt32();
                else
                    itemId = packet.ReadUInt16();
                history.ItemID = itemId;

                history.Category = packet.ReadUInt16();
                history.RecoveryTime = packet.ReadInt32();
                history.CategoryRecoveryTime = packet.ReadInt32();

                histories.Entries.Add(history);

                // JimsProxy (Kronos Chronoboon): capture item on-use cooldowns so HandleShowBank can repaint
                // a banked boon's sweep — the client gets the spell cooldown now but won't bind it to a bank
                // item that only becomes visible when the bank opens. Keyed by on-use spell; endTick = now+left.
                if (history.ItemID != 0 && history.RecoveryTime > 0)
                {
                    GetSession().GameState.ChronoboonOnUseCooldownEndMs[history.SpellID] = Environment.TickCount64 + history.RecoveryTime;
                    // JimsProxy (Kronos Chronoboon): also keyed by item entry — the boon's store and restore are
                    // DIFFERENT spells, so a lookup via the current template's on-use spell misses the cooldown
                    // left by the other state's use. Item-entry key finds it regardless.
                    GetSession().GameState.LoginItemCooldownByItemEntry[history.ItemID] = (history.SpellID, Environment.TickCount64 + history.RecoveryTime);
                }
            }
            SendPacketToClient(histories, Opcode.SMSG_SEND_UNLEARN_SPELLS);
        }

        // These packets don't exist in Vanilla.
        if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            SendPacketToClient(new SendUnlearnSpells());
            SendPacketToClient(new SendSpellCharges());
        }
    }

    [PacketHandler(Opcode.SMSG_SUPERCEDED_SPELLS)]
    void HandleSupercededSpells(WorldPacket packet)
    {
        SupercededSpells spells = new SupercededSpells();
        uint spellId;
        uint supercededId;
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
        {
            supercededId = packet.ReadUInt32();
            spellId = packet.ReadUInt32();
        }
        else
        {
            supercededId = packet.ReadUInt16();
            spellId = packet.ReadUInt16();
        }
        spells.SpellID.Add(spellId);
        spells.Superceded.Add(supercededId);
        // JimsProxy (cast-block-unknown-spells): keep CurrentPlayerKnownSpells in sync
        // so the outbound CMSG_CAST_SPELL guard sees the actual server-side known set.
        // Without this, a rank-up replaces the action-bar binding but the proxy still
        // thinks the old rank is known and never tracks the new one.
        // Ban defense: the server really removed the old rank — drop it and confirm (clear
        // without restore) any matching pending speculative removal.
        GetSession().GameState.ApplySupercededSpellKnownState(spellId, supercededId);
        // Clear in-flight trainer-buy on rank-upgrade response too — match on either
        // the new or the superseded id so we don't strand stale in-flight state.
        if (GetSession().GameState.InFlightTrainerBuySpellId == spellId
            || GetSession().GameState.InFlightTrainerBuySpellId == supercededId)
        {
            GetSession().GameState.InFlightTrainerBuySpellId = 0u;
            GetSession().GameState.InFlightTrainerBuyTickMs = 0;
        }
        SendPacketToClient(spells);
        ReconcileTalentRankInjection();
    }

    [PacketHandler(Opcode.SMSG_LEARNED_SPELL)]
    void HandleLearnedSpell(WorldPacket packet)
    {
        LearnedSpells spells = new LearnedSpells();
        uint spellId = packet.ReadUInt32();
        spells.Spells.Add(spellId);
        // JimsProxy (cast-block-unknown-spells + racial-downrank restore): records the learn and,
        // for the pending trainer buy, restores the speculatively-removed predecessor — a learn
        // with no SUPERCEDED_SPELLS means the server kept the lower rank (see the op's doc for
        // the supersede-ordering and no-response ban-safety analysis).
        uint restoredPredecessor = GetSession().GameState.ApplyLearnedSpellKnownState(spellId);
        if (restoredPredecessor != 0)
        {
            Log.Event("spell.trainer_buy.predecessor_restored_on_learn", new
            {
                learned_spell_id = spellId,
                predecessor_spell_id = restoredPredecessor,
            });
        }
        // Clear in-flight trainer-buy on confirmed learn so the next CMSG
        // for the same spell isn't dropped as a stale duplicate.
        if (GetSession().GameState.InFlightTrainerBuySpellId == spellId)
        {
            GetSession().GameState.InFlightTrainerBuySpellId = 0u;
            GetSession().GameState.InFlightTrainerBuyTickMs = 0;
        }
        SendPacketToClient(spells);
        ReconcileTalentRankInjection();
    }

    // Reconciles SynthesizedTalentRanks against the real CurrentPlayerKnownSpells set.
    // For every known spell that's a talent rank, the proxy needs the modern client's
    // known-spells set to also contain every LOWER-rank spell id of the same talent —
    // otherwise addons probing IsPlayerSpell(rank1Id) get false even when the player
    // has spent points there (vanilla server LearnTalent calls RemoveSpell on the
    // previous rank, so only the highest stays in the server-side known list).
    //
    // Computes the delta between the *desired* synthesized set (predecessors of every
    // real known spell, minus anything the server already grants directly) and the
    // *current* synthesized set, then emits SMSG_LEARNED_SPELLS / SMSG_UNLEARNED_SPELLS
    // to bring the modern client in line. Both packets cap at 8 spells per emit, so
    // large deltas (e.g. respec wiping 30+ ranks) are split across multiple packets.
    // The LEARNED packets carry SuppressMessaging so the client doesn't fire a
    // "new spell learned" toast or callback for synthesized ranks.
    private void ReconcileTalentRankInjection()
    {
        if (GameData.TalentRankPredecessors.Count == 0)
            return;

        var realKnown = GetSession().GameState.CurrentPlayerKnownSpells;
        var synthesized = GetSession().GameState.SynthesizedTalentRanks;

        var desired = new HashSet<uint>();
        foreach (var sid in realKnown)
        {
            if (!GameData.TalentRankPredecessors.TryGetValue(sid, out var preds))
                continue;
            foreach (var p in preds)
            {
                if (!realKnown.Contains(p))
                    desired.Add(p);
            }
        }

        var toAdd = new List<uint>();
        foreach (var d in desired)
            if (!synthesized.Contains(d))
                toAdd.Add(d);

        var toRemove = new List<uint>();
        foreach (var s in synthesized)
            if (!desired.Contains(s))
                toRemove.Add(s);

        if (toAdd.Count == 0 && toRemove.Count == 0)
            return;

        // Apply tracking first so any callback re-entering through a packet handler sees
        // the post-reconcile state.
        foreach (var x in toAdd) synthesized.Add(x);
        foreach (var x in toRemove) synthesized.Remove(x);

        const int BatchSize = 8;
        for (int offset = 0; offset < toAdd.Count; offset += BatchSize)
        {
            var batch = new LearnedSpells();
            batch.SuppressMessaging = true;
            for (int j = offset; j < toAdd.Count && j < offset + BatchSize; j++)
                batch.Spells.Add(toAdd[j]);
            SendPacketToClient(batch);
        }
        for (int offset = 0; offset < toRemove.Count; offset += BatchSize)
        {
            var batch = new UnlearnedSpells();
            batch.SuppressMessaging = true;
            for (int j = offset; j < toRemove.Count && j < offset + BatchSize; j++)
                batch.Spells.Add(toRemove[j]);
            SendPacketToClient(batch);
        }

        Log.Event("spell.talent_rank_injection.reconciled", new
        {
            added = toAdd.Count,
            removed = toRemove.Count,
            real_known = realKnown.Count,
            synthesized = synthesized.Count,
        });
    }

    [PacketHandler(Opcode.SMSG_SEND_UNLEARN_SPELLS)]
    void HandleSendUnlearnSpells(WorldPacket packet)
    {
        SendUnlearnSpells spells = new SendUnlearnSpells();
        uint spellCount = packet.ReadUInt32();
        var knownSpellsSendUnlearn = GetSession().GameState.CurrentPlayerKnownSpells;
        for (uint i = 0; i < spellCount; i++)
        {
            uint spellId = packet.ReadUInt32();
            spells.Spells.Add(spellId);
            // JimsProxy (cast-block-unknown-spells): drop unlearned spells from the
            // proxy-side known set so the CMSG_CAST_SPELL guard matches the real server state.
            knownSpellsSendUnlearn.Remove(spellId);
            ReleaseRespecLockedSpell(spellId);
        }
        SendPacketToClient(spells);
        ReconcileTalentRankInjection();
    }

    [PacketHandler(Opcode.SMSG_UNLEARNED_SPELLS)]
    void HandleUnlearnedSpells(WorldPacket packet)
    {
        UnlearnedSpells spells = new UnlearnedSpells();
        uint spellId;
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_1_0_9767))
            spellId = packet.ReadUInt32();
        else
            spellId = packet.ReadUInt16();
        spells.Spells.Add(spellId);
        // JimsProxy (cast-block-unknown-spells): GMs deleveling players (PTR) and talent
        // respecs (live) both unlearn spells via this opcode. Without removing from the
        // proxy-side known set, the outbound CMSG_CAST_SPELL guard would still allow casts
        // for unlearned spells — same autoban path Nellag confirmed (server treats CMSG_CAST_SPELL
        // for an unknown spell as cheating and bans).
        GetSession().GameState.CurrentPlayerKnownSpells.Remove(spellId);
        ReleaseRespecLockedSpell(spellId);
        SendPacketToClient(spells);
        ReconcileTalentRankInjection();
    }

    // JimsProxy (respec cast lock): the server confirmed this spell is gone, so the known-set check
    // now covers it — hand it back from the speculative lock. Logs the moment the wipe drains.
    private void ReleaseRespecLockedSpell(uint spellId)
    {
        if (!GetSession().GameState.ReleaseRespecLockedSpell(spellId, out int remaining))
            return;
        if (remaining == 0 && Framework.Settings.DebugOutput)
            Log.Event("spell.respec_lock.drained", new { last_spell_id = spellId });
    }

    // JimsProxy (stuck-logout-stun): drain and hex-dump whatever the server appended beyond the
    // fields we parse — the 2026-07-17 incident's CAST_RESULTs were 7 bytes on the wire, one more
    // than the vanilla spellId+status+reason layout accounts for. Only called from the
    // cast.result.while_stuck_stun captures, after all regular fields are consumed.
    private static string ReadTrailingBytesHex(WorldPacket packet)
    {
        if (!packet.CanRead())
            return "";
        var sb = new System.Text.StringBuilder();
        int guard = 0;
        while (packet.CanRead() && guard++ < 16)
            sb.Append(packet.ReadUInt8().ToString("X2"));
        return sb.ToString();
    }

    [PacketHandler(Opcode.SMSG_CAST_FAILED)]
    void HandleCastFailed(WorldPacket packet)
    {
        // JimsProxy (PR #161 follow-up): clean up any prior peek that didn't
        // get its own trailing CAST_FAILED — happens occasionally on Kronos
        // for cast-time + target-dies. Self-healing on every cast event.
        GetSession().RunWatchdogEviction();
        // JimsProxy (dup-failure frame hold): after the watchdog may have evicted a started
        // cast, deliver any held dup failures whose anchor died — same self-healing cadence.
        ReleaseStaleHeldDupFailures();

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            packet.ReadUInt8(); // cast count

        uint spellId = packet.ReadUInt32();
        if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            var status = packet.ReadUInt8();
            if (status != 2)
            {
                // JimsProxy (stuck-logout-stun): while an artificial logout stun is live the
                // server emits unsolicited own-cast CAST_RESULTs (2026-07-17 incident: one per
                // Defensive State proc, ~2 s cadence) that the drop paths in this handler swallow
                // silently. Their raw decode is the only record of WHAT the server refuses and
                // WHY — capture while the condition is active. Twin below for status==2.
                if (GetSession().GameState.StuckStunDetectedThisLogin)
                    Log.Event("cast.result.while_stuck_stun", new
                    {
                        spell_id = spellId,
                        status = status,
                        trailing_hex = ReadTrailingBytesHex(packet),
                    });

                // JimsProxy (#442): this discard used to be INVISIBLE in the JSONL — a rejection
                // swallowed here is the difference between a leaked queue entry self-healing and
                // jamming the whole session, and the 2026-07 silent-lockout investigation lost days
                // to not being able to see it. Ungated: bounded by the rate of own-cast RESULT
                // packets — rejections plus proc-driven status!=2 results (e.g. Defensive State
                // 5302, ~2 s cadence in the 2026-07-17 stuck-stun capture) — a few lines a minute
                // in heavy combat at worst.
                Log.Event("cast.result.discarded", new
                {
                    spell_id = spellId,
                    status = status,
                });

                // JimsProxy (engineering-malfunction jam): a discarded CAST_FAILED can be a
                // server-side substitute (e.g. Goblin Mortar -> Malfunction Explosion 13261) that
                // preempted a forwarded item-use cast (13237). The item-use then never starts and
                // never fails on its own, so it sits forwarded-unstarted and HasForwardedPendingCast()
                // jams every later press ("can't cast" until relog). Clear that orphan now — instant,
                // no timeout, item-use-only — and release its button state silently.
                if (GetSession().GameState.TryEvictForwardedItemUseCast(spellId, out var orphan) && orphan != null)
                {
                    GetSession().InstanceSocket.SendCastRequestFailed(orphan, false, SpellCastResultClassic.DontReport);
                    Log.Event("cast.item_use_orphan_evicted", new { evicted_spell_id = orphan.SpellId, trigger_spell_id = spellId });
                }
                return;
            }
        }

        uint reason = packet.ReadUInt8();
        if (LegacyVersion.InVersion(ClientVersionBuild.V2_0_1_6180, ClientVersionBuild.V3_0_2_9056))
            packet.ReadUInt8(); // cast count
        int arg1 = 0;
        int arg2 = 0;
        if (packet.CanRead())
            arg1 = packet.ReadInt32();
        if (packet.CanRead())
            arg2 = packet.ReadInt32();

        // JimsProxy (stuck-logout-stun): twin of the status!=2 capture above — a failed-status
        // result's reason names the server's enforcement (e.g. 100 = vanilla Stunned).
        if (GetSession().GameState.StuckStunDetectedThisLogin)
            Log.Event("cast.result.while_stuck_stun", new
            {
                spell_id = spellId,
                status = 2,
                reason_id = reason,
                arg1 = arg1,
                arg2 = arg2,
                trailing_hex = ReadTrailingBytesHex(packet),
            });

        // JimsProxy (H7): NotReady / SpellInProgress is a duplicate-rejection — the press the
        // server bounced because another cast of the same spell is already in progress. Its
        // CAST_FAILED must consume the UNSTARTED dup entry, NOT the started entry whose SPELL_GO
        // is still in flight (preferStarted=false below). Real failures (OOR, LoS, OOM) fall
        // through to the main path and resolve the started cast (preferStarted=true).
        bool isTransientReason = reason == (uint)SpellCastResultVanilla.NotReady ||
                                 reason == (uint)SpellCastResultVanilla.SpellInProgress;

        // JimsProxy (#379 form-exit): a REAL failure crossing the form-exit defer must retract
        // the not-yet-sent START (see CancelFormExitDeferredCast). Transient dup-rejections
        // leave it — the started cast is healthy and its GO will pair the deferred START.
        if (!isTransientReason)
            CancelFormExitDeferredCast(spellId, "cast_failed");

        // JimsProxy (rtt-prefire, Knocker): while a knock loop is live for this spell, transient
        // rejections are expected chaff — the deliberate early knocks bouncing off the still-armed
        // server GCD (NOT_READY) or the occupied caster (SpellInProgress). Swallow them WITHOUT
        // consuming or acking the pending entry: a later knock inside the window is still
        // eligible to land, and the loop self-terminates on START/GO/real failure (the entry
        // leaves the non-started set) or on supersession. The loop's final bounce arrives after
        // IsKnockActiveForSpell drops and resolves the press through the normal transient paths
        // below. Real failures carry non-transient reasons and flow through unaffected. This is
        // our-architecture equivalent of SugarProxy's AddFailedPacket chaff buffering —
        // adjudicated purely by packet pairing, never by clocks.
        if (isTransientReason && GetSession().GameState.IsKnockActiveForSpell(spellId))
        {
            if (Framework.Settings.DebugOutput)
                Log.Event("cast.knock_chaff_swallowed", new { spell_id = spellId, reason_id = reason });
            return;
        }

        // JimsProxy (transient-no-dismiss-started): a transient failure (NOT_READY /
        // SpellInProgress) is the server rejecting a DUPLICATE press, never an interrupt of the
        // cast already in progress — the server never starts a cast and then rejects it with a
        // pre-cast reason. If no unstarted duplicate is still queued to consume (the on-START
        // sweep already cleared + acked it), this rejection is stale — drop it BEFORE the
        // suppression branch and the dequeue below, both of which would otherwise fall back to
        // the STARTED cast and dismiss its bar (the "interrupted but fired" desync, and in queue
        // mode the client-side START→CastFailed→GO one-frame contradiction that orphans the cast
        // kit — the #394 looping sound). Originally gated to LowLatencyMode on the premise that
        // queue mode sends no dups; the #394 JSONL disproved that — the GCD-boundary held-release
        // timer race double-forwards in queue mode too (see ForwardHeldGcdCast's supersede skip).
        // Real failures (OOR/LoS/OOM) are non-transient and unaffected. Next-melee / auto-repeat
        // slots live outside PendingNormalCasts — a transient rejection matching one of those
        // must still flow to the special-cast branch below to resolve and clear its slot.
        if (isTransientReason &&
            !GetSession().GameState.HasNonStartedPendingCastForSpell(spellId) &&
            GetSession().GameState.CurrentClientNextMeleeCast?.SpellId != spellId &&
            GetSession().GameState.CurrentClientAutoRepeatCast?.SpellId != spellId)
        {
            if (Framework.Settings.DebugOutput)
                Log.Event("cast.transient_stale_dropped", new { spell_id = spellId });
            return;
        }

        // JimsProxy: optional suppression of transient cast errors (NotReady = GCD active,
        // SpellInProgress = cast bar active). Useful with Low Latency Mode where mid-GCD
        // presses reach the server and bounce back. The 1.14 client's "Suppress Error Speech"
        // setting covers audio but not the red error text; this covers both.
        // JimsProxy (raptor-strike-wedge): a suppressed transient failure matching a special slot must fall through to the special-cast branch below — returning early leaves the slot occupied forever and HandleCastSpell locally rejects every later press until relog.
        bool suppressTransient = Settings.SuppressSpellCastErrors && isTransientReason;
        bool matchesSpecialSlot =
            GetSession().GameState.CurrentClientNextMeleeCast?.SpellId == spellId ||
            GetSession().GameState.CurrentClientAutoRepeatCast?.SpellId == spellId;

        if (suppressTransient && !matchesSpecialSlot)
        {
            // JimsProxy (suppress-ack-stuck-button): suppress the red error text, but STILL ack
            // the client so the action-button pending/lit state clears. Under LowLatencyMode the
            // mid-GCD press was forwarded immediately and bounced back NOT_READY/SpellInProgress;
            // the SPELL_FAILURE broadcast is already skipped for the local caster, and this dequeue
            // is the proxy's LAST record of the press — so returning silently strands the button
            // lit forever (the later ClearNonStartedNormalCasts sweep can't help; the entry is
            // gone). SendCastRequestFailed emits a SpellPrepare first (only if never started, so
            // the client can match by CastID) then a CastFailed(DontReport) — clears the button
            // with no popup / error sound. Mirrors the item-use-orphan eviction ack above.
            // preferStarted:false (H7, from #372): consume the UNSTARTED dup, leave the started cast for its GO.
            if (GetSession().GameState.TryDequeuePendingNormalCast(spellId, out var suppressedCast, preferStarted: false) && suppressedCast != null)
            {
                // JimsProxy (dup-failure frame hold): if this dup's started twin is still in
                // flight, even the DontReport ack rides the hold — whether a DontReport
                // CastFailed skips the client's (unit, visualID) kit-cancel sweep is unproven,
                // and the ack loses nothing by arriving one terminal later.
                if (!suppressedCast.HasStarted &&
                    GetSession().GameState.HasStartedPendingCastForSpell(spellId))
                {
                    GetSession().GameState.HoldDupFailure(new GameSessionData.HeldDupFailure
                    {
                        SpellId = suppressedCast.SpellId,
                        SuppressAck = suppressedCast,
                        ReasonId = reason,
                        HeldAtMs = Environment.TickCount64,
                    });
                    if (Framework.Settings.DebugOutput)
                        Log.Event("cast.fail.dup_held", new
                        {
                            spell_id = suppressedCast.SpellId,
                            reason_id = reason,
                            path = "suppress_ack",
                        });
                }
                else
                    GetSession().InstanceSocket.SendCastRequestFailed(suppressedCast, false, SpellCastResultClassic.DontReport);
            }
            Log.Event("cast.error_suppressed", new
            {
                spell_id = spellId,
                reason_id = reason,
            });
            return;
        }

        // JimsProxy HealComm bridge: SMSG_CAST_FAILED targets the local
        // caster directly, so any pending resurrection cast tracked for
        // us is now cancelled — emit HC-1.0 stop so 1.12-native listeners
        // clear the rez indicator on their unit frames.
        // JimsProxy (dup-failure frame hold rider): transient reasons (NotReady /
        // SpellInProgress) are dup-press rejections, never an interrupt of the cast in
        // progress (the #397 axiom: the server never starts a cast and then rejects it with a
        // pre-cast reason) — firing the stop for them falsely cleared the rez indicator while
        // the real cast was still casting. Real failures keep firing exactly as before.
        if (!isTransientReason)
            GetSession().HealCommBridge.OnLocalPlayerSpellStop(spellId);

        // Check special casts first - try next melee, then auto repeat
        ClientCastRequest? specialCast = null;
        bool isAutoRepeat = false;

        if (GetSession().GameState.CurrentClientNextMeleeCast != null &&
            GetSession().GameState.CurrentClientNextMeleeCast!.SpellId == spellId)
        {
            specialCast = GetSession().GameState.CurrentClientNextMeleeCast;
        }
        else if (GetSession().GameState.CurrentClientAutoRepeatCast != null &&
                 GetSession().GameState.CurrentClientAutoRepeatCast!.SpellId == spellId)
        {
            specialCast = GetSession().GameState.CurrentClientAutoRepeatCast;
            isAutoRepeat = true;
        }

        if (specialCast != null)
        {
            CastFailed failed = new();
            failed.SpellID = specialCast.SpellId;
            failed.SpellXSpellVisualID = specialCast.SpellXSpellVisualId;
            // JimsProxy (raptor-strike-wedge): keep the error text suppressed for transient bounces.
            failed.Reason = suppressTransient
                ? (uint)SpellCastResultClassic.DontReport
                : LegacyVersion.ConvertSpellCastResult(reason);
            failed.CastID = specialCast.ServerGUID;
            failed.FailedArg1 = arg1;
            failed.FailedArg2 = arg2;
            SendPacketToClient(failed);

            if (isAutoRepeat && IsRetryableAutoRepeatFailure(reason))
            {
                ScheduleAutoRepeatRetry(specialCast);
            }
            else if (isAutoRepeat)
            {
                GetSession().GameState.CurrentClientAutoRepeatCast = null;
            }
            else
                GetSession().GameState.CurrentClientNextMeleeCast = null;

            // JimsProxy (gated at merge, diagnostics policy): fires on EVERY special-slot
            // failure — including each Auto Shot out-of-range bounce while kiting — so it
            // must not reach DebugOutput-off field logs.
            if (Framework.Settings.DebugOutput)
            {
                Log.Event("cast.special_slot_failure_resolved", new
                {
                    spell_id = spellId,
                    reason_id = reason,
                    slot = isAutoRepeat ? "auto_repeat" : "next_melee",
                    suppressed = suppressTransient,
                    retry_scheduled = isAutoRepeat && IsRetryableAutoRepeatFailure(reason),
                });
            }
        }
        // Look up pending normal cast by SpellId (queue-based, FIFO order). A transient
        // duplicate-rejection (NotReady/SpellInProgress reaching here with suppression off)
        // fails the unstarted dup; a real failure resolves the started cast. See H7.
        else if (GetSession().GameState.TryDequeuePendingNormalCast(spellId, out var pendingCast, preferStarted: !isTransientReason))
        {
            // JimsProxy (PR #161 follow-up — movement preemption): if this
            // cast was marked when the user started moving, the modern client
            // sent CMSG_CANCEL_CAST and is waiting for SMSG_CAST_FAILED to
            // confirm. Suppressing CastFailed entirely makes the bar linger
            // for the legacy round-trip (~150-200ms — observed as a "small
            // delay" by testers). Emit CastFailed with DontReport so the
            // client gets its ack instantly with no popup or error sound.
            // Skip the SpellPrepare (no point prepping a cast we're failing).
            bool movementSuppressed = pendingCast!.MovementCancelled;
            uint effectiveReason = movementSuppressed
                ? (uint)SpellCastResultClassic.DontReport
                : LegacyVersion.ConvertSpellCastResult(reason);
            if (movementSuppressed)
            {
                Log.Event("cast.movement_cancel_suppressed", new
                {
                    queue = "normal",
                    spell_id = pendingCast.SpellId,
                    client_cast_id = pendingCast.ClientGUID.ToString(),
                });
                // DIAGNOSTIC (stuck-spell investigation): remove when closed
                if (Framework.Settings.DebugOutput)
                    Log.Event("cast.movement_resolved", new
                    {
                        spell_id = pendingCast.SpellId,
                        resolved_via = "cast_failed",
                        ms_from_mark = pendingCast.MarkedAtTickMs > 0
                            ? Environment.TickCount64 - pendingCast.MarkedAtTickMs
                            : 0L,
                        client_cast_id = pendingCast.ClientGUID.ToString(),
                    });
            }
            // JimsProxy (dup-failure frame hold, the #394 collision strand): a dup press's
            // failure resolved while its same-spell STARTED cast is still in flight. Delivering
            // it now can land it in the same client frame as that cast's SPELL_GO (Stonetavern
            // batches the dup rejection into the tick that completes the cast — 2/2 specimens in
            // the 2026-08-14 reporter JSONL, both at Δ0-1ms from the GO). The failure's CastID is
            // correct (the dup's), but the client's kit-cancel sweep runs by (unit, visualID) —
            // a same-frame FAILED+GO can tear the live kit ahead of its end-event close and
            // orphan the loop sound. Build everything exactly as before, but HOLD the delivery;
            // released after the started cast's terminal event forwards (GO / real CAST_FAILED /
            // eviction sweep) — SugarProxy's AddFailedPacket shape, keyed on data dependency,
            // never a clock. MovementCancelled acks are exempt: the client is blocked on them
            // (its own cancel awaits the confirm — the #161 bar-linger), and they never carry a
            // live same-spell started twin anyway.
            bool holdAsDup = !pendingCast.HasStarted && !movementSuppressed &&
                GetSession().GameState.HasStartedPendingCastForSpell(spellId);

            // JimsProxy (stuck action button, RE round 15, 2026-09-08): a never-started press used
            // to get a SpellPrepare (client id -> server id) here and then the CastFailed on the
            // server id. That re-key left the client's press object pinned in its casting state
            // with the action button lit until relog (three live PTR specimens under the harness,
            // about one in ten rejected heal-spam frames, all on this path). A press the client
            // has never been told to re-key now fails on its CLIENT id with no PREPARE, the
            // duplicate-drop shape that has never stuck; a rejected press never gets a START or
            // GO, so the client has no use for the server id. An off-GCD press was re-keyed at
            // forward time, so it keeps the old shape (the same PREPARE again, then the server
            // id); a started cast keeps the server id it was re-keyed to at START.
            SpellPrepare? dupPrepare = null;
            if (!movementSuppressed && pendingCast.NeedsPrepareBeforeFailure)
            {
                SpellPrepare prepare2 = new SpellPrepare();
                prepare2.ClientCastID = pendingCast.ClientGUID;
                prepare2.ServerCastID = pendingCast.ServerGUID;
                if (holdAsDup)
                    dupPrepare = prepare2;
                else
                    SendPacketToClient(prepare2);
            }

            CastFailed failed = new();
            failed.SpellID = pendingCast.SpellId;
            failed.SpellXSpellVisualID = pendingCast.SpellXSpellVisualId;
            failed.Reason = effectiveReason;
            failed.CastID = pendingCast.FailureCastId;
            // T1 (identity-pinned): a real failure terminates the STARTED cast — stamp it with the
            // recorded START CastID (popped FIFO) and consume the FIFO entry so a later same-spell
            // GO can't pop this now-resolved cast's CastID. Transient dup rejections resolve the
            // UNSTARTED dup (HasStarted=false, no FIFO entry) and leave the started cast's entry.
            if (pendingCast.HasStarted &&
                GetSession().GameState.TryPopForwardedStartCastId(pendingCast.SpellId, out var pinnedFailCastId))
                failed.CastID = pinnedFailCastId;
            failed.FailedArg1 = arg1;
            failed.FailedArg2 = arg2;
            if (holdAsDup)
            {
                var held = new GameSessionData.HeldDupFailure
                {
                    SpellId = pendingCast.SpellId,
                    ReasonId = reason,
                    HeldAtMs = Environment.TickCount64,
                };
                if (dupPrepare != null)
                    held.Packets.Add(dupPrepare);
                held.Packets.Add(failed);
                GetSession().GameState.HoldDupFailure(held);
                if (Framework.Settings.DebugOutput)
                    Log.Event("cast.fail.dup_held", new
                    {
                        spell_id = pendingCast.SpellId,
                        reason_id = reason,
                        path = "cast_failed",
                    });
            }
            else
            {
                SendPacketToClient(failed);

                // JimsProxy (#485 self-side measurement): the forwarded CastFailed is the packet
                // that dismisses the LOCAL player's own cast bar — the one client-bound
                // terminator with no log event, which left "did our own bar die and the cast
                // fire anyway" unanswerable from field logs (observed casters have
                // spell.failed_other.routed / spell.failure.routed; this had nothing).
                // DebugOutput-gated per the diagnostics rubric: fires on every real local cast
                // failure, normal flow. Emitted on the IMMEDIATE-delivery path only: a held
                // dup's later delivery is logged by cast.fail.dup_flushed, and a
                // was_started=true failure is never held (the hold predicate requires an
                // unstarted dup), so the killed-then-fired sweep population always lands here
                // with a delivery-accurate timestamp.
                if (Framework.Settings.DebugOutput)
                    Log.Event("cast.failed.routed", new
                    {
                        spell_id = pendingCast.SpellId,
                        reason_raw = reason,
                        reason_effective = effectiveReason,
                        cast_id_low = failed.CastID.GetCounter(),
                        was_started = pendingCast.HasStarted,
                        movement_suppressed = movementSuppressed,
                    });
            }

            // JimsProxy (transient-no-dismiss-started): under LowLatencyMode the SPELL_FAILURE
            // deferred the caster-side visual-cancel to here so the REAL reason drives it. A real
            // failure of a STARTED cast still needs its casting-pose / channel visual cancelled (the
            // 1.14 client doesn't reliably do it from CAST_FAILED alone) — mirror HandleSpellFailure's
            // cast-failure-stuck-visual cleanup. Transient dup-rejections and movement-cancelled casts
            // never reach here started, so this is real failures only.
            if (Settings.LowLatencyMode && pendingCast.HasStarted && !movementSuppressed)
            {
                uint resolvedVisual = GameData.GetSpellVisualIdFromXSpellVisual(pendingCast.SpellXSpellVisualId);
                if (resolvedVisual != 0)
                {
                    CancelSpellVisual cancelVisual = new CancelSpellVisual();
                    cancelVisual.Source = GetSession().GameState.CurrentPlayerGuid;
                    cancelVisual.SpellVisualID = (int)resolvedVisual;
                    SendPacketToClient(cancelVisual);
                }
            }

            // JimsProxy (dup-failure frame hold): this failure terminated the STARTED cast —
            // its terminal is on the wire, so release any dup failures held against it, after
            // it (a FAILED+FAILED frame contradicts nothing; the kit is closing via the real
            // terminator that just went out).
            if (pendingCast.HasStarted)
            {
                var heldOnTerminator = GetSession().GameState.TakeHeldDupFailures(pendingCast.SpellId);
                if (heldOnTerminator != null)
                    DeliverHeldDupFailures(heldOnTerminator, "terminator");
            }

            var gameState = GetSession().GameState;
            var heldCastTimeDrop = gameState.ClearHeldCastTimeCast();
            if (heldCastTimeDrop != null)
                GetSession().InstanceSocket.SendCastRequestFailed(heldCastTimeDrop, false);
            if (!gameState.IsGcdHoldActive() && !gameState.HasForwardedPendingCast())
            {
                var heldCast = gameState.TakeHeldCastIfReady();
                if (heldCast != null)
                {
                    Log.Event("spell.held_fire_on_failure", new
                    {
                        failed_spell_id = spellId,
                        held_spell_id = heldCast.SpellId,
                    });
                    gameState.OnGcdHeldCastFire?.Invoke(heldCast);
                }
            }
        }
        // JimsProxy (fifo-terminator-symmetry): no pending entry at all — if the FIFO holds a
        // forwarded START CastID, this failure is that orphan cast's terminator (its pending
        // entry was evicted before the START arrived). POP the entry and forward the failure on
        // the popped CastID so the client closes the bar it actually opened and the FIFO head
        // stays aligned for later same-spell casts (the mining cast-bar-overrun wedge).
        else if (GetSession().GameState.TryPopForwardedStartCastId(spellId, out var orphanFailCastId))
        {
            CastFailed orphanFailed = new();
            orphanFailed.SpellID = spellId;
            orphanFailed.SpellXSpellVisualID = GameData.GetSpellVisual(spellId);
            orphanFailed.Reason = LegacyVersion.ConvertSpellCastResult(reason);
            orphanFailed.CastID = orphanFailCastId;
            orphanFailed.FailedArg1 = arg1;
            orphanFailed.FailedArg2 = arg2;
            SendPacketToClient(orphanFailed);
            Log.Event("cast.orphan_start_failure_resolved", new
            {
                spell_id = spellId,
                reason_id = reason,
                cast_id = orphanFailCastId.ToString(),
            });
        }
    }

    [PacketHandler(Opcode.SMSG_PET_CAST_FAILED, ClientVersionBuild.Zero, ClientVersionBuild.V2_0_1_6180)]
    void HandlePetCastFailed(WorldPacket packet)
    {
        // Vanilla SMSG_PET_CAST_FAILED wire format varies between server flavors:
        //   cMaNGOS / vmangos canonical:  uint32 SpellID, uint8 Result.
        //   Kronos 5 (TrinityCore-1.12):  uint32 SpellID only (4 body bytes).
        // The original implementation always read SpellID + uint8 status, gated on
        // status==2, then read another uint8 reason. On Kronos 5 that meant:
        //   (a) the very first ReadUInt8 ran past end-of-buffer when SpellID
        //       consumed the entire 4-byte body → IndexOutOfRangeException in
        //       the world-client receive loop → connection died → a follow-on
        //       CMSG_CHAT_ADDON_MESSAGE NRE'd HandleAddonMessage → process crash;
        //   (b) on cMaNGOS-style 5-byte bodies, reason!=2 silently dropped the
        //       failure (action button stayed lit), and reason==2 crashed on the
        //       second ReadUInt8.
        // Repro that surfaced the crash: warlock /cast Consume Shadows on a pet
        // that's full-HP via macro (Kronos 5, captured in
        // jimsproxy-20260510-115151.jsonl, packet body size 4).
        uint spellId = packet.ReadUInt32();
        bool hasReason = packet.CanRead();
        uint legacyReason = hasReason ? packet.ReadUInt8() : 0u;

        // Look up pending pet cast by SpellId (queue-based, FIFO order)
        if (!GetSession().GameState.TryDequeuePendingPetCast(spellId, out var pendingCast))
        {
            // JimsProxy: CMSG_PET_ACTION (player presses a pet ability button)
            // doesn't populate PendingPetCasts the way CMSG_PET_CAST_SPELL does,
            // so a failed pet action arrives here with no pending entry to match.
            // Previously we logged and dropped, leaving the modern client's pet
            // UI in a stuck "casting" state because it never received a failure
            // signal for the press it had locally predicted. Warlock testers
            // report this as "pet sound stuck" / "stuck pet animation" — the
            // modern client appears to loop the casting indicator + any tied
            // sound until /reload.
            //
            // Emit a defensive fallback PetCastFailed with a deterministic
            // CastID (matching the seed pattern HandleSpellStartOrGo uses for
            // pet casts so a future CastID match still works) and DontReport
            // reason — the client unwinds button + state cleanly without a
            // misleading popup. Also send CancelSpellVisual for any visual
            // kit anchored on press: pet auto-cast spells like 7809 / 17735 /
            // 17850 DO have valid SpellVisualKit entries in modern Classic
            // 1.14.2 (unlike spells 75 / 5019), so the cancel actually lands.
            var petGuid = GetSession().GameState.CurrentPetGuid;
            // Defense in depth: only emit the fallback when we have a real
            // spell ID and a real pet GUID to anchor the synthesized CastID
            // and CancelSpellVisual source. SpellID == 0 would produce a
            // wonky CastID the client almost certainly ignores; targeting an
            // empty pet GUID is meaningless.
            if (!petGuid.IsEmpty() && spellId != 0)
            {
                uint spellVisual = GameData.GetSpellVisual(spellId);
                uint resolvedSpellVisualId = GameData.GetSpellVisualIdFromXSpellVisual(spellVisual);
                if (resolvedSpellVisualId != 0)
                {
                    CancelSpellVisual cancelVisual = new CancelSpellVisual();
                    cancelVisual.Source = petGuid;
                    cancelVisual.SpellVisualID = (int)resolvedSpellVisualId;
                    SendPacketToClient(cancelVisual);
                }

                PetCastFailed fallback = new PetCastFailed();
                fallback.SpellID = spellId;
                fallback.Reason = (uint)SpellCastResultClassic.DontReport;
                fallback.CastID = WowGuid128.Create(
                    HighGuidType703.Cast,
                    SpellCastSource.Normal,
                    (uint)(GetSession().GameState.CurrentMapId ?? 0),
                    spellId,
                    (ulong)spellId + petGuid.GetCounter());
                SendPacketToClient(fallback);

                Log.Event("pet.cast_failed.no_pending", new
                {
                    spell_id = spellId,
                    has_reason = hasReason,
                    legacy_reason = legacyReason,
                    fallback_sent = true,
                    pet_guid_low = petGuid.GetCounter(),
                    spell_visual = spellVisual,
                    resolved_visual_id = resolvedSpellVisualId,
                });
            }
            else
            {
                Log.Event("pet.cast_failed.no_pending", new
                {
                    spell_id = spellId,
                    has_reason = hasReason,
                    legacy_reason = legacyReason,
                    fallback_sent = false,
                    pet_guid_empty = petGuid.IsEmpty(),
                    spell_id_zero = spellId == 0,
                });
            }
            return;
        }

        // JimsProxy (PR #161 follow-up — movement preemption parity): mirror
        // the player-side suppression. If the pet's pending cast was marked
        // MovementCancelled, force the reason to DontReport so no popup or
        // error sound fires while still acking the cancel to the client.
        bool movementSuppressed = pendingCast!.MovementCancelled;
        if (!pendingCast.HasStarted && !movementSuppressed)
        {
            SpellPrepare prepare2 = new SpellPrepare();
            prepare2.ClientCastID = pendingCast.ClientGUID;
            prepare2.ServerCastID = pendingCast.ServerGUID;
            SendPacketToClient(prepare2);
        }

        PetCastFailed spell = new PetCastFailed();
        spell.SpellID = spellId;
        // If movement-suppressed OR the wire didn't carry a reason byte
        // (Kronos-style 4-byte body), send DontReport so the action button
        // releases without a misleading popup.
        spell.Reason = (movementSuppressed || !hasReason)
            ? (uint)SpellCastResultClassic.DontReport
            : LegacyVersion.ConvertSpellCastResult(legacyReason);
        spell.CastID = pendingCast.ServerGUID;
        SendPacketToClient(spell);

        Log.Event("pet.cast_failed.routed", new
        {
            spell_id = spellId,
            has_reason = hasReason,
            legacy_reason = legacyReason,
            translated_reason = spell.Reason,
            movement_suppressed = movementSuppressed,
            had_started = pendingCast.HasStarted,
            cast_id = pendingCast.ServerGUID.ToString(),
        });
    }

    [PacketHandler(Opcode.SMSG_PET_CAST_FAILED, ClientVersionBuild.V2_0_1_6180)]
    void HandlePetCastFailedTBC(WorldPacket packet)
    {
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            packet.ReadUInt8(); // cast count

        uint spellId = packet.ReadUInt32();

        // Look up pending pet cast by SpellId (queue-based, FIFO order)
        if (!GetSession().GameState.TryDequeuePendingPetCast(spellId, out var pendingCast))
            return;

        // JimsProxy (PR #161 follow-up — movement preemption parity): mirror
        // the player-side suppression. See HandlePetCastFailed for rationale.
        bool movementSuppressed = pendingCast!.MovementCancelled;
        if (!pendingCast.HasStarted && !movementSuppressed)
        {
            SpellPrepare prepare2 = new SpellPrepare();
            prepare2.ClientCastID = pendingCast.ClientGUID;
            prepare2.ServerCastID = pendingCast.ServerGUID;
            SendPacketToClient(prepare2);
        }

        PetCastFailed failed = new PetCastFailed();
        failed.SpellID = spellId;
        uint reason = packet.ReadUInt8();
        failed.Reason = movementSuppressed
            ? (uint)SpellCastResultClassic.DontReport
            : LegacyVersion.ConvertSpellCastResult(reason);
        failed.CastID = pendingCast.ServerGUID;

        if (packet.CanRead())
            failed.FailedArg1 = packet.ReadInt32();
        if (packet.CanRead())
            failed.FailedArg2 = packet.ReadInt32();

        SendPacketToClient(failed);
    }

    // JimsProxy (warlock-pet-gcd-on-failure): synth SMSG_PET_CAST_FAILED(DontReport) so the modern client releases its predicted pet-button GCD sweep for a failed pet cast. Silent (the fizzle already played); the client matches by SpellID since CMSG_PET_ACTION presses carry no client CastID.
    void SendPetGcdRelease(uint spellId, WowGuid128 castId)
    {
        PetCastFailed petFailed = new PetCastFailed();
        petFailed.SpellID = spellId;
        petFailed.Reason = (uint)SpellCastResultClassic.DontReport;
        petFailed.CastID = castId;
        SendPacketToClient(petFailed);
    }

    // JimsProxy (warlock-pet-gcd-on-failure): true if a CMSG_PET_CAST_SPELL for this spell is still queued — those get their own trailing SMSG_PET_CAST_FAILED, so the synthesized GCD release is gated to unqueued CMSG_PET_ACTION presses to avoid a double-fail.
    bool HasQueuedPetCast(uint spellId) =>
        GetSession().GameState.PendingPetCasts.Any(c => c.SpellId == spellId || (c.LegacySpellId != 0 && c.LegacySpellId == spellId));

    private static bool IsRetryableAutoRepeatFailure(uint reason)
    {
        uint classicReason = LegacyVersion.ConvertSpellCastResult(reason);
        return classicReason == (uint)SpellCastResultClassic.LineOfSight ||
               classicReason == (uint)SpellCastResultClassic.OutOfRange;
    }

    private void ScheduleAutoRepeatRetry(ClientCastRequest cast)
    {
        int delayMs = GetAutoRepeatRetryDelayMs(cast);
        // Legacy servers stop ranged auto-repeat after pre-shot LoS/range failures.
        // Keep the user's Shoot/Auto Shot intent alive at the natural ranged swing cadence.
        System.Threading.Tasks.Task.Delay(delayMs).ContinueWith(_ =>
        {
            try
            {
                var current = GetSession().GameState.CurrentClientAutoRepeatCast;
                if (!ReferenceEquals(current, cast))
                    return;

                GetSession().GameState.OnAutoRepeatRetry?.Invoke(cast);
            }
            catch
            {
                // Best-effort retry: a stale callback should never tear down the world session.
            }
        });
    }

    private int GetAutoRepeatRetryDelayMs(ClientCastRequest cast)
    {
        uint rangedAttackTime = GetSession().GameState.GetLegacyFieldValueUInt32(
            GetSession().GameState.CurrentPlayerGuid,
            UnitField.UNIT_FIELD_RANGEDATTACKTIME);
        int attackTimeMs = rangedAttackTime > 0
            ? (int)rangedAttackTime
            : AutoRepeatRetryFallbackDelayMs;
        attackTimeMs = Math.Clamp(attackTimeMs, AutoRepeatRetryMinDelayMs, AutoRepeatRetryMaxDelayMs);

        int elapsedSinceAttemptMs = (int)Math.Max(0, Environment.TickCount - cast.Timestamp);
        return Math.Clamp(
            attackTimeMs - elapsedSinceAttemptMs,
            AutoRepeatRetryMinDelayMs,
            AutoRepeatRetryMaxDelayMs);
    }

    [PacketHandler(Opcode.SMSG_SPELL_FAILED_OTHER)]
    void HandleSpellFailedOther(WorldPacket packet)
    {
        //MIRASU - capture raw payload for wire-format diagnosis (mob-cast-bar interrupt bug).
        //MIRASU   GetData() returns the full body buffer; we hex-dump the first ~32 bytes so we
        //MIRASU   can compare what Kronos sends vs what HandleSpellStartOrGo's packed-guid read
        //MIRASU   was working with. If GUID format differs, the synthesized CastID won't match
        //MIRASU   the cast bar's CastID and the modern client won't reset it.
        byte[] rawData = packet.GetData() ?? Array.Empty<byte>();
        string rawHex = Convert.ToHexString(rawData, 0, Math.Min(rawData.Length, 32));

        WowGuid128 casterUnit;
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            casterUnit = packet.ReadPackedGuid().To128(GetSession().GameState);
        else
            casterUnit = packet.ReadGuid().To128(GetSession().GameState);

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            packet.ReadUInt8(); // Cast Count

        uint spellId = packet.ReadUInt32();
        byte reason = 61;
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            reason = (byte)LegacyVersion.ConvertSpellCastResult(packet.ReadUInt8());

        // JimsProxy: dedup the auto-cast retry storm. Kronos pet auto-cast fires
        // SMSG_SPELL_FAILED_OTHER 5+/sec while a target is out of range / dying;
        // forwarding each one chains CancelSpellVisuals into a stuck cast sound on
        // the 1.14.2 client. The first failure carries all the state the client
        // needs; subsequent same-(caster, spell) failures within 500ms add nothing —
        // UNLESS the failure terminates a live tracked cast instance
        // (GameSessionData.ShouldDedupSpellFailedOther): that one is the instance's
        // only terminator and must always be forwarded, or the cast-hold kit strands
        // on the 1.14.2 client (2026-08-14 observed-skinning capture).
        const long DedupWindowMs = 500;
        long nowMs = Time.GetMSTime();
        var dedupKey = (casterUnit, spellId);
        if (GetSession().GameState.ShouldDedupSpellFailedOther(casterUnit, spellId, nowMs, DedupWindowMs, out long msSinceLastForwarded))
        {
            // JimsProxy (warlock-pet-gcd-on-failure): the visual/SpellFailure storm is deduped, but a double-clicked pet-bar press is a distinct failed cast whose predicted GCD sweep must still be released. Gated to unqueued presses (CMSG_PET_ACTION, deterministic seed CastID).
            bool dedupReleasePetGcd = GetSession().GameState.CurrentPetGuid == casterUnit && !HasQueuedPetCast(spellId);
            if (dedupReleasePetGcd)
                SendPetGcdRelease(spellId, WowGuid128.Create(HighGuidType703.Cast, SpellCastSource.Normal, (uint)GetSession().GameState.CurrentMapId!, spellId, spellId + casterUnit.GetCounter()));
            Log.Event("spell.failed_other.dedup_skipped", new
            {
                spellId,
                reason,
                casterCounter = casterUnit.GetCounter(),
                ms_since_last = msSinceLastForwarded,
                sentPetCastFailed = dedupReleasePetGcd,
            });
            return;
        }
        // Gated: this is the fix-working breadcrumb, not an unexpected-edge signature
        // (2026-08-18 review rubric — devs/testers run DebugOutput on).
        if (msSinceLastForwarded >= 0 && Framework.Settings.DebugOutput)
            Log.Event("spell.failed_other.dedup_bypassed_live_cast", new
            {
                spellId,
                reason,
                casterCounter = casterUnit.GetCounter(),
                ms_since_last = msSinceLastForwarded,
            });
        GetSession().GameState.RecentlyForwardedSpellFailedOther[dedupKey] = nowMs;

        WowGuid128 castId;
        uint spellVisual;
        // JimsProxy (#484): whether this terminator paired with the LIVE (newest) tracked
        // observed cast — the one whose bar is on screen. False only when it consumed a
        // superseded predecessor's entry; the interrupt-kit synthesis is gated on it.
        // Defaults true so the local/pet/fallback paths keep today's behavior.
        bool pairedLiveObservedCast = true;
        // Try to find pending cast info (peek, don't remove - this is informational).
        // Match by either modern SpellId or LegacySpellId for SoM-renumbered items.
        if (GetSession().GameState.CurrentPlayerGuid == casterUnit &&
            GetSession().GameState.PendingNormalCasts.FirstOrDefault(c => c.SpellId == spellId || (c.LegacySpellId != 0 && c.LegacySpellId == spellId)) is { } pendingNormal)
        {
            castId = pendingNormal.ServerGUID;
            spellVisual = pendingNormal.SpellXSpellVisualId;
            if (pendingNormal.LegacySpellId != 0)
                spellId = pendingNormal.SpellId;
        }
        else if (GetSession().GameState.CurrentPetGuid == casterUnit &&
                 GetSession().GameState.PendingPetCasts.FirstOrDefault(c => c.SpellId == spellId || (c.LegacySpellId != 0 && c.LegacySpellId == spellId)) is { } pendingPet)
        {
            castId = pendingPet.ServerGUID;
            spellVisual = pendingPet.SpellXSpellVisualId;
            if (pendingPet.LegacySpellId != 0)
                spellId = pendingPet.SpellId;
        }
        else
        {
            //MIRASU - Non-player caster: prefer the unique CastID minted at SPELL_START so
            //MIRASU   the dismiss references the same in-flight cast the modern client is
            //MIRASU   tracking. Falls back to the deterministic seed if no active cast was
            //MIRASU   recorded (e.g. SPELL_START was missed or arrived out of order).
            // JimsProxy (#484): pairs with the OLDEST tracked entry — when a rapid recast
            // superseded a predecessor, the predecessor's late cancel echo is the first
            // terminator to arrive and must consume the PREDECESSOR's ID, not the live
            // cast's. pairedLiveObservedCast=false marks that case: the interrupt-kit
            // synthesis below is skipped so the echo can't dismiss the on-screen bar.
            var activeKey = (casterUnit, spellId);
            if (GetSession().GameState.TryPairObservedTerminatorCastId(casterUnit, spellId, out var trackedCastId, out var pairedLive))
            {
                castId = trackedCastId;
                pairedLiveObservedCast = pairedLive;
                // JimsProxy (announced heals): the cast this failure was paired to has ended. If
                // it is the heal the HealComm bridge is tracking for this caster, the heal ends
                // here. By cast id: a 1.12 failure names only caster and spell, and the same
                // packets also report an earlier cast of that spell (44 logged casts of one
                // healer had such an echo about 80 ms after the next cast began).
                GetSession().HealCommBridge.OnRealSpellEndFromOther(casterUnit, spellId, trackedCastId, completed: false);
            }
            // JimsProxy: pet AUTO-CAST failure — pull the unique CastID stored at
            // SPELL_START in PetAutoCastActiveCastIds. Without this lookup, the
            // synthesized CancelSpellVisual below targets the deterministic seed
            // (spellId + casterCounter) instead of the in-flight cast, the 1.14.2
            // client doesn't recognize the dismiss, and Firebolt sound loops when
            // the target dies mid-cast.
            else if (GetSession().GameState.CurrentPetGuid == casterUnit &&
                     GetSession().GameState.PetAutoCastActiveCastIds.TryRemove(activeKey, out var petCastId))
                castId = petCastId;
            else
                castId = WowGuid128.Create(HighGuidType703.Cast, SpellCastSource.Normal, (uint)GetSession().GameState.CurrentMapId!, spellId, spellId + casterUnit.GetCounter());
            spellVisual = GameData.GetSpellVisual(spellId);
        }

        bool casterIsPlayer = GetSession().GameState.CurrentPlayerGuid == casterUnit;
        bool casterIsPet = GetSession().GameState.CurrentPetGuid == casterUnit;

        SpellFailure spell = new SpellFailure();
        spell.CasterUnit = casterUnit;
        spell.CastID = castId;
        spell.SpellID = spellId;
        spell.SpellXSpellVisualID = spellVisual;
        spell.Reason = reason;
        SendPacketToClient(spell);

        SpellFailedOther spell2 = new SpellFailedOther();
        spell2.CasterUnit = casterUnit;
        spell2.CastID = castId;
        spell2.SpellID = spellId;
        spell2.SpellXSpellVisualID = spellVisual;
        spell2.Reason = reason;
        SendPacketToClient(spell2);

        //MIRASU - For interrupted (kicked/counterspelled) mob casts, modern clients dismiss
        //MIRASU   the target-frame cast bar via SMSG_SPELL_INTERRUPT_LOG and a
        //MIRASU   SMSG_CANCEL_SPELL_VISUAL terminating the active visual kit. Vanilla 1.12
        //MIRASU   has neither opcode -- the proxy synthesizes both. We attribute the
        //MIRASU   interrupt to the local player (reliably the Kick/Counterspell source on
        //MIRASU   the JSONL stream) and resolve the SpellVisualID from the wrapper ID via
        //MIRASU   the SpellXSpellVisualToSpellVisual table loaded at startup.
        bool sentInterruptLog = false;
        bool sentCancelVisual = false;
        uint resolvedSpellVisualId = 0;
        // JimsProxy (mob-channel-cleanup-diag 2026-05-07): capture the actual GUIDs and
        // BackfireSpellID we stamp on the synthesized packets so a bug bundle can prove
        // whether either is being filled with the wrong value (e.g. player GUID instead
        // of mob GUID, or BackfireSpellID=0). Default 0 = packet was not synthesized.
        ulong interruptLogCasterLow = 0;
        ulong interruptLogVictimLow = 0;
        int interruptLogBackfireSpellId = 0;
        ulong cancelVisualSourceLow = 0;
        // JimsProxy (#484): pairedLiveObservedCast gate — InterruptLog/CancelSpellVisual are
        // caster-addressed (no cast identity on the wire), so when this terminator consumed a
        // superseded predecessor's entry they would dismiss the SUCCESSOR's on-screen bar and
        // kill its casting kit. Skip them; the FAILED_OTHER above still carries the
        // predecessor's CastID for the combat log.
        if (reason == 61 /* Interrupted */ && !casterIsPlayer && !casterIsPet && pairedLiveObservedCast)
        {
            SpellInterruptLog interruptLog = new SpellInterruptLog();
            interruptLog.Caster = GetSession().GameState.CurrentPlayerGuid;
            interruptLog.Victim = casterUnit;
            interruptLog.InterruptedSpellID = (int)spellId;
            //MIRASU - BackfireSpellID is the school-lockout dummy spell in retail. We don't
            //MIRASU   know the actual lockout ID from 1.12 wire (Kronos doesn't send it), so
            //MIRASU   loop the interrupted spell back. Theory: client may gate the
            //MIRASU   target-frame cast-bar dismiss on BackfireSpellID != 0, treating 0 as
            //MIRASU   "informational interrupt" that doesn't actually break the bar.
            interruptLog.BackfireSpellID = (int)spellId;
            SendPacketToClient(interruptLog);
            sentInterruptLog = true;
            interruptLogCasterLow = interruptLog.Caster.GetCounter();
            interruptLogVictimLow = interruptLog.Victim.GetCounter();
            interruptLogBackfireSpellId = interruptLog.BackfireSpellID;

            resolvedSpellVisualId = GameData.GetSpellVisualIdFromXSpellVisual(spellVisual);
            if (resolvedSpellVisualId != 0)
            {
                CancelSpellVisual cancelVisual = new CancelSpellVisual();
                cancelVisual.Source = casterUnit;
                cancelVisual.SpellVisualID = (int)resolvedSpellVisualId;
                SendPacketToClient(cancelVisual);
                sentCancelVisual = true;
                cancelVisualSourceLow = cancelVisual.Source.GetCounter();
            }
        }

        // Pet auto-cast failure (mirrors HandleSpellFailure fix). Defensive: if the
        // server ever broadcasts pet auto-cast failure via FAILED_OTHER, dismiss visual.
        if (casterIsPet && !sentCancelVisual)
        {
            resolvedSpellVisualId = GameData.GetSpellVisualIdFromXSpellVisual(spellVisual);
            if (resolvedSpellVisualId != 0)
            {
                CancelSpellVisual cancelVisual = new CancelSpellVisual();
                cancelVisual.Source = casterUnit;
                cancelVisual.SpellVisualID = (int)resolvedSpellVisualId;
                SendPacketToClient(cancelVisual);
                sentCancelVisual = true;
                cancelVisualSourceLow = cancelVisual.Source.GetCounter();
            }
        }

        // JimsProxy (warlock-pet-gcd-on-failure): Kronos reports failed pet-bar casts via FAILED_OTHER only — release the client's predicted pet-button GCD sweep. Gated to unqueued presses (CMSG_PET_ACTION); a queued CMSG_PET_CAST_SPELL gets its own trailing PetCastFailed. The dedup branch above covers double-clicks.
        bool sentPetCastFailed = false;
        if (casterIsPet && !HasQueuedPetCast(spellId))
        {
            SendPetGcdRelease(spellId, castId);
            sentPetCastFailed = true;
        }

        Log.Event("spell.failed_other.routed", new
        {
            spellId,
            reason,
            rawHex,
            casterCounter = casterUnit.GetCounter(),
            castIdCounter = castId.GetCounter(),
            casterIsPlayer,
            casterIsPet,
            // JimsProxy (2026-08-16): decoded guid kind (Player/Creature/Pet/...). casterIsPlayer
            // above means "caster is the LOCAL player" (CurrentPlayerGuid compare) — every OTHER
            // player logs false, so any caster-kind split keyed on the flag buckets other players
            // as mobs. Both corpora were mis-swept on exactly that this week. The flag stays for
            // tooling compatibility; new sweeps must key on casterKind.
            casterKind = casterUnit.GetHighType().ToString(),
            // JimsProxy (#484): false = this terminator consumed a superseded predecessor's
            // entry (interrupt-kit synthesis skipped). Always-on for corpus sweeps.
            pairedLiveCast = pairedLiveObservedCast,
            sentInterruptLog,
            sentCancelVisual,
            sentPetCastFailed,
            resolvedSpellVisualId,
            // Diagnostic: actual content of synthesized cleanup packets
            interruptLogCasterLow,
            interruptLogVictimLow,
            interruptLogBackfireSpellId,
            cancelVisualSourceLow,
            playerGuidLow = GetSession().GameState.CurrentPlayerGuid.GetCounter(),
        });
    }

    /// <summary>
    /// JimsProxy (strafe cancel-gap presentation parity): the client-bound SpellFailure
    /// reason for a movement-cancelled cast's trailing failure, or null to keep today's
    /// suppression. Forward/back/jump cancels are predicted client-side — the 1.14 client
    /// already flashed the red "Interrupted" on its own cast bar, so the broadcast stays
    /// suppressed (null). Strafe cancels are synthesized by the proxy (the client never
    /// sends nor predicts one), so return the interrupt reason to forward SMSG_SPELL_FAILURE
    /// and reproduce that same "Interrupted" render instead of a silent fizzle. Pure /
    /// deterministic — decided solely by the tracked cast's StrafeSynthCancelled flag, which
    /// is only ever set when the StrafeCancelPreempt synth fired.
    /// </summary>
    internal static SpellCastResultClassic? ResolveMovementCancelInterruptReason(ClientCastRequest cast)
    {
        return cast.StrafeSynthCancelled ? SpellCastResultClassic.Interrupted : null;
    }

    // JimsProxy: SMSG_SPELL_FAILURE handler. Block 2 gameplay testing on Kronos
    // surfaced this as packet.untranslated 7x in a 10-min priest leveling session
    // (Smite/Heal failing for OOM, OOR, LoS). Without this, the modern client
    // never sees the cast failure -- cast bar doesn't reset, button stays in
    // "casting" state until the next valid cast. Spells feel unresponsive.
    //
    // SMSG_SPELL_FAILURE is the caster's direct notification (always sent to
    // the caster); SMSG_SPELL_FAILED_OTHER is the broadcast variant for nearby
    // players. Both opcodes carry essentially the same data; mirror the
    // FAILED_OTHER handler logic but read the 1.12 wire format which includes
    // the reason byte (FAILED_OTHER drops it because the broadcast variant in
    // 1.12 didn't carry it consistently).
    [PacketHandler(Opcode.SMSG_SPELL_FAILURE)]
    void HandleSpellFailure(WorldPacket packet)
    {
        // JimsProxy (PR #161 follow-up): clean up any prior peek that didn't
        // get a trailing CAST_FAILED within the watchdog window. Runs before
        // we set up a new watchdog so leaks can't accumulate across failures.
        GetSession().RunWatchdogEviction();
        // JimsProxy (dup-failure frame hold): same self-healing cadence as the other
        // cast-event handlers — the watchdog above may have just evicted a held dup's anchor.
        ReleaseStaleHeldDupFailures();

        WowGuid128 casterUnit;
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            casterUnit = packet.ReadPackedGuid().To128(GetSession().GameState);
        else
            casterUnit = packet.ReadGuid().To128(GetSession().GameState);

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            packet.ReadUInt8(); // Cast Count

        uint spellId = packet.ReadUInt32();

        // 1.12 SMSG_SPELL_FAILURE wire format does include the reason byte
        // (caster-direct notification, not the broadcast variant). Read and
        // translate it via the same conversion table the modern client expects.
        byte reason = 61; // SPELL_FAILED_UNKNOWN fallback
        if (packet.CanRead())
            reason = (byte)LegacyVersion.ConvertSpellCastResult(packet.ReadUInt8());

        // Resolve cast/visual ID from pending cast bookkeeping. For the caster path,
        // DEQUEUE the pending cast (don't peek): SMSG_SPELL_GO won't arrive for an
        // interrupted/failed cast, so leaving it in the queue causes subsequent casts
        // of the same spell to inherit the stale ServerGUID via FirstOrDefault FIFO
        // matching -- the modern client's active cast bar (keyed on the NEW ServerGUID)
        // then doesn't match the SpellFailure CastID and the bar finishes filling
        // visually instead of resetting on interrupt. Mirrors HandleCastFailed.
        // JimsProxy: vmangos / Twinstar's Spell::SendInterrupted hardcodes the SMSG_SPELL_FAILURE
        // reason byte to 0 (a generic "interrupted" signal) and follows it ~0-5ms later with a
        // SMSG_CAST_FAILED carrying the real reason. On the modern 1.14 client, SMSG_SPELL_FAILURE
        // for the LOCAL caster is interpreted as "in-flight cast was interrupted" -- which latches
        // the action-bar GCD anticipation as committed. By the time SMSG_CAST_FAILED arrives with
        // pre-cast-failure semantics that would cancel the GCD, the lock has already been
        // committed and the button stays greyed for the full 1.5s. Skip the SpellFailure forward
        // for local-player/pet casts so the canonical SMSG_CAST_FAILED is the only signal the
        // client receives -- it dismisses the cast bar AND cancels the GCD anticipation. Other
        // casters (mobs, remote players) still flow through; the mob-interrupt fix from PR #65
        // depends on that path for target-frame cast-bar dismiss on Kick / Counterspell.
        bool casterIsLocalPlayer = GetSession().GameState.CurrentPlayerGuid == casterUnit;
        bool casterIsLocalPet    = GetSession().GameState.CurrentPetGuid    == casterUnit;

        // JimsProxy HealComm bridge: emit HC-1.0 stop for any in-flight
        // resurrection cast that just failed/got interrupted. No-op for
        // non-rez spells (the bridge tracks rez state internally).
        if (casterIsLocalPlayer)
        {
            GetSession().HealCommBridge.OnLocalPlayerSpellStop(spellId);

            // JimsProxy (#379 form-exit): SPELL_FAILURE is the interrupt signal (vmangos/Kronos
            // hardcode reason 0, the real reason follows in CAST_FAILED) — retract a deferred/
            // stashed form-exit START for this spell before the failure reaches the client.
            CancelFormExitDeferredCast(spellId, "spell_failure");

            // JimsProxy (next-melee slot wedge): the server has dropped this queued swing. Mark the
            // next-melee slot so a CAST_FAILED that never comes (charm) cannot leave it occupied;
            // the normal trailing CAST_FAILED still clears it below. See MarkNextMeleeServerFailure.
            GetSession().GameState.MarkNextMeleeServerFailure(spellId);
        }

        // Ranged auto-attack exception (mirrors the SPELL_START allowlist in
        // HandleSpellStart): for Auto Shot (75) / Shoot (5019), the modern
        // client requires SMSG_SPELL_FAILURE to cancel the bow-draw / wand-aim
        // animation. Suppressing it leaves the bow drawn forever after a single
        // out-of-range / LoS rejection, which the user sees as
        //   "animation ready but the shot never fires".
        // CAST_FAILED + CANCEL_AUTO_REPEAT alone are not enough to retract the
        // ranged-attack visual on 1.14 — observed in the 2026-04-28 hunter
        // bundle where every Auto Shot SPELL_START was paired with a suppressed
        // SPELL_FAILURE reason=1 and the bow stuck drawn.
        // SPELL_FAILURE is now forwarded for all casters including local player (matches
        // upstream Xian55/HermesProxy). The client needs it to cancel the animation that
        // SPELL_START started. PR #72 originally suppressed this for local player, but the
        // GCD-lock bug was caused by the dequeue (now changed to peek), not the forwarding.

        WowGuid128 castId;
        uint spellVisual;
        bool dequeued = false;
        bool wasStarted = false;
        bool foundActiveCastId = false;
        // JimsProxy (#484): see HandleSpellFailedOther — false when the terminator consumed
        // a superseded predecessor's tracked entry; gates the interrupt-kit synthesis.
        bool failurePairedLiveCast = true;
        // JimsProxy (fifo-terminator-symmetry): forwarded failure CastID pinned from the FIFO front.
        bool orphanFifoPinned = false;

        // JimsProxy: Twinstar's Spell::SendInterrupted hardcodes the wire reason
        // byte to vanilla 0 (= classic AffectingCombat=1 after translation). For
        // local-player/pet casts the real reason arrives ~1ms later in
        // SMSG_CAST_FAILED, but the misleading "You are in combat" popup from
        // SMSG_SPELL_FAILURE has already shown. Bundle 20260505-191020 caught
        // this on a Mage casting Remove Lesser Curse with no curse to remove
        // (real reason: AlreadyAtFullHealth). Override the broadcast reason to
        // DontReport (classic 30) for local casts so the cast-bar / bow-draw
        // dismiss still happens but no error popup fires; CastFailed (from
        // either this path's inline send or HandleCastFailed) carries the real
        // reason and renders the correct popup.
        bool overrideReasonForLocalBroadcast = false;
        bool skipBroadcastFailure = false;
        // JimsProxy (strafe cancel-gap presentation parity): when set, the broadcast
        // SpellFailure is forwarded with THIS classic reason instead of being
        // suppressed — used for strafe-synth-cancelled casts so the client renders
        // the red "Interrupted" it never predicted locally. Null leaves the existing
        // suppress / reason-override behavior untouched.
        byte? forcedBroadcastReason = null;
        // JimsProxy (transient-no-dismiss-started): under LowLatencyMode, defer a STARTED local
        // cast's bar-dismiss AND visual-cancel to the caller-aware trailing CAST_FAILED (which
        // knows the real reason — spare a dup-rejection, dismiss a real failure). Set in the
        // local-player branch; gates the cast-failure visual cleanup below.
        bool deferLocalDismissToCastFailed = false;
        // 1.14 needs SMSG_SPELL_FAILURE to retract the bow-draw / wand-aim visual
        // for ranged auto-attacks; CastFailed + CANCEL_AUTO_REPEAT alone leaves the
        // bow stuck drawn. Other instants can drop the broadcast entirely -- there's
        // no animation to cancel.
        // Source of truth: AutoRepeatSpells CSV (same set HandleCastSpell uses for
        // the isAutoRepeat early-return). Avoids missing wand/shoot ranks that aren't
        // 5019 and Auto Shot variants that aren't 75.
        bool isRangedAutoAttack = GameData.AutoRepeatSpells.Contains((uint)spellId);

        // JimsProxy: PEEK (don't dequeue) so the trailing SMSG_CAST_FAILED — which
        // carries the real failure reason on vmangos/Twinstar after Spell::SendInterrupted
        // hardcodes the SpellFailure wire reason to 0 (= AffectingCombat after translation)
        // — can be matched by HandleCastFailed via TryDequeuePendingNormalCast and
        // delivered to the client. Sending an inline CastFailed here would (a) consume
        // the queue entry HandleCastFailed needs, leaving its dequeue empty, and (b)
        // ship the misleading hardcoded reason to the client, which the 1.14 popup +
        // button-state renderer reads regardless of whether the broadcast SpellFailure
        // was suppressed. Trade-off: on Kronos, where the trailing SMSG_CAST_FAILED can
        // be dropped (e.g. target dies mid-cast on cast-time spells), the cast can leak
        // in the queue. For the SendInterrupted hardcoded-zero path that triggers this
        // suppression — overwhelmingly instants on vmangos/Twinstar — the trailing
        // CAST_FAILED reliably arrives. ClearHeldCastTimeCast still fires to release
        // any cast-time-held press attached to a now-failed cast bar.
        if (GetSession().GameState.CurrentPlayerGuid == casterUnit &&
            GetSession().GameState.PendingNormalCasts.FirstOrDefault(c => c.SpellId == spellId || (c.LegacySpellId != 0 && c.LegacySpellId == spellId)) is { } pendingNormal)
        {
            castId = pendingNormal.ServerGUID;
            // T1 (identity-pinned): SPELL_FAILURE only PEEKS the pending cast (the trailing
            // CAST_FAILED / GO / watchdog pops it), so stamp the forwarded failure's CastID from
            // the FIFO front WITHOUT consuming it — the later pop stays paired.
            if (pendingNormal.HasStarted &&
                GetSession().GameState.TryPeekForwardedStartCastId(pendingNormal.SpellId, out var pinnedFailureCastId))
                castId = pinnedFailureCastId;
            spellVisual = pendingNormal.SpellXSpellVisualId;
            if (pendingNormal.LegacySpellId != 0)
                spellId = pendingNormal.SpellId;
            wasStarted = pendingNormal.HasStarted;
            dequeued = false; // peeked — HandleCastFailed dequeues on the trailing SMSG_CAST_FAILED
            // JimsProxy (PR #161 follow-up): arm the watchdog. If the trailing
            // SMSG_CAST_FAILED arrives within 2.5s, HandleCastFailed dequeues
            // normally (deadline becomes irrelevant). If not (Kronos-style
            // target-dies-mid-cast drop), the next event runs RunWatchdogEviction
            // and force-dequeues with synthetic SpellPrepare + CastFailed(DontReport)
            // so HasStartedNormalCast doesn't permanently block subsequent casts.
            pendingNormal.WatchdogDeadlineMs = Environment.TickCount64 + WatchdogWindowMs;

            var heldCastTimeDrop = GetSession().GameState.ClearHeldCastTimeCast();
            if (heldCastTimeDrop != null)
                GetSession().InstanceSocket.SendCastRequestFailed(heldCastTimeDrop, false);

            // JimsProxy (PR #161 follow-up — movement preemption): if the user
            // started moving while this cast-time spell was in progress, the
            // modern client already cancelled its own cast bar via client-side
            // prediction. Suppress the broadcast SpellFailure entirely —
            // emitting it would surface a misleading "You are in combat" popup
            // (Spell::SendInterrupted hardcodes the wire reason to 0).
            //
            // JimsProxy (strafe cancel-gap presentation parity): EXCEPT when the
            // proxy synthesized the cancel itself (strafe). The 1.14 client never
            // sends nor predicts a cancel on strafe, so it never rendered the red
            // "Interrupted" — suppressing here would leave a silent fizzle. Forward
            // the interrupt instead (SMSG_SPELL_FAILURE for the local caster is read
            // as "in-flight cast interrupted"), keyed purely on the tracked cast, so
            // the bar matches the forward/back/jump presentation. Inert when the
            // strafe synth (StrafeCancelPreempt) never fired.
            if (pendingNormal.MovementCancelled)
            {
                var strafeInterruptReason = ResolveMovementCancelInterruptReason(pendingNormal);
                if (strafeInterruptReason.HasValue)
                    forcedBroadcastReason = (byte)strafeInterruptReason.Value;
                else
                    skipBroadcastFailure = true;
            }
            // Instant cast that wasn't a ranged auto-attack: SPELL_START was
            // never forwarded, so there's no cast bar to dismiss. Skip the misleading
            // broadcast SpellFailure entirely. The trailing SMSG_CAST_FAILED via
            // HandleCastFailed sends SpellPrepare + CastFailed with the real reason,
            // which clears button-lit state and shows the correct popup.
            else if (!pendingNormal.HasStarted && !isRangedAutoAttack)
                skipBroadcastFailure = true;
            // JimsProxy (transient-no-dismiss-started): under LowLatencyMode this SPELL_FAILURE may be
            // a duplicate-rejection rather than an interrupt of the in-progress cast (the server
            // hardcodes the reason, so we can't tell here). Defer BOTH the bar-dismiss and the
            // visual-cancel to the caller-aware trailing CAST_FAILED, which knows the real reason.
            // Ranged auto-attacks still forward (the bow-draw / wand-aim retract needs it).
            else if (Settings.LowLatencyMode && !isRangedAutoAttack)
            {
                skipBroadcastFailure = true;
                deferLocalDismissToCastFailed = true;
            }
            else
                overrideReasonForLocalBroadcast = true;
        }
        else if (GetSession().GameState.CurrentPetGuid == casterUnit &&
                 GetSession().GameState.PendingPetCasts.FirstOrDefault(c => c.SpellId == spellId || (c.LegacySpellId != 0 && c.LegacySpellId == spellId)) is { } pendingPet)
        {
            castId = pendingPet.ServerGUID;
            spellVisual = pendingPet.SpellXSpellVisualId;
            if (pendingPet.LegacySpellId != 0)
                spellId = pendingPet.SpellId;
            wasStarted = pendingPet.HasStarted;
            dequeued = false; // peeked — HandlePetCastFailed dequeues on the trailing SMSG_PET_CAST_FAILED
            pendingPet.WatchdogDeadlineMs = Environment.TickCount64 + WatchdogWindowMs;

            // Pet path: PetCastFailed handles the pet UI. Suppress the broadcast
            // SpellFailure for instants (no cast bar); for cast-time pet spells
            // forward with DontReport so the bar dismisses without popup spam.
            if (!pendingPet.HasStarted)
                skipBroadcastFailure = true;
            else
                overrideReasonForLocalBroadcast = true;
        }
        else
        {
            //MIRASU - Non-local caster (enemy player in PvP, or any third-party unit). Vanilla
            //MIRASU   1.12 broadcasts SMSG_SPELL_FAILURE to ALL nearby observers via
            //MIRASU   SendMessageToSet(true), not just the caster. So when you Counterspell/Kick
            //MIRASU   an enemy player, this handler runs for THEIR cast. Pull the unique CastID
            //MIRASU   minted at SPELL_START from OtherCasterActiveCastIds so the dismiss
            //MIRASU   references the same in-flight cast the modern client is tracking;
            //MIRASU   otherwise the deterministic seed mismatches and the target-frame cast bar
            //MIRASU   keeps filling until movement triggers a separate dismiss path.
            // JimsProxy (#484): same oldest-first pairing + live-cast synth gate as
            // HandleSpellFailedOther — a superseded predecessor's echo must not consume
            // the live cast's ID or dismiss its bar.
            var activeKey = (casterUnit, spellId);
            foundActiveCastId = GetSession().GameState.TryPairObservedTerminatorCastId(casterUnit, spellId, out var trackedCastId, out failurePairedLiveCast);
            if (foundActiveCastId)
            {
                castId = trackedCastId;
                // JimsProxy (announced heals): see HandleSpellFailedOther. Kronos sends an
                // observer both packets for one interrupt; this one arrives first.
                GetSession().HealCommBridge.OnRealSpellEndFromOther(casterUnit, spellId, trackedCastId, completed: false);
            }
            // JimsProxy: pet AUTO-CAST failure path — same rationale as
            // HandleSpellFailedOther. Without this lookup the synthesized dismiss
            // packets target the deterministic seed and the client ignores them.
            else if (GetSession().GameState.CurrentPetGuid == casterUnit &&
                     GetSession().GameState.PetAutoCastActiveCastIds.TryRemove(activeKey, out var petCastId))
            {
                castId = petCastId;
                foundActiveCastId = true;
            }
            // JimsProxy (fifo-terminator-symmetry): local-player failure with no pending entry —
            // PEEK the FIFO (the trailing CAST_FAILED pops) so the forwarded failure carries the
            // orphan START's CastID the client is actually tracking, not a re-minted seed.
            else if (casterIsLocalPlayer &&
                     GetSession().GameState.TryPeekForwardedStartCastId(spellId, out var orphanStartCastId))
            {
                castId = orphanStartCastId;
                orphanFifoPinned = true;
            }
            else
                castId = WowGuid128.Create(HighGuidType703.Cast, SpellCastSource.Normal, (uint)GetSession().GameState.CurrentMapId!, spellId, spellId + casterUnit.GetCounter());
            spellVisual = GameData.GetSpellVisual(spellId);

            // DIAGNOSTIC (stuck-spell investigation): remove when closed
            // Local-player SPELL_FAILURE that found no matching pending cast — the proxy
            // is about to forward a SpellFailure with a deterministic CastID that the
            // 1.14 client has no live cast to match against. Captured here so we can
            // measure how often Cascade B (lag flood / preemptive sweep) produces these.
            if (casterIsLocalPlayer && !foundActiveCastId && Framework.Settings.DebugOutput)
                Log.Event("cast.unmatched_failure_forwarded", new
                {
                    packet_type = "spell_failure",
                    spell_id = spellId,
                    reason,
                    pending_queue_depth = GetSession().GameState.PendingNormalCasts.Count,
                    fifo_pinned = orphanFifoPinned,
                });
        }

        byte broadcastReason = forcedBroadcastReason
            ?? (overrideReasonForLocalBroadcast ? (byte)SpellCastResultClassic.DontReport : reason);
        if (!skipBroadcastFailure)
        {
            SpellFailure spell = new SpellFailure();
            spell.CasterUnit = casterUnit;
            spell.CastID = castId;
            spell.SpellID = spellId;
            spell.SpellXSpellVisualID = spellVisual;
            spell.Reason = broadcastReason;
            SendPacketToClient(spell);
        }

        //MIRASU - Mirror the FAILED_OTHER interrupt synthesis for the broadcasted FAILURE path.
        //MIRASU   PvP scenario: you Counterspell an enemy player -> Kronos broadcasts
        //MIRASU   SMSG_SPELL_FAILURE for the victim to nearby observers. Without these synthesized
        //MIRASU   modern packets the 1.14 target-frame cast bar doesn't dismiss until movement.
        //MIRASU   Gate on foundActiveCastId so we don't double-fire if FAILED_OTHER already
        //MIRASU   consumed the entry and synthesized the same packets.
        bool casterIsPlayer = GetSession().GameState.CurrentPlayerGuid == casterUnit;
        bool casterIsPet = GetSession().GameState.CurrentPetGuid == casterUnit;
        bool sentInterruptLog = false;
        bool sentCancelVisual = false;
        uint resolvedSpellVisualId = 0;
        // JimsProxy (mob-channel-cleanup-diag 2026-05-07): see HandleSpellFailedOther for rationale.
        ulong interruptLogCasterLow = 0;
        ulong interruptLogVictimLow = 0;
        int interruptLogBackfireSpellId = 0;
        ulong cancelVisualSourceLow = 0;
        if (reason == 61 /* Interrupted */ && foundActiveCastId && !casterIsPlayer && !casterIsPet && failurePairedLiveCast)
        {
            SpellInterruptLog interruptLog = new SpellInterruptLog();
            interruptLog.Caster = GetSession().GameState.CurrentPlayerGuid;
            interruptLog.Victim = casterUnit;
            interruptLog.InterruptedSpellID = (int)spellId;
            interruptLog.BackfireSpellID = (int)spellId;
            SendPacketToClient(interruptLog);
            sentInterruptLog = true;
            interruptLogCasterLow = interruptLog.Caster.GetCounter();
            interruptLogVictimLow = interruptLog.Victim.GetCounter();
            interruptLogBackfireSpellId = interruptLog.BackfireSpellID;

            resolvedSpellVisualId = GameData.GetSpellVisualIdFromXSpellVisual(spellVisual);
            if (resolvedSpellVisualId != 0)
            {
                CancelSpellVisual cancelVisual = new CancelSpellVisual();
                cancelVisual.Source = casterUnit;
                cancelVisual.SpellVisualID = (int)resolvedSpellVisualId;
                SendPacketToClient(cancelVisual);
                sentCancelVisual = true;
                cancelVisualSourceLow = cancelVisual.Source.GetCounter();
            }
        }

        // Pet auto-cast failure: when a pet's AI-initiated spell fails (target dies,
        // LoS, range), the cast fell through to the else branch (no PendingPetCasts
        // entry for auto-casts). SpellFailure packet dismisses the cast bar, but the
        // visual kit (animation + looping sound) needs explicit CancelSpellVisual.
        if (casterIsPet && !dequeued && !sentCancelVisual)
        {
            resolvedSpellVisualId = GameData.GetSpellVisualIdFromXSpellVisual(spellVisual);
            if (resolvedSpellVisualId != 0)
            {
                CancelSpellVisual cancelVisual = new CancelSpellVisual();
                cancelVisual.Source = casterUnit;
                cancelVisual.SpellVisualID = (int)resolvedSpellVisualId;
                SendPacketToClient(cancelVisual);
                sentCancelVisual = true;
                cancelVisualSourceLow = cancelVisual.Source.GetCounter();
            }
        }

        // JimsProxy (warlock-pet-gcd-on-failure): pet failures via SMSG_SPELL_FAILURE (not FAILED_OTHER) also need the predicted pet-button GCD sweep released. Gated to unqueued presses for the same reason as HandleSpellFailedOther.
        bool sentPetCastFailed = false;
        if (casterIsPet && !HasQueuedPetCast(spellId))
        {
            SendPetGcdRelease(spellId, castId);
            sentPetCastFailed = true;
        }

        // JimsProxy (cast-failure-stuck-visual 2026-05-10): For local-player cast
        // failures where SPELL_START was forwarded, the modern 1.14 client does not
        // reliably cancel the caster-side visual kit (casting pose, looping channel
        // sound, bow-draw / wand-aim) from SMSG_SPELL_FAILURE alone. Two repros in
        // bundle 20260509-111449:
        //   1. Holy Light: server emits SPELL_START + SPELL_FAILURE in the same
        //      packet batch (vmangos/Twinstar post-START LoS/range rejection).
        //      The just-anchored visual kit stays running through the failure.
        //   2. Holy Light during movement: SpellFailure broadcast suppressed
        //      (client-side cast-bar prediction already unwound the bar) but the
        //      casting pose is not part of that prediction.
        // User reports the same stuck-visual on Auto Shot (75) every session.
        // Mirrors the pet block above — purely additive, idempotent on the client.
        //
        // 2026-05-11 follow-up (ranged-auto-repeat stuck sound): The original gate
        // also requires wasStarted=true (i.e. a matching PendingNormalCasts entry).
        // Wand/Auto-Shot AUTO-REPEAT ticks after the first shot have no such entry
        // — the client sends CMSG_CAST_SPELL once, then the server fires SPELL_START
        // + SPELL_GO autonomously for each repeat. After the first SPELL_GO clears
        // the queue, subsequent failures (target out of range, target dead) fall
        // through to the else-branch with wasStarted=false. Bundle
        // jimsproxy-20260511-114307 captured 28 such failures for spell 5019
        // (Shoot/wand), all with sentCancelVisual=false → looping wand-aim sound
        // until /reload. SPELL_START is forwarded for all local-player spells (PR
        // #72's instant-suppression was removed once SpellFailure switched to peek),
        // so for auto-repeat ticks the visual is live on the client regardless of
        // whether the pending queue tracked it.
        if (casterIsLocalPlayer && (wasStarted || isRangedAutoAttack) && !sentCancelVisual && !deferLocalDismissToCastFailed)
        {
            resolvedSpellVisualId = GameData.GetSpellVisualIdFromXSpellVisual(spellVisual);
            if (resolvedSpellVisualId != 0)
            {
                CancelSpellVisual cancelVisual = new CancelSpellVisual();
                cancelVisual.Source = casterUnit;
                cancelVisual.SpellVisualID = (int)resolvedSpellVisualId;
                SendPacketToClient(cancelVisual);
                sentCancelVisual = true;
                cancelVisualSourceLow = cancelVisual.Source.GetCounter();
            }
        }

        Log.Event("spell.failure.routed", new
        {
            spellId,
            reason,
            broadcast_reason = broadcastReason,
            broadcast_skipped = skipBroadcastFailure,
            broadcast_reason_overridden = overrideReasonForLocalBroadcast,
            is_ranged_auto_attack = isRangedAutoAttack,
            isCaster = GetSession().GameState.CurrentPlayerGuid == casterUnit,
            isPetCaster = GetSession().GameState.CurrentPetGuid == casterUnit,
            // JimsProxy (2026-08-16): decoded guid kind — see spell.failed_other.routed. isCaster
            // above is a LOCAL-player compare, not a kind test.
            casterKind = casterUnit.GetHighType().ToString(),
            dequeued,
            wasStarted,
            foundActiveCastId,
            // JimsProxy (#484): false = consumed a superseded predecessor's entry (synth skipped).
            pairedLiveCast = failurePairedLiveCast,
            sentInterruptLog,
            sentCancelVisual,
            sentPetCastFailed,
            spellVisual,
            resolvedSpellVisualId,
            // Diagnostic: actual content of synthesized cleanup packets
            interruptLogCasterLow,
            interruptLogVictimLow,
            interruptLogBackfireSpellId,
            cancelVisualSourceLow,
            casterUnitLow = casterUnit.GetCounter(),
            playerGuidLow = GetSession().GameState.CurrentPlayerGuid.GetCounter(),
        });
    }

    // JimsProxy (observed-bow): forwarding an observed ranged auto-repeat SPELL_START (Auto Shot/Shoot) latches the 1.14 client's intrinsic auto-repeat aim (spell 75 = SPELL_ATTR2_AUTO_REPEAT, no client SpellVisual) and nothing retracts it for observers (SPELL_GO / SPELL_FAILURE / SPELL_FAILED_OTHER / CANCEL_AUTO_REPEAT / a SheatheState push were all verified non-working in-client — SheatheState only stows the weapon, leaving the arms locked in the aim). So we hold each observed auto-repeat START here and replay it paired with its SPELL_GO (HandleSpellGo) only when the shot fires — the draw shows for shots that fire, and a shot that aborts (no GO) is never forwarded, so it can't stick. Held per caster; touched only on the WorldClient ReceiveLoop (HandleSpellStart/Go), so no lock needed.
    private readonly Dictionary<WowGuid128, SpellStart> _pendingObservedAutoRepeatStart = new();

    // JimsProxy (observed-bow retract): lower an observed shooter's latched ranged-aim by synthesizing SMSG_CANCEL_AUTO_REPEAT with THAT unit's GUID (the legacy handler only ever cancels the local player, and vanilla never broadcasts a stop for other units). Driven both from deterministic stop edges on the WorldClient ReceiveLoop (target death / shooter death / move / retarget) and from the quiescence sweep's ThreadPool thread; SendPacketToClient is already used off-thread (taxi/GCD), so this is safe.
    private void SendObservedAutoRepeatCancel(WowGuid128 shooter)
    {
        // If the session is mid-teardown skip rather than block in SendPacketToClient's wait-for-instance loop — the aim is moot once disconnected.
        if (GetSession().InstanceSocket == null || !GetSession().GameState.IsConnectedToInstance)
            return;
        SendPacketToClient(new CancelAutoRepeat { Guid = shooter });
        if (Framework.Settings.DebugOutput)
            Log.Event("ranged.auto_repeat.remote_cancel", new { caster_low = shooter.GetCounter() });
    }

    // JimsProxy (observed-bow retract): a shooter stopped firing in place (moved) or died — lower its bow if it was latched. One dict remove => exactly one cancel.
    private void RetractObservedShooterOnStop(WowGuid128 shooter)
    {
        if (GetSession().GameState.TryEndObservedAutoRepeat(shooter))
            SendObservedAutoRepeatCancel(shooter);
    }

    // JimsProxy (observed-bow retract): the shooter switched or cleared its target — the prior auto-repeat series ended; retract if it was latched and the target actually changed.
    private void RetractObservedShooterOnTargetChange(WowGuid128 shooter, WowGuid128 newTarget)
    {
        if (GetSession().GameState.TryEndObservedAutoRepeatOnTargetChange(shooter, newTarget))
            SendObservedAutoRepeatCancel(shooter);
    }

    // JimsProxy (observed-bow retract): a unit died — retract every observed shooter aimed at it (terminal-proof), plus the dead unit itself if it was a shooter.
    private void RetractObservedShootersOnUnitDeath(WowGuid128 victim)
    {
        foreach (var shooter in GetSession().GameState.EndObservedAutoRepeatForVictim(victim))
            SendObservedAutoRepeatCancel(shooter);
        RetractObservedShooterOnStop(victim);
    }

    // JimsProxy (#379 form-exit): a cast-time START forwarded via Task.Delay. Cancelled is set
    // (ReceiveLoop) when a real failure for the same spell arrives inside the defer — otherwise
    // the failure would reach the client BEFORE the delayed START and the START would be
    // orphaned (a new instance of the very stuck-visual class this fix targets). Volatile:
    // written on the ReceiveLoop, read by the ThreadPool defer task.
    private sealed class FormExitDeferredStart
    {
        public int SpellId;
        public volatile bool Cancelled;
    }
    private FormExitDeferredStart? _formExitDeferredStart;

    // JimsProxy (#379 form-exit): an INSTANT cast's START stashed to be sent together with its
    // SPELL_GO after the defer (splitting an instant's START from its same-tick GO sticks the
    // shifted-into form's transform — ice-92's form→form finding). Mirrors the observed-bow
    // stash: touched only on the ReceiveLoop; a stash whose GO never arrives (real failure
    // evicts it, or it goes stale) is simply never shown — harmless.
    private SpellStart? _formExitHeldStart;
    private long _formExitHeldStartAtMs;
    private const long FormExitHeldStartMaxAgeMs = 2000;

    // JimsProxy (#379 form-exit): a real failure for the deferred/stashed cast arriving inside
    // the defer window must retract the not-yet-sent START — otherwise the failure reaches the
    // client BEFORE the START and the START lands last with no terminator (orphaned visual, the
    // exact class this fix targets). E.g. form-exit Healing Touch cancelled by movement within
    // FormExitStartDeferMs. Transient dup-rejections must NOT call this (the started cast is
    // healthy; its GO is coming). ReceiveLoop-only.
    private void CancelFormExitDeferredCast(uint spellId, string source)
    {
        var deferred = _formExitDeferredStart;
        if (deferred != null && deferred.SpellId == spellId && !deferred.Cancelled)
        {
            deferred.Cancelled = true;
            Log.Event("spell.start.form_exit_defer_cancelled", new
            {
                spell_id = spellId,
                source,
            });
        }
        var held = _formExitHeldStart;
        if (held != null && held.Cast.SpellID == spellId)
        {
            _formExitHeldStart = null;
            Log.Event("spell.start.form_exit_stash_dropped", new
            {
                spell_id = spellId,
                source,
            });
        }
    }

    [PacketHandler(Opcode.SMSG_SPELL_START)]
    void HandleSpellStart(WorldPacket packet)
    {
        if (GetSession().GameState.CurrentMapId == null)
            return;

        SpellStart spell = new SpellStart();
        try
        {
            spell.Cast = HandleSpellStartOrGo(packet, false);
        }
        catch (Exception e)
        {
            // Log + skip the cast instead of letting the parse exception
            // bubble up through ReceiveLoop and DC the user. See HandleSpellGo
            // for the in-the-wild repro and rationale.
            LogSpellStartGoParseFailure(packet, e, isSpellGo: false);
            DrainOrphanedStartedNormalCastsOnParseFailure(isSpellGo: false);
            return;
        }

        bool casterIsLocalPlayer = GetSession().GameState.CurrentPlayerGuid == spell.Cast.CasterUnit;
        bool casterIsLocalPet    = GetSession().GameState.CurrentPetGuid    == spell.Cast.CasterUnit;

        // JimsProxy (feared-while-sitting, issue #479): the fear-lands stand-up moved from
        // here (SPELL_START) to the SPELL_GO path in HandleSpellGo — see that trigger and
        // FearStandSynth.ShouldStandOnFearGoHit. Standing at START breaks the drink of a
        // seated player even when the fear cast is then interrupted / the caster dies / it
        // fails at completion (no GO ever arrives); standing at GO-with-self-in-hit fires
        // only when the fear actually lands.

        // Mark pending cast as started (queue-based, FIFO order)
        if (casterIsLocalPlayer &&
            GetSession().GameState.TryMarkPendingNormalCastStarted((uint)spell.Cast.SpellID, out var pendingCast))
        {
            spell.Cast.CastID = pendingCast!.ServerGUID;
            spell.Cast.SpellXSpellVisualID = pendingCast.SpellXSpellVisualId;
            // SoM-renumbered item: rewrite the legacy spell id back to the modern one the client expects.
            if (pendingCast.LegacySpellId != 0)
                spell.Cast.SpellID = (int)pendingCast.SpellId;
            // JimsProxy issue #43 follow-up: capture the wire-reported cast time so the
            // GCD-hold gate in HandleSpellGo can tell instant casts (Kronos emits
            // SMSG_SPELL_START even for these) apart from real cast-time spells.
            pendingCast.StartedCastTimeMs = spell.Cast.CastTime;

            // Skip SpellPrepare if the hold-accept path (or off-GCD path) already sent
            // one for this cast. Without this guard, held casts get a duplicate
            // SpellPrepare (one at hold-accept, one here); the modern client treats
            // duplicates as idempotent, but suppressing the second is cleaner and makes
            // the contract explicit.
            if (!pendingCast.HasSentPrepare)
            {
                SpellPrepare prepare = new();
                prepare.ClientCastID = pendingCast.ClientGUID;
                prepare.ServerCastID = spell.Cast.CastID;
                SendPacketToClient(prepare);
                pendingCast.HasSentPrepare = true;
            }

            // Clear non-started casts and send failures for them
            // (keeps the started cast so SPELL_GO can dequeue it)
            var failedCasts = GetSession().GameState.ClearNonStartedNormalCasts();
            // DIAGNOSTIC (stuck-spell investigation): hoist toggle read; remove with diagnostics
            bool debugEventsNormal = Framework.Settings.DebugOutput;
            foreach (var failed in failedCasts)
            {
                GetSession().InstanceSocket.SendCastRequestFailed(failed, false);
                // DIAGNOSTIC (stuck-spell investigation): remove when closed
                if (debugEventsNormal)
                    Log.Event("cast.non_started_swept", new
                    {
                        queue = "normal",
                        spell_id = failed.SpellId,
                        triggering_spell_id = (uint)spell.Cast.SpellID,
                        client_cast_id = failed.ClientGUID.ToString(),
                    });
            }

            // JimsProxy (GCD held_pending race): if this START is a cast-time spell, release any
            // press parked behind it (ForceHoldCast via the HasForwardedPendingCast guard) so it
            // doesn't ride the whole cast and fire a full cast-time late. Cast-time spells arm no
            // GCD-expiry timer and their next SPELL_GO is at completion. Forward the released
            // press so the server returns its real response (SpellInProgress while the cast
            // occupies the caster); instant starts (CastTime == 0) are left to the GO/BeginGcd
            // path. Placed after the non-started sweep so the released press isn't swept here.
            var orphanedHold = GetSession().GameState.TakeForcedHoldOrphanedByCastTimeStart(spell.Cast.CastTime);
            if (orphanedHold != null)
            {
                Log.Event("spell.held_release_on_casttime_start", new
                {
                    started_spell_id = spell.Cast.SpellID,
                    held_spell_id = orphanedHold.SpellId,
                });
                GetSession().GameState.OnGcdHeldCastFire?.Invoke(orphanedHold);
            }
        }
        bool petCastWasPlayerPressed = false;
        if (casterIsLocalPet &&
            GetSession().GameState.TryMarkPendingPetCastStarted((uint)spell.Cast.SpellID, out var pendingPetCast))
        {
            petCastWasPlayerPressed = true;
            spell.Cast.CastID = pendingPetCast!.ServerGUID;
            spell.Cast.SpellXSpellVisualID = pendingPetCast.SpellXSpellVisualId;
            if (pendingPetCast.LegacySpellId != 0)
                spell.Cast.SpellID = (int)pendingPetCast.SpellId;

            SpellPrepare prepare = new();
            prepare.ClientCastID = pendingPetCast.ClientGUID;
            prepare.ServerCastID = spell.Cast.CastID;
            SendPacketToClient(prepare);

            // Clear non-started pet casts and send failures for them
            var failedPetCasts = GetSession().GameState.ClearNonStartedPetCasts();
            // DIAGNOSTIC (stuck-spell investigation): hoist toggle read; remove with diagnostics
            bool debugEventsPet = Framework.Settings.DebugOutput;
            foreach (var failed in failedPetCasts)
            {
                GetSession().InstanceSocket.SendCastRequestFailed(failed, true);
                // DIAGNOSTIC (stuck-spell investigation): remove when closed
                if (debugEventsPet)
                    Log.Event("cast.non_started_swept", new
                    {
                        queue = "pet",
                        spell_id = failed.SpellId,
                        triggering_spell_id = (uint)spell.Cast.SpellID,
                        client_cast_id = failed.ClientGUID.ToString(),
                    });
            }
        }

        // JimsProxy: suppress SMSG_SPELL_START forward for the LOCAL player/pet's INSTANT
        // casts (CastTime == 0). Twinstar / vmangos emit SPELL_START before running the
        // LoS / range / target validation that ultimately rejects the cast a few hundred
        // ms later; once the modern 1.14 client processes a SPELL_START for an in-flight
        // cast it commits the action-bar GCD anticipation and won't roll it back when the
        // subsequent SMSG_CAST_FAILED arrives. By withholding SPELL_START for instants
        // we let the failure path (HandleCastFailed → SpellPrepare + CastFailed) cancel
        // the GCD cleanly. Successful instants still apply real GCD via SPELL_GO. Cast-
        // time spells (CastTime > 0) and NPC casts forward as before — for them, GCD has
        // genuinely been committed server-side and the cast-bar visual is needed.
        // Ranged auto-attack exception: spells like Auto Shot (75) and Shoot (5019)
        // are instant casts where SMSG_SPELL_START is what plays the visible bow
        // draw / wand aim animation. Suppressing it leaves the player firing
        // invisibly — the shots still hit (via SPELL_GO) but the character never
        // animates, which is what the user observed for Hunter Auto Shot.
        // Whitelist these so they bypass the issue-#43 instant-suppression.
        bool isRangedAutoAttack = GameData.AutoRepeatSpells.Contains((uint)spell.Cast.SpellID);
        bool isChanneled = GameData.IsChanneledSpell((uint)spell.Cast.SpellID);
        // PR #72 originally suppressed SPELL_START for local player instants to prevent
        // GCD-lock-on-failure. Root cause was HandleSpellFailure dequeuing the pending cast
        // before CAST_FAILED could reach the client. Fixed by changing SPELL_FAILURE to peek
        // instead of dequeue. SPELL_START is now forwarded for all spells (matches upstream
        // Xian55/HermesProxy) — instant animations play immediately instead of ~RTT/2 late.
        if (isRangedAutoAttack && (casterIsLocalPlayer || casterIsLocalPet) && spell.Cast.CastTime == 0)
        {
            Log.Event("spell.start.ranged_auto_forwarded", new
            {
                spell_id = spell.Cast.SpellID,
                caster_is_player = casterIsLocalPlayer,
                caster_is_pet = casterIsLocalPet,
            });
            // Track the natural SPELL_START so HandleSpellGo can decide
            // whether to synthesize one for subsequent auto-repeat ticks
            // that arrive without a preceding START.
            if (casterIsLocalPlayer)
                GetSession().GameState.LastNaturalAutoShotSpellStartMs[(uint)spell.Cast.SpellID] = Time.GetMSTime();
        }
        if (isChanneled && (casterIsLocalPlayer || casterIsLocalPet) && spell.Cast.CastTime == 0)
        {
            Log.Event("spell.start.channel_forwarded", new
            {
                spell_id = spell.Cast.SpellID,
                caster_is_player = casterIsLocalPlayer,
                caster_is_pet = casterIsLocalPet,
            });
        }

        // JimsProxy HealComm bridge: dismiss any active synthesized SpellStart
        // for this remote caster + spell BEFORE forwarding the real one. The
        // bridge synthesizes SMSG_SPELL_START from inbound HC-1.0 addon comms
        // because vanilla servers gate-broadcast SPELL_START (out-of-range
        // raid healers' casts never reach the modern client). When the real
        // SPELL_START does arrive (caster came into update range mid-cast),
        // we need to clear the synth's cast bar so the client doesn't render
        // two overlapping bars for the same cast. Gated to non-player-non-pet
        // so the pet-instant-buff suppression below is unaffected.
        if (!casterIsLocalPlayer && !casterIsLocalPet)
        {
            GetSession().HealCommBridge.OnRealSpellStartFromOther(spell.Cast.CasterUnit, (uint)spell.Cast.SpellID, spell.Cast.CastTime, spell.Cast.CastID,
                spell.Cast.SpellXSpellVisualID, spell.Cast.CastFlags, spell.Cast.CastFlagsEx);
        }

        // JimsProxy (pet-instant-buff-double-sound): suppress SMSG_SPELL_START for pet
        // server-driven AUTO-CASTS that are instant. For these, SPELL_START + SPELL_GO
        // arrive in the same millisecond — the modern Classic 1.14 client's SpellVisualKit
        // fires sound on each, producing a noticeably stuck/repeated sound (tester first
        // reported succubus Lesser Invisibility 7870; says all 4 warlock pets exhibit it
        // on their auto-cast spawn abilities). SPELL_GO arrives normally and plays the
        // single correct sound; the pet aura still applies via aura.slot.set independent
        // of whether SPELL_START reached the client.
        //
        // Heuristic: pet caster + CastTime == 0 + no matching pending CMSG_PET_CAST_SPELL.
        // The pending check distinguishes auto-casts from player-pressed pet-bar abilities
        // (Sacrifice, Spell Lock, manually-triggered Lesser Invisibility, etc.) where the
        // START visual matters for snappy feel — those still forward as before.
        if (casterIsLocalPet && spell.Cast.CastTime == 0 && !petCastWasPlayerPressed)
        {
            Log.Event("spell.start.suppressed_pet_auto_double_sound", new
            {
                spell_id = spell.Cast.SpellID,
                spell_visual_id = spell.Cast.SpellXSpellVisualID,
                caster_low = spell.Cast.CasterUnit.GetCounter(),
            });
            return;
        }

        // Cannibalize channel (20578): the 1.12 server triggers this as a
        // sub-spell of wrapper 20577. No CMSG_CAST_SPELL was sent for 20578,
        // so the pending-cast queue has no entry — SPELL_START arrives at the
        // client with an unmapped CastID (no SpellPrepare), corrupting the
        // animation dispatcher for all subsequent cast-time spells.
        // Channel functionality is preserved via MSG_CHANNEL_START +
        // UNIT_CHANNEL_SPELL; SPELL_GO 20577 still drives the GCD synth.
        if (spell.Cast.SpellID == 20578 && (casterIsLocalPlayer || casterIsLocalPet))
        {
            Log.Event("spell.start.suppressed_cannibalize_channel", new
            {
                spell_id = spell.Cast.SpellID,
                spell_visual_id = spell.Cast.SpellXSpellVisualID,
            });
            return;
        }

        // JimsProxy (observed-bow): hold the observed Auto Shot/Shoot SPELL_START; HandleSpellGo replays it paired with the GO so the draw shows only for shots that fire. Forwarding it standalone latches the client's auto-repeat aim with no way to retract it.
        if (!casterIsLocalPlayer && !casterIsLocalPet && isRangedAutoAttack)
        {
            _pendingObservedAutoRepeatStart[spell.Cast.CasterUnit] = spell;
            if (Framework.Settings.DebugOutput)
                Log.Event("ranged.auto_repeat.start_held", new { caster_low = spell.Cast.CasterUnit.GetCounter(), spell_id = spell.Cast.SpellID });
        }
        else
        {
            // JimsProxy (cast-go-castid-recovery): record the CastID we forward for the
            // local player's SPELL_START in a per-spell FIFO so HandleSpellGo can recover it
            // if the pending entry is gone by GO time (server-initiated casts with no CMSG, or
            // a duplicate's CAST_FAILED having consumed the entry). The FIFO preserves START
            // order so concurrent same-spell starts each retain their forwarded CastID.
            // Fallback only — normal casts override with ServerGUID at GO and never read it.
            if (casterIsLocalPlayer)
                GetSession().GameState.EnqueueForwardedStartCastId((uint)spell.Cast.SpellID, spell.Cast.CastID);

            // JimsProxy (#379 form-exit): this START belongs to the cast that auto-shifted the
            // player out of a form. The 1.12 server emits it ~20ms BEFORE the form-removal
            // UPDATE_OBJECT, so forwarded as-is its visual kit starts on the still-shifted model
            // and is orphaned during the model swap — looping cast sound until /reload.
            // Cast-time spell: defer the START by a small bounded delay so the model swap
            // renders first. The delay is ≪ the cast time, so the START can NEVER land after its
            // own GO (an unbounded hold — delayUntilOpcode — bricks the client's cast state
            // machine when START crosses GO; verified by ice-92 in #379, do not use it).
            // Instant (incl. the shifted-INTO form's own cast on form→form): stash the START and
            // send it together with its GO from one deferred continuation in HandleSpellGo —
            // splitting an instant's START from its same-tick GO sticks the new form's transform.
            if (casterIsLocalPlayer && Settings.FormExitStartDeferMs > 0 &&
                GetSession().GameState.TryConsumeFormExitWindow())
            {
                // #379 channel-brick: a channeled cast emits its SPELL_GO immediately after the START
                // (not seconds later like a cast-time spell), so deferring the START lands it AFTER its
                // own GO — the START-crosses-GO case that bricks the client cast state machine (stuck
                // cast pose, Escape stops opening the game menu, no new cast animation until logout).
                // Forward channeled STARTs immediately; the minor model-swap sound glitch beats the brick.
                if (isChanneled)
                {
                    SendPacketToClient(spell);
                    Log.Event("spell.start.form_exit_channel_immediate", new
                    {
                        spell_id = spell.Cast.SpellID,
                    });
                }
                else if (spell.Cast.CastTime > 0)
                {
                    var deferred = new FormExitDeferredStart { SpellId = spell.Cast.SpellID };
                    _formExitDeferredStart = deferred;
                    var deferredStart = spell;
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(Settings.FormExitStartDeferMs);
                        try
                        {
                            if (!deferred.Cancelled)
                                SendPacketToClient(deferredStart);
                        }
                        catch
                        {
                            // session/socket may have torn down during the defer — best-effort
                        }
                    });
                    Log.Event("spell.start.form_exit_deferred", new
                    {
                        spell_id = spell.Cast.SpellID,
                        cast_time = spell.Cast.CastTime,
                        defer_ms = Settings.FormExitStartDeferMs,
                    });
                }
                else
                {
                    _formExitHeldStart = spell;
                    _formExitHeldStartAtMs = Environment.TickCount64;
                    Log.Event("spell.start.form_exit_stashed", new
                    {
                        spell_id = spell.Cast.SpellID,
                    });
                }
            }
            else
            {
                SendPacketToClient(spell);
            }
        }

        // JimsProxy HealComm bridge: when local player begins a resurrection
        // cast, synthesize HC-1.0 "Resurrection/{name}/start/" addon outbound
        // so 1.12-native HealComm-1.0 listeners (Luna unit frames) light up
        // the incoming-rez indicator on the corpse. Modern peers ignore the
        // "HealComm" prefix; their Luna uses the native UnitHasIncomingRes
        // API driven by the SMSG_SPELL_START we just forwarded above.
        if (casterIsLocalPlayer)
        {
            GetSession().HealCommBridge.OnLocalPlayerSpellStart((uint)spell.Cast.SpellID, spell.Cast.Target.Unit);
        }

        // Send cast-time sideband for non-self casters so the addon gets
        // the server-reported cast time instead of GetSpellInfo() which
        // returns the observer's own modified value (wrong rank/talents).
        if (GetSession().GameState.IsJimsPlusSidebandActive() &&
            spell.Cast.CasterUnit != GetSession().GameState.CurrentPlayerGuid &&
            spell.Cast.CasterUnit != GetSession().GameState.CurrentPetGuid &&
            spell.Cast.CastTime > 0)
        {
            string guidStr = spell.Cast.CasterUnit.ToClientGuidString();
            var chatPkt = new ChatPkt(GetSession(), ChatMessageTypeModern.System,
                $"JP_CS:{guidStr}:{spell.Cast.SpellID}:{spell.Cast.CastTime}");
            SendPacketToClient(chatPkt);
        }
    }

    [PacketHandler(Opcode.SMSG_SPELL_GO)]
    void HandleSpellGo(WorldPacket packet)
    {
        if (GetSession().GameState.CurrentMapId == null)
            return;

        SpellGo spell = new SpellGo();
        // JimsProxy (CancelWindupKitOnGo): set only on the two branches that complete a cast the
        // client was started on (orphan-recovery and the pending dequeue); consumed right before
        // the GO is forwarded (see SendWindupKitCancels).
        uint windupCancelXVisual = 0;
        try
        {
            spell.Cast = HandleSpellStartOrGo(packet, true);
        }
        catch (Exception e)
        {
            // Some legacy servers emit a SMSG_SPELL_GO that the parser
            // misreads — most often around channeled-spell ticks (Drain
            // Soul on Kronos PTR was the original repro). Without this
            // guard the exception bubbles up through ReceiveLoop and
            // DCs the entire WorldClient session. Log full packet
            // contents so the next hit gives us bytes to fix the parser.
            LogSpellStartGoParseFailure(packet, e, isSpellGo: true);
            DrainOrphanedStartedNormalCastsOnParseFailure(isSpellGo: true);
            return;
        }

        // JimsProxy (feared-while-sitting, issue #479): a fear-aura cast has GONE with the
        // seated local player in its HIT list — the fear actually LANDS. Synthesize a legacy
        // CMSG_STAND_STATE_CHANGE(STAND) now, at the GO, not at the START. Standing at START
        // was field-rejected: a started fear that is interrupted / whose caster dies / that
        // fails at completion never GOes, so standing at START broke the player's drink for
        // nothing. Gated on the HIT list only — a resisted/immune fear lists the player in
        // the MISS list and must NOT stand them. This runs for casts by OTHER units targeting
        // us (a fear is never self-cast): CasterUnit != local player, so the SoM remap in the
        // dequeue block below never touches SpellID — the raw legacy id read here is correct,
        // and this insertion is independent of that local-caster remap. Timing: the stand
        // races the aura application inside Kronos's ~400ms batching window; win → the fear
        // lands on a standing player and fear-break items pass NOT_STANDING both sides; lose →
        // it degrades to a harmless mid-fear stand attempt, the same packet the CC-onset
        // fallback (trigger 2, UpdateHandler) would send. Instant fears carry no victim-side
        // GO and fall to that fallback. The (cheap) hit-list scan is gated behind the FrozenSet
        // spell-id lookup so the common non-fear SPELL_GO path stays scan-free.
        if (Framework.Settings.SynthStandOnFear &&
            FearStandSynth.FearAuraSpellIds.Contains((uint)spell.Cast.SpellID))
        {
            var fearVictimGuid = GetSession().GameState.CurrentPlayerGuid;
            bool selfInFearHitTargets = !fearVictimGuid.IsEmpty() &&
                                        spell.Cast.HitTargets.Contains(fearVictimGuid);
            if (FearStandSynth.ShouldStandOnFearGoHit(Framework.Settings.SynthStandOnFear,
                    (uint)spell.Cast.SpellID, selfInFearHitTargets,
                    GetSession().GameState.GetLocalPlayerStandState()))
                SendSynthStandUp("fear_go_hit", (uint)spell.Cast.SpellID);
        }

        // JimsProxy (#383): a Summoning Portal (GameObject) casting a participant's
        // "Arcane Channeling" appears as the SPELL_GO cast-source. Remember it per
        // caster so the UNIT_CHANNEL_SPELL handler can restore the channel object
        // Kronos omits for ritual participants; cleared when the channel ends.
        if (spell.Cast.CasterGUID.GetObjectType() == ObjectType.GameObject &&
            spell.Cast.CasterGUID != spell.Cast.CasterUnit &&
            !spell.Cast.CasterUnit.IsEmpty())
        {
            GetSession().GameState.ChannelSourceObjectByUnit[spell.Cast.CasterUnit] =
                (spell.Cast.CasterGUID, spell.Cast.SpellID);
        }

        // JimsProxy (Kronos Chronoboon): the long on-use cast just completed → NOW re-query the item
        // (its tooltip changed server-side once the buffs were stored) and let HandleItemQueryResponse
        // mint the refreshed alias + recreate. Deferred from HandleUseItem because refreshing mid-cast
        // cancels the cast. Match on (player caster, on-use spell id).
        if (GetSession().GameState.CurrentPlayerGuid == spell.Cast.CasterUnit &&
            GetSession().GameState.ChronoboonCastAwaitingGo.TryGetValue((uint)spell.Cast.SpellID, out var chronoPending))
        {
            GetSession().GameState.ChronoboonCastAwaitingGo.TryRemove((uint)spell.Cast.SpellID, out _);
            GetSession().GameState.DynamicItemRefreshPending[chronoPending.Entry] = chronoPending.Guid;
            WorldPacket chronoQuery = new WorldPacket(Opcode.CMSG_ITEM_QUERY_SINGLE);
            chronoQuery.WriteUInt32(chronoPending.Entry);
            if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                chronoQuery.WriteGuid(WowGuid64.Empty);
            SendPacketToServer(chronoQuery);
        }

        // Cannibalize channel (20578): matching the SPELL_START suppression.
        // No pending-cast entry exists for 20578, so all dequeue/GCD paths
        // below are no-ops. GCD is driven by SPELL_GO 20577 (the wrapper).
        if (spell.Cast.SpellID == 20578 &&
            (GetSession().GameState.CurrentPlayerGuid == spell.Cast.CasterUnit ||
             GetSession().GameState.CurrentPetGuid == spell.Cast.CasterUnit))
        {
            Log.Event("spell.go.suppressed_cannibalize_channel", new
            {
                spell_id = spell.Cast.SpellID,
            });
            return;
        }

        // JimsProxy (synth-spell-start-for-autoshot): the 1.12 server only
        // emits SMSG_SPELL_START at toggle/retarget for ranged auto attacks
        // (Auto Shot 75, Shoot 5019). Every auto-repeat tick is a bare
        // SPELL_GO. Modern Classic 1.14 servers emit SPELL_START per tick,
        // so addons that listen for COMBAT_LOG_EVENT SPELL_CAST_START
        // (Kaedin's swing timer, Quartz, etc.) only fire once per series
        // through the proxy. Synthesize a SPELL_START before the GO when
        // no natural one was forwarded within AutoShotSynthSpellStartGapMs.
        bool isRangedAutoAttack = GameData.AutoRepeatSpells.Contains((uint)spell.Cast.SpellID);
        if (isRangedAutoAttack &&
            spell.Cast.CasterUnit == GetSession().GameState.CurrentPlayerGuid)
        {
            long now = Time.GetMSTime();
            long lastNaturalMs = GetSession().GameState.LastNaturalAutoShotSpellStartMs
                .GetValueOrDefault((uint)spell.Cast.SpellID, 0);
            long gapMs = now - lastNaturalMs;
            const long AutoShotSynthSpellStartGapMs = 1000;
            if (gapMs > AutoShotSynthSpellStartGapMs)
            {
                SpellStart synthStart = new SpellStart();
                synthStart.Cast = spell.Cast;
                SendPacketToClient(synthStart);
                Log.Event("spell.start.synth_for_autoshot", new
                {
                    spell_id = spell.Cast.SpellID,
                    gap_ms = gapMs,
                });
            }
        }

        // JimsProxy HealComm bridge: SMSG_SPELL_GO for the local player marks
        // natural completion of a tracked cast. If it's a resurrection, clear
        // the pending tracker so a later same-spell-id failure can't emit a
        // spurious HC-1.0 stop, and so stale entries don't accumulate across
        // successful rezzes in the session. No HC-1.0 stop is emitted for
        // natural completion — Luna clears its rez indicator on its own via
        // the target's SPELL_AURA_APPLIED for the Resurrection Request buff.
        if (GetSession().GameState.CurrentPlayerGuid == spell.Cast.CasterUnit)
        {
            GetSession().HealCommBridge.OnLocalPlayerSpellCompleted((uint)spell.Cast.SpellID);
        }
        // JimsProxy (announced heals): another player's cast completed. If the bridge is
        // tracking a heal of theirs, this is where it landed.
        else if (GetSession().GameState.CurrentPetGuid != spell.Cast.CasterUnit)
        {
            GetSession().HealCommBridge.OnRealSpellEndFromOther(spell.Cast.CasterUnit, (uint)spell.Cast.SpellID, spell.Cast.CastID, completed: true);
        }

        // JimsProxy (fifo-terminator-symmetry): a FIFO entry with NO started pending cast but a
        // fresh UNSTARTED press queued means this GO completes the orphan START (one in-flight
        // started cast per player), not the press — stamp it from the FIFO and leave the press
        // pending for its own terminator instead of letting the dequeue below steal its entry.
        if (GetSession().GameState.CurrentPlayerGuid == spell.Cast.CasterUnit &&
            GetSession().GameState.HasNonStartedPendingCastForSpell((uint)spell.Cast.SpellID) &&
            !GetSession().GameState.HasStartedPendingCastForSpell((uint)spell.Cast.SpellID) &&
            GetSession().GameState.TryPopForwardedStartCastId((uint)spell.Cast.SpellID, out var orphanGoCastId))
        {
            spell.Cast.CastID = orphanGoCastId;
            // JimsProxy (CancelWindupKitOnGo): this GO closes a cast the client was started on (the
            // forwarded START put the id in the FIFO), the exact shape the cancel exists for. No
            // pending entry here, so key on the parser-resolved visual and test the channel on the
            // wire spell id; a SoM-renumbered item cast on this branch misses the table and gets no
            // cancel, a safe miss. The send stays at the GO's tail with the other branch's.
            if (ShouldCancelWindupKitsOnGo(Settings.CancelWindupKitOnGo, GameData.IsChanneledSpell((uint)spell.Cast.SpellID)))
                windupCancelXVisual = spell.Cast.SpellXSpellVisualID;
            Log.Event("cast.go.orphan_castid_recovered", new
            {
                spell_id = spell.Cast.SpellID,
                recovered_cast_id = orphanGoCastId.ToString(),
            });
        }
        // Dequeue completed cast (queue-based, FIFO order)
        else if (GetSession().GameState.CurrentPlayerGuid == spell.Cast.CasterUnit &&
            GetSession().GameState.TryDequeuePendingNormalCast((uint)spell.Cast.SpellID, out var pendingCast))
        {
            spell.Cast.CastID = pendingCast!.ServerGUID;
            // T1 (identity-pinned): for a STARTED cast, stamp GO with the CastID recorded at
            // SPELL_START (popped from the per-spell FIFO) instead of the dequeued entry's
            // ServerGUID, so START↔GO pair even if the dequeue resolved a different concurrent
            // same-spell entry. Skip-START instants (HasStarted=false, no FIFO entry) keep the
            // dequeued ServerGUID. Belt-and-suspenders over #372's preferStarted dequeue: matches
            // it in the common case, diverges only under concurrent same-spell starts.
            if (pendingCast.HasStarted &&
                GetSession().GameState.TryPopForwardedStartCastId(pendingCast.SpellId, out var pinnedGoCastId))
                spell.Cast.CastID = pinnedGoCastId;
            spell.Cast.SpellXSpellVisualID = pendingCast.SpellXSpellVisualId;
            // JimsProxy (CancelWindupKitOnGo): remember the visual whose wind-up this GO closes.
            // Channels keep their own visual lifecycle and are excluded. The cancel itself goes
            // out immediately before the GO is forwarded.
            uint windupLookupId = pendingCast.LegacySpellId != 0 ? pendingCast.LegacySpellId : (uint)spell.Cast.SpellID;
            if (ShouldCancelWindupKitsOnGo(Settings.CancelWindupKitOnGo, GameData.IsChanneledSpell(windupLookupId)))
                windupCancelXVisual = spell.Cast.SpellXSpellVisualID;
            // SoM-renumbered item: rewrite the legacy spell id back to the modern one the client expects.
            if (pendingCast.LegacySpellId != 0)
                spell.Cast.SpellID = (int)pendingCast.SpellId;

            // JimsProxy (held-aware GCD anchoring): the parse-time CastTime stamp is skipped
            // under LL, but a press released from the hold slot (RttPrefire=Timer) was RE-TIMED
            // by the proxy — exactly the drift source the bb4bb18 stamp anchors. Re-stamp here,
            // where the matched entry tells us this specific cast was held; never-held LL casts
            // keep CastTime=0 (Sugar parity). Queue mode is unaffected (parse-time stamp already
            // fired, CastTime != 0). Alpha review, cross-PR #411×#412.
            if (Settings.LowLatencyMode && pendingCast.WasHeld && spell.Cast.CastTime == 0)
                spell.Cast.CastTime = Time.GetMSTime();

            // For instant spells that skip SPELL_START, we need to send SpellPrepare
            // before SpellGo so the client knows which cast completed.
            // Off-GCD casts already sent SpellPrepare at forward time (HasSentPrepare).
            if (!pendingCast.HasStarted && !pendingCast.HasSentPrepare)
            {
                SpellPrepare prepare = new();
                prepare.ClientCastID = pendingCast.ClientGUID;
                prepare.ServerCastID = spell.Cast.CastID;
                SendPacketToClient(prepare);
            }

            // JimsProxy (issue #43): start the local GCD hold window only for INSTANT on-GCD
            // player casts on vanilla. Matching a pending queue entry filters out proc /
            // triggered SMSG_SPELL_GOs (e.g. Windfury Weapon, weapon enchant procs, Thunderfury
            // chain lightning, Hand of Justice) — those have no CMSG_CAST_SPELL from the
            // client, so PendingNormalCasts has no matching entry. Real cast-time spells
            // (CastTime > 0) had their server-side GCD start at SMSG_SPELL_START, so by the
            // time SMSG_SPELL_GO arrives the GCD has already expired during the cast — starting
            // a fresh 1500ms hold here would be a spurious post-cast delay. Finally, gating on
            // ExpansionVersion==1 keeps this vanilla-only; the whitelist CSV is vanilla-only,
            // and haste-adjusted GCDs on TBC+ would make the blanket 1500ms wrong.
            //
            // JimsProxy issue #43 follow-up: gate on StartedCastTimeMs == 0 (instant) instead
            // of !HasStarted. Kronos 1.12 emits SMSG_SPELL_START even for instants (Arcane
            // Explosion, Counterspell, etc.), so the old !HasStarted gate caused BeginGcd to
            // be skipped for every instant cast → no GCD hold → mid-GCD mashes flooded Kronos
            // and bounced back as SMSG_SPELL_FAILURE. Bug bundle showed 4 NOT_READY failures
            // per AE GCD on 2026-04-26.
            //
            // JimsProxy (issue #43): use the legacy (1.12) spell id for whitelist / GCD-duration
            // lookups when the cast was SoM-renumbered. The rewrite a few lines above already
            // changed spell.Cast.SpellID to the modern id for the outbound packet, but
            // OffGcdSpells and Spell1sGcd are keyed on legacy ids (the CSVs are vanilla Spell.dbc
            // extracts). This is defensive: any future SoM-renumbered spell that the DBC marks
            // off-GCD would silently miss the whitelist without this fallback. (Most currently
            // renumbered on-use items, e.g. Diamond Flask 24427, are on-GCD per the 1.12 DBC
            // — so today this branch is mostly an insurance policy, not load-bearing.)
            uint gcdLookupId = pendingCast.LegacySpellId != 0
                ? pendingCast.LegacySpellId
                : (uint)spell.Cast.SpellID;

            if (LegacyVersion.ExpansionVersion == 1 &&
                pendingCast.StartedCastTimeMs == 0 &&
                !GameData.IsOffGcd(gcdLookupId))
            {
                long gcdMs = GameData.GetGcdDurationMs(gcdLookupId);
                long now = Environment.TickCount64;
                long expireAt = now + gcdMs;
                int adaptiveOffset = GetSession().GameState.GetAdaptiveFireOffsetMs();
                long fireAt = expireAt - adaptiveOffset;
                GetSession().GameState.BeginGcd(expireAt, fireAt);

                Log.Event("gcd.begin", new
                {
                    spell_id = spell.Cast.SpellID,
                    gcd_ms = gcdMs,
                    fire_offset_ms = adaptiveOffset,
                    smoothed_rtt_ms = GetSession().GameState.GetSmoothedRttMs(),
                    legacy_lookup_id = pendingCast.LegacySpellId,
                });

                // JimsProxy (2026-07-10): skip the synthetic SMSG_SPELL_COOLDOWN under Low-Latency mode
                // for casts that were never held. The cooldown exists to stop the 1.14 GCD bar drifting
                // across HELD instant casts (#124) — a drift the proxy hold-queue's re-timing induces.
                // A never-held LL cast forwarded immediately has no re-timing to correct; the packet is
                // just a gratuitous extra client-bound send in the coalesced cast burst (SugarProxy, the
                // queue-less analogue, sends none and the client's own GCD anchors fine — user-verified).
                // Leading suspect for raising the client's per-cast kit-teardown race odds under LL.
                // Gate on HELD-NESS, not mode alone: RttPrefire=Timer re-admits the hold path under LL,
                // and a held-and-re-timed cast needs its anchor regardless of mode (alpha review,
                // cross-PR #409×#412). Queue mode is unchanged (never LL ⇒ first clause fires); BeginGcd
                // above still runs (inert in LL when nothing is held).
                if (!Settings.LowLatencyMode || pendingCast.WasHeld)
                {
                    var gcdCooldown = new SpellCooldownPkt();
                    gcdCooldown.Caster = spell.Cast.CasterUnit;
                    gcdCooldown.Flags = 0x01; // SPELL_COOLDOWN_FLAG_INCLUDE_GCD
                    gcdCooldown.SpellCooldowns.Add(new SpellCooldownStruct
                    {
                        SpellID = (uint)spell.Cast.SpellID,
                        ForcedCooldown = (uint)gcdMs,
                        ModRate = 1.0f,
                    });
                    SendPacketToClient(gcdCooldown);

                    Log.Event("gcd.cooldown_synth", new
                    {
                        spell_id = spell.Cast.SpellID,
                        forced_cooldown_ms = gcdMs,
                        flags = 0x01,
                    });
                }
            }

            // RefireSpellGo: runs on the FIRST SMSG_SPELL_GO the proxy receives from the server (Kronos
            // always sends it — that's the trigger). When the client doesn't process that GO for an
            // instant, the cast never closes client-side → the reported stuck cast: frozen cast pose +
            // looping cast sound + lit action button, persisting until logout (survives /reload). Seen on
            // Blade Flurry, Sunder, Battle Shout, holy casts. (Natural trigger appears to be the client
            // coalescing the GO with the same-frame START, but that's inferred — we reproduce it with the
            // injector, not yet captured in the wild.) We re-fire the cast-finish a frame-clearing delay later (RefireSpellGoDeferMs) as a
            // DUPLICATE SPELL_GO in a CLEAN frame (visual suppressed, no targets/log): the client
            // processes the clean-frame copy and closes the cast. No effect/CLEU replay, cancels nothing,
            // no-op on clean casts. Original GO forwards first (below).
            // Caveat: needs the server to send the first GO — a server-missing GO wouldn't trigger this.
            // JimsProxy (observed-refire / Option 1b): now covers local CAST-TIME spells too, not just instants — a spammed heal (Flash of Light, the live-caught culprit) coalesces GO(N) with the next cast's START(N+1), the same end-event drop. Channels excluded (refiring their GO would restart the channel visual); auto-repeat + charge-stun sub-effects never reach here (no PendingNormalCast entry).
            // JimsProxy (crafting-regression): NEVER refire off-GCD spells (any cast time). Off-GCD is the client's double-send / re-issue-on-GO class — crafting (3275/3276) auto-repeats on GO so a duplicate GO desyncs the craft-all queue (stops early), and the same re-issue risk applies to off-GCD instants (untested — the refire was never field-active before). Every known loop target (FoL, Shadow Bolt, holy/combat casts) is on-GCD.
            if (Settings.RefireSpellGo && !GameData.IsChanneledSpell(gcdLookupId) &&
                !GameData.IsOffGcd(gcdLookupId))
            {
                var rfCasterGuid = spell.Cast.CasterGUID;
                var rfCasterUnit = spell.Cast.CasterUnit;
                var rfCastId = spell.Cast.CastID;
                var rfOriginalCastId = spell.Cast.OriginalCastID;
                int rfSpellId = spell.Cast.SpellID;
                uint rfCastFlags = spell.Cast.CastFlags;
                uint rfCastFlagsEx = spell.Cast.CastFlagsEx;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(Settings.RefireSpellGoDeferMs);
                    try
                    {
                        var refire = new SpellGo();
                        refire.Cast.CasterGUID = rfCasterGuid;
                        refire.Cast.CasterUnit = rfCasterUnit;
                        refire.Cast.CastID = rfCastId;
                        refire.Cast.OriginalCastID = rfOriginalCastId;
                        refire.Cast.SpellID = rfSpellId;
                        refire.Cast.SpellXSpellVisualID = 0; // suppress visual so nothing replays
                        refire.Cast.CastFlags = rfCastFlags;
                        refire.Cast.CastFlagsEx = rfCastFlagsEx;
                        // targets + LogData left empty: a pure cast-finish, no effect/CLEU replay
                        SendPacketToClient(refire);
                        if (Framework.Settings.DebugOutput)
                            Log.Event("cast.success_refire", new
                            {
                                spell_id = rfSpellId,
                                defer_ms = Settings.RefireSpellGoDeferMs,
                            });
                    }
                    catch
                    {
                        // session/socket may have torn down during the defer — best-effort
                    }
                });
            }

            var gameStateAfter = GetSession().GameState;
            if (!gameStateAfter.HasForwardedPendingCast())
            {
                var heldCast = gameStateAfter.TakeHeldCastIfReady();
                if (heldCast != null)
                {
                    Log.Event("spell.held_fire_on_success", new
                    {
                        success_spell_id = spell.Cast.SpellID,
                        held_spell_id = heldCast.SpellId,
                    });
                    gameStateAfter.OnGcdHeldCastFire?.Invoke(heldCast);
                }
            }

            var heldCastTime = gameStateAfter.TakeHeldCastTimeCast();
            if (heldCastTime != null)
            {
                Log.Event("cast.held_fire_on_cast_complete", new
                {
                    completed_spell_id = spell.Cast.SpellID,
                    held_spell_id = heldCastTime.SpellId,
                });
                gameStateAfter.OnGcdHeldCastFire?.Invoke(heldCastTime);
            }
        }
        else if (GetSession().GameState.CurrentPlayerGuid == spell.Cast.CasterUnit &&
            GetSession().GameState.CurrentClientNextMeleeCast != null &&
            GetSession().GameState.CurrentClientNextMeleeCast!.SpellId == spell.Cast.SpellID)
        {
            spell.Cast.CastID = GetSession().GameState.CurrentClientNextMeleeCast!.ServerGUID;
            spell.Cast.SpellXSpellVisualID = GetSession().GameState.CurrentClientNextMeleeCast!.SpellXSpellVisualId;
            GetSession().GameState.CurrentClientNextMeleeCast = null;
        }
        else if (GetSession().GameState.CurrentPlayerGuid == spell.Cast.CasterUnit &&
            GetSession().GameState.CurrentClientAutoRepeatCast != null &&
            GetSession().GameState.CurrentClientAutoRepeatCast!.SpellId == spell.Cast.SpellID)
        {
            var current = GetSession().GameState.CurrentClientAutoRepeatCast!;
            spell.Cast.CastID = current.ServerGUID;
            spell.Cast.SpellXSpellVisualID = current.SpellXSpellVisualId;
            // Note: Don't clear auto-repeat cast here - it stays active until cancelled
        }
        else if (GetSession().GameState.CurrentPetGuid == spell.Cast.CasterUnit &&
                 GetSession().GameState.TryDequeuePendingPetCast((uint)spell.Cast.SpellID, out var pendingPetCast))
        {
            spell.Cast.CastID = pendingPetCast!.ServerGUID;
            spell.Cast.SpellXSpellVisualID = pendingPetCast.SpellXSpellVisualId;
            if (pendingPetCast.LegacySpellId != 0)
                spell.Cast.SpellID = (int)pendingPetCast.SpellId;

            // For instant pet spells that skip SPELL_START
            if (!pendingPetCast.HasStarted)
            {
                SpellPrepare prepare = new();
                prepare.ClientCastID = pendingPetCast.ClientGUID;
                prepare.ServerCastID = spell.Cast.CastID;
                SendPacketToClient(prepare);
            }
        }
        // JimsProxy (cast-go-castid-recovery): FALLBACK — reached only when none of the
        // branches above matched, i.e. the local player's SPELL_GO has no PendingNormalCast,
        // melee, or auto-repeat entry. HandleSpellStartOrGo therefore left a freshly-minted
        // sequence-unique CastID that won't match the CastID we forwarded at SPELL_START.
        // The 1.14 client pairs START↔GO by CastID, so the mismatch leaves the player's cast
        // un-terminated → stuck casting animation + looping cast sound. Re-stamp the GO with
        // the START's forwarded CastID so the pair matches and the client closes the cast.
        // Hits server-initiated player casts with no CMSG (GO loot subspells e.g. Whipper
        // Root 15343, weapon/trinket procs) and casts whose pending entry was consumed by a
        // duplicate's CAST_FAILED before the GO (Blade Flurry, re-clicked gathers).
        // JimsProxy (cast-go-castid-recovery, FIFO-backed): when the GO has no pending entry
        // (consumed by a duplicate's CAST_FAILED, or a server-initiated cast with no CMSG),
        // recover the forwarded START CastID from the per-spell FIFO so START↔GO still pair.
        // The FIFO preserves START order, so concurrent same-spell casts each recover their own
        // forwarded CastID (a single spellId->CastID slot would collapse them onto the newest).
        else if (GetSession().GameState.CurrentPlayerGuid == spell.Cast.CasterUnit &&
                 GetSession().GameState.TryPopForwardedStartCastId((uint)spell.Cast.SpellID, out var pinnedRecoverCastId))
        {
            spell.Cast.CastID = pinnedRecoverCastId;
            Log.Event("cast.go.castid_recovered", new
            {
                spell_id = spell.Cast.SpellID,
                caster_low = spell.Cast.CasterUnit.GetCounter(),
                recovered_cast_id = pinnedRecoverCastId.ToString(),
            });
        }

        if (!spell.Cast.CasterUnit.IsEmpty() && GameData.AuraSpells.Contains((uint)spell.Cast.SpellID))
        {
            uint spellId = (uint)spell.Cast.SpellID;

            foreach (WowGuid128 target in spell.Cast.HitTargets)
            {
                // Check if this is an aura refresh (target already has this aura)
                var updateFields = GetSession().GameState.GetCachedObjectFieldsLegacy(target);
                if (updateFields != null)
                {
                    // JimsProxy (#513): a refresh belongs to THIS caster's slot. Damage-over-time
                    // debuffs from different casters sit in separate slots on 1.12, so the first
                    // slot holding the spell may be someone else's; refreshing it would reset or
                    // blank their timer. Pick the slot whose caster matches, else one with no
                    // caster on record, else none (the new slot then arrives as a fresh application).
                    int existingSlot = FindAuraSlotBySpellIdForCaster(target, spellId, spell.Cast.CasterUnit, updateFields);
                    if (existingSlot >= 0)
                    {
                        // Aura refresh detected - send AuraUpdate to refresh the duration timer
                        SendAuraRefreshUpdate(target, spellId, spell.Cast.CasterUnit, (byte)existingSlot, updateFields);
                    }
                }

                GetSession().GameState.StoreLastAuraCasterOnTarget(target, spellId, spell.Cast.CasterUnit);
            }
        }

        // Vanilla 1.12 doesn't include SpellCastLogData in SMSG_SPELL_GO, but the
        // modern 1.14 client needs it present to populate CLEU spell IDs. Without it,
        // CombatLogGetCurrentEventInfo() returns spellId=0 for non-self spells, breaking
        // every addon that reads CLEU spell IDs (damage meters, cast bars, WeakAuras).
        if (spell.LogData == null)
            spell.LogData = new SpellCastLogData();

        // JimsProxy (warrior-charge-revisit): vanilla Twinstar/Kronos broadcast a second
        // SMSG_SPELL_GO ~1ms after the parent Charge/Intercept GO for the triggered stun
        // sub-effect (7922 Charge Stun / 20615 Intercept Stun) with caster=local player.
        // The modern 1.14 client kicks the sub-effect's SpellVisualKit on the caster on
        // top of the Charge/Intercept lunge kit — two overlapping caster-side animations
        // read as the warrior twitching ("on crack"). We want both visuals: Charge lunge
        // on the warrior (parent spell 100/20252 GO already handled that), stun pose on
        // the mob. Solution: rewrite CasterGUID/CasterUnit to the hit target so the
        // modern client plays the stun kit's caster events on the mob instead of the
        // warrior. Stun aura/icon on the mob is unaffected (SMSG_AURA_UPDATE drives that
        // independently). CLEU will show spell 7922/20615 source=mob, but damage meters
        // attribute Charge/Intercept damage to the parent spell, not this sub-effect.
        if ((spell.Cast.SpellID == 7922 || spell.Cast.SpellID == 20615) &&
            GetSession().GameState.CurrentPlayerGuid == spell.Cast.CasterUnit &&
            spell.Cast.HitTargets.Count > 0)
        {
            WowGuid128 stunTarget = spell.Cast.HitTargets[0];
            Log.Event("spell.go.stun_subeffect_redirected", new
            {
                spell_id = spell.Cast.SpellID,
                spell_visual_id = spell.Cast.SpellXSpellVisualID,
                redirected_to = stunTarget.ToString(),
            });
            spell.Cast.CasterGUID = stunTarget;
            spell.Cast.CasterUnit = stunTarget;
        }

        // JimsProxy (observed-bow): replay this observed caster's held auto-repeat START now, paired to this GO (CastID-matched) so the client renders a complete draw+fire, and latch the shooter against its target so a deterministic stop edge can lower the weapon. A held START whose GO never arrives is never forwarded, so it can't latch the aim.
        if (spell.Cast.CasterUnit != GetSession().GameState.CurrentPlayerGuid
            && spell.Cast.CasterUnit != GetSession().GameState.CurrentPetGuid
            && GameData.AutoRepeatSpells.Contains((uint)spell.Cast.SpellID))
        {
            if (_pendingObservedAutoRepeatStart.Remove(spell.Cast.CasterUnit, out var heldStart))
            {
                heldStart.Cast.CastID = spell.Cast.CastID;
                SendPacketToClient(heldStart);
                if (Framework.Settings.DebugOutput)
                    Log.Event("ranged.auto_repeat.start_replayed", new { caster_low = spell.Cast.CasterUnit.GetCounter(), spell_id = spell.Cast.SpellID });
            }
            // Latch the shooter against the unit it's shooting (explicit target, else the hit/miss target) so target-death retracts it; refreshed each shot so a mid-series retarget updates the death-match key. Every observed shot re-latches (replayed START or bare tick GO).
            WowGuid128 shotTarget = !spell.Cast.Target.Unit.IsEmpty() ? spell.Cast.Target.Unit
                : spell.Cast.HitTargets.Count > 0 ? spell.Cast.HitTargets[0]
                : spell.Cast.MissTargets.Count > 0 ? spell.Cast.MissTargets[0]
                : WowGuid128.Empty;
            // Bind the sweep's cancel callback lazily to this live WorldClient (mirrors OnGcdHeldCastFire); also gates the quiescence timer on in NoteObservedAutoRepeatActivity.
            GetSession().GameState.OnObservedAutoRepeatExpire ??= SendObservedAutoRepeatCancel;
            GetSession().GameState.NoteObservedAutoRepeatActivity(spell.Cast.CasterUnit, shotTarget);
        }

        // JimsProxy (observed-refire): extend RefireSpellGo to OBSERVED casters — the stuck precast sound is mostly other players/NPCs (live-caught on Flash of Light, a cast-time heal), which our local-only, instants-only refire never covered. Gate on the seen START↔GO pair (loop precondition, set in HandleSpellStartOrGo) so it fires only for a real observed cast; exclude auto-repeat (its GO is handled above and a duplicate would double the shot visual). Re-fire the GO a frame-clearing delay later (RefireSpellGoDeferMs) as a clean-frame duplicate (visual suppressed, empty targets/log) so a coalesced START+GO whose kit end-event dropped still closes. No-op on cleanly-closed casts; opt-in via RefireSpellGo (default off).
        if (Settings.RefireSpellGo && _observedGoStartPaired &&
            !GameData.AutoRepeatSpells.Contains((uint)spell.Cast.SpellID) &&
            !GameData.IsOffGcd((uint)spell.Cast.SpellID))
        {
            var rfCasterGuid = spell.Cast.CasterGUID;
            var rfCasterUnit = spell.Cast.CasterUnit;
            var rfCastId = spell.Cast.CastID;
            var rfOriginalCastId = spell.Cast.OriginalCastID;
            int rfSpellId = spell.Cast.SpellID;
            uint rfCastFlags = spell.Cast.CastFlags;
            uint rfCastFlagsEx = spell.Cast.CastFlagsEx;
            _ = Task.Run(async () =>
            {
                await Task.Delay(Settings.RefireSpellGoDeferMs);
                try
                {
                    var refire = new SpellGo();
                    refire.Cast.CasterGUID = rfCasterGuid;
                    refire.Cast.CasterUnit = rfCasterUnit;
                    refire.Cast.CastID = rfCastId;
                    refire.Cast.OriginalCastID = rfOriginalCastId;
                    refire.Cast.SpellID = rfSpellId;
                    refire.Cast.SpellXSpellVisualID = 0; // suppress visual so nothing replays
                    refire.Cast.CastFlags = rfCastFlags;
                    refire.Cast.CastFlagsEx = rfCastFlagsEx;
                    // targets + LogData left empty: a pure cast-finish, no effect/CLEU replay
                    SendPacketToClient(refire);
                    if (Framework.Settings.DebugOutput)
                        Log.Event("cast.observed_success_refire", new
                        {
                            spell_id = rfSpellId,
                            caster_low = rfCasterUnit.GetCounter(),
                            defer_ms = Settings.RefireSpellGoDeferMs,
                        });
                }
                catch
                {
                    // session/socket may have torn down during the defer — best-effort
                }
            });
        }

        // JimsProxy (#379 form-exit): this GO completes the instant cast whose START was stashed
        // at the form-exit (see HandleSpellStart). Send START+GO together after the defer so the
        // pair lands ordered, in one clean frame, AFTER the model swap. CastID re-stamped from
        // the GO (dequeue/T1/recovery upstream already resolved it) so the pair always matches.
        // A stale stash (GO never came — its cast failed without reaching the eviction, or a
        // world transfer intervened) is dropped rather than paired with a later cast's GO.
        // Note: the ThreatTracker update below still runs immediately, so a THREAT_UPDATE can
        // precede this GO by up to the defer — cosmetic meter-ordering only.
        if (spell.Cast.CasterUnit == GetSession().GameState.CurrentPlayerGuid &&
            _formExitHeldStart != null &&
            _formExitHeldStart.Cast.SpellID == spell.Cast.SpellID)
        {
            var formExitStart = _formExitHeldStart;
            _formExitHeldStart = null;
            if (Environment.TickCount64 - _formExitHeldStartAtMs <= FormExitHeldStartMaxAgeMs)
            {
                formExitStart.Cast.CastID = spell.Cast.CastID;
                var pairedGo = spell;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(Settings.FormExitStartDeferMs);
                    try
                    {
                        SendPacketToClient(formExitStart);
                        SendWindupKitCancels(pairedGo.Cast.CasterUnit, windupCancelXVisual, pairedGo.Cast.SpellID);
                        SendPacketToClient(pairedGo);
                    }
                    catch
                    {
                        // session/socket may have torn down during the defer — best-effort
                    }
                });
                Log.Event("spell.go.form_exit_pair_deferred", new
                {
                    spell_id = spell.Cast.SpellID,
                    defer_ms = Settings.FormExitStartDeferMs,
                });
            }
            else
            {
                // Stale stash: drop it, forward this GO normally (a lone GO is safe — it's the
                // START-without-GO ordering that sticks).
                Log.Event("spell.start.form_exit_stash_stale_dropped", new
                {
                    stashed_spell_id = formExitStart.Cast.SpellID,
                });
                SendWindupKitCancels(spell.Cast.CasterUnit, windupCancelXVisual, spell.Cast.SpellID);
                SendPacketToClient(spell);
            }
        }
        else
        {
            SendWindupKitCancels(spell.Cast.CasterUnit, windupCancelXVisual, spell.Cast.SpellID);
            SendPacketToClient(spell);
        }

        // JimsProxy (dup-failure frame hold): the local cast's GO is on the wire — release any
        // dup failures held against it now, AFTER the GO (Sugar's replay position: the failure
        // can no longer share the frame that closes the kit ahead of the close). In the
        // form-exit branch above the GO send is deferred; releasing here puts the failure
        // BEFORE the deferred START+GO pair, which is the safe order (sweep with nothing live,
        // then open+close in a later frame).
        if (spell.Cast.CasterUnit == GetSession().GameState.CurrentPlayerGuid)
        {
            var heldOnGo = GetSession().GameState.TakeHeldDupFailures((uint)spell.Cast.SpellID);
            if (heldOnGo != null)
                DeliverHeldDupFailures(heldOnGo, "go");
        }

        // JimsProxy (dup-failure frame hold): the stale sweep for THIS handler runs here, after
        // the forward — NOT at the top like the failure handlers' sweeps. A top-of-handler
        // sweep can front-run a same-spell GO in this very invocation: a held dup whose
        // STARTED anchor was destroy-evicted while the server still completes the cast (the
        // #493 mining-race geometry, started variant) would release its FAILED first and put
        // FAILED-then-GO in one flush with the kit live — the exact contradiction this fix
        // exists to prevent. Post-forward, every release lands after the GO in all geometries.
        // The failure handlers keep their top-of-handler sweeps: they only ever emit
        // failure-class packets, and a FAILED+FAILED frame contradicts nothing.
        ReleaseStaleHeldDupFailures();

        // JimsProxy threat translation: route Hunter / Pet / class abilities
        // through the threat tracker so SMSG_THREAT_UPDATE reflects the cast.
        // Done after SendPacketToClient so the SpellGo arrives first and any
        // resulting THREAT_UPDATE follows it on the wire (matches the
        // server-driven ordering the modern client expects).
        GetSession().ThreatTracker.OnSpellCast(spell.Cast.CasterUnit, spell.Cast.SpellID, spell.Cast.HitTargets);
    }

    private static void LogSpellStartGoParseFailure(WorldPacket packet, Exception e, bool isSpellGo)
    {
        // Capture full packet bytes (capped) as a hex string so the next time
        // this fires we have exact bytes to trace the parse divergence.
        const int maxBytes = 512;
        byte[] data = packet.GetData();
        int dumpLen = data.Length < maxBytes ? data.Length : maxBytes;
        var sb = new System.Text.StringBuilder(dumpLen * 2);
        for (int i = 0; i < dumpLen; i++)
            sb.Append(data[i].ToString("x2"));

        Log.PrintNet(LogType.Error, LogNetDir.S2P,
            $"SMSG_SPELL_{(isSpellGo ? "GO" : "START")} parse failed (suppressed DC): {e.Message}");
        Log.Event("spell.parse_failed", new
        {
            phase = isSpellGo ? "go" : "start",
            packet_size = data.Length,
            dumped_bytes = dumpLen,
            packet_hex = sb.ToString(),
            error = e.Message,
            stack = e.StackTrace,
        });
    }

    // JimsProxy (synth-spell-start-for-autoshot follow-up): when a SPELL_START
    // or SPELL_GO packet fails to parse, the matching pending-cast queue entry
    // is orphaned — no normal completion path dequeues it. For HasStarted=true
    // entries this is bad: HasStartedNormalCast() permanently returns true and
    // blocks subsequent cast-time spells. Emit a synthetic CastFailed(DontReport)
    // for each orphaned entry so the modern client's cast bar dismisses
    // silently and the queue self-heals. We can't tell from a failed parse
    // whether the packet was for the local player or a foreign caster; on
    // average there's at most one HasStarted=true entry (the GCD gate ensures
    // serial cast-time spells), so worst-case spurious cleanup is bounded to
    // one cast — a small price to avoid the permanent lock.
    private void DrainOrphanedStartedNormalCastsOnParseFailure(bool isSpellGo)
    {
        var gameState = GetSession().GameState;
        var queue = gameState.PendingNormalCasts;
        var keep = new List<ClientCastRequest>();
        var orphanedCasts = new List<ClientCastRequest>();

        // Compound drain-rebuild: hold PendingCastsLock across it (a concurrent CMSG-thread
        // Enqueue or watchdog drain would otherwise scramble the FIFO). No packet I/O inside.
        lock (gameState.PendingCastsLock)
        {
            while (queue.TryDequeue(out var cast))
            {
                if (cast.HasStarted)
                    orphanedCasts.Add(cast);
                else
                    keep.Add(cast);
            }
            foreach (var c in keep)
                queue.Enqueue(c);
        }

        foreach (var cast in orphanedCasts)
        {
            // Force-closing a STARTED cast without a server terminating event: release its
            // forwarded-START CastID, exactly as RunWatchdogEviction does. Otherwise the dead
            // cast's CastID stays at the head of the per-spell FIFO and the NEXT same-spell
            // SPELL_GO pops it, stamping the new cast's GO with the dead cast's CastID — the
            // 1.14 client pairs START↔GO by CastID, so the new cast never closes (stuck cast
            // animation + looping cast sound). The synthetic CastFailed below already carries
            // cast.ServerGUID, which is the value the FIFO holds.
            //
            // Deliberately ungated: a no-op while the FIFO is off (it is empty then), and correct
            // once the FIFO becomes the unconditional recovery store. RunWatchdogEviction makes the
            // same call for the same reason.
            gameState.RemoveForwardedStartCastId(cast.SpellId, cast.ServerGUID);

            CastFailed failed = new();
            failed.SpellID = cast.SpellId;
            failed.SpellXSpellVisualID = cast.SpellXSpellVisualId;
            failed.Reason = (uint)SpellCastResultClassic.DontReport;
            failed.CastID = cast.ServerGUID;
            SendPacketToClient(failed);
        }

        if (orphanedCasts.Count > 0)
        {
            Log.Event("spell.parse_failed.queue_drained", new
            {
                phase = isSpellGo ? "go" : "start",
                orphaned_count = orphanedCasts.Count,
            });
        }
    }

    // JimsProxy (CancelWindupKitOnGo): the decision seam for the two local-cast branches of HandleSpellGo.
    // Each branch already guarantees "local player, a cast the client was started on"; this adds the setting
    // and the channel exclusion.
    internal static bool ShouldCancelWindupKitsOnGo(bool enabled, bool channeled)
    {
        return enabled && !channeled;
    }

    // JimsProxy (CancelWindupKitOnGo): see Settings.CancelWindupKitOnGo. One packet per exclusive
    // wind-up kit of the visual, sent immediately BEFORE the GO so the client's safe release runs
    // before its own cast-end. No-op when the setting is off or the GO did not complete a local
    // started or pressed cast (xVisual == 0), or when the visual has no exclusive wind-up kit.
    private void SendWindupKitCancels(WowGuid128 casterUnit, uint xVisual, int spellId)
    {
        if (xVisual == 0)
            return;
        foreach (uint kit in GameData.GetWindupKitsForXSpellVisual(xVisual))
        {
            var cancel = new CancelSpellVisualKit
            {
                Source = casterUnit,
                SpellVisualKitID = (int)kit,
            };
            SendPacketToClient(cancel);
            if (Framework.Settings.DebugOutput)
                Log.Event("cast.windup_kit_cancel", new
                {
                    spell_id = spellId,
                    spell_visual_id = xVisual,
                    kit_id = kit,
                    caster_low = casterUnit.GetCounter(),
                });
        }
    }

    SpellCastData HandleSpellStartOrGo(WorldPacket packet, bool isSpellGo)
    {
        SpellCastData dbdata = new SpellCastData();
        _observedGoStartPaired = false; // set below only for an observed GO that pairs with a seen START

        dbdata.CasterGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        dbdata.CasterUnit = packet.ReadPackedGuid().To128(GetSession().GameState);

        // Queue-based spell tracking replaces the need for artificial delay.
        // The old Thread.Sleep workaround was needed because single-variable tracking
        // would get overwritten when spamming spells, causing CastID mismatches.

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            packet.ReadUInt8(); // cast count

        dbdata.SpellID = packet.ReadInt32();
        dbdata.SpellXSpellVisualID = GameData.GetSpellVisual((uint)dbdata.SpellID);

        //MIRASU - For non-player/non-pet casters, we previously generated a deterministic
        //MIRASU   CastID (spellId+casterCounter) which was identical for every cast of the
        //MIRASU   same spell by the same mob. Modern clients assume CastIDs are unique per
        //MIRASU   cast; reusing the ID caused visual chunks to drift, sounds to clip, and
        //MIRASU   target-frame cast bars to ignore the dismiss on Kick interrupts.
        //MIRASU   We now mint a unique CastID per SPELL_START and recall it on SPELL_GO so
        //MIRASU   the entire cast lifecycle references one consistent ID.
        var gameState = GetSession().GameState;
        bool casterIsPlayer = dbdata.CasterUnit == gameState.CurrentPlayerGuid;
        bool casterIsPet = dbdata.CasterUnit == gameState.CurrentPetGuid;
        if (!casterIsPlayer && !casterIsPet)
        {
            if (isSpellGo && gameState.TryPairObservedGoCastId(dbdata.CasterUnit, (uint)dbdata.SpellID, out var existingCastId))
            {
                // Cast started before; reuse the same CastID assigned at SPELL_START.
                // Pairs with the NEWEST tracked entry — only the live cast can complete;
                // an older entry is a superseded predecessor this GO purges (#484).
                dbdata.CastID = existingCastId;
                // JimsProxy (observed-refire): a seen START↔GO pair on an observed caster is the stuck-precast-sound precondition; flag it so HandleSpellGo can re-fire the GO in a clean frame.
                _observedGoStartPaired = true;
            }
            // JimsProxy (#485 killed-then-fired): a terminator already consumed the tracked
            // entry but the cast completed anyway (Kronos broadcasts SPELL_FAILED_OTHER for
            // casts it then fires — 536/16.7k observed casts in the 12-day corpus). Re-use
            // the terminated cast's ID so START/terminator/GO reference one cast instead of
            // shipping a GO the client never saw start.
            else if (isSpellGo && gameState.TryRecoverTerminatedObservedCastId(dbdata.CasterUnit, (uint)dbdata.SpellID, out var terminatedCastId))
            {
                dbdata.CastID = terminatedCastId;
                if (Framework.Settings.DebugOutput)
                    Log.Event("cast.observed_go_after_terminator", new
                    {
                        spell_id = dbdata.SpellID,
                        caster_low = dbdata.CasterUnit.GetCounter(),
                        cast_id_low = terminatedCastId.GetCounter(),
                    });
            }
            else
            {
                // SPELL_START (or instant SPELL_GO with no prior start): mint a fresh unique ID.
                uint sequence = (uint)Interlocked.Increment(ref gameState.OtherCastSequenceCounter);
                ulong uniqueLow = ((ulong)sequence << 32) | (uint)((uint)dbdata.SpellID + dbdata.CasterUnit.GetCounter());
                dbdata.CastID = WowGuid128.Create(HighGuidType703.Cast, SpellCastSource.Normal, (uint)gameState.CurrentMapId!, (uint)dbdata.SpellID, uniqueLow);
                if (!isSpellGo)
                    gameState.EnqueueObservedStartCastId(dbdata.CasterUnit, (uint)dbdata.SpellID, dbdata.CastID);
            }
        }
        else
        {
            // JimsProxy: pet AUTO-CASTs (Imp Firebolt auto-fire etc.) have no
            // PendingPetCast entry, so the downstream ServerGUID override in
            // HandleSpellStart / HandleSpellGo misses them. Using a deterministic
            // seed (spellId + casterCounter) means every auto-cast of the same
            // spell from the same pet shares the SAME CastID — the 1.14.2 client
            // treats this as updates to one in-flight cast and the audio pipeline
            // overlaps into a stuck cast sound. Mint a unique CastID at SPELL_START
            // and store it in PetAutoCastActiveCastIds so the matching SPELL_GO
            // can recall it; START/GO of one cast share one ID, distinct casts
            // get distinct IDs. Player-pressed pet casts still get overridden
            // with ServerGUID downstream, so the stored entry is a harmless
            // orphan in that case.
            var petKey = (dbdata.CasterUnit, (uint)dbdata.SpellID);
            if (isSpellGo)
            {
                if (casterIsPet && gameState.PetAutoCastActiveCastIds.TryRemove(petKey, out var startedCastId))
                {
                    // Pair this GO with the unique ID minted at the matching SPELL_START.
                    dbdata.CastID = startedCastId;
                }
                else
                {
                    // Player/pet SPELL_GO: unique CastID per packet. Channeled tick spells
                    // (Arcane Missiles 7269) don't match PendingNormalCasts — without unique
                    // IDs every tick shares the same CastID and the client drops a missile.
                    // For casts that DO match, HandleSpellGo overwrites with ServerGUID anyway.
                    uint seq = (uint)Interlocked.Increment(ref gameState.PlayerChildCastSequence);
                    dbdata.CastID = WowGuid128.Create(HighGuidType703.Cast, SpellCastSource.Normal, (uint)gameState.CurrentMapId!, (uint)dbdata.SpellID, ((ulong)seq << 32) | (uint)((uint)dbdata.SpellID + dbdata.CasterUnit.GetCounter()));
                }
            }
            else if (casterIsPet)
            {
                // Pet SPELL_START: unique CastID, stored for the matching SPELL_GO.
                uint seq = (uint)Interlocked.Increment(ref gameState.PlayerChildCastSequence);
                var uniqueCastId = WowGuid128.Create(HighGuidType703.Cast, SpellCastSource.Normal, (uint)gameState.CurrentMapId!, (uint)dbdata.SpellID, ((ulong)seq << 32) | (uint)((uint)dbdata.SpellID + dbdata.CasterUnit.GetCounter()));
                dbdata.CastID = uniqueCastId;
                gameState.PetAutoCastActiveCastIds[petKey] = uniqueCastId;
            }
            else
            {
                // Player SPELL_START: deterministic seed, overridden by ServerGUID on GO
                // via PendingNormalCasts dequeue. Player CMSG_CAST_SPELL always
                // populates PendingNormalCasts so the override always fires.
                dbdata.CastID = WowGuid128.Create(HighGuidType703.Cast, SpellCastSource.Normal, (uint)gameState.CurrentMapId!, (uint)dbdata.SpellID, (ulong)dbdata.SpellID + dbdata.CasterUnit.GetCounter());
            }
        }

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180) && LegacyVersion.RemovedInVersion(ClientVersionBuild.V3_0_2_9056) && !isSpellGo)
            packet.ReadUInt8(); // cast count

        uint flags;
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            flags = packet.ReadUInt32();
        else
            flags = packet.ReadUInt16();
        dbdata.CastFlags = flags;

        if (!isSpellGo || LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            dbdata.CastTime = packet.ReadUInt32();

        // Vanilla 1.12 SPELL_GO doesn't carry CastTime. Without a timestamp the
        // 1.14 client chains GCD starts (new = old + 1500ms) instead of anchoring
        // to server time, causing ~RTT drift per cast. Stamp with proxy time so the
        // client's TIME_SYNC offset can convert it to local time.
        // JimsProxy (2026-07-10): skip under Low-Latency mode — the drift this fixes was
        // observed under the hold-queue's re-timing; LL never queues (plain LL), and SugarProxy
        // (queue-less, sends 0) shows the client's GCD anchors fine without it. Second
        // member of the GCD-sweep-sync cluster (see the #409 cooldown gate); covers the
        // cast-time half of the LL residual (Frostbolt, I9/I10). HELD LL casts
        // (RttPrefire=Timer re-admits the hold path) are re-stamped in HandleSpellGo's
        // matched branch, where the pending entry's WasHeld tells us this cast WAS re-timed —
        // the shared parse here runs before the queue match, so it can't know.
        if (isSpellGo && dbdata.CastTime == 0 && !Settings.LowLatencyMode)
            dbdata.CastTime = Time.GetMSTime();

        // JimsProxy: emit structured spell.cast event so we can diagnose spell-ID
        // and visual-kit lookup issues without parsing .pkt files. Particularly
        // useful for comparing what different 1.12 servers (Kronos vs Ashen-wow)
        // send for the same spell -- on Kronos PW:Shield doesn't render the
        // bubble visual; on Ashen-wow it does. If spell_visual_id=0 here, the
        // CSV lookup failed (either wrong spellId from server or missing row).
        // Emitted for both SMSG_SPELL_START and SMSG_SPELL_GO (shared codepath).
        // Logged after CastFlags + CastTime are parsed so the bundle can grep
        // pet-only instant-cast SPELL_STARTs (warlock-pet spawn glow triage).
        Log.Event("spell.cast", new
        {
            direction = "s2c",
            phase = isSpellGo ? "go" : "start",
            spell_id = dbdata.SpellID,
            spell_visual_id = dbdata.SpellXSpellVisualID,
            visual_lookup_missing = dbdata.SpellXSpellVisualID == 0,
            caster_guid = dbdata.CasterGUID.ToString(),
            // JimsProxy (2026-08-16): caster_is_player means "caster is the LOCAL player" (guid
            // compare against CurrentPlayerGuid) — other players log false. caster_kind is the
            // decoded guid kind (Player/Creature/Pet/...); observed-caster sweeps must key on it.
            caster_is_player = dbdata.CasterGUID == GetSession().GameState.CurrentPlayerGuid,
            caster_is_pet = dbdata.CasterUnit == GetSession().GameState.CurrentPetGuid,
            caster_kind = dbdata.CasterUnit.GetHighType().ToString(),
            cast_time = dbdata.CastTime,
            cast_flags = dbdata.CastFlags,
            casterCounter = dbdata.CasterUnit.GetCounter(), //MIRASU - lets us correlate with spell.failed_other.routed
            castIdCounter = dbdata.CastID.GetCounter(),     //MIRASU - this is the CastID the modern client tracks
        });

        if (isSpellGo)
        {
            var hitCount = packet.ReadUInt8();
            // JimsProxy: bounds-check the declared hitCount against actual remaining
            // packet bytes BEFORE entering the fixed-stride read loop. If hitCount * 8
            // (one full GUID per target) exceeds what's left, throw a descriptive
            // exception that the outer try/catch in HandleSpellGo logs along with the
            // packet hex bytes. Without this guard, ReadGuid() bottoms out in
            // BinaryPrimitives.ReadUInt64LittleEndian and throws a generic
            // ArgumentOutOfRangeException with no spell context — diagnostically
            // useless and (on builds that lack the outer try/catch) caused player DCs.
            // Most likely trigger: an earlier optional field was read with the wrong
            // LegacyVersion gate, shifting byte alignment so hitCount lands on a bogus
            // value like 0xFF, producing a 2040-byte target list demand.
            if (hitCount * 8 > packet.BytesRemaining)
                throw new InvalidOperationException(
                    $"SMSG_SPELL_GO parse overrun: spell={dbdata.SpellID} hitCount={hitCount} needs {hitCount * 8} bytes but only {packet.BytesRemaining} remain");
            for (var i = 0; i < hitCount; i++)
            {
                WowGuid128 hitTarget = packet.ReadGuid().To128(GetSession().GameState);
                dbdata.HitTargets.Add(hitTarget);
            }

            var missCount = packet.ReadUInt8();
            // Vanilla TC-1.12 forks (Kronos) emit an extra uint8 between the hit
            // section and targetFlags that the proxy reads as missCount. Treating
            // it as a real miss target sends the parser into a bogus 8-byte GUID +
            // missType read, shredding alignment and overrunning the Vector3 in
            // target data — which #180 catches but then drains the player's active
            // cast queue, making their cast bar vanish mid-cast.
            // The phantom byte varies (0x01, 0x03 observed). Detect it by either:
            //  (a) the would-be missType peek lands on an invalid value (>Reflect=11), OR
            //  (b) missCount demands more bytes than the packet can possibly hold —
            //      a real server never claims more misses than data.
            // Real misses (vmangos-style) have a valid missType and fit the packet.
            // Gated to vanilla only: TBC+ uses uint32 targetFlags and a different trailer
            // alignment, so the heuristic's invariants don't translate cleanly and could
            // mask unrelated parse drift instead of throwing.
            // JimsProxy (a resisted or immune cast left open, 2026-10-18): first take the miss count
            // whose entries and target section fit the packet exactly. With one miss Kronos sends the
            // byte 2 and one entry; zeroing it (below) read that entry as the target section, the parse
            // failed and the GO was dropped, so the cast never completed on the client and the caster
            // stayed in the casting pose. The phantom check below runs only when no count fits.
            int resolvedMisses = -1;
            if (missCount > 0 && LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
            {
                byte[] missSection = packet.ReadBytes((uint)packet.BytesRemaining);
                packet.Skip(-missSection.Length);
                resolvedMisses = VanillaSpellGoMissCount.Resolve(missSection, missCount, flags);
                // Fix-working breadcrumb (the phantom byte resolving to 0, a one-miss byte 2 to 1):
                // DebugOutput only. A shape nothing fits still logs phantom_misscount_skipped below.
                if (resolvedMisses >= 0 && resolvedMisses != missCount && Framework.Settings.DebugOutput)
                {
                    Log.Event("spell.spell_go.misscount_resolved", new
                    {
                        spell_id = dbdata.SpellID,
                        misscount_byte = missCount,
                        resolved = resolvedMisses,
                        hit_count = hitCount,
                        bytes_remaining = packet.BytesRemaining,
                    });
                }
                if (resolvedMisses >= 0)
                    missCount = (byte)resolvedMisses;
            }
            if (resolvedMisses < 0 && missCount > 0 && LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
            {
                bool isPhantom = false;
                string phantomReason = "";

                if (missCount * 9 > packet.BytesRemaining)
                {
                    isPhantom = true;
                    phantomReason = "overrun";
                }
                else
                {
                    packet.Skip(8); // past would-be miss GUID
                    byte peekMissType = packet.ReadUInt8();
                    packet.Skip(-9); // rewind to start of miss section
                    if (peekMissType > (byte)SpellMissInfo.Reflect)
                    {
                        isPhantom = true;
                        phantomReason = $"invalid_misstype_{peekMissType}";
                    }
                }

                if (isPhantom)
                {
                    Log.Event("spell.spell_go.phantom_misscount_skipped", new
                    {
                        spell_id = dbdata.SpellID,
                        misscount_byte = missCount,
                        reason = phantomReason,
                        cast_flags = dbdata.CastFlags,
                        hit_count = hitCount,
                        bytes_remaining = packet.BytesRemaining,
                    });
                    missCount = 0;
                }
            }

            // Same bounds check for miss-target loop. Floor 9 bytes per entry (GUID +
            // missType byte); reflect adds an optional byte, so 9 * missCount is the
            // minimum. Underestimating is fine — individual reads still succeed up to
            // the actual end, and the outer try/catch handles any residual overrun.
            if (missCount * 9 > packet.BytesRemaining)
                throw new InvalidOperationException(
                    $"SMSG_SPELL_GO parse overrun: spell={dbdata.SpellID} missCount={missCount} needs {missCount * 9} bytes but only {packet.BytesRemaining} remain (after {hitCount} hit targets)");
            for (var i = 0; i < missCount; i++)
            {
                WowGuid128 missTarget = packet.ReadGuid().To128(GetSession().GameState);
                SpellMissInfo missType = (SpellMissInfo)packet.ReadUInt8();
                SpellMissInfo reflectType = SpellMissInfo.None;
                if (missType == SpellMissInfo.Reflect)
                    reflectType = (SpellMissInfo)packet.ReadUInt8();

                dbdata.MissTargets.Add(missTarget);
                dbdata.MissStatus.Add(new SpellMissStatus(missType, reflectType));
            }
        }

        var targetFlags = LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180) ?
            (SpellCastTargetFlags)packet.ReadUInt32() : (SpellCastTargetFlags)packet.ReadUInt16();
        dbdata.Target.Flags = targetFlags;

        WowGuid128 unitTarget = WowGuid128.Empty;
        if (targetFlags.HasAnyFlag(SpellCastTargetFlags.Unit | SpellCastTargetFlags.CorpseEnemy | SpellCastTargetFlags.GameObject |
            SpellCastTargetFlags.CorpseAlly | SpellCastTargetFlags.UnitMinipet))
            unitTarget = packet.ReadPackedGuid().To128(GetSession().GameState);
        dbdata.Target.Unit = unitTarget;

        WowGuid128 itemTarget = WowGuid128.Empty;
        if (targetFlags.HasAnyFlag(SpellCastTargetFlags.Item | SpellCastTargetFlags.TradeItem))
            itemTarget = packet.ReadPackedGuid().To128(GetSession().GameState);
        dbdata.Target.Item = itemTarget;

        if (targetFlags.HasAnyFlag(SpellCastTargetFlags.SourceLocation))
        {
            dbdata.Target.SrcLocation = new TargetLocation();
            dbdata.Target.SrcLocation.Transport = WowGuid128.Empty;
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_2_0_10192))
                dbdata.Target.SrcLocation.Transport = packet.ReadPackedGuid().To128(GetSession().GameState);

            dbdata.Target.SrcLocation.Location = packet.ReadVector3();
        }

        if (targetFlags.HasAnyFlag(SpellCastTargetFlags.DestLocation))
        {
            dbdata.Target.DstLocation = new TargetLocation();
            dbdata.Target.DstLocation.Transport = WowGuid128.Empty;
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_8_9464))
                dbdata.Target.DstLocation.Transport = packet.ReadPackedGuid().To128(GetSession().GameState);

            dbdata.Target.DstLocation.Location = packet.ReadVector3();
        }

        if (targetFlags.HasAnyFlag(SpellCastTargetFlags.String))
            dbdata.Target.Name = packet.ReadCString();

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
        {
            if (flags.HasAnyFlag(CastFlag.PredictedPower))
            {
                packet.ReadInt32(); // Rune Cooldown
            }

            if (flags.HasAnyFlag(CastFlag.RuneInfo))
            {
                var spellRuneState = packet.ReadUInt8();
                var playerRuneState = packet.ReadUInt8();

                for (var i = 0; i < 6; i++)
                {
                    var mask = 1 << i;
                    if ((mask & spellRuneState) == 0)
                        continue;

                    if ((mask & playerRuneState) != 0)
                        continue;

                    packet.ReadUInt8(); // Rune Cooldown Passed
                }
            }

            if (isSpellGo)
            {
                if (flags.HasAnyFlag(CastFlag.AdjustMissile))
                {
                    dbdata.MissileTrajectory.Pitch = packet.ReadFloat(); // Elevation
                    dbdata.MissileTrajectory.TravelTime = packet.ReadUInt32(); // Delay time
                }
            }
        }

        if (flags.HasAnyFlag(CastFlag.Projectile))
        {
            dbdata.AmmoDisplayId = packet.ReadInt32();
            dbdata.AmmoInventoryType = packet.ReadInt32();
        }

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
        {
            if (isSpellGo)
            {
                if (flags.HasAnyFlag(CastFlag.VisualChain))
                {
                    packet.ReadInt32();
                    packet.ReadInt32();
                }

                if (targetFlags.HasAnyFlag(SpellCastTargetFlags.DestLocation))
                    packet.ReadInt8(); // Some count

                if (targetFlags.HasAnyFlag(SpellCastTargetFlags.ExtraTargets))
                {
                    var targetCount = packet.ReadInt32();
                    if (targetCount > 0)
                    {
                        TargetLocation location = new();
                        for (var i = 0; i < targetCount; i++)
                        {
                            location.Location = packet.ReadVector3();
                            location.Transport = packet.ReadGuid().To128(GetSession().GameState);
                        }
                        dbdata.TargetPoints.Add(location);
                    }
                }
            }
            else
            {
                if (flags.HasAnyFlag(CastFlag.Immunity))
                {
                    dbdata.Immunities.School = packet.ReadUInt32();
                    dbdata.Immunities.Value = packet.ReadUInt32();
                }

                if (flags.HasAnyFlag(CastFlag.HealPrediction))
                {
                    packet.ReadInt32(); // Predicted Spell ID

                    if (packet.ReadUInt8() == 2)
                        packet.ReadPackedGuid();
                }
            }
        }

        return dbdata;
    }

    // JimsProxy: a creature in combat with the player can resist Feign Death. The server then keeps the aura (the
    // button greys for the cooldown) but never sets the dead flags, and this packet is the only word the client gets.
    // Unforwarded, the player sees a greyed button and nothing else (Kronos, 2026-09-11, idle in combat at a dummy).
    [PacketHandler(Opcode.SMSG_FEIGN_DEATH_RESISTED)]
    void HandleFeignDeathResisted(WorldPacket packet)
    {
        Log.Event("spell.feign_death_resisted", new { });
        SendPacketToClient(new FeignDeathResisted());
    }

    [PacketHandler(Opcode.SMSG_CANCEL_AUTO_REPEAT)]
    void HandleCancelAutoRepeat(WorldPacket packet)
    {
        // Clear the auto-repeat cast tracking
        GetSession().GameState.CurrentClientAutoRepeatCast = null;

        CancelAutoRepeat cancel = new CancelAutoRepeat();
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            cancel.Guid = packet.ReadPackedGuid().To128(GetSession().GameState);
        else
            cancel.Guid = GetSession().GameState.CurrentPlayerGuid;
        SendPacketToClient(cancel);
    }

    [PacketHandler(Opcode.SMSG_SPELL_COOLDOWN)]
    void HandleSpellCooldown(WorldPacket packet)
    {
        SpellCooldownPkt cooldown = new();
        try
        {
            cooldown.Caster = packet.ReadGuid().To128(GetSession().GameState);
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                cooldown.Flags = packet.ReadUInt8();
            while (packet.CanRead())
            {
                SpellCooldownStruct cd = new();
                cd.SpellID = packet.ReadUInt32();
                cd.ForcedCooldown = packet.ReadUInt32();
                cooldown.SpellCooldowns.Add(cd);
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            // wrong structure from arcemu
            // https://github.com/arcemu/arcemu/blob/2_4_3/src/arcemu-world/Spell.cpp#L1554
            packet.ResetReadPos();
            SpellCooldownStruct cd = new();
            cd.SpellID = packet.ReadUInt32();
            cooldown.Caster = packet.ReadPackedGuid().To128(GetSession().GameState);
            cd.ForcedCooldown = packet.ReadUInt32();
            cooldown.SpellCooldowns.Add(cd);
        }
        SendPacketToClient(cooldown);
    }

    [PacketHandler(Opcode.SMSG_COOLDOWN_EVENT)]
    void HandleCooldownEvent(WorldPacket packet)
    {
        CooldownEvent cooldown = new();
        cooldown.SpellID = packet.ReadUInt32();
        WowGuid64 guid = packet.ReadGuid();
        cooldown.IsPet = guid.GetHighType() == HighGuidType.Pet;
        SendPacketToClient(cooldown);
    }

    [PacketHandler(Opcode.SMSG_CLEAR_COOLDOWN)]
    void HandleClearCooldown(WorldPacket packet)
    {
        ClearCooldown cooldown = new();
        cooldown.SpellID = packet.ReadUInt32();
        WowGuid64 guid = packet.ReadGuid();
        cooldown.IsPet = guid.GetHighType() == HighGuidType.Pet;

        // JimsProxy (Kronos Chronoboon): drop the on-use cooldown event for the player's Chronoboon
        // spell — it would briefly paint the cooldown on the OLD item just before the destroy+recreate
        // (a visible blink). We re-assert the cooldown on the recreated item instead (the dynamic
        // refresh in HandleItemQueryResponse), so it only ever appears on the new item.
        if (!cooldown.IsPet &&
            GetSession().GameState.ChronoboonOnUseSpells.ContainsKey(cooldown.SpellID))
        {
            return;
        }

        SendPacketToClient(cooldown);
    }

    [PacketHandler(Opcode.SMSG_COOLDOWN_CHEAT)]
    void HandleCooldownCheat(WorldPacket packet)
    {
        CooldownCheat cooldown = new();
        cooldown.Guid = packet.ReadGuid().To128(GetSession().GameState);
        SendPacketToClient(cooldown);
    }

    [PacketHandler(Opcode.SMSG_SPELL_NON_MELEE_DAMAGE_LOG)]
    void HandleSpellNonMeleeDamageLog(WorldPacket packet)
    {
        SpellNonMeleeDamageLog spell = new();
        spell.TargetGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        spell.CasterGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        spell.SpellID = packet.ReadUInt32();
        spell.SpellXSpellVisualID = GameData.GetSpellVisual(spell.SpellID);
        spell.CastID = WowGuid128.Create(HighGuidType703.Cast, SpellCastSource.Normal, (uint)GetSession().GameState.CurrentMapId!, spell.SpellID, spell.SpellID + spell.CasterGUID.GetCounter());
        spell.Damage = packet.ReadInt32();
        spell.OriginalDamage = spell.Damage;

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_3_9183))
            spell.Overkill = packet.ReadInt32();
        else
            spell.Overkill = -1;

        byte school = packet.ReadUInt8();
        if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
            school = (byte)(1u << school);

        spell.SchoolMask = school;
        spell.Absorbed = packet.ReadInt32();
        spell.Resisted = packet.ReadInt32();
        spell.Periodic = packet.ReadBool();
        packet.ReadUInt8(); // unused
        spell.ShieldBlock = packet.ReadInt32();
        spell.Flags = (SpellHitType)packet.ReadUInt32();

        bool debugOutput = packet.ReadBool();
        if (debugOutput)
        {
            if (!spell.Flags.HasAnyFlag(SpellHitType.Split))
            {
                if (spell.Flags.HasAnyFlag(SpellHitType.CritDebug))
                {
                    packet.ReadFloat(); // roll
                    packet.ReadFloat(); // needed
                }

                if (spell.Flags.HasAnyFlag(SpellHitType.HitDebug))
                {
                    packet.ReadFloat(); // roll
                    packet.ReadFloat(); // needed
                }

                if (spell.Flags.HasAnyFlag(SpellHitType.AttackTableDebug))
                {
                    packet.ReadFloat(); // miss chance
                    packet.ReadFloat(); // dodge chance
                    packet.ReadFloat(); // parry chance
                    packet.ReadFloat(); // block chance
                    packet.ReadFloat(); // glance chance
                    packet.ReadFloat(); // crush chance
                }
            }
        }

        SendPacketToClient(spell);

        // Threat translation: feed spell damage (direct hit) into the tracker.
        // Pass the spell id so the per-ability damage multiplier (Maul x1.75,
        // Earth Shock x2, Holy Nova x0, etc.) can apply.
        GetSession().ThreatTracker.OnDamage(spell.CasterGUID, spell.TargetGUID, (int)spell.SpellID, spell.Damage);
    }

    // JimsProxy (2026-10-06): one decoded SMSG_SPELL_EXECUTE_LOG. Diagnostic only: nothing in it
    // is forwarded to the modern client. It exists so the Kronos byte layout can be driven through
    // the parser in tests, and so a parse that dies half-way still leaves breadcrumbs for the
    // error line.
    internal sealed class SpellExecuteLogParse
    {
        public WowGuid128 Caster = WowGuid128.Empty;
        public uint SpellId;
        public uint EffectCount;
        public uint LastEffectIndex;
        public uint LastEffectType;
        public uint LastTargetCount;
        public uint LastTargetIndex;
        public List<SpellExecuteLogTarget> Targets = new();
        // Set when an effect's per-target layout is not in the table, or the packet ends before
        // the record it promised. Decoding stops there; nothing after it is read or guessed.
        public uint? UnknownEffectType;
    }

    internal readonly record struct SpellExecuteLogTarget(uint EffectType, WowGuid128 Target, uint Value1, uint Value2, float Multiplier);

    // Bytes one per-target record occupies on Kronos for this effect, or -1 when the layout is
    // not in the table. Ids are 1.12 values (mangos-classic SpellEffectDefines.h).
    //
    // Kronos writes every per-target guid as a plain 8-byte guid, never packed the way the
    // mangos/cmangos writers do. Verified 2026-10-05: the mined node's guid taken from the
    // SMSG_LOOT_RESPONSE that follows each Mining hit reproduces, byte for byte, every
    // "Unknown legacy high-guid" warning the packed read had produced over ten days of logs
    // (Mining, Taunt, Growl, Counterspell, Cleanse, Remove Curse, Redemption, Rebirth).
    // Summon-family effects carry no per-target payload at all (Dragon's Call 13049 and the NPC
    // guardian summons were the "SpellExecuteLog parse failed" errors); totem slots add four
    // bytes this table leaves unread.
    internal static int SpellExecuteLogRecordSize(uint effectType) => effectType switch
    {
        8 => 8 + 4 + 4 + 4,                                   // POWER_DRAIN: target, amount, power, multiplier
        19 or 68 => 8 + 4,                                    // ADD_EXTRA_ATTACKS: target, count / INTERRUPT_CAST: target, spell
        111 => 8 + 4 + 4,                                     // DURABILITY_DAMAGE: target, item, slot
        24 or 101 => 4,                                       // CREATE_ITEM / FEED_PET: item id
        1 or 18 or 33 or 38 or 59 or 102 or 113 or 114 => 8,  // INSTAKILL, RESURRECT, OPEN_LOCK, DISPEL, OPEN_LOCK_ITEM,
                                                              // DISMISS_PET, RESURRECT_NEW, ATTACK_ME: target
        3 or 50 or 69 or 77 => 0,                             // DUMMY, TRANS_DOOR, DISTRACT, SCRIPT_EFFECT
        28 or 41 or 42 or 56 or 73 or 74 or 76 or 93 or 97 or 112
            or (>= 87 and <= 90) or (>= 104 and <= 107) => 0, // summon family
        _ => -1,
    };

    internal static SpellExecuteLogParse ParseSpellExecuteLog(WorldPacket packet, GameSessionData gameState)
    {
        var log = new SpellExecuteLogParse();
        ParseSpellExecuteLog(packet, gameState, log);
        return log;
    }

    internal static void ParseSpellExecuteLog(WorldPacket packet, GameSessionData gameState, SpellExecuteLogParse log)
    {
        log.Caster = packet.ReadPackedGuid().To128(gameState); // the caster is packed; only the targets are not
        log.SpellId = packet.ReadUInt32();
        log.EffectCount = packet.ReadUInt32();

        for (uint i = 0; i < log.EffectCount; i++)
        {
            uint effectType = packet.ReadUInt32();
            uint targetCount = packet.ReadUInt32();
            log.LastEffectIndex = i;
            log.LastEffectType = effectType;
            log.LastTargetCount = targetCount;
            int recordSize = SpellExecuteLogRecordSize(effectType);

            for (uint t = 0; t < targetCount; t++)
            {
                log.LastTargetIndex = t;
                if (recordSize < 0 || !packet.CanRead(recordSize))
                {
                    log.UnknownEffectType = effectType;
                    return;
                }

                WowGuid128 target = WowGuid128.Empty;
                uint value1 = 0;
                uint value2 = 0;
                float multiplier = 0;
                switch (effectType)
                {
                    case 8:
                        target = packet.ReadGuid().To128(gameState);
                        value1 = packet.ReadUInt32();
                        value2 = packet.ReadUInt32();
                        multiplier = packet.ReadFloat();
                        break;
                    case 19:
                    case 68:
                        target = packet.ReadGuid().To128(gameState);
                        value1 = packet.ReadUInt32();
                        break;
                    case 111:
                        target = packet.ReadGuid().To128(gameState);
                        value1 = packet.ReadUInt32();
                        value2 = packet.ReadUInt32();
                        break;
                    case 24:
                    case 101:
                        value1 = packet.ReadUInt32();
                        break;
                    case 1:
                    case 18:
                    case 33:
                    case 38:
                    case 59:
                    case 102:
                    case 113:
                    case 114:
                        target = packet.ReadGuid().To128(gameState);
                        break;
                    default:
                        break; // no-payload effect (recordSize == 0)
                }
                log.Targets.Add(new SpellExecuteLogTarget(effectType, target, value1, value2, multiplier));
            }
        }
    }

    // Once per (spell, effect) per session: the breadcrumb for a layout the table does not know,
    // without spamming the JSONL.
    private readonly HashSet<(uint SpellId, uint EffectType)> _executeLogUnknownLayouts = new();

    [PacketHandler(Opcode.SMSG_SPELL_EXECUTE_LOG)]
    void HandleSpellExecuteLog(WorldPacket packet)
    {
        // SMSG_SPELL_EXECUTE_LOG is diagnostic-only: nothing here is forwarded to the modern
        // client, so a parse problem must never reach the ReceiveLoop (it would DC the player).
        // ParseSpellExecuteLog carries the Kronos layout table and stops instead of guessing;
        // the try/catch is the backstop for a packet without even a sane header.
        var log = new SpellExecuteLogParse();
        try
        {
            ParseSpellExecuteLog(packet, GetSession().GameState, log);

            if (log.UnknownEffectType is uint unknownEffect
                && _executeLogUnknownLayouts.Add((log.SpellId, unknownEffect)))
            {
                Log.Event("combat.execute_log.unknown_layout", new
                {
                    spell_id = log.SpellId,
                    effect_type = unknownEffect,
                    target_count = log.LastTargetCount,
                    packet_size = packet.GetSize(),
                });
            }

            if (Log.VerboseLogEnabled)
            {
                Log.Print(LogType.Server, $"SpellExecuteLog: caster={log.Caster} spell={log.SpellId} effects={log.EffectCount}");
                foreach (var entry in log.Targets)
                    Log.Print(LogType.Server, $"  Effect {entry.EffectType}: target={entry.Target} value1={entry.Value1} value2={entry.Value2} multiplier={entry.Multiplier}");
                if (log.UnknownEffectType is uint stoppedAt)
                    Log.Print(LogType.Server, $"  Effect {stoppedAt}: layout not in table, decoding stopped");
            }
        }
        catch (Exception ex)
        {
            // Read for diagnostic logging only; a malformed packet must never disconnect the player.
            Log.Print(LogType.Error, $"SpellExecuteLog parse failed (non-fatal, packet dropped): spell={log.SpellId} effectType={log.LastEffectType} {ex.GetType().Name}: {ex.Message}");
            Log.Event("combat.execute_log.parse_failed", new
            {
                exception_type = ex.GetType().Name,
                exception_message = ex.Message,
                spell_id = log.SpellId,
                effect_index = log.LastEffectIndex,
                effect_type = log.LastEffectType,
                target_count = log.LastTargetCount,
                target_index = log.LastTargetIndex,
                packet_size = packet.GetSize(),
            });
        }
    }

    [PacketHandler(Opcode.SMSG_SPELL_HEAL_LOG)]
    void HandleSpellHealLog(WorldPacket packet)
    {
        SpellHealLog spell = new();
        spell.TargetGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        spell.CasterGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        spell.SpellID = packet.ReadUInt32();
        spell.HealAmount = packet.ReadInt32();
        spell.OriginalHealAmount = spell.HealAmount;

        bool wireHasOverheal = LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_3_9183);
        bool wireHasAbsorbed = LegacyVersion.AddedInVersion(ClientVersionBuild.V3_2_0_10192);

        if (wireHasOverheal)
            spell.OverHeal = packet.ReadUInt32();

        if (wireHasAbsorbed)
            spell.Absorbed = packet.ReadUInt32();

        spell.Crit = packet.ReadBool();

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            bool debugOutput = packet.ReadBool();
            if (debugOutput)
            {
                spell.CritRollMade = packet.ReadFloat();
                spell.CritRollNeeded = packet.ReadFloat();
            }
        }

        uint computedOverHeal = ComputeOverHealFromCache(spell.TargetGUID, spell.HealAmount, wireHasOverheal);
        if (!wireHasOverheal)
            spell.OverHeal = computedOverHeal;

        SendPacketToClient(spell);

        // Threat translation: heal threat = 0.5 x effective heal, distributed
        // across every mob in combat with the heal target. Overheal AND absorbed
        // generate no threat — feed only the amount that actually landed on hp.
        long effectiveHeal = (long)spell.HealAmount - (long)spell.OverHeal - (long)spell.Absorbed;
        if (effectiveHeal > 0)
        {
            GetSession().ThreatTracker.OnHeal(spell.CasterGUID, spell.TargetGUID, (int)spell.SpellID, effectiveHeal);
        }
    }

    // Computes overhealing for a heal event by looking up the target's current HP
    // in our cache (populated from SMSG_UPDATE_OBJECT). On 1.12 servers the wire
    // doesn't carry overheal, so we synthesize it: overheal = max(0, heal - (maxHp - hp)).
    // After computing, we bump the cached HP forward by the effective amount so
    // back-to-back heals (faster than UPDATE_OBJECT can resync) compute accurately.
    // If the cache has no entry for the target (e.g., never received a UPDATE_OBJECT
    // for them), we leave overheal at 0 and don't touch the cache.
    private uint ComputeOverHealFromCache(WowGuid128 target, int healAmount, bool wireHadOverheal)
    {
        if (wireHadOverheal || healAmount <= 0)
            return 0;

        var cache = GetSession().GameState.UnitHealthCache;
        if (!cache.TryGetValue(target, out var state) || state.MaxHp <= 0)
            return 0;

        int missing = state.MaxHp - state.Hp;
        if (missing < 0) missing = 0;
        int effective = Math.Min(healAmount, missing);
        int overheal = healAmount - effective;

        int newHp = state.Hp + effective;
        if (newHp > state.MaxHp) newHp = state.MaxHp;
        cache[target] = (newHp, state.MaxHp);

        return (uint)overheal;
    }

    [PacketHandler(Opcode.SMSG_SPELL_PERIODIC_AURA_LOG)]
    void HandleSpellPeriodicAuraLog(WorldPacket packet)
    {
        SpellPeriodicAuraLog spell = new();
        spell.TargetGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        spell.CasterGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        spell.SpellID = packet.ReadUInt32();

        // JimsProxy (Rupture-DoT-Lingering-Icon): tag every periodic tick with spell + target so
        // we can pinpoint last-tick-timestamp vs aura-removal-timestamp in the bundle. Remove
        // once the lingering bug is rooted.
        Framework.Logging.Log.Event("aura.tick", new
        {
            target_low = spell.TargetGUID.GetCounter(),
            caster_low = spell.CasterGUID.GetCounter(),
            spell_id = spell.SpellID,
            caster_is_player = spell.CasterGUID == GetSession().GameState.CurrentPlayerGuid,
        });

        var count = packet.ReadInt32();
        for (var i = 0; i < count; i++)
        {
            var aura = (AuraType)packet.ReadUInt32();
            switch (aura)
            {
                case AuraType.PeriodicDamage:
                case AuraType.PeriodicDamagePercent:
                    {
                        SpellPeriodicAuraLog.SpellLogEffect effect = new();
                        effect.Effect = (uint)aura;
                        effect.Amount = packet.ReadInt32();
                        effect.OriginalDamage = effect.Amount;

                        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
                            effect.OverHealOrKill = packet.ReadUInt32();

                        uint school = packet.ReadUInt32();
                        if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                            school = (1u << (byte)school);

                        effect.SchoolMaskOrPower = school;
                        effect.AbsorbedOrAmplitude = packet.ReadUInt32();
                        effect.Resisted = packet.ReadUInt32();

                        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_1_2_9901))
                            effect.Crit = packet.ReadBool();

                        spell.Effects.Add(effect);
                        break;
                    }
                case AuraType.PeriodicHeal:
                case AuraType.ObsModHealth:
                    {
                        SpellPeriodicAuraLog.SpellLogEffect effect = new();
                        effect.Effect = (uint)aura;
                        effect.Amount = packet.ReadInt32();
                        effect.OriginalDamage = effect.Amount;

                        bool wireHasOverhealHot = LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056);

                        if (wireHasOverhealHot)
                            effect.OverHealOrKill = packet.ReadUInt32();

                        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_3_0_10958))
                            // no idea when this was added exactly
                            effect.AbsorbedOrAmplitude = packet.ReadUInt32();

                        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_1_2_9901))
                            effect.Crit = packet.ReadBool();

                        uint computedOverHealHot = ComputeOverHealFromCache(spell.TargetGUID, effect.Amount, wireHasOverhealHot);
                        if (!wireHasOverhealHot)
                            effect.OverHealOrKill = computedOverHealHot;

                        spell.Effects.Add(effect);
                        break;
                    }
                case AuraType.ObsModPower:
                case AuraType.PeriodicEnergize:
                    {
                        SpellPeriodicAuraLog.SpellLogEffect effect = new();
                        effect.Effect = (uint)aura;
                        effect.SchoolMaskOrPower = packet.ReadUInt32();
                        effect.Amount = packet.ReadInt32();
                        spell.Effects.Add(effect);
                        break;
                    }
                case AuraType.PeriodicManaLeech:
                    {
                        SpellPeriodicAuraLog.SpellLogEffect effect = new();
                        effect.Effect = (uint)aura;
                        effect.SchoolMaskOrPower = packet.ReadUInt32();
                        effect.Amount = packet.ReadInt32();
                        packet.ReadFloat(); // Gain multiplier
                        spell.Effects.Add(effect);
                        break;
                    }
            }
        }
        SendPacketToClient(spell);

        // Threat translation: feed periodic damage (DoT ticks) into the tracker.
        // Sum the damage portion of all PeriodicDamage / PeriodicDamagePercent
        // effect entries; heal ticks generate heal threat instead.
        double dotDamage = 0;
        double hotHeal = 0;
        foreach (var effect in spell.Effects)
        {
            if (effect.Effect == (uint)AuraType.PeriodicDamage ||
                effect.Effect == (uint)AuraType.PeriodicDamagePercent)
            {
                dotDamage += effect.Amount;
            }
            else if (effect.Effect == (uint)AuraType.PeriodicHeal)
            {
                hotHeal += effect.Amount;
            }
        }
        if (dotDamage > 0)
        {
            GetSession().ThreatTracker.OnDamage(spell.CasterGUID, spell.TargetGUID, (int)spell.SpellID, dotDamage);
        }
        if (hotHeal > 0)
        {
            // HoT ticks don't carry overheal on the wire; compute it from the
            // unit HP cache so a Rejuv tick on a topped-off target produces
            // 0 threat instead of full-tick threat (resto-druid raid healing).
            uint hotOverheal = ComputeOverHealFromCache(spell.TargetGUID, (int)hotHeal, wireHadOverheal: false);
            double effectiveHotHeal = hotHeal - hotOverheal;
            if (effectiveHotHeal > 0)
                GetSession().ThreatTracker.OnHeal(spell.CasterGUID, spell.TargetGUID, (int)spell.SpellID, effectiveHotHeal);
        }

        // Periodic energize threat (Spirit Tap, Innervate, Mana Tide ticks,
        // Vampiric Embrace mana-return). Each effect can carry its own
        // power type via SchoolMaskOrPower — process per-effect rather than
        // summing.
        foreach (var effect in spell.Effects)
        {
            if (effect.Effect == (uint)AuraType.PeriodicEnergize && effect.Amount > 0)
            {
                var powerType = (PowerType)effect.SchoolMaskOrPower;
                GetSession().ThreatTracker.OnEnergize(spell.CasterGUID, spell.TargetGUID, (int)spell.SpellID, powerType, effect.Amount);
            }
        }
    }

    [PacketHandler(Opcode.SMSG_SPELL_ENERGIZE_LOG)]
    void HandleSpellEnergizeLog(WorldPacket packet)
    {
        SpellEnergizeLog spell = new();
        spell.TargetGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        spell.CasterGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        spell.SpellID = packet.ReadUInt32();
        spell.Type = (PowerType)packet.ReadUInt32();
        spell.Amount = packet.ReadInt32();
        SendPacketToClient(spell);

        // Threat translation: energize generates caster-side threat per LTC2
        // (mana ×0.5, others ×5). Server pre-caps amount to actual gain so
        // zero-gain energizes don't reach us.
        GetSession().ThreatTracker.OnEnergize(spell.CasterGUID, spell.TargetGUID, (int)spell.SpellID, spell.Type, spell.Amount);
    }

    [PacketHandler(Opcode.SMSG_SPELL_DELAYED)]
    void HandleSpellDelayed(WorldPacket packet)
    {
        SpellDelayed delay = new();
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            delay.CasterGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        else
            delay.CasterGUID = packet.ReadGuid().To128(GetSession().GameState);
        delay.Delay = packet.ReadInt32();
        SendPacketToClient(delay);
    }

    [PacketHandler(Opcode.MSG_CHANNEL_START)]
    void HandleSpellChannelStart(WorldPacket packet)
    {
        SpellChannelStart channel = new();
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            channel.CasterGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        else
            channel.CasterGUID = GetSession().GameState.CurrentPlayerGuid;
        channel.SpellID = packet.ReadUInt32();
        channel.SpellXSpellVisualID = GameData.GetSpellVisual(channel.SpellID);
        channel.Duration = packet.ReadUInt32();
        // JimsProxy (#244 emote channel guard): record our own channel window
        // so text-emote forwards hold off while it is open.
        if (channel.CasterGUID == GetSession().GameState.CurrentPlayerGuid)
            GetSession().GameState.OnLocalChannelStart(channel.SpellID, channel.Duration);
        SendPacketToClient(channel);
    }

    [PacketHandler(Opcode.MSG_CHANNEL_UPDATE)]
    void HandleSpellChannelUpdate(WorldPacket packet)
    {
        SpellChannelUpdate channel = new();
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            channel.CasterGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        else
            channel.CasterGUID = GetSession().GameState.CurrentPlayerGuid;
        channel.TimeRemaining = packet.ReadInt32();
        if (channel.TimeRemaining <= 0 && channel.CasterGUID == GetSession().GameState.CurrentPlayerGuid)
        {
            // JimsProxy (fishing recast wedge 2026-09-01): on a fresh fishing recast the
            // server ends the NEW channel when the previous bobber times out (its timeout
            // finishes whatever channel is current). Keep the client's channel open so the
            // new bobber can be waited out: park this zero-update until the old bobber's
            // teardown in this read pass drops it, or the socket drains and releases it.
            // See GameSessionData.ClassifyLocalChannelZeroUpdate.
            switch (GetSession().GameState.ClassifyLocalChannelZeroUpdate(channel))
            {
                case GameSessionData.LocalChannelZeroUpdateDisposition.Held:
                    return;
                case GameSessionData.LocalChannelZeroUpdateDisposition.Dropped:
                    OnStaleChannelZeroUpdateDropped("teardown_before_update");
                    return;
            }
        }
        SendPacketToClient(channel);
    }

    // JimsProxy (fishing recast wedge): SMSG_DESTROY_OBJECT / SMSG_FISH_NOT_HOOKED are the
    // anchors that identify a held zero-update as the previous bobber's teardown.
    private void DropHeldChannelZeroUpdateIfAnchored(WowGuid128 destroyedGuid, string anchor)
    {
        if (GetSession().GameState.OnFishingBobberTeardownAnchor(destroyedGuid))
            OnStaleChannelZeroUpdateDropped(anchor);
    }

    // The same server tick that sends the zero-update also clears the player's channel
    // spell and channel object fields, and that values block was already forwarded ahead
    // of it — without the fields the client drops the fishing pose, refuses the bobber and
    // refuses a recast. Point them at the new bobber again so the client's channel is whole.
    private void OnStaleChannelZeroUpdateDropped(string anchor)
    {
        var state = GetSession().GameState;
        UpdateObject updateObject = new UpdateObject(state);
        ObjectUpdate update = new ObjectUpdate(state.CurrentPlayerGuid, UpdateTypeModern.Values, GetSession());
        update.UnitData.ChannelData = new UnitChannel((int)state.LocalChannelSpellId, (int)GameData.GetSpellVisual(state.LocalChannelSpellId));
        update.UnitData.ChannelObject = state.OrphanedClientChannelBobberGuid;
        updateObject.ObjectUpdates.Add(update);
        SendPacketToClient(updateObject);
        if (Settings.DebugOutput)
            Log.Event("spell.channel.stale_zero_update_dropped", new
            {
                spell_id = state.LocalChannelSpellId,
                anchor,
                bobber = state.OrphanedClientChannelBobberGuid.ToString(),
            });
    }

    // The server never ends a channel it no longer has, so the new bobber's destroy is
    // where the client's kept-alive channel must end instead.
    private void EndOrphanedClientChannelIfBobber(WowGuid128 destroyedGuid)
    {
        var state = GetSession().GameState;
        uint spellId = state.LocalChannelSpellId;
        if (!state.TakeOrphanedClientChannelEnd(destroyedGuid))
            return;
        SpellChannelUpdate end = new() { CasterGUID = state.CurrentPlayerGuid, TimeRemaining = 0 };
        SendPacketToClient(end);
        if (Settings.DebugOutput)
            Log.Event("spell.channel.orphan_end_synthesized", new { spell_id = spellId, bobber = destroyedGuid.ToString() });
    }

    // JimsProxy (fishing recast wedge): the read pass ended with the zero-update still
    // held — no bobber teardown came with it, so it was a genuine end and goes through.
    internal void ReleaseHeldChannelZeroUpdateAtDrain()
    {
        uint spellId = GetSession().GameState.LocalChannelSpellId;
        var held = GetSession().GameState.TakeHeldLocalChannelZeroUpdateAtDrain();
        if (held == null)
            return;
        Log.Event("spell.channel.zero_update_released_at_drain", new { spell_id = spellId });
        SendPacketToClient(held);
    }

    [PacketHandler(Opcode.SMSG_SPELL_DAMAGE_SHIELD)]
    void HandleSpellDamageShield(WorldPacket packet)
    {
        SpellDamageShield spell = new();
        spell.VictimGUID = packet.ReadGuid().To128(GetSession().GameState);
        spell.CasterGUID = packet.ReadGuid().To128(GetSession().GameState);

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            spell.SpellID = packet.ReadUInt32();
        else
            spell.SpellID = 7294; // Retribution Aura

        spell.Damage = packet.ReadInt32();
        spell.OriginalDamage = spell.Damage;

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            spell.OverKill = packet.ReadUInt32();

        uint school = packet.ReadUInt32();
        if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
            school = (1u << (byte)school);

        spell.SchoolMask = school;
        SendPacketToClient(spell);

        // Threat translation: damage-shield reflects (Thorns, Retribution Aura,
        // Lightning Shield) generate threat to the attacker who hit us. The
        // CasterGUID here is whoever owns the shield (us or our pet), the
        // VictimGUID is the attacker who got reflected on. Pass the shield
        // spell id so Holy Shield (x1.2) and friends pick up the right mult.
        GetSession().ThreatTracker.OnDamage(spell.CasterGUID, spell.VictimGUID, (int)spell.SpellID, spell.Damage);
    }

    // JimsProxy (2026-10-06): three 1.12 combat-log packets that were never translated. The cases
    // a cast's own SMSG_SPELL_GO covers (miss, resist, immune on the cast itself) already reach the
    // client; these are the ones with no cast behind them.
    //   SMSG_SPELL_MISS_LOG: a periodic tick or damage shield that fully missed or resisted
    //     (vmangos SpellAuras periodic handlers, Unit::TriggerDamageShields). On 1.12 that is the
    //     "Resist" float over the target; without it the tick looked like it silently skipped.
    //   SMSG_SPELL_OR_DAMAGE_IMMUNE: a periodic tick or damage shield on an immune target (same
    //     senders). On 1.12 that is the "Immune" float, e.g. a DoT ticking on a bubbled paladin.
    //   SMSG_PROC_RESIST: a proc that resisted after a melee or ranged hit. Kronos sends it
    //     (cmangos defines SendSpellDamageResist but never calls it); it only feeds the combat
    //     log tab.
    // Legacy layouts are the cmangos Unit.cpp writers; the sizes match the Kronos captures
    // (28, 23 and 23 bytes with the opcode). Modern layouts are the WowPacketParser V6
    // CombatLogHandler ones, which the 1.14 and 2.5 tables share.
    [PacketHandler(Opcode.SMSG_SPELL_MISS_LOG)]
    void HandleSpellMissLog(WorldPacket packet)
    {
        SendPacketToClient(ParseSpellMissLog(packet, GetSession().GameState));
    }

    internal static SpellMissLog ParseSpellMissLog(WorldPacket packet, GameSessionData gameState)
    {
        SpellMissLog log = new();
        log.SpellID = packet.ReadUInt32();
        log.Caster = packet.ReadGuid().To128(gameState);
        packet.ReadUInt8(); // log format: 0 default, 1 debug; 1.12 cores always write 0
        uint count = packet.ReadUInt32();
        for (uint i = 0; i < count && packet.CanRead(9); i++)
        {
            SpellLogMissEntry entry = new();
            entry.Victim = packet.ReadGuid().To128(gameState);
            entry.MissReason = (SpellMissInfo)packet.ReadUInt8(); // same values on both sides
            log.Entries.Add(entry);
        }
        return log;
    }

    [PacketHandler(Opcode.SMSG_PROC_RESIST)]
    void HandleProcResist(WorldPacket packet)
    {
        SendPacketToClient(ParseProcResist(packet, GetSession().GameState));
    }

    internal static ProcResist ParseProcResist(WorldPacket packet, GameSessionData gameState)
    {
        ProcResist resist = new();
        resist.Caster = packet.ReadGuid().To128(gameState);
        resist.Target = packet.ReadGuid().To128(gameState);
        resist.SpellID = packet.ReadUInt32();
        // The trailing byte is the log format (0 default, 1 debug). The modern Rolled/Needed
        // floats only exist in the debug format, which 1.12 never sends.
        return resist;
    }

    [PacketHandler(Opcode.SMSG_SPELL_OR_DAMAGE_IMMUNE)]
    void HandleSpellOrDamageImmune(WorldPacket packet)
    {
        SendPacketToClient(ParseSpellOrDamageImmune(packet, GetSession().GameState, Framework.Settings.ServerType));
    }

    internal static SpellOrDamageImmune ParseSpellOrDamageImmune(WorldPacket packet, GameSessionData gameState, Framework.ServerFork serverType)
    {
        SpellOrDamageImmune immune = new();
        immune.CasterGUID = packet.ReadGuid().To128(gameState);
        immune.VictimGUID = packet.ReadGuid().To128(gameState);
        immune.SpellID = packet.ReadUInt32();
        // The trailing byte. vmangos writes isPeriodic there since 5793125fc (2026-12-13); a build
        // older than that writes 0. It sends this packet from two kinds of place only: a periodic
        // effect ticking on an immune target (true) and a damage shield meeting an immune attacker
        // (false). Under ServerType Generic the byte goes on as the 1.14 packet's periodic flag,
        // which is what lets the combat log tell a periodic tick apart.
        // What Kronos puts in that byte is not known: this packet's translation was written from
        // Kronos captures of the client side, and read the byte as a log format after another
        // emulator's source. Under Kronos the flag therefore stays off, and the byte is logged
        // so that a Kronos session can show its value.
        byte trailing = packet.CanRead() ? packet.ReadUInt8() : (byte)0;
        immune.IsPeriodic = serverType != Framework.ServerFork.Kronos && trailing != 0;
        if (Framework.Settings.DebugOutput)
            Framework.Logging.Log.Event("combatlog.immune.trailing_byte", new
            {
                value = trailing,
                spell_id = immune.SpellID,
                server_type = serverType.ToString(),
                periodic_sent = immune.IsPeriodic,
            });
        return immune;
    }

    [PacketHandler(Opcode.SMSG_ENVIRONMENTAL_DAMAGE_LOG)]
    void HandleEnvironmentalDamageLog(WorldPacket packet)
    {
        EnvironmentalDamageLog damage = new();
        damage.Victim = packet.ReadGuid().To128(GetSession().GameState);
        damage.Type = (EnvironmentalDamage)packet.ReadUInt8();
        damage.Amount = packet.ReadInt32();
        damage.Absorbed = packet.ReadInt32();
        damage.Resisted = packet.ReadInt32();
        SendPacketToClient(damage);
    }

    [PacketHandler(Opcode.SMSG_SPELL_INSTAKILL_LOG)]
    void HandleSpellInstakillLog(WorldPacket packet)
    {
        SpellInstakillLog spell = new();
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            spell.CasterGUID = packet.ReadGuid().To128(GetSession().GameState);
            spell.TargetGUID = packet.ReadGuid().To128(GetSession().GameState);
        }
        else
            spell.CasterGUID = spell.TargetGUID = packet.ReadGuid().To128(GetSession().GameState);
        spell.SpellID = packet.ReadUInt32();
        SendPacketToClient(spell);
    }

    [PacketHandler(Opcode.SMSG_SPELL_DISPELL_LOG)]
    void HandleSpellDispellLog(WorldPacket packet)
    {
        // Kronos's vanilla format for this opcode is not fully understood —
        // neither the standard mangos layout nor the collaborator's assumption
        // matches the actual wire bytes. Wrap in try-catch so a parse failure
        // doesn't kill the session (dispel log is cosmetic).
        try
        {
            SpellDispellLog spell = new();
            spell.TargetGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
            spell.CasterGUID = packet.ReadPackedGuid().To128(GetSession().GameState);

            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            {
                spell.DispelledBySpellID = GameData.GetModernSpellId(packet.ReadUInt32());
            }
            else
            {
                spell.DispelledBySpellID = GetSession().GameState.LastDispellSpellId;
            }

            bool hasDebug;
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                hasDebug = packet.ReadBool();
            else
                hasDebug = false;

            int count = packet.ReadInt32();
            if (count < 0 || count > 100)
                return; // Sanity check — bad parse, bail without crashing

            for (int i = 0; i < count; i++)
            {
                SpellDispellData dispel = new SpellDispellData();
                dispel.SpellID = GameData.GetModernSpellId(packet.ReadUInt32());
                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                    dispel.Harmful = packet.ReadBool();
                spell.DispellData.Add(dispel);
            }

            if (hasDebug)
            {
                packet.ReadInt32();
                packet.ReadInt32();
            }

            SendPacketToClient(spell);
        }
        catch
        {
            // Parse failed — Kronos wire format unknown. Dispel still works
            // gameplay-wise (buff is removed server-side); only the combat log
            // entry is lost.
        }
    }

    [PacketHandler(Opcode.SMSG_PLAY_SPELL_VISUAL)]
    void HandlePlaySpellVisualKit(WorldPacket packet)
    {
        PlaySpellVisualKit spell = new();
        spell.Unit = packet.ReadGuid().To128(GetSession().GameState);
        spell.KitRecID = packet.ReadUInt32();
        SendPacketToClient(spell);
    }

    [PacketHandler(Opcode.SMSG_UPDATE_AURA_DURATION)]
    void HandleUpdateAuraDuration(WorldPacket packet)
    {
        byte slot = packet.ReadUInt8();
        int duration = packet.ReadInt32();

        WowGuid128 guid = GetSession().GameState.CurrentPlayerGuid;
        if (guid == default)
            return;

        GetSession().GameState.StoreAuraDurationLeft(guid, slot, duration, (int)packet.GetReceivedTime());
        GetSession().GameState.StoreAuraDurationFull(guid, slot, duration);
        GetSession().GameState.StoreAuraDurationPushTime(guid, slot, (int)packet.GetReceivedTime());
        if (duration <= 0)
            return;

        var updateFields = GetSession().GameState.GetCachedObjectFieldsLegacy(guid);
        if (updateFields == null)
            return;

        AuraInfo aura = new AuraInfo();
        aura.Slot = slot;
        aura.AuraData = ReadAuraSlot(slot, guid, updateFields)!;
        if (aura.AuraData == null)
            return;

        aura.AuraData.Flags |= AuraFlagsModern.Duration;
        aura.AuraData.Duration = duration;
        aura.AuraData.Remaining = duration;
        // Server-authoritative self duration — keep the durable expiry map in sync so a
        // later relog doesn't restore a stale value for our own buffs (SELF class, #513).
        GetSession().GameState.RecordAuraExpiry(guid, (int)aura.AuraData.SpellID, duration,
            AuraStartClass.Self, AuraDurationSource.Local, duration, 0, GetSession().GameState.GetAuraCaster(guid, slot, (uint)aura.AuraData.SpellID));

        //MIRASU: Populate CastUnit and set NoCaster when caster is unknown — same rule as
        //MIRASU: the UpdateHandler aura loop. SMSG_UPDATE_AURA_DURATION arrives during login
        //MIRASU: (Kronos refreshes durations on every player-own aura right after
        //MIRASU: SMSG_UPDATE_OBJECT) and ReadAuraSlot doesn't fill CastUnit itself. Without
        //MIRASU: this block the delta SMSG_AURA_UPDATE(updateAll=false) we emit writes
        //MIRASU: CastUnit=default with NoCaster=false — which the 1.14.2 client silently
        //MIRASU: mishandles in its /reload-survivable aura cache. Symptom is buff icons
        //MIRASU: visible during the session but gone after /reload, until the next fresh
        //MIRASU: cast repopulates UnitAuraCaster and a subsequent delta overwrites the
        //MIRASU: polluted slot with a display-valid entry.
        var castUnit = GetSession().GameState.GetAuraCaster(guid, slot, aura.AuraData.SpellID);
        aura.AuraData.CastUnit = castUnit;
        if (castUnit == default)
            aura.AuraData.Flags |= AuraFlagsModern.NoCaster;

        AuraUpdate update = new AuraUpdate(guid, false);
        update.Auras.Add(aura);
        SendPacketToClient(update);
    }

    [PacketHandler(Opcode.SMSG_SET_EXTRA_AURA_INFO)]
    [PacketHandler(Opcode.SMSG_SET_EXTRA_AURA_INFO_NEED_UPDATE)]
    void HandleSetExtraAuraInfo(WorldPacket packet)
    {
        WowGuid128 guid = packet.ReadPackedGuid().To128(GetSession().GameState);
        if (!packet.CanRead())
            return;

        byte slot = packet.ReadUInt8();
        uint spellId = packet.ReadUInt32();
        int durationFull = packet.ReadInt32();
        int durationLeft = packet.ReadInt32();

        GetSession().GameState.StoreAuraDurationFull(guid, slot, durationFull);
        GetSession().GameState.StoreAuraDurationLeft(guid, slot, durationLeft, (int)packet.GetReceivedTime());
        GetSession().GameState.StoreAuraDurationPushTime(guid, slot, (int)packet.GetReceivedTime());

        if (packet.GetUniversalOpcode(false) == Opcode.SMSG_SET_EXTRA_AURA_INFO_NEED_UPDATE)
            GetSession().GameState.StoreAuraCaster(guid, slot, GetSession().GameState.CurrentPlayerGuid);

        if (durationFull <= 0 && durationLeft <= 0)
            return;

        var updateFields = GetSession().GameState.GetCachedObjectFieldsLegacy(guid);
        if (updateFields == null)
            return;

        AuraInfo aura = new AuraInfo();
        aura.Slot = slot;
        aura.AuraData = ReadAuraSlot(slot, guid, updateFields)!;
        if (aura.AuraData == null)
            return;
        if (aura.AuraData.SpellID != spellId)
            return;

        //MIRASU: Set NoCaster when caster lookup returns empty — same rule as the
        //MIRASU: UpdateHandler aura loop and HandleUpdateAuraDuration. SMSG_SET_EXTRA_AURA_INFO
        //MIRASU: is a TBC-style duration push that fires on target aura slots (mob debuffs,
        //MIRASU: party buffs). Without the NoCaster flag on an empty-caster delta the modern
        //MIRASU: client's /reload-survivable aura cache drops the entry.
        var castUnit = GetSession().GameState.GetAuraCaster(guid, slot, spellId);
        aura.AuraData.CastUnit = castUnit;
        if (castUnit == default)
            aura.AuraData.Flags |= AuraFlagsModern.NoCaster;
        aura.AuraData.Flags |= AuraFlagsModern.Duration;
        aura.AuraData.Duration = durationFull;
        aura.AuraData.Remaining = durationLeft;

        if (WorldClient.ShouldDropModScaleAura(guid, (uint)aura.AuraData.SpellID))
        {
            Framework.Logging.Log.Event("aura.slot.dropped_mod_scale_npc", new
            {
                target_low = guid.GetCounter(),
                high_type = guid.GetHighType().ToString(),
                slot = (int)slot,
                spell_id = aura.AuraData.SpellID,
                source = "extra_aura_info",
            });
            return;
        }

        AuraUpdate update = new AuraUpdate(guid, false);
        update.Auras.Add(aura);
        SendPacketToClient(update);
    }

    [PacketHandler(Opcode.SMSG_CLEAR_EXTRA_AURA_INFO)]
    void HandleClearExtraAuraInfo(WorldPacket packet)
    {
        // This TBC opcode clears aura duration info for a target.
        // The modern client doesn't use this mechanism - it uses update fields instead.
        // Simply acknowledge the packet without forwarding to the client.
        packet.ReadPackedGuid(); // target guid
    }

    [PacketHandler(Opcode.SMSG_RESURRECT_REQUEST)]
    void HandleResurrectRequest(WorldPacket packet)
    {
        ResurrectRequest revive = new();
        revive.CasterGUID = packet.ReadGuid().To128(GetSession().GameState);
        revive.CasterVirtualRealmAddress = GetSession().RealmId.GetAddress();
        packet.ReadUInt32(); // Name Length
        revive.Name = packet.ReadCString();
        revive.Sickness = packet.ReadBool();
        revive.UseTimer = packet.ReadBool();
        SendPacketToClient(revive);
    }

    [PacketHandler(Opcode.SMSG_TOTEM_CREATED)]
    void HandleTotemCreated(WorldPacket packet)
    {
        TotemCreated totem = new();
        totem.Slot = packet.ReadUInt8();
        totem.Totem = packet.ReadGuid().To128(GetSession().GameState);
        totem.Duration = packet.ReadUInt32();
        totem.SpellId = packet.ReadUInt32();
        SendPacketToClient(totem);
    }

    [PacketHandler(Opcode.SMSG_SET_FLAT_SPELL_MODIFIER)]
    [PacketHandler(Opcode.SMSG_SET_PCT_SPELL_MODIFIER)]
    void HandleSetSpellModifier(WorldPacket packet)
    {
        byte classIndex = packet.ReadUInt8();
        byte modIndex = packet.ReadUInt8();
        int modValue = packet.ReadInt32();

        if (GetSession().GameState.CurrentPlayerCreateTime != 0)
        {
            SetSpellModifier spell = new SetSpellModifier(packet.GetUniversalOpcode(false));
            SpellModifierInfo mod = new SpellModifierInfo();
            SpellModifierData data = new SpellModifierData();
            data.ClassIndex = classIndex;
            mod.ModIndex = modIndex;
            data.ModifierValue = modValue;
            mod.ModifierData.Add(data);
            spell.Modifiers.Add(mod);
            SendPacketToClient(spell);
        }

        if (packet.GetUniversalOpcode(false) == Opcode.SMSG_SET_FLAT_SPELL_MODIFIER)
            GetSession().GameState.SetFlatSpellMod(modIndex, classIndex, modValue);
        else
            GetSession().GameState.SetPctSpellMod(modIndex, classIndex, modValue);
    }

    /// <summary>
    /// Finds the aura slot containing the specified spell on a target.
    /// Returns -1 if the spell is not found in any aura slot.
    /// </summary>
    // JimsProxy (#513): the slot of this spell that this caster owns: a slot whose tracked caster
    // is the given one, else a slot with no caster on record, else -1.
    private int FindAuraSlotBySpellIdForCaster(WowGuid128 target, uint spellId, WowGuid128 caster, Dictionary<int, UpdateField> updateFields)
    {
        int UNIT_FIELD_AURA = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURA);
        if (UNIT_FIELD_AURA < 0)
            return -1;

        int unownedSlot = -1;
        int aurasCount = LegacyVersion.GetAuraSlotsCount();
        for (int i = 0; i < aurasCount; i++)
        {
            if (!updateFields.TryGetValue(UNIT_FIELD_AURA + i, out var field) || field.UInt32Value != spellId)
                continue;
            var slotCaster = GetSession().GameState.GetAuraCaster(target, (byte)i);
            if (slotCaster == caster)
                return i;
            if (slotCaster == default && unownedSlot < 0)
                unownedSlot = i;
        }

        return unownedSlot;
    }

    private int FindAuraSlotBySpellId(WowGuid128 target, uint spellId, Dictionary<int, UpdateField> updateFields)
    {
        int UNIT_FIELD_AURA = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURA);
        if (UNIT_FIELD_AURA < 0)
            return -1;

        int aurasCount = LegacyVersion.GetAuraSlotsCount();
        for (int i = 0; i < aurasCount; i++)
        {
            if (updateFields.TryGetValue(UNIT_FIELD_AURA + i, out var field) && field.UInt32Value == spellId)
                return i;
        }

        return -1;
    }

    /// <summary>
    /// Sends an AuraUpdate packet to refresh the duration of an existing aura on a target.
    /// Called when an aura spell is recast on a target that already has the aura.
    /// </summary>
    private void SendAuraRefreshUpdate(WowGuid128 target, uint spellId, WowGuid128 caster, byte slot, Dictionary<int, UpdateField> updateFields, bool forceFullRemaining = false)
    {
        AuraDataInfo? auraData = ReadAuraSlot(slot, target, updateFields);
        if (auraData == null || auraData.SpellID != spellId)
        {
            return;
        }

        auraData.CastUnit = caster;

        // For the current player, SMSG_UPDATE_AURA_DURATION will follow with the
        // correct server-authoritative duration (accounting for combo points, talents
        // like Improved Slice and Dice, etc.). Don't include a stale cached duration
        // in this proactive refresh update — it would show the wrong value briefly
        // and compound errors on subsequent refreshes.
        bool isCurrentPlayer = (target == GetSession().GameState.CurrentPlayerGuid);

        if (!isCurrentPlayer)
        {
            // JimsProxy (#513): a seen cast hit is an OBSERVED_GO start, so the timer restarts
            // at the full duration now, never at the previous application's decayed remaining
            // (the old refresh re-sent the decayed value, which then ran short by the age of
            // the previous application). The full duration is known only when it does not
            // depend on the caster (rule 3): a talent-modified spell or a combo-point finisher
            // cast by someone else goes out without values, so the client drops its timer
            // instead of showing a guess. forceFullRemaining is kept for its caller; full
            // remaining is now the rule for every seen refresh.
            bool localCast = caster == GetSession().GameState.CurrentPlayerGuid;
            bool talentSpell = GameData.TalentDurationModifiers.ContainsKey(spellId);
            bool finisher = GameData.IsComboPointFinisher(spellId);
            int fixedMs = GameData.GetAuraSpellDuration(spellId);
            var source = AuraTimerProvenance.DurationSourceFor(fixedMs > 0, localCast, talentSpell, finisher);
            int durationFull = 0;
            if (source == AuraDurationSource.Local)
            {
                // JimsProxy (Rupture-DoT-Lingering-Icon): the combo-point snapshot wins for the
                // local player's finishers (each cast can consume a different CP count); a
                // talent-modified spell takes the talent table; else the fixed value.
                int? finisherDurationMs = finisher
                    ? GetSession().GameState.TryGetPendingFinisherDurationMs(spellId, target) : null;
                int? talentDur = talentSpell
                    ? GameData.TryGetTalentDuration(spellId, GetSession().GameState.CurrentPlayerKnownSpells) : null;
                durationFull = finisherDurationMs is int snapMs && snapMs > 0 ? snapMs : (talentDur ?? fixedMs);
            }
            else if (source == AuraDurationSource.Fixed)
            {
                durationFull = fixedMs;
            }

            if (AuraTimerProvenance.IsKnown(AuraStartClass.ObservedGo, source, durationFull, 0))
            {
                auraData.Flags |= AuraFlagsModern.Duration;
                auraData.Duration = durationFull;
                auraData.Remaining = durationFull;

                GetSession().GameState.StoreAuraDurationLeft(target, slot, durationFull, Environment.TickCount);
                GetSession().GameState.StoreAuraDurationFull(target, slot, durationFull);
                // The map is keyed by the modern spell id (the id the emit path records under).
                GetSession().GameState.RecordAuraExpiry(target, (int)GameData.GetModernSpellId(spellId), durationFull,
                    AuraStartClass.ObservedGo, source, durationFull, 0, caster);
            }
            else
            {
                auraData.Flags &= ~AuraFlagsModern.Duration;
                auraData.Duration = null;
                auraData.Remaining = null;
                GetSession().GameState.ClearAuraDuration(target, slot);
                GetSession().GameState.ClearAuraExpiry(target, (int)GameData.GetModernSpellId(spellId));
                // Per hit target on every other caster's recast of such a spell: DebugOutput only.
                if (Framework.Settings.DebugOutput)
                    Framework.Logging.Log.Event("aura.refresh.unknown_duration", new
                    {
                        target_low = target.GetCounter(),
                        slot = (int)slot,
                        spell_id = spellId,
                        local_cast = localCast,
                        duration_source = source.ToString(),
                    });
            }
        }

        if (WorldClient.ShouldDropModScaleAura(target, spellId))
        {
            Framework.Logging.Log.Event("aura.slot.dropped_mod_scale_npc", new
            {
                target_low = target.GetCounter(),
                high_type = target.GetHighType().ToString(),
                slot = (int)slot,
                spell_id = spellId,
                source = "refresh",
            });
            return;
        }

        AuraInfo aura = new AuraInfo();
        aura.Slot = slot;
        aura.AuraData = auraData;

        // 1. The Flicker: Tell the client the slot is temporarily empty
        AuraUpdate clearUpdate = new AuraUpdate(target, false);
        AuraInfo clearAura = new AuraInfo();
        clearAura.Slot = slot;
        clearUpdate.Auras.Add(clearAura);
        SendPacketToClient(clearUpdate);

        // 2. The Reapplication: Send our fully loaded duration packet
        AuraUpdate update = new AuraUpdate(target, false);
        update.Auras.Add(aura);
        SendPacketToClient(update);
    }
}
