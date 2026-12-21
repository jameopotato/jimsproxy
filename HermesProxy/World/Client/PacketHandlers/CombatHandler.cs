using Framework;
using HermesProxy.Enums;
using HermesProxy.World.Enums;
using HermesProxy.World.Objects;
using HermesProxy.World.Server.Packets;
using System;

namespace HermesProxy.World.Client;

public partial class WorldClient
{
    // Handlers for SMSG opcodes coming the legacy world server
    [PacketHandler(Opcode.SMSG_ATTACK_START)]
    void HandleAttackStart(WorldPacket packet)
    {
        SAttackStart attack = new();
        attack.Attacker = packet.ReadGuid().To128(GetSession().GameState);
        var rawVictim = packet.ReadGuid();
        attack.Victim = rawVictim.To128(GetSession().GameState);

        if (attack.Attacker == GetSession().GameState.CurrentPlayerGuid)
        {
            GetSession().GameState.WaitingForAttackStart = false;
            // JimsProxy (post-kill upstream stop): the server just confirmed a fresh swing on this
            // victim, so any pending synthetic-stop echo for the same guid is stale (a respawned
            // static spawn or a resurrected player reuses it) — drop it so a genuine later stop
            // naming this victim is never swallowed as "our echo".
            GetSession().GameState.InvalidateSyntheticUpstreamStopEcho(rawVictim);
        }

        SendPacketToClient(attack);
    }
    [PacketHandler(Opcode.SMSG_ATTACK_STOP)]
    void HandleAttackStop(WorldPacket packet)
    {
        SAttackStop attack = new();
        attack.Attacker = packet.ReadPackedGuid().To128(GetSession().GameState);
        var rawVictim = packet.ReadPackedGuid();
        attack.Victim = rawVictim.To128(GetSession().GameState);
        attack.NowDead = packet.ReadUInt32() != 0;

        var state = GetSession().GameState;
        if (attack.Attacker == state.CurrentPlayerGuid)
        {
            // JimsProxy (post-kill upstream stop): this stop is the server ECHOING the synthetic
            // CMSG_ATTACK_STOP we sent when the victim died (HandlePartyKillLog) — the modern
            // client already got its stop from the preempt. Forwarding would hand it a duplicate,
            // and running the handshake bookkeeping below could tear down a swing the player
            // re-started within the echo RTT (~200ms), the #464 wedge shape. Consumed by exact
            // victim match only; empty-victim stops always fall through to the normal path.
            // Checked BEFORE the armed-preempt consume: in the pathological ordering where the
            // echo somehow beats the drain flush, the armed client stop must stay armed so the
            // client still receives a stop.
            if (state.TryConsumeSyntheticUpstreamStopEcho(rawVictim))
            {
                if (Framework.Settings.DebugOutput)
                    Framework.Logging.Log.Event("combat.attack_stop_upstream_echo_swallowed", new
                    {
                        victim_low = rawVictim.GetCounter(),
                        now_dead = attack.NowDead,
                    });
                return;
            }

            // JimsProxy (#450): the server's own player stop arrived while our preemptive stop
            // was still armed. This packet forwards below — consume the armed one so the drain
            // flush can't follow it with a duplicate.
            state.TryConsumePreemptAttackStop(attack.Attacker, attack.Victim);

            // All handshake bookkeeping lives in GameSessionData.ApplyLocalPlayerAttackStop
            // (pure, unit-tested). We only own the socket side: forwarding a stop that was
            // deferred behind an in-flight swing handshake.
            var pinnedBefore = state.CurrentAttackTarget;
            var outcome = state.ApplyLocalPlayerAttackStop(rawVictim);

            if (outcome == PlayerAttackStopOutcome.FlushDeferredStop)
            {
                WorldPacket stopPacket = new WorldPacket(Opcode.CMSG_ATTACK_STOP);
                SendPacketToServer(stopPacket, Opcode.MSG_NULL_ACTION);
            }
            else if (outcome == PlayerAttackStopOutcome.ClearRejectedHandshake &&
                     rawVictim == WowGuid64.Empty)
            {
                // TEMP-DIAG (#464 follow-up) — REMOVE once the trigger has a clean repro.
                // Until then this measures how often the condition fires during DEV testing;
                // delete this block, LastAttackSwingSentTick, and its stamp in
                // Server/PacketHandlers/CombatHandler.cs together.
                //
                // JimsProxy (#464 follow-up): the exact condition #464 fixes — the legacy server
                // refused our swing with a victim-less SMSG_ATTACKSTOP while the swing handshake
                // was still in flight. Before #464 this pinned CurrentAttackTarget forever and the
                // de-dupe guard ate every retry, so the player could never auto-attack that unit
                // again (wire-confirmed 2026-08-12: a full fight with zero player swings).
                //
                // DebugOutput-gated per the diagnostics policy: this is a dev-testing
                // instrument (devs run DebugOutput on), not field telemetry. ms_since_swing
                // ~200ms = the charge race; a large value would be a different animal.
                if (Framework.Settings.DebugOutput)
                {
                    Framework.Logging.Log.Event("combat.attack_stop_empty_victim_cleared", new
                    {
                        pinned_victim_low = pinnedBefore.GetCounter(),
                        ms_since_swing = state.LastAttackSwingSentTick != 0
                            ? Environment.TickCount64 - state.LastAttackSwingSentTick
                            : -1,
                        now_dead = attack.NowDead,
                    });
                }
            }
        }

        SendPacketToClient(attack);
    }
    [PacketHandler(Opcode.SMSG_ATTACKER_STATE_UPDATE)]
    void HandleAttackerStateUpdate(WorldPacket packet)
    {
        AttackerStateUpdate attack = new();
        uint hitInfo = packet.ReadUInt32();
        attack.HitInfo = LegacyVersion.ConvertHitInfoFlags(hitInfo);
        attack.AttackerGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        attack.VictimGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        attack.Damage = packet.ReadInt32();
        attack.OriginalDamage = attack.Damage;

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_3_9183))
            attack.OverDamage = packet.ReadInt32();
        else
            attack.OverDamage = -1;

        byte subDamageCount = packet.ReadUInt8();
        for (int i = 0; i < subDamageCount; i++)
        {
            SubDamage subDmg = new();

            uint school = packet.ReadUInt32();
            if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                school = (1u << (byte)school);

            subDmg.SchoolMask = school;
            subDmg.FloatDamage = packet.ReadFloat();
            subDmg.IntDamage = packet.ReadInt32();

            if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V3_0_3_9183) ||
                hitInfo.HasAnyFlag(HitInfo.PartialAbsorb | HitInfo.FullAbsorb))
                subDmg.Absorbed = packet.ReadInt32();

            if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V3_0_3_9183) ||
                hitInfo.HasAnyFlag(HitInfo.PartialResist | HitInfo.FullResist))
                subDmg.Resisted = packet.ReadInt32();

            attack.SubDmg.Add(subDmg);
        }

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_3_9183))
            attack.VictimState = packet.ReadUInt8();
        else
            attack.VictimState = (byte)packet.ReadUInt32();

        attack.AttackerState = packet.ReadInt32();
        attack.MeleeSpellID = packet.ReadUInt32();

        if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V3_0_3_9183) ||
            hitInfo.HasAnyFlag(HitInfo.Block))
            attack.BlockAmount = packet.ReadInt32();

        if (hitInfo.HasAnyFlag(HitInfo.RageGain))
            attack.RageGained = packet.ReadInt32();

        if (hitInfo.HasAnyFlag(HitInfo.Unk0))
        {
            attack.UnkState = new();
            attack.UnkState.State1 = packet.ReadUInt32();
            attack.UnkState.State2 = packet.ReadFloat();
            attack.UnkState.State3 = packet.ReadFloat();
            attack.UnkState.State4 = packet.ReadFloat();
            attack.UnkState.State5 = packet.ReadFloat();
            attack.UnkState.State6 = packet.ReadFloat();
            attack.UnkState.State7 = packet.ReadFloat();
            attack.UnkState.State8 = packet.ReadFloat();
            attack.UnkState.State9 = packet.ReadFloat();
            attack.UnkState.State10 = packet.ReadFloat();
            attack.UnkState.State11 = packet.ReadFloat();
            attack.UnkState.State12 = packet.ReadUInt32();
            packet.ReadUInt32();
            packet.ReadUInt32();
        }

        SendPacketToClient(attack);

        // JimsProxy (#450): if this hit is the local player's killing blow on the victim whose
        // preemptive stop is armed (Kronos sends the blow AFTER PARTY_KILL_LOG), release the
        // stop now — hit first, then stop — so the modern client folds the blow into the swing
        // it's already playing instead of re-swinging at the corpse seconds later.
        if (GetSession().GameState.TryConsumePreemptAttackStop(attack.AttackerGUID, attack.VictimGUID))
            SendPreemptAttackStop(attack.VictimGUID, "asu");

        // JimsProxy (#320): on a real swing for the local player, record the swing time
        // and flush any deferred BASEATTACKTIME so the speed change reaches the addon at
        // the moment the new server-side cadence becomes effective. The HitInfo.OffHand
        // bit picks the right slot.
        if (attack.AttackerGUID == GetSession().GameState.CurrentPlayerGuid)
        {
            int slot = (hitInfo & (uint)HitInfo.OffHand) != 0 ? 1 : 0;
            FlushDeferredBaseAttackTime(slot);

            // JimsProxy (judgement-refresh-on-melee): our own swing refreshes our Judgement
            // debuff on the victim server-side; synthesize the duration reset so the 1.14
            // client's debuff timer follows (the 1.12 server doesn't echo enemy-debuff durations).
            RefreshOwnJudgementOnVictim(attack.VictimGUID);
        }

        // Threat translation: feed melee swing damage into the threat tracker.
        // Vanilla damage threat is 1.0 × raw damage, no school weighting.
        GetSession().ThreatTracker.OnDamage(attack.AttackerGUID, attack.VictimGUID, attack.Damage);
    }

    // JimsProxy (#320): record the swing timestamp and, if a BASEATTACKTIME change was
    // deferred while the in-flight swing was running, synthesize a values-update carrying
    // just the new AttackRoundBaseTime so addons re-poll UnitAttackSpeed with the correct
    // post-swing value. Called from HandleAttackerStateUpdate (slot per HitInfo.OffHand)
    // and from the combat-exit / attack-stop paths (both slots) so a pending value never
    // outlives the swing window.
    void FlushDeferredBaseAttackTime(int slot)
    {
        var state = GetSession().GameState;
        state.LastAttackerStateUpdateMs[slot] = Environment.TickCount64;
        if (!state.HasPendingBaseAttackTime[slot])
            return;

        uint pending = state.PendingBaseAttackTime[slot];
        UpdateObject updateObject = new UpdateObject(state);
        ObjectUpdate update = new ObjectUpdate(state.CurrentPlayerGuid, UpdateTypeModern.Values, GetSession());
        update.UnitData.AttackRoundBaseTime[slot] = pending;
        updateObject.ObjectUpdates.Add(update);
        SendPacketToClient(updateObject);

        state.LastSentBaseAttackTime[slot] = pending;
        state.HasPendingBaseAttackTime[slot] = false;
    }

    // JimsProxy (judgement-refresh-on-melee): mirror cmangos Unit.cpp DealMeleeDamage — a
    // paladin's melee hit resets their OWN Judgement debuff (JoL/JoW/JoC/JoJ) on the victim
    // to full duration server-side. The 1.12 server doesn't echo enemy-debuff durations, so
    // the modern client's debuff timer would just count down. Re-emit a full-duration aura
    // update for any of our Judgements on the victim. Gated to a paladin local player; an
    // untracked caster is treated as ours since only the local paladin reaches here.
    void RefreshOwnJudgementOnVictim(WowGuid128 victim)
    {
        var state = GetSession().GameState;
        WowGuid128 localPlayer = state.CurrentPlayerGuid;
        if (localPlayer == default || victim == default)
            return;
        if (state.CurrentPlayerClass != (byte)Class.Paladin)
            return;

        var updateFields = state.GetCachedObjectFieldsLegacy(victim);
        if (updateFields == null)
            return;
        int auraField = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURA);
        if (auraField < 0)
            return;

        int slots = LegacyVersion.GetAuraSlotsCount();
        for (byte i = 0; i < slots; i++)
        {
            if (!updateFields.TryGetValue(auraField + i, out var field))
                continue;
            uint spellId = field.UInt32Value;
            if (spellId == 0 || !GameData.IsJudgementDebuff(spellId))
                continue;
            WowGuid128 caster = state.GetAuraCaster(victim, i, spellId);
            if (caster != localPlayer && caster != default)
                continue;

            SendAuraRefreshUpdate(victim, spellId, localPlayer, i, updateFields, forceFullRemaining: true);
            // JimsProxy: gate this per-swing diagnostic behind DebugOutput (fires on every melee hit while a Judgement is up).
            if (Framework.Settings.DebugOutput)
                Framework.Logging.Log.Event("judgement.refresh.synth", new
                {
                    victim_low = victim.GetCounter(),
                    slot = (int)i,
                    spell_id = spellId,
                });
        }
    }
    [PacketHandler(Opcode.SMSG_ATTACKSWING_NOTINRANGE)]
    void HandleAttackSwingNotInRange(WorldPacket packet)
    {
        AttackSwingError attack = new();
        attack.Reason = AttackSwingErr.NotInRange;
        SendPacketToClient(attack);
    }
    [PacketHandler(Opcode.SMSG_ATTACKSWING_BADFACING)]
    void HandleAttackSwingBadFacing(WorldPacket packet)
    {
        AttackSwingError attack = new();
        attack.Reason = AttackSwingErr.BadFacing;
        SendPacketToClient(attack);
    }
    [PacketHandler(Opcode.SMSG_ATTACKSWING_DEADTARGET)]
    void HandleAttackSwingDeadTarget(WorldPacket packet)
    {
        AttackSwingError attack = new();
        attack.Reason = AttackSwingErr.DeadTarget;
        SendPacketToClient(attack);
    }
    [PacketHandler(Opcode.SMSG_ATTACKSWING_CANT_ATTACK)]
    void HandleAttackSwingCantAttack(WorldPacket packet)
    {
        AttackSwingError attack = new();
        attack.Reason = AttackSwingErr.CantAttack;
        SendPacketToClient(attack);
    }
    [PacketHandler(Opcode.SMSG_CANCEL_COMBAT)]
    void HandleCancelCombat(WorldPacket packet)
    {
        GetSession().GameState.CurrentAttackTarget = default;
        GetSession().GameState.WaitingForAttackStart = false;
        GetSession().GameState.DeferredAttackStop = false;
        CancelCombat combat = new();
        SendPacketToClient(combat);

        // JimsProxy (#320): combat ended — flush any deferred BASEATTACKTIME for both slots
        // so a SnD/buff applied just before combat exit doesn't sit pending forever.
        FlushDeferredBaseAttackTime(0);
        FlushDeferredBaseAttackTime(1);

        // Drop every mob's threat list — vanilla 1.12 doesn't emit a
        // "threat ended" signal, so without this the modern client retains
        // every mob we ever fought and Luna / ThreatPlates leave red
        // indicators lit on stale nameplates.
        GetSession().ThreatTracker.OnLocalPlayerLeftCombat();
    }
    [PacketHandler(Opcode.SMSG_AI_REACTION)]
    void HandleAIReaction(WorldPacket packet)
    {
        AIReaction reaction = new();
        reaction.UnitGUID = packet.ReadGuid().To128(GetSession().GameState);
        reaction.Reaction = packet.ReadUInt32();
        SendPacketToClient(reaction);
    }
    [PacketHandler(Opcode.SMSG_PARTY_KILL_LOG)]
    void HandlePartyKillLog(WorldPacket packet)
    {
        PartyKillLog log = new();
        log.Player = packet.ReadGuid().To128(GetSession().GameState);
        var rawVictim = packet.ReadGuid();
        log.Victim = rawVictim.To128(GetSession().GameState);
        SendPacketToClient(log);

        var state = GetSession().GameState;

        // JimsProxy (ghost-swing fix): if our SETTLED auto-attack target is the unit that just
        // died, tear our melee down NOW instead of waiting ~1 RTT (~200ms on a remote realm)
        // for the legacy server to echo our CMSG_ATTACK_STOP. The modern client treats
        // auto-attack as server-authoritative, so until that SMSG_ATTACK_STOP lands it keeps
        // swinging the corpse — a damage-less "ghost swing" with no combat-log line.
        //
        // Terminal proof, so safe to preempt: PARTY_KILL_LOG means the victim is already dead
        // server-side, and a dead unit can never be auto-attacked — the server cannot contradict
        // "you stopped attacking it." TryClearSettledAttackTargetOnDeath gates on a settled
        // attack state so a swing-start handshake / target-switch (owned by PR #321's
        // SMSG_ATTACK_STOP handling) is never disturbed; the real stop ~200ms later is a no-op.
        // Same shape as the movement-cancel preempt (Server/PacketHandlers/MovementHandler.cs).
        //
        // JimsProxy (#450): the stop is ARMED here, not emitted. Kronos sends the melee killing
        // blow's SMSG_ATTACKER_STATE_UPDATE *after* PARTY_KILL_LOG in the same burst, and a stop
        // emitted between the kill and that hit makes the modern client re-play the hit as a
        // fresh swing on the corpse — floating text + swing sound seconds late, after the loot
        // window is already open. HandleAttackerStateUpdate flushes the armed stop right after
        // forwarding the trailing hit; the receive loop flushes at socket drain when no hit trails.
        if (state.TryClearSettledAttackTargetOnDeath(rawVictim))
        {
            var priorArmed = state.ArmPreemptAttackStop(log.Victim);
            if (priorArmed != default)
                SendPreemptAttackStop(priorArmed, "rearm"); // multi-kill burst: flush the older stop before re-arming

            // JimsProxy (post-kill upstream stop): the preempt above is CLIENT-only. The modern
            // client, told its attack stopped, will never send CMSG_ATTACK_STOP — but Kronos
            // never stopped the player's swing on victim death either, so the server keeps
            // swinging at the corpse and refuses it on the next swing tick:
            // ATTACKSWING_DEADTARGET 1.4-3.5s after essentially every kill (26 swing errors
            // across ~26 kills in the 2026-08-18 capture). For those seconds server and client
            // disagree about whether the player is attacking — the window where the post-kill
            // stuck-highlight / silent /startattack reports cluster. Send the server the stop a
            // real 1.12 client would have produced so both sides agree the melee ended. The
            // echo it answers with (it names the corpse) is consumed in HandleAttackStop.
            //
            // Kronos only. All of the above was measured on Kronos. vmangos stops the killer's
            // swing itself when the victim dies, so the stop is not needed there, and since
            // vmangos 94a7aa4d9 (2026-11-14, "Combat: Answer every attack stop request") it
            // answers a stop from a player with no victim with a stop that names no victim.
            // That answer is not consumed as our echo and takes the normal stop path.
            if (Framework.Settings.PreemptAttackStopUpstream &&
                Framework.Settings.ServerType == Framework.ServerFork.Kronos)
            {
                state.RecordSyntheticUpstreamAttackStop(rawVictim);
                WorldPacket upstreamStop = new WorldPacket(Opcode.CMSG_ATTACK_STOP);
                SendPacketToServer(upstreamStop, Opcode.MSG_NULL_ACTION);
                if (Framework.Settings.DebugOutput)
                    Framework.Logging.Log.Event("combat.attack_stop_upstream_synth", new
                    {
                        victim_low = rawVictim.GetCounter(),
                    });
            }
        }

        // Mob just died — drop its threat list immediately so the modern
        // client's threat APIs go quiet on this unit instead of waiting for
        // the corpse-despawn SMSG_DESTROY_OBJECT. OnMobKilled also tombstones
        // the guid so the trailing killing-blow ASU can't resurrect the dead
        // mob's threat list (#450).
        GetSession().ThreatTracker.OnMobKilled(log.Victim);

        // JimsProxy (observed-bow retract): the victim's death is a terminal stop edge — lower the bow of any observed shooter aimed at it (a corpse can't be shot, so this can't be contradicted).
        RetractObservedShootersOnUnitDeath(log.Victim);
    }

    // JimsProxy (#450): emit the armed preemptive player SMSG_ATTACK_STOP (see
    // HandlePartyKillLog for why it's held). flush names the trigger that released it:
    //   "asu"   — right after forwarding the trailing killing-blow ATTACKER_STATE_UPDATE
    //             (the common Kronos melee-kill shape)
    //   "drain" — legacy socket had no more buffered packets (no trailing hit, e.g. a
    //             spell killing blow)
    //   "rearm" — a second kill armed before the first flushed (multi-kill burst)
    internal void SendPreemptAttackStop(WowGuid128 victim, string flush)
    {
        SAttackStop stop = new();
        stop.Attacker = GetSession().GameState.CurrentPlayerGuid;
        stop.Victim = victim;
        stop.NowDead = true; // proven by PARTY_KILL_LOG
        SendPacketToClient(stop);

        Framework.Logging.Log.Event("combat.attack_stop_preempted", new
        {
            victim_low = victim.GetCounter(),
            trigger = "party_kill_log",
            flush,
        });
    }
}
