//#define DEBUG_UPDATES

using Framework;
using Framework.GameMath;
using Framework.Logging;
using Framework.Util;
using HermesProxy.Enums;
using HermesProxy.World.Enums;
using HermesProxy.World.Objects;
using HermesProxy.World.Server.Packets;
using System;
using System.Collections;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace HermesProxy.World.Client;

public partial class WorldClient
{
    // JimsProxy (warlock-pet-scale): inverse-CMS pet-scale fix from PR #117 over-bumped
    // every warlock pet by ~2x at K=1.5 (tester screenshots 2026-05-06: Imp/Felhunter/
    // Voidwalker/Succubus all uniformly oversized vs 1.12). Halving K for the warlock
    // family lands them at 1.12 size without disturbing hunter-pet behavior. Detection
    // is by DisplayID — vanilla warlock pet roster is fixed and small.
    private static readonly FrozenSet<int> WarlockPetDisplayIds = new[]
    {
        4449,   // Imp
        850,    // Felhunter
        1132,   // Voidwalker
        4162,   // Succubus
        1813,   // Felsteed
        18223,  // Dreadsteed
    }.ToFrozenSet();

    // Per-ModelId M_native ratio multiplier on vanilla CMS_v, compensating for
    // 1.12-vs-1.14 M2 intrinsic ModelScale divergence on the same model file.
    internal static readonly FrozenDictionary<int, float> M2NativeRatio = new Dictionary<int, float>
    {
        { 411, 2.33f },  // FelBat — 1.12 intrinsic ≈ 2.33× modern's (Ressan-validated)
        { 1531, 4.0f },  // Mini Diablo (entry 11326, display 10992) — 1.14 mesh shrunk vs 1.12; calibrate from in-game test
    }.ToFrozenDictionary();

    // Per-ModelId render-time compensation for divergences invisible to DBC/M2 files.
    // Confirmed 2026-05-12 via same-server 1.12 vs 1.14 parity (static-prop reference
    // proves equal camera): vertex positions, bone hierarchy by key_bone_id, CMS, and
    // CreatureModelData.ModelScale all agree across builds, yet 1.14 renders tauren
    // visibly larger. Best hypothesis: a hardcoded race scale in the 1.14 client's
    // character render path that we can't reach from data. Eye-balled 0.85 from
    // screenshot pair; tune via the unit.m2_mesh_adjust.applied JSONL event.
    // ModelId 59 = Male Tauren (NPC + player per ChrRaces.MaleDisplayID),
    // ModelId 60 = Female Tauren (FemaleDisplayID). Players use same DisplayIDs as
    // NPCs, so this table covers both via the same model_id lookup.
    private static readonly FrozenDictionary<int, float> M2MeshAdjust = new Dictionary<int, float>
    {
        { 59, 0.75f },
        { 60, 0.75f },
    }.ToFrozenDictionary();

    // Spells whose modern Classic SpellEffect.db2 carries an EffectAura=61 (MOD_SCALE)
    // with positive BasePoints — the 1.14 client applies a flat +N% scale on top of
    // wire × CMS × ModelScale whenever the unit has one of these auras. Vanilla 1.12
    // client either didn't parse 17205 as MOD_SCALE or had different effect data, so
    // mobs that carry the aura by design (Winterfall furbolg are all drunk on
    // firewater) render ~+24% bigger on 1.14 than on 1.12 native.
    //
    // Filter rule (see ShouldDropModScaleAura): drop the aura from outgoing
    // SMSG_AURA_UPDATE when the unit's high GUID type is Creature. Players, pets, and
    // vehicles still see the size effect — a player drinking the Winterfall Firewater
    // ITEM (which casts 17038/17205 on self) still grows; only the world mobs lose it.
    //
    // List sourced from wago.tools SpellEffect DB2 build 1.14.2.42597 by filtering
    // EffectAura==61 AND EffectBasePoints>0. Starting with just the two Winterfall
    // Firewater rows; extend with sibling spells (Enlarge, Frenzy, Enrage, ...) as
    // testers report other oversized mobs.
    private static readonly FrozenSet<uint> ModScaleSpellIds = new HashSet<uint>
    {
        8269,   // Enrage (BP=14) — Crushridge Warmonger "goes into a rage after seeing a friend fall in battle"
        17038,  // Winterfall Firewater (variant A)
        17205,  // Winterfall Firewater (variant B — observed on Winterfall furbolg)
    }.ToFrozenSet();

    internal static bool ShouldDropModScaleAura(WowGuid128 guid, uint spellId)
    {
        if (LegacyVersion.ExpansionVersion != 1)
            return false;
        if (!ModScaleSpellIds.Contains(spellId))
            return false;
        return guid.GetHighType() == HighGuidType.Creature;
    }

    // JimsProxy (#382 PetInCombat charm strip): tracking predicate for a PLAYER charmed by
    // ANOTHER PLAYER — all perspectives (victim's own session and the charmer's included:
    // the victim FPS-drops too, and the hybrid state is wrong from every viewpoint). NPC
    // charmers (Lucifron's Dominate Mind et al.) are excluded — long-stable raid content.
    internal static bool IsPlayerCharmedByPlayer(WowGuid128 guid, WowGuid128 charmedBy)
    {
        return guid.IsPlayer() && charmedBy.IsPlayer();
    }

    // JimsProxy (#382): strip UNIT_FLAG_PET_IN_COMBAT (0x800) from a player's forwarded
    // flags for exactly the duration of a player-charm. Vanilla cores pin the flag on the
    // charmed unit itself (cmangos/vmangos SetInCombatState: any unit with a charmer);
    // modern servers pin it on the CHARMER — so charm+0x800 on one player is a hybrid no
    // modern server produces, and the leading #382 suspect. Deliberate concession: a
    // charmed pet-class player whose own pet keeps fighting loses the (then-legitimate)
    // flag while charmed — that coexistence IS the suspected trigger, so no exemption.
    internal static uint ApplyPetInCombatCharmStrip(uint modernFlags, bool leverOn, bool isCharmTracked)
    {
        if (!leverOn || !isCharmTracked)
            return modernFlags;
        return modernFlags & ~(uint)UnitFlags.PetInCombat;
    }

    // JimsProxy (#382, the pre-charmed-pet-owner corner): a charm apply can arrive with NO
    // flags write in the block (capture cap2: CHARMEDBY+faction only) — a passive strip
    // never fires and the client keeps its held pre-charm 0x800 alongside the new charm
    // state. On a charm EDGE (apply or clear) with no flags in the update mask and a cached
    // last-known raw carrying 0x800, synthesize a flags re-send (stripped on apply, restored
    // on clear) so the client's held state never combines charm + PetInCombat.
    internal static bool ShouldSynthPetInCombatFlagsResync(bool leverOn, bool charmEdgeThisBlock, bool flagsInUpdateMask, bool cachedRawHasPetInCombat)
    {
        return leverOn && charmEdgeThisBlock && !flagsInUpdateMask && cachedRawHasPetInCombat;
    }

    // (DisplayId, wire * 1000 rounded) pairs where Twinstar's bias on top of CMS_v
    // is the deliberate vanilla-intended visible scale, not a pre-scaled sibling.
    // The wirePreScaled heuristic would otherwise catch and shrink these to CMS_v,
    // visibly shrinking Cairne Bloodhoof / Mr. Smite / Lady Onyxia and other
    // leader-class creatures. List built from a vmangos creature_template audit
    // against the heuristic — these are the 32 entries where post-heuristic render
    // moved FURTHER from vmangos display_scale1 than pre-heuristic pass-through.
    // Encoding `wire * 1000` rounded to int avoids float comparison in the hot path.
    private static readonly FrozenSet<long> ScaleExemptDeliberateBias = new HashSet<long>
    {
        EncodeScaleBiasKey(831,   1.50f),  // Large Loch Crocolisk
        EncodeScaleBiasKey(1941,  1.62f),  // Disciple of Naralex
        EncodeScaleBiasKey(2017,  1.40f),  // Bleakheart Shadowstalker
        EncodeScaleBiasKey(2026,  1.62f),  // Mr. Smite
        EncodeScaleBiasKey(4307,  1.62f),  // Cairne Bloodhoof
        EncodeScaleBiasKey(4519,  1.62f),  // Arch Druid Hamuul Runetotem
        EncodeScaleBiasKey(5436,  1.20f),  // Gnome Pit Crewman
        EncodeScaleBiasKey(5437,  1.20f),  // Gnome Pit Crewman (sibling display)
        EncodeScaleBiasKey(5438,  1.20f),  // Gnome Pit Boss
        EncodeScaleBiasKey(5443,  1.20f),  // Rizzle Brassbolts
        EncodeScaleBiasKey(5647,  1.09f),  // Talvash del Kissel
        EncodeScaleBiasKey(5781,  1.50f),  // Firesworn
        EncodeScaleBiasKey(6633,  1.10f),  // Greater Silithid Flayer
        EncodeScaleBiasKey(6633,  1.40f),  // Supreme Silithid Flayer
        EncodeScaleBiasKey(6981,  1.26f),  // Leprous Defender
        EncodeScaleBiasKey(6982,  1.26f),  // Leprous Defender (sibling display)
        EncodeScaleBiasKey(7350,  1.10f),  // Greater Silithid Flayer
        EncodeScaleBiasKey(7350,  1.40f),  // Supreme Silithid Flayer
        EncodeScaleBiasKey(7671,  1.20f),  // Murk Worm
        EncodeScaleBiasKey(7852,  1.09f),  // Felix Whindlebolt
        EncodeScaleBiasKey(8309,  1.80f),  // Lady Onyxia
        EncodeScaleBiasKey(9272,  1.48f),  // Bulrug
        EncodeScaleBiasKey(9900,  1.21f),  // Pao'ka Swiftmountain
        EncodeScaleBiasKey(10069, 1.62f),  // Mulgris Deepriver
        EncodeScaleBiasKey(10989, 1.03f),  // Drag Master Miglen
        EncodeScaleBiasKey(11091, 1.40f),  // Supreme Silithid Flayer
        EncodeScaleBiasKey(11096, 1.10f),  // Greater Silithid Flayer
        EncodeScaleBiasKey(11096, 1.40f),  // Supreme Silithid Flayer
        EncodeScaleBiasKey(11344, 1.40f),  // Xavian Betrayer
        EncodeScaleBiasKey(11346, 1.40f),  // Xavian Felsworn
        EncodeScaleBiasKey(11797, 1.62f),  // Maggran Earthbinder
    }.ToFrozenSet();

    // Per-display baseline emit for force-strip mode (wirePreScaled fires
    // regardless of ratio). Default if not in dict: 1.0 (modern client default
    // scale × CMS × ModelScale render). Lift above 1.0 when CMS × MS alone
    // looks too small for visually-prominent mob types.
    //
    // Use for creatures whose 1.12 native render should be a uniform target
    // across ALL server-side wire variants (including above the 1.5 × CMS_v
    // heuristic bound). The Winterfall furbolg entries were set 2026-05-17
    // after side-by-side iteration with the user.
    private static readonly FrozenDictionary<int, float> ScaleForceStripBaseline = new Dictionary<int, float>
    {
        { 6211,  1.2f  },  // Winterfall Ursa        (entry 7442, CMS_v 1.3, wire 1.3)
        { 6818,  1.2f  },  // Winterfall Totemic     (entry 7441, CMS_v 1.3, wire 1.62)
        { 6828,  1.2f  },  // Winterfall Shaman      (entry 7440, CMS_v 1.4 — handles 1.75 unbuffed + 2.1875 buffed)
        { 6829,  1.2f  },  // Winterfall Pathfinder  (entry 7438, CMS_v 1.5 — handles 1.5 + 1.875 variants)
        { 6830,  1.2f  },  // Winterfall Den Watcher (entry 7439, CMS_v 1.4 — handles 1.4 + 1.75 variants)
        { 11568, 0.85f },  // Crushridge Enforcer    (entry 2257, CMS_v 1.9 — base too big at 1.0 strip; 0.85 → render 1.62)
    }.ToFrozenDictionary();

    // Per-(display, wire) override that wins over ScaleForceStripBaseline. Use
    // to give "buffed" wire variants a moderate visual bump over the baseline,
    // preserving the server's wire-ratio intent without piling on the full
    // +24% MOD_SCALE aura the modern client would otherwise add. Encoding:
    // same (displayId, wire * 1000) key as ScaleExemptDeliberateBias.
    private static readonly FrozenDictionary<long, float> ScaleForceStripEmitOverride = new Dictionary<long, float>
    {
        // Winterfall Shaman buffed (wire 2.1875 = unbuffed × 1.25). Emit 1.5
        // = baseline 1.2 × 1.25 → renders 25% larger than unbuffed Shaman
        // (matches server wire-ratio intent).
        { EncodeScaleBiasKey(6828, 2.1875f), 1.5f },
    }.ToFrozenDictionary();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long EncodeScaleBiasKey(uint displayId, float wire)
        => ((long)displayId << 32) | (uint)MathF.Round(wire * 1000f);

    // Handlers for SMSG opcodes coming the legacy world server
    [PacketHandler(Opcode.SMSG_DESTROY_OBJECT)]
    void HandleDestroyObject(WorldPacket packet)
    {
        WowGuid128 guid = packet.ReadGuid().To128(GetSession().GameState);

        // MIRASU (mc-rune-dousing): record MC rune/circle despawns; a destroyed rune must also leave the resync map so a later boss-death synth can't target a stale guid.
        uint destroyedEntry = guid.GetEntry();
        if (guid.GetHighType() == HighGuidType.GameObject && ((destroyedEntry >= 176951 && destroyedEntry <= 176957) || (destroyedEntry >= 178187 && destroyedEntry <= 178193)))
        {
            GetSession().GameState.McRunesSeen.Remove(destroyedEntry);
            GetSession().GameState.McCirclesSeen.Remove(destroyedEntry);
            Log.Event("gameobject.mc_rune_or_circle.destroyed", new { guid = guid.ToString(), entry = destroyedEntry });
        }

        // JimsProxy (mount-and-quest-diagnostics): capture cached entry/displayId BEFORE
        // the cache eviction below so the bundle records what was being destroyed. Used
        // to triage the Aean Swiftriver Outrunner cat-mount persistence bug — testers'
        // summary of bundle 20260503-144300 found the cats are NOT MOUNTDISPLAYID values
        // on the riders but separate Pet-high-GUID creature spawns (entry 4196). Without
        // this event, we can't tell whether the legacy server ever sends a destroy for
        // those mount GUIDs around aggro/death time.
        // JimsProxy (target-buffs-stuck-after-render-roundtrip): drop the
        // four per-target aura tables for this guid. Without this, the
        // modern client surfaces stale buffs when the unit re-enters
        // render distance — fresh OBJECT_UPDATE deltas don't reliably
        // overwrite the old slot data before the addon's first read.
        GetSession().GameState.EvictUnitAuraState(guid);

        // JimsProxy (#513 follow-up): a party member (or party pet) leaving view keeps its
        // last in-view aura slots in the out-of-view table, so the first party-stats delta
        // after this patches a complete list. Must run before the field cache is dropped.
        PrimePartyAuraSlotsOnLeaveView(guid);

        lock (GetSession().GameState.ObjectCacheLock)
        {
            GetSession().GameState.ObjectCacheLegacy.Remove(guid);
            GetSession().GameState.ObjectCacheModern.Remove(guid);
        }
        GetSession().GameState.LastAuraCasterOnTarget.Remove(guid);

        // JimsProxy (fishing recast wedge): the previous bobber's destroy is the anchor
        // that lets a held channel zero-update be dropped as its teardown, and the new
        // bobber's destroy is where the kept-alive client channel ends.
        DropHeldChannelZeroUpdateIfAnchored(guid, "destroy_object");
        EndOrphanedClientChannelIfBobber(guid);

        // JimsProxy (PR #161 follow-up — destroy-hook fast path): if any pending
        // cast was aimed at this GUID, evict it now and emit synthetic
        // CastFailed(BadTargets). Faster than waiting up to 2.5s for the
        // watchdog and carries the correct popup reason since we know exactly
        // why the cast can't proceed (target was just destroyed). Covers the
        // Kronos "target dies mid-cast, no trailing CAST_FAILED" scenario at
        // the source of the problem instead of the watchdog catch-all.
        GetSession().EvictPendingCastsForDestroyedTarget(guid);

        // JimsProxy (out-of-range-ghost): suppress any stray trailing movement the legacy server broadcasts for this guid after the destroy, until a CreateObject re-creates it.
        GetSession().GameState.MarkObjectRecentlyDestroyed(guid);
        // JimsProxy (another player stuck dancing): a unit that left this client's view no longer dances
        // there, so no stop is owed for it any more.
        GetSession().GameState.ObservedLoopingEmotes.Remove(guid);

        // MIRASU (onyxia-landed-still-hovering): forget hover state on destroy — a missed UNSET_HOVER while out of range must not poison the stable guid; re-approach re-seeds if still airborne.
        SetHoverState(guid, false, "destroyed", synthesize: false);

        // JimsProxy (announced heals): end any incoming heal the HealComm bridge attached to a
        // cast of this unit while the client still has the unit; nothing removes it afterwards.
        GetSession().HealCommBridge.OnUnitLeavingView(guid);

        UpdateObject updateObject = new UpdateObject(GetSession().GameState);
        updateObject.DestroyedGuids.Add(guid);
        SendPacketToClient(updateObject);

        // Threat translation: when a unit despawns / dies / leaves the player's
        // visibility, drop any threat list keyed off it (it was a mob we tracked)
        // and any entries it held on other mobs (it was a player/pet who left
        // the fight). The first call emits SMSG_THREAT_CLEAR; the loop emits
        // per-mob updates so the modern client's threat APIs go quiet.
        GetSession().ThreatTracker.OnUnitDestroyed(guid);
    }

    // MIRASU (mc-rune-dousing): MC rune boss NPC entry -> paired Rune of Warding GO entry (cmangos molten_core.h).
    private static readonly FrozenDictionary<uint, uint> McRuneEntryByBossEntry = new Dictionary<uint, uint>
    {
        [11982] = 176956, // Magmadar -> Rune of Kress
        [12259] = 176957, // Gehennas -> Rune of Mohn
        [12057] = 176955, // Garr -> Rune of Blaz
        [12264] = 176953, // Shazzrah -> Rune of Mazj
        [12056] = 176952, // Baron Geddon -> Rune of Zeth
        [11988] = 176954, // Golemagg -> Rune of Theri
        [12098] = 176951, // Sulfuron -> Rune of Koro
    }.ToFrozenDictionary();

    private static readonly FrozenDictionary<uint, uint> McBossEntryByRuneEntry =
        McRuneEntryByBossEntry.ToDictionary(kv => kv.Value, kv => kv.Key).ToFrozenDictionary();

    // MIRASU (mc-rune-dousing): rune entries whose boss life state flipped mid-packet; flushed after the containing update packet is sent so the resync can't outrun a same-packet rune create.
    private readonly List<uint> _pendingMcRuneResyncs = new();

    // JimsProxy (#417 symptom 2): mounts held back from an update so the client can get a mount display
    // of 0 for that player first (MountCacheResetTracker); sent after the containing update packet, each
    // as its own packet, so the 0 is applied before the mount and after everything the server sent first.
    private readonly List<(WowGuid128 Guid, int MountDisplayId)> _pendingMountCacheResets = new();

    private void FlushPendingMountCacheResets()
    {
        if (_pendingMountCacheResets.Count == 0)
            return;
        var state = GetSession().GameState;
        foreach (var (guid, mountDisplayId) in _pendingMountCacheResets)
        {
            foreach (int value in new[] { 0, mountDisplayId })
            {
                UpdateObject updateObject = new UpdateObject(state);
                ObjectUpdate update = new ObjectUpdate(guid, UpdateTypeModern.Values, GetSession());
                update.UnitData.MountDisplayID = value;
                updateObject.ObjectUpdates.Add(update);
                SendPacketToClient(updateObject);
            }
            // Fix-working breadcrumb: DebugOutput only.
            if (Framework.Settings.DebugOutput)
                Log.Event("unit.mount.cache_reset", new
                {
                    guid_low = guid.GetCounter(),
                    mount_display_id = mountDisplayId,
                });
        }
        _pendingMountCacheResets.Clear();
    }

    // MIRASU (mc-rune-dousing): douseable = not yet doused (no legacy InUse) and paired boss not currently known alive; never-seen bosses count as dead, matching what a 1.12 client could attempt.
    private bool IsMcRuneDouseable(uint runeEntry, GameObjectFlagsLegacy legacyFlags)
    {
        if (legacyFlags.HasFlag(GameObjectFlagsLegacy.InUse))
            return false;
        return !(McBossEntryByRuneEntry.TryGetValue(runeEntry, out uint bossEntry)
            && GetSession().GameState.McBossAlive.TryGetValue(bossEntry, out bool alive) && alive);
    }

    private void UpdateMcBossLifeState(uint bossEntry, bool alive)
    {
        var state = GetSession().GameState;
        bool wasAlive = state.McBossAlive.TryGetValue(bossEntry, out bool prev) && prev;
        state.McBossAlive[bossEntry] = alive;
        if (wasAlive == alive)
            return;
        uint runeEntry = McRuneEntryByBossEntry[bossEntry];
        Log.Event("mc_boss.life_state.changed", new { boss_entry = bossEntry, rune_entry = runeEntry, alive });
        if (state.McRunesSeen.ContainsKey(runeEntry) && !_pendingMcRuneResyncs.Contains(runeEntry))
            _pendingMcRuneResyncs.Add(runeEntry);
    }

    // MIRASU (mc-rune-dousing): re-send a rune's GAMEOBJECT_FLAGS with targetability recomputed after its boss's life state flipped (the server itself never resends rune fields on a kill).
    private void FlushPendingMcRuneResyncs()
    {
        if (_pendingMcRuneResyncs.Count == 0)
            return;
        var state = GetSession().GameState;
        foreach (uint runeEntry in _pendingMcRuneResyncs)
        {
            if (!state.McRunesSeen.TryGetValue(runeEntry, out var rune))
                continue;
            var legacyFlags = (GameObjectFlagsLegacy)rune.LegacyFlags;
            var modernFlags = legacyFlags.ToModern();
            bool douseable = IsMcRuneDouseable(runeEntry, legacyFlags);
            if (douseable)
                modernFlags &= ~GameObjectFlagsModern.NotSelectable;
            UpdateObject updateObject = new UpdateObject(state);
            ObjectUpdate update = new ObjectUpdate(rune.Guid, UpdateTypeModern.Values, GetSession());
            update.GameObjectData.Flags = (uint)modernFlags;
            updateObject.ObjectUpdates.Add(update);
            SendPacketToClient(updateObject);
            Log.Event("gameobject.mc_rune.resync", new
            {
                guid = rune.Guid.ToString(),
                rune_entry = runeEntry,
                douseable = douseable,
                modern_flags = modernFlags.ToString(),
            });
        }
        _pendingMcRuneResyncs.Clear();
    }

    // MIRASU (mc-rune-dousing): Kronos respawns the flame circle around already-doused runes on reload (vmangos deletes it only live, at douse time) — destroy such circles client-side so doused runes don't look active to late joiners. Circle entry = rune entry + 1236 (verified for all 7 pairs against vmangos GOHello_go_rune_MC).
    private void SuppressMcCirclesOnDousedRunes()
    {
        var state = GetSession().GameState;
        if (state.McCirclesSeen.Count == 0)
            return;
        List<uint>? suppressed = null;
        foreach (var (circleEntry, circleGuid) in state.McCirclesSeen)
        {
            if (!state.McRunesSeen.TryGetValue(circleEntry - 1236, out var rune) ||
                !((GameObjectFlagsLegacy)rune.LegacyFlags).HasFlag(GameObjectFlagsLegacy.InUse))
                continue;
            UpdateObject updateObject = new UpdateObject(state);
            updateObject.DestroyedGuids.Add(circleGuid);
            SendPacketToClient(updateObject);
            (suppressed ??= new List<uint>()).Add(circleEntry);
            Log.Event("gameobject.mc_circle.suppressed", new
            {
                guid = circleGuid.ToString(),
                circle_entry = circleEntry,
                rune_entry = circleEntry - 1236,
            });
        }
        if (suppressed != null)
            foreach (uint circleEntry in suppressed)
                state.McCirclesSeen.Remove(circleEntry);
    }

    [PacketHandler(Opcode.SMSG_COMPRESSED_UPDATE_OBJECT)]
    void HandleCompressedUpdateObject(WorldPacket packet)
    {
        using (var packet2 = packet.Inflate(packet.ReadInt32()))
        {
            HandleUpdateObject(packet2);
        }
    }

    [PacketHandler(Opcode.SMSG_UPDATE_OBJECT)]
    void HandleUpdateObject(WorldPacket packet)
    {
        // JimsProxy (camp login-eviction merge): the first object update after a
        // held instanced login-verify means no eviction is coming — healthy login.
        // Flush the held stream in arrival order ahead of this update's own
        // translation. Cost on healthy instanced logins = the create-arrival delay
        // the hold added (~4-200ms observed). No-op (null) when nothing is held.
        var evictionHoldReleased = GetSession().GameState.LoginEvictionHold.TryReleaseOnFirstUpdateObject();
        if (evictionHoldReleased != null)
        {
            foreach (var held in evictionHoldReleased)
                SendPacketToClientDirect(held);
            if (Settings.DebugOutput)
            {
                Log.Event("login.eviction_hold.released_healthy", new
                {
                    held_packets = evictionHoldReleased.Count,
                    hold_ms = Environment.TickCount64 - GetSession().GameState.LoginEvictionHold.StartTick,
                });
            }
        }

        var count = packet.ReadUInt32();
        PrintString($"Updates Count = {count}");

        if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V3_0_2_9056))
            packet.ReadBool(); // Has Transport

        HashSet<uint> missingItemTemplates = new HashSet<uint>();
        List<AuraUpdate> auraUpdates = new List<AuraUpdate>();
        UpdateObject updateObject = new UpdateObject(GetSession().GameState);

        for (var i = 0; i < count; i++)
        {
            UpdateTypeLegacy type = (UpdateTypeLegacy)packet.ReadUInt8();
            PrintString($"Update Type = {type}", i);

            switch (type)
            {
                case UpdateTypeLegacy.Values:
                {
                    var guid = packet.ReadPackedGuid().To128(GetSession().GameState);
                    PrintString($"Guid = {guid.ToString()}", i);

                    ObjectUpdate updateData = new ObjectUpdate(guid, UpdateTypeModern.Values, GetSession());
                    // JimsProxy (aura-refresh-after-far-objects): if this unit
                    // was just FarObjects-evicted, the modern client dropped
                    // the unit's aura state on OutOfRangeGuids — a delta
                    // AuraUpdate has nothing to merge against and the buff
                    // bar lingers stale. Promote this AuraUpdate to a full
                    // refresh so the modern client reseeds from scratch.
                    bool needsFullAuraRefresh = GetSession().GameState.NeedsFullAuraRefresh.Remove(guid);
                    AuraUpdate auraUpdate = new AuraUpdate(guid, needsFullAuraRefresh);
                    PowerUpdate powerUpdate = new PowerUpdate(guid);
                    ReadValuesUpdateBlock(packet, guid, updateData, auraUpdate, powerUpdate, i);

                    if (powerUpdate.Powers.Count != 0)
                        SendPacketToClient(powerUpdate);
                    updateObject.ObjectUpdates.Add(updateData);
                    if (auraUpdate.Auras.Count != 0)
                        auraUpdates.Add(auraUpdate);
                    break;
                }
                case UpdateTypeLegacy.Movement:
                {
                    var guid = LegacyVersion.AddedInVersion(ClientVersionBuild.V3_1_2_9901) ? packet.ReadPackedGuid() : packet.ReadGuid();
                    PrintString($"Guid = {guid.ToString()}", i);
                    ReadMovementUpdateBlock(packet, guid, null, i);
                    break;
                }
                case UpdateTypeLegacy.CreateObject1:
                {
                    var oldGuid = packet.ReadPackedGuid();

                    // workaround for lack of dynamic guids on private servers
                    if (oldGuid.GetHighType() == HighGuidType.Creature || oldGuid.GetHighType() == HighGuidType.GameObject)
                    {
                        if (!GetSession().GameState.ObjectSpawnCount.ContainsKey(oldGuid))
                            GetSession().GameState.ObjectSpawnCount.Add(oldGuid, 0);
                        else if (oldGuid.GetHighType() == HighGuidType.GameObject && GetSession().GameState.DespawnedGameObjects.Contains(oldGuid))
                                GetSession().GameState.IncrementObjectSpawnCounter(oldGuid);
                    }

                    var guid = oldGuid.To128(GetSession().GameState);
                    PrintString($"Guid = {guid.ToString()}", i);

                    // workaround for mind vision and mind control
                    // mangos sends a create object for own player upon interrupt
                    // instead of a values update like on official servers
                    // modern client seems to ignore create packets for existing objects
                    if (guid == GetSession().GameState.CurrentPlayerGuid &&
                        GetSession().GameState.IsInFarSight)
                    {
                        UpdateObject updateObject2 = new UpdateObject(GetSession().GameState);
                        ObjectUpdate updateData2 = new ObjectUpdate(guid, UpdateTypeModern.Values, GetSession());
                        updateData2.ActivePlayerData.FarsightObject = WowGuid128.Empty;
                        updateObject2.ObjectUpdates.Add(updateData2);
                        SendPacketToClient(updateObject2);
                    }

                    ObjectUpdate updateData = new ObjectUpdate(guid, UpdateTypeModern.CreateObject1, GetSession());
                    AuraUpdate auraUpdate = new AuraUpdate(guid, true);
                    // CREATE already uses UpdateAll=true; just clear the
                    // FarObjects bookkeeping so a later Values update for
                    // this guid doesn't double-promote.
                    GetSession().GameState.NeedsFullAuraRefresh.Remove(guid);
                    // JimsProxy (out-of-range-ghost): unit re-created → stop suppressing its movement.
                    GetSession().GameState.ClearRecentlyDestroyedObject(guid);
                    if (!ReadCreateObjectBlock(packet, guid, updateData, auraUpdate, i))
                    {
                        ReportCreateLeftOut(oldGuid, guid, updateData.CreateData.ObjectType, type);
                        break;
                    }
                    NoteTransportKeptWhole(oldGuid, updateData);
                    // JimsProxy (aura re-send after a loading screen): this create lists the
                    // player's auras, so the loading screen it falls in needs no re-send.
                    if (guid == GetSession().GameState.CurrentPlayerGuid)
                        GetSession().GameState.SelfCreatedSinceLoadingScreenShown = true;

                    if (updateData.Guid == GetSession().GameState.CurrentPlayerGuid)
                        GetSession().GameState.CurrentPlayerStorage.CompletedQuests.WriteAllCompletedIntoArray(updateData.ActivePlayerData.QuestCompleted);

                    if (guid.IsItem() && updateData.ObjectData.EntryID != null &&
                       !GameData.ItemTemplates.ContainsKey((uint)updateData.ObjectData.EntryID))
                    {
                        missingItemTemplates.Add((uint)updateData.ObjectData.EntryID);
                    }

                    if (updateData.CreateData.MoveInfo != null || !guid.IsWorldObject() )
                    {
                        updateObject.ObjectUpdates.Add(updateData);
                        if (auraUpdate.Auras.Count != 0)
                            auraUpdates.Add(auraUpdate);
                    }
                    else
                        Log.Print(LogType.Error, $"Broken create1 without position for {guid}");
                    
                    break;
                }
                case UpdateTypeLegacy.CreateObject2:
                {
                    var oldGuid = packet.ReadPackedGuid();

                    // workaround for lack of dynamic guids on private servers
                    if (oldGuid.GetHighType() == HighGuidType.Creature || oldGuid.GetHighType() == HighGuidType.GameObject)
                        GetSession().GameState.IncrementObjectSpawnCounter(oldGuid);

                    var guid = oldGuid.To128(GetSession().GameState);
                    PrintString($"Guid = {guid.ToString()}", i);

                    ObjectUpdate updateData = new ObjectUpdate(guid, UpdateTypeModern.CreateObject2, GetSession());
                    AuraUpdate auraUpdate = new AuraUpdate(guid, true);
                    GetSession().GameState.NeedsFullAuraRefresh.Remove(guid);
                    // JimsProxy (out-of-range-ghost): unit re-created → stop suppressing its movement.
                    GetSession().GameState.ClearRecentlyDestroyedObject(guid);
                    if (!ReadCreateObjectBlock(packet, guid, updateData, auraUpdate, i))
                    {
                        ReportCreateLeftOut(oldGuid, guid, updateData.CreateData.ObjectType, type);
                        break;
                    }
                    NoteTransportKeptWhole(oldGuid, updateData);
                    // JimsProxy (aura re-send after a loading screen): this create lists the
                    // player's auras, so the loading screen it falls in needs no re-send.
                    if (guid == GetSession().GameState.CurrentPlayerGuid)
                        GetSession().GameState.SelfCreatedSinceLoadingScreenShown = true;

                    if (guid.IsItem() && updateData.ObjectData.EntryID != null &&
                       !GameData.ItemTemplates.ContainsKey((uint)updateData.ObjectData.EntryID))
                    {
                        missingItemTemplates.Add((uint)updateData.ObjectData.EntryID);
                    }

                    if (updateData.CreateData.MoveInfo != null || !guid.IsWorldObject())
                    {
                        updateObject.ObjectUpdates.Add(updateData);
                        if (auraUpdate.Auras.Count != 0)
                            auraUpdates.Add(auraUpdate);
                    }
                    else
                        Log.Print(LogType.Error, $"Broken create2 without position for {guid}");

                    break;
                }
                case UpdateTypeLegacy.NearObjects:
                {
                    ReadNearObjectsBlock(packet, i);
                    break;
                }
                case UpdateTypeLegacy.FarObjects:
                {
                    ReadFarObjectsBlock(packet, updateObject, i);
                    break;
                }
            }
        }

        if (updateObject.ObjectUpdates.Count == 0 &&
            GetSession().GameState.IsWaitingForNewWorld)
            return;

        foreach (uint itemId in missingItemTemplates)
        {
            WorldPacket packet2 = new WorldPacket(Opcode.CMSG_ITEM_QUERY_SINGLE);
            packet2.WriteUInt32(itemId);
            if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                packet2.WriteGuid(WowGuid64.Empty);
            SendPacketToServer(packet2);
        }

        int activePlayerUpdateIndex = -1;
        for (int i = 0; i < updateObject.ObjectUpdates.Count; i++)
        {
            if (updateObject.ObjectUpdates[i].CreateData != null &&
                updateObject.ObjectUpdates[i].CreateData.ThisIsYou)
            {
                activePlayerUpdateIndex = i;
                break;
            }
        }

        // resend spell mods on player create
        if (activePlayerUpdateIndex >= 0)
        {
            if (GetSession().GameState.FlatSpellMods.Count > 0)
            {
                SetSpellModifier spell = new SetSpellModifier(Opcode.SMSG_SET_FLAT_SPELL_MODIFIER);
                foreach (var modItr in GetSession().GameState.FlatSpellMods)
                {
                    SpellModifierInfo mod = new SpellModifierInfo();
                    mod.ModIndex = modItr.Key;
                    foreach (var dataItr in modItr.Value)
                    {
                        SpellModifierData data = new SpellModifierData();
                        data.ClassIndex = dataItr.Key;
                        data.ModifierValue = dataItr.Value;
                        mod.ModifierData.Add(data);
                    }
                    spell.Modifiers.Add(mod);
                }
                SendPacketToClient(spell);
            }
            if (GetSession().GameState.PctSpellMods.Count > 0)
            {
                SetSpellModifier spell = new SetSpellModifier(Opcode.SMSG_SET_PCT_SPELL_MODIFIER);
                foreach (var modItr in GetSession().GameState.PctSpellMods)
                {
                    SpellModifierInfo mod = new SpellModifierInfo();
                    mod.ModIndex = modItr.Key;
                    foreach (var dataItr in modItr.Value)
                    {
                        SpellModifierData data = new SpellModifierData();
                        data.ClassIndex = dataItr.Key;
                        data.ModifierValue = dataItr.Value;
                        mod.ModifierData.Add(data);
                    }
                    spell.Modifiers.Add(mod);
                }
                SendPacketToClient(spell);
            }
        }

        if (activePlayerUpdateIndex > 0)
        {
            ObjectUpdate tmp = updateObject.ObjectUpdates[0];
            updateObject.ObjectUpdates[0] = updateObject.ObjectUpdates[activePlayerUpdateIndex];
            updateObject.ObjectUpdates[activePlayerUpdateIndex] = tmp;
        }

        // Fix flag carrier positions on map bugging out when player goes out of range
        if (GetSession().GameState.CurrentMapId == (uint)BattlegroundMapID.WarsongGulch)
        {
            bool resetBgPlayerPositions = false;
            foreach (var guid in updateObject.OutOfRangeGuids)
            {
                if (guid.IsPlayer() && GetSession().GameState.FlagCarrierGuids.Contains(guid))
                {
                    resetBgPlayerPositions = true;
                    break;
                }
            }
            if (resetBgPlayerPositions)
            {
                BattlegroundPlayerPositions bglist = new BattlegroundPlayerPositions();
                SendPacketToClient(bglist);
            }
        }

        if (updateObject.ObjectUpdates.Count != 0 ||
            updateObject.DestroyedGuids.Count != 0 ||
            updateObject.OutOfRangeGuids.Count != 0)
            SendPacketToClient(updateObject);

        foreach (var auraUpdate in auraUpdates)
            SendPacketToClient(auraUpdate);

        // (temp-enchant-0s-after-relogin): deliver enchant timers whose server push
        // beat the item's create — the client dropped (or would have dropped) the
        // original, so re-emit now that the create is out. Seconds on the wire,
        // matching SendItemEnchantTimeUpdate in every mangos-lineage core.
        var enchantReemits = GetSession().GameState.TakeEnchantTimeReemits();
        if (enchantReemits != null)
        {
            foreach (var (itemGuid, modernSlot, durationSeconds) in enchantReemits)
            {
                ItemEnchantTimeUpdate enchant = new ItemEnchantTimeUpdate();
                enchant.ItemGuid = itemGuid;
                enchant.DurationLeft = durationSeconds;
                enchant.Slot = modernSlot;
                enchant.OwnerGuid = GetSession().GameState.CurrentPlayerGuid;
                SendPacketToClient(enchant);
                if (Settings.DebugOutput)
                {
                    Log.Event("enchant.duration.reemitted_post_create", new
                    {
                        item_guid = itemGuid.ToString(),
                        modern_slot = modernSlot,
                        duration_seconds = durationSeconds,
                    });
                }
            }
        }

        // JimsProxy (item-time-at-login, #539): the same for timed items whose server push
        // beat the item's create; the countdown the tooltip shows reads this packet only.
        var itemTimeReemits = GetSession().GameState.TakeItemTimeReemits();
        if (itemTimeReemits != null)
        {
            foreach (var (itemGuid, durationSeconds) in itemTimeReemits)
            {
                ItemTimeUpdate itemTime = new ItemTimeUpdate();
                itemTime.ItemGuid = itemGuid;
                itemTime.DurationLeft = durationSeconds;
                SendPacketToClient(itemTime);
                if (Settings.DebugOutput)
                {
                    Log.Event("item.time.reemitted_post_create", new
                    {
                        item_guid = itemGuid.ToString(),
                        duration_seconds = durationSeconds,
                    });
                }
            }
        }

        // JimsProxy (camp stun lock, step 2): this update carried the login's first
        // self create block (marked in DetectStuckLogoutStunAtSelfCreate) — release
        // any control ops held from before it, in arrival order, now that the create
        // and its aura updates are out. On healthy logins the list is empty (their
        // ops arrive after the create); a non-empty release IS the wedge signature,
        // so the event is always-on.
        var preCreateOpsReleased = GetSession().GameState.PreCreateOpHold.TakeForRelease();
        if (preCreateOpsReleased != null && preCreateOpsReleased.Count > 0)
        {
            foreach (var heldOp in preCreateOpsReleased)
                SendPacketToClient(heldOp);
            Log.Event("login.precreate_op_hold.released", new
            {
                op_count = preCreateOpsReleased.Count,
                ops = preCreateOpsReleased.ConvertAll(p => p.GetUniversalOpcode().ToString()),
                held_ms = Environment.TickCount64 - GetSession().GameState.PreCreateOpHold.ArmTick,
            });
        }

        // MIRASU (mc-rune-dousing): after the packet's own updates are out, push rune targetability for any boss life-state edges seen in it, and hide respawned circles around doused runes.
        FlushPendingMcRuneResyncs();
        SuppressMcCirclesOnDousedRunes();
        // JimsProxy (#417 symptom 2): after the packet's own updates, the held-back mounts, each preceded by a 0.
        FlushPendingMountCacheResets();

        // JimsProxy (Kronos Chronoboon): repaint the remaining on-use sweep AFTER the aliased create is
        // forwarded — the fresh alias replaced the item the client bound its login cooldown to.
        if (GetSession().GameState.ChronoboonRepaintPendingGuid is { } chronoRepaintGuid)
        {
            GetSession().GameState.ChronoboonRepaintPendingGuid = null;
            SendChronoboonRemainingCooldown(chronoRepaintGuid);
        }

        // JimsProxy (stuck-logout-stun): fire the cure only after the whole update packet is
        // processed and forwarded. Armed exclusively by DetectStuckLogoutStunAtSelfCreate;
        // one shot per login.
        if (GetSession().GameState.StuckStunCancelArmed)
        {
            GetSession().GameState.StuckStunCancelArmed = false;
            GetSession().GameState.AwaitingSynthLogoutCancelAck = true;
            WorldPacket cancel = new WorldPacket(Opcode.CMSG_LOGOUT_CANCEL);
            SendPacketToServer(cancel);
            Log.Event("login.stuck_stun.cancel_synthesized", null);
        }

        // JimsProxy (carried-root cure): deliver the missing unroot after the whole
        // destination update has forwarded (never ahead of the create). Sentinel
        // counter — the legacy server never sent this op; its ack is swallowed in
        // HandleMoveForceAck2. Always-on event: this firing means a player would
        // otherwise have arrived movement-locked.
        if (GetSession().GameState.WorldEntryCarriedRootCureArmed)
        {
            GetSession().GameState.WorldEntryCarriedRootCureArmed = false;
            GetSession().GameState.ClientBelievesRooted = false;
            MoveSetFlag cureUnroot = new MoveSetFlag(Opcode.SMSG_MOVE_UNROOT);
            cureUnroot.MoverGUID = GetSession().GameState.CurrentPlayerGuid;
            cureUnroot.MoveCounter = WorldEntryCeremonyTracker.SynthCounterUnroot;
            SendPacketToClient(cureUnroot);
            Log.Event("worldentry.carried_root_cured", new
            {
                map_id = GetSession().GameState.CurrentMapId,
            });
        }
    }

    public void ReadNearObjectsBlock(WorldPacket packet, object index)
    {
        var objCount = packet.ReadInt32();
        PrintString($"NearObjectsCount = {objCount}", index);
        for (var j = 0; j < objCount; j++)
        {
            var guid = packet.ReadPackedGuid();
            PrintString($"Guid = {objCount}", index, j);
        }
    }

    // JimsProxy (#513 follow-up, out-of-view party buff lists): snapshot a party member's (or a
    // party pet's) UNIT_FIELD_AURA slots from the legacy field cache into the out-of-view table
    // the party-stats handlers patch. Without it, the first slot-indexed delta after the unit
    // leaves view would be emitted as a one-entry list and the 1.14 client, which replaces the
    // member's list with every aura-bearing state, would show only that one buff. Receive-thread
    // only, like the tables themselves.
    void PrimePartyAuraSlotsOnLeaveView(WowGuid128 guid)
    {
        var gameState = GetSession().GameState;
        Dictionary<WowGuid128, uint[]> store;
        WowGuid128 key;
        if (gameState.IsGroupMemberGuid(guid))
        {
            store = gameState.PartyMemberAuraSlots;
            key = guid;
        }
        else if (gameState.GroupMemberOwningPet(guid) is WowGuid128 owner)
        {
            store = gameState.PartyPetAuraSlots;
            key = owner;
        }
        else
            return;

        var fields = gameState.GetCachedObjectFieldsLegacy(guid);
        if (fields == null)
            return;
        int auraFieldBase = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURA);
        if (auraFieldBase < 0)
            return;
        PartyAuraSlotTable.PrimeFromUnitFields(gameState.GetOrAddPartyAuraSlots(store, key), fields, auraFieldBase);
    }

    public void ReadFarObjectsBlock(WorldPacket packet, UpdateObject updateObject, object index)
    {
        var objCount = packet.ReadInt32();
        PrintString($"FarObjectsCount = {objCount}", index);
        for (var j = 0; j < objCount; j++)
        {
            var guid = packet.ReadPackedGuid().To128(GetSession().GameState);
            // Temporary fix for freeze issue after hunter 'Eyes of the Beast' exclude current player guid when update OutOfRangeGuids.
            // It was fixed in vmangos but some cores might not have been updated yet
            // See: https://github.com/vmangos/core/commit/14b2598d8d9f0910cb1a492b81502296d272dad3
            if (guid == GetSession().GameState.CurrentPlayerGuid)
                continue;
            PrintString($"Guid = {objCount}", index, j);

            // JimsProxy (#513, rule 6): the out-of-range leave evicts the per-slot DURATION
            // state as the destroy path does, so the class-tagged expiry map is the only timer
            // carrier across either leave and every cold emit consults it. Before this, the
            // per-slot cache survived this path and was read before the map. The slot casters
            // are kept: a unit that walks out and back must still show the local player's own
            // debuffs as theirs.
            GetSession().GameState.EvictUnitAuraDurations(guid);
            // JimsProxy (#513 follow-up): same priming as the destroy path (the out-of-range
            // list is the other way a party member leaves view). Before the cache is dropped.
            PrimePartyAuraSlotsOnLeaveView(guid);

            lock (GetSession().GameState.ObjectCacheLock)
            {
                GetSession().GameState.ObjectCacheLegacy.Remove(guid);
                GetSession().GameState.ObjectCacheModern.Remove(guid);
            }
            GetSession().GameState.LastAuraCasterOnTarget.Remove(guid);
            // JimsProxy (aura-refresh-after-far-objects): aura state only
            // applies to units (players, creatures, pets, vehicles). Skip
            // gameobjects, items, dynamic objects, corpses, etc. — sending
            // an AuraUpdate for those is at best ignored and at worst
            // malformed traffic the client logs as an error.
            bool guidIsUnit = guid.IsPlayer() || guid.IsCreature();
            if (guidIsUnit)
            {
                // JimsProxy (aura-refresh-after-far-objects): mark this guid so
                // the next Values OBJECT_UPDATE for it arrives as
                // AuraUpdate(UpdateAll=true). The modern client just dropped the
                // unit's aura state on OutOfRangeGuids; without the promotion,
                // a later delta merges against nothing and the buff bar lingers
                // stale until the user reloads the UI.
                GetSession().GameState.NeedsFullAuraRefresh.Add(guid);
                // Proactively wipe the modern client's buff/debuff bar for this
                // unit. The target frame keeps showing the last-known auras
                // after the unit leaves render — sending an empty AuraUpdate
                // with UpdateAll=true wipes them immediately so PvPers don't
                // see stale debuff icons (e.g. Detect Magic) hanging on a
                // target that ran out of range. Re-entry via CreateObject1/2
                // carries the full aura state from the legacy server, so the
                // bar repopulates correctly when the unit returns.
                SendPacketToClient(new AuraUpdate(guid, true));
            }

            // If the pet is too far away, sends a SMSG_UPDATE_OBJECT protocol
            if (GetSession().GameState.CurrentPetGuid == guid)
            {
                UpdateObject updateObject2 = new UpdateObject(GetSession().GameState);
                ObjectUpdate updateData2 = new ObjectUpdate(guid, UpdateTypeModern.Values, GetSession());
                updateObject2.ObjectUpdates.Add(updateData2);
                SendPacketToClient(updateObject2);

            }
            // JimsProxy (threat-wipe-on-combat-drop): an out-of-range guid is a visibility loss
            // exactly like SMSG_DESTROY_OBJECT — the legacy cache is dropped above, so the threat
            // tracker must drop it too. Without this, a mob that leaves via the FarObjects/out-of-range
            // path (NOT an explicit destroy) keeps its threat list forever: we never get flags updates
            // for an out-of-range unit, so the IN_COMBAT-evade edge can't fire, and threat kept building
            // off range-independent combat-log broadcasts. Confirmed in 20260612 log: the mobs the player
            // died to were uncached (in_client_cache=False) yet still emitting threat. Mirrors the destroy
            // handler so out-of-range and destroy are consistent.
            GetSession().ThreatTracker.OnUnitDestroyed(guid);
            // JimsProxy (announced heals): as in the destroy handler, ahead of the update that
            // takes the unit off the client.
            GetSession().HealCommBridge.OnUnitLeavingView(guid);
            // JimsProxy (out-of-range-ghost): suppress stray trailing movement for this guid until it is re-created on re-approach.
            GetSession().GameState.MarkObjectRecentlyDestroyed(guid);
            // JimsProxy (another player stuck dancing): a unit that left this client's view no longer
            // dances there, so no stop is owed for it any more.
            GetSession().GameState.ObservedLoopingEmotes.Remove(guid);

            // MIRASU (onyxia-landed-still-hovering): out-of-range is a visibility loss like destroy — forget hover state so a missed UNSET_HOVER can't poison the guid.
            SetHoverState(guid, false, "out_of_range", synthesize: false);

            updateObject.OutOfRangeGuids.Add(guid);
        }
    }

    // Returns false when the create is left out of the translated packet: its GUID is of a kind the
    // proxy does not know (it translates to the empty GUID), or the object type the server wrote is
    // one the update made for that GUID has no section for. Translating it anyway failed on the
    // first field of the missing section and ended the session (2026-12-04, a vmangos server's
    // transports with a 0x6000 or 0x8000 high part in the first object update after login). The
    // block is still read to its end, so the next one starts at the right byte; nothing of it is
    // stored.
    private bool ReadCreateObjectBlock(WorldPacket packet, WowGuid128 guid, ObjectUpdate updateData, AuraUpdate auraUpdate, object index)
    {
        ObjectType objectType = ObjectTypeConverter.Convert((ObjectTypeLegacy)packet.ReadUInt8());
        updateData.CreateData.ObjectType = objectType;
        if (guid.IsEmpty() || !updateData.HasDataFor(objectType))
        {
            ReadMovementUpdateBlock(packet, guid, null, index);
            ReadValuesUpdateBlock(packet, ref objectType, index, true, null, out _, out _);
            return false;
        }

        GetSession().GameState.StoreOriginalObjectType(guid, objectType);
        ReadMovementUpdateBlock(packet, guid, updateData, index);
        ReadValuesUpdateBlockOnCreate(packet, guid, objectType, updateData, auraUpdate, index);
        return true;
    }

    // One event per session for each legacy high part and object type left out, with the whole
    // legacy GUID: one log is then enough to tell what the server sent.
    private void ReportCreateLeftOut(WowGuid64 legacyGuid, WowGuid128 guid, ObjectType objectType, UpdateTypeLegacy updateType)
    {
        uint legacyHigh = (uint)(legacyGuid.Low >> 48);
        if (!GetSession().GameState.CreatesLeftOutLogged.Add((legacyHigh, objectType)))
            return;

        Log.Print(LogType.Warn, $"Left out a {objectType} create: legacy GUID 0x{legacyGuid.Low:X16} cannot be used for that object type.");
        Log.Event("update.create.left_out", new
        {
            legacy_guid = $"0x{legacyGuid.Low:X16}",
            legacy_high = $"0x{legacyHigh:X4}",
            guid_type = guid.GetHighType().ToString(),
            object_type = objectType.ToString(),
            update_type = updateType.ToString(),
        });
    }

    // Notes, once per session for each such high part and game object type, a transport whose legacy
    // GUID is kept whole (WowGuid64.KeepsWholeValue), so a log shows that the translation ran and
    // on what kind of object.
    private void NoteTransportKeptWhole(WowGuid64 legacyGuid, ObjectUpdate updateData)
    {
        if (!Settings.DebugOutput || !legacyGuid.KeepsWholeValue())
            return;
        int gameObjectType = updateData.GameObjectData?.TypeID ?? -1;
        if (!GetSession().GameState.TransportsKeptWholeLogged.Add(((uint)(legacyGuid.Low >> 48), gameObjectType)))
            return;

        Log.Event("guid.legacy.transport_kept_whole", new
        {
            legacy_guid = $"0x{legacyGuid.Low:X16}",
            object_type = updateData.CreateData.ObjectType.ToString(),
            gameobject_type = gameObjectType,
            entry = updateData.ObjectData.EntryID,
            has_position = updateData.CreateData.MoveInfo != null,
        });
    }

    public void ReadValuesUpdateBlockOnCreate(WorldPacket packet, WowGuid128 guid, ObjectType type, ObjectUpdate updateData, AuraUpdate auraUpdate, object index)
    {
        BitArray? updateMaskArray = null;
        var updates = ReadValuesUpdateBlock(packet, ref type, index, true, null, out updateMaskArray, out var actuallyChangedValuesMaskArray);
        // JimsProxy (collision-visual-parity #359): publish the field cache BEFORE the store
        // hook runs, matching the values-update path (which mutates the cached dictionary in
        // place, so its hook always sees current values). The old write-after order made every
        // GetLegacyFieldValue* read inside AfterStoreObjectUpdateHook miss on creates — the
        // player collision-height block hit its rawScaleX==0 guard and silently skipped, so
        // login/teleport-arrival creates never emitted a collision packet while later value
        // updates did, splitting the client between two height sources (#359's
        // fits-at-login-stuck-after-shift asymmetry).
        lock (GetSession().GameState.ObjectCacheLock)
        {
            GetSession().GameState.ObjectCacheLegacy[guid] = updates;
        }
        StoreObjectUpdate(guid, type, updateMaskArray, updates, auraUpdate, null, true, updateData, actuallyChangedValuesMaskArray);
    }

    public void ReadValuesUpdateBlock(WorldPacket packet, WowGuid128 guid, ObjectUpdate updateData, AuraUpdate auraUpdate, PowerUpdate powerUpdate, int index)
    {
        BitArray? updateMaskArray = null;
        ObjectType type = GetSession().GameState.GetOriginalObjectType(guid);
        var updates = ReadValuesUpdateBlock(packet, ref type, index, false, GetSession().GameState.GetCachedObjectFieldsLegacy(guid), out updateMaskArray, out var actuallyChangedValuesMaskArray);
        StoreObjectUpdate(guid, type, updateMaskArray, updates, auraUpdate, powerUpdate, false, updateData, actuallyChangedValuesMaskArray);
    }

    private string GetIndexString(params object[] values)
    {
        var list = values.Flatten();

        return list.Where(value => value != null)
            .Aggregate(string.Empty, (current, value) =>
            {
                var s = value is string ? "()" : "[]";
                return current + (s[0] + value.ToString() + s[1] + ' ');
            });
    }

    private void PrintString(string txt, params object[] indexes)
    {
#if DEBUG_UPDATES
        Console.WriteLine("{0}{1}", GetIndexString(indexes), txt);
#endif
    }

    private T PrintValue<T>(string name, T obj, params object[] indexes)
    {
#if DEBUG_UPDATES
        Console.WriteLine("{0}{1}: {2}", GetIndexString(indexes), name, obj);
#endif
        return obj;
    }

    private Dictionary<int, UpdateField> ReadValuesUpdateBlock(WorldPacket packet, ref ObjectType type, object index, bool isCreating, Dictionary<int, UpdateField>? oldValues, out BitArray outUpdateMaskArray, out BitArray outActuallyChangedValuesMaskArray)
    {
        bool missingCreateObject = !isCreating && oldValues == null;
        var maskSize = packet.ReadUInt8();

        var updateMask = new int[maskSize];
        for (var i = 0; i < maskSize; i++)
            updateMask[i] = packet.ReadInt32();

        var mask = new BitArray(updateMask);
        outUpdateMaskArray = mask;
        outActuallyChangedValuesMaskArray = new BitArray(new int[maskSize]);
        var dict = oldValues ?? new Dictionary<int, UpdateField>();

        if (missingCreateObject)
        {
            switch (type)
            {
                case ObjectType.Item:
                {
                    if (mask.Count >= LegacyVersion.GetUpdateField(ItemField.ITEM_END))
                    {
                        // Container MaskSize = 8 (6.1.0 - 8.0.1) 5 (2.4.3 - 6.0.3)
                        if (maskSize == Convert.ToInt32((LegacyVersion.GetUpdateField(ContainerField.CONTAINER_END) + 32) / 32))
                            type = ObjectType.Container;
                    }
                    break;
                }
                case ObjectType.Player:
                {
                    if (mask.Count >= LegacyVersion.GetUpdateField(PlayerField.PLAYER_END))
                    {
                        // ActivePlayer MaskSize = 184 (8.0.1)
                        if (maskSize == Convert.ToInt32((LegacyVersion.GetUpdateField(ActivePlayerField.ACTIVE_PLAYER_END) + 32) / 32))
                            type = ObjectType.ActivePlayer;
                    }
                    break;
                }
                default:
                    break;
            }
        }
        else
        {
            switch (type)
            {
                case ObjectType.Item:
                {
                    int ITEM_END = LegacyVersion.GetUpdateField(ItemField.ITEM_END);
                    if (mask.Length < ITEM_END)
                        mask.Length = ITEM_END;
                    break;
                }
                case ObjectType.Container:
                {
                    int CONTAINER_END = LegacyVersion.GetUpdateField(ContainerField.CONTAINER_END);
                    if (mask.Length < CONTAINER_END)
                        mask.Length = CONTAINER_END;
                    break;
                }
                case ObjectType.Unit:
                {
                    int UNIT_END = LegacyVersion.GetUpdateField(UnitField.UNIT_END);
                    if (mask.Length < UNIT_END)
                        mask.Length = UNIT_END;
                    break;
                }
                case ObjectType.Player:
                {
                    int PLAYER_END = LegacyVersion.GetUpdateField(PlayerField.PLAYER_END);
                    if (mask.Length < PLAYER_END)
                        mask.Length = PLAYER_END;
                    break;
                }
                case ObjectType.GameObject:
                {
                    int GAMEOBJECT_END = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_END);
                    if (mask.Length < GAMEOBJECT_END)
                        mask.Length = GAMEOBJECT_END;
                    break;
                }
                case ObjectType.DynamicObject:
                {
                    int DYNAMICOBJECT_END = LegacyVersion.GetUpdateField(DynamicObjectField.DYNAMICOBJECT_END);
                    if (mask.Length < DYNAMICOBJECT_END)
                        mask.Length = DYNAMICOBJECT_END;
                    break;
                }
                case ObjectType.Corpse:
                {
                    int CORPSE_END = LegacyVersion.GetUpdateField(CorpseField.CORPSE_END);
                    if (mask.Length < CORPSE_END)
                        mask.Length = CORPSE_END;
                    break;
                }
            }
        }

        int objectEnd = LegacyVersion.GetUpdateField(ObjectField.OBJECT_END);
        for (var i = 0; i < mask.Count; ++i)
        {
            if (!mask[i])
                continue;

            UpdateField blockVal = packet.ReadUpdateField();

            string key = "Block Value " + i;
            string value = blockVal.UInt32Value + "/" + blockVal.FloatValue;
            UpdateFieldInfo? fieldInfo = null;

            if (i < objectEnd)
            {
                fieldInfo = LegacyVersion.GetUpdateFieldInfo<ObjectField>(i);
            }
            else
            {
                switch (type)
                {
                    case ObjectType.Container:
                    {
                        if (i < LegacyVersion.GetUpdateField(ItemField.ITEM_END))
                            goto case ObjectType.Item;

                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<ContainerField>(i);
                        break;
                    }
                    case ObjectType.Item:
                    {
                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<ItemField>(i);
                        break;
                    }
                    case ObjectType.AzeriteEmpoweredItem:
                    {
                        if (i < LegacyVersion.GetUpdateField(ItemField.ITEM_END))
                            goto case ObjectType.Item;

                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<AzeriteEmpoweredItemField>(i);
                        break;
                    }
                    case ObjectType.AzeriteItem:
                    {
                        if (i < LegacyVersion.GetUpdateField(ItemField.ITEM_END))
                            goto case ObjectType.Item;

                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<AzeriteItemField>(i);
                        break;
                    }
                    case ObjectType.Player:
                    {
                        if (i < LegacyVersion.GetUpdateField(UnitField.UNIT_END) || i < LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_END))
                            goto case ObjectType.Unit;

                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<PlayerField>(i);
                        break;
                    }
                    case ObjectType.ActivePlayer:
                    {
                        if (i < LegacyVersion.GetUpdateField(PlayerField.PLAYER_END))
                            goto case ObjectType.Player;

                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<ActivePlayerField>(i);
                        break;
                    }
                    case ObjectType.Unit:
                    {
                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<UnitField>(i);
                        break;
                    }
                    case ObjectType.GameObject:
                    {
                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<GameObjectField>(i);
                        break;
                    }
                    case ObjectType.DynamicObject:
                    {
                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<DynamicObjectField>(i);
                        break;
                    }
                    case ObjectType.Corpse:
                    {
                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<CorpseField>(i);
                        break;
                    }
                    case ObjectType.AreaTrigger:
                    {
                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<AreaTriggerField>(i);
                        break;
                    }
                    case ObjectType.SceneObject:
                    {
                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<SceneObjectField>(i);
                        break;
                    }
                    case ObjectType.Conversation:
                    {
                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<ConversationField>(i);
                        break;
                    }
                }
            }
            int start = i;
            int size = 1;
            UpdateFieldType updateFieldType = UpdateFieldType.Default;
            if (fieldInfo != null)
            {
                key = fieldInfo.Name;
                size = fieldInfo.Size;
                start = fieldInfo.Value;
                updateFieldType = fieldInfo.Format;
            }

            List<UpdateField> fieldData = new List<UpdateField>();
            for (int k = start; k < i; ++k)
            {
                UpdateField updateField;
                if (oldValues == null || !oldValues.TryGetValue(k, out updateField))
                    updateField = new UpdateField(0);

                fieldData.Add(updateField);
            }
            fieldData.Add(blockVal);
            for (int k = i - start + 1; k < size; ++k)
            {
                int currentPosition = ++i;
                UpdateField updateField;
                if (mask[currentPosition])
                    updateField = packet.ReadUpdateField();
                else if (oldValues == null || !oldValues.TryGetValue(currentPosition, out updateField))
                    updateField = new UpdateField(0);

                fieldData.Add(updateField);
            }

            switch (updateFieldType)
            {
                case UpdateFieldType.Guid:
                {
                    var guidSize = LegacyVersion.AddedInVersion(ClientVersionBuild.V6_0_2_19033) ? 4 : 2;
                    var guidCount = size / guidSize;
                    for (var guidI = 0; guidI < guidCount; ++guidI)
                    {
                        bool hasGuidValue = false;
                        for (var guidPart = 0; guidPart < guidSize; ++guidPart)
                            if (mask[start + guidI * guidSize + guidPart])
                                hasGuidValue = true;

                        if (!hasGuidValue)
                            continue;

                        if (!LegacyVersion.AddedInVersion(ClientVersionBuild.V6_0_2_19033))
                        {
                            ulong guid = fieldData[guidI * guidSize + 1].UInt32Value;
                            guid <<= 32;
                            guid |= fieldData[guidI * guidSize + 0].UInt32Value;
                            if (isCreating && guid == 0)
                                continue;

                            PrintValue(key + (guidCount > 1 ? " + " + guidI : ""), new WowGuid64(guid), index);
                        }
                        else
                        {
                            ulong low = (fieldData[guidI * guidSize + 1].UInt32Value << 32);
                            low <<= 32;
                            low |= fieldData[guidI * guidSize + 0].UInt32Value;
                            ulong high = fieldData[guidI * guidSize + 3].UInt32Value;
                            high <<= 32;
                            high |= fieldData[guidI * guidSize + 2].UInt32Value;
                            if (isCreating && (high == 0 && low == 0))
                                continue;

                            PrintValue(key + (guidCount > 1 ? " + " + guidI : ""), new WowGuid128(low, high), index);
                        }
                    }
                    break;
                }
                case UpdateFieldType.Quaternion:
                {
                    var quaternionCount = size / 4;
                    for (var quatI = 0; quatI < quaternionCount; ++quatI)
                    {
                        bool hasQuatValue = false;
                        for (var guidPart = 0; guidPart < 4; ++guidPart)
                            if (mask[start + quatI * 4 + guidPart])
                                hasQuatValue = true;

                        if (!hasQuatValue)
                            continue;

                        PrintValue(key + (quaternionCount > 1 ? " + " + quatI : ""), new Quaternion(fieldData[quatI * 4 + 0].FloatValue, fieldData[quatI * 4 + 1].FloatValue,
                            fieldData[quatI * 4 + 2].FloatValue, fieldData[quatI * 4 + 3].FloatValue), index);
                    }
                    break;
                }
                case UpdateFieldType.PackedQuaternion:
                {
                    var quaternionCount = size / 2;
                    for (var quatI = 0; quatI < quaternionCount; ++quatI)
                    {
                        bool hasQuatValue = false;
                        for (var guidPart = 0; guidPart < 2; ++guidPart)
                            if (mask[start + quatI * 2 + guidPart])
                                hasQuatValue = true;

                        if (!hasQuatValue)
                            continue;

                        long quat = fieldData[quatI * 2 + 1].UInt32Value;
                        quat <<= 32;
                        quat |= fieldData[quatI * 2 + 0].UInt32Value;
                        PrintValue(key + (quaternionCount > 1 ? " + " + quatI : ""), NumericsExtensions.FromPackedLong(quat), index);
                    }
                    break;
                }
                case UpdateFieldType.Uint:
                {
                    for (int k = 0; k < fieldData.Count; ++k)
                        if (mask[start + k] && (!isCreating || fieldData[k].UInt32Value != 0))
                            PrintValue(k > 0 ? key + " + " + k : key, fieldData[k].UInt32Value, index);
                    break;
                }
                case UpdateFieldType.Int:
                {
                    for (int k = 0; k < fieldData.Count; ++k)
                        if (mask[start + k] && (!isCreating || fieldData[k].UInt32Value != 0))
                            PrintValue(k > 0 ? key + " + " + k : key, fieldData[k].Int32Value, index);
                    break;
                }
                case UpdateFieldType.Float:
                {
                    for (int k = 0; k < fieldData.Count; ++k)
                        if (mask[start + k] && (!isCreating || fieldData[k].UInt32Value != 0))
                            PrintValue(k > 0 ? key + " + " + k : key, fieldData[k].FloatValue, index);
                    break;
                }
                case UpdateFieldType.Bytes:
                {
                    for (int k = 0; k < fieldData.Count; ++k)
                    {
                        if (mask[start + k] && (!isCreating || fieldData[k].UInt32Value != 0))
                        {
                            byte[] intBytes = BitConverter.GetBytes(fieldData[k].UInt32Value);
                            PrintValue(k > 0 ? key + " + " + k : key, intBytes[0] + "/" + intBytes[1] + "/" + intBytes[2] + "/" + intBytes[3], index);
                        }
                    }
                    break;
                }
                case UpdateFieldType.Short:
                {
                    for (int k = 0; k < fieldData.Count; ++k)
                    {
                        if (mask[start + k] && (!isCreating || fieldData[k].UInt32Value != 0))
                            PrintValue(k > 0 ? key + " + " + k : key, ((short)(fieldData[k].UInt32Value & 0xffff)) + "/" + ((short)(fieldData[k].UInt32Value >> 16)), index);
                    }
                    break;
                }
                case UpdateFieldType.Custom:
                default:
                    for (int k = 0; k < fieldData.Count; ++k)
                        if (mask[start + k] && (!isCreating || fieldData[k].UInt32Value != 0))
                            PrintValue(k > 0 ? key + " + " + k : key, fieldData[k].UInt32Value + "/" + fieldData[k].FloatValue, index);
                    break;
            }

            for (int k = 0; k < fieldData.Count; ++k)
            {
                if (!dict.ContainsKey(start + k))
                {
                    outActuallyChangedValuesMaskArray.Set(start + k, true);
                    dict.Add(start + k, fieldData[k]);
                }
                else
                {
                    if (dict[start + k] != fieldData[k])
                        outActuallyChangedValuesMaskArray.Set(start + k, true);
                    dict[start + k] = fieldData[k];
                }
            }
        }

        return dict;
    }

    // Overload for WowGuid64 - converts to WowGuid128
    void ReadMovementUpdateBlock(WorldPacket packet, WowGuid64 guid, ObjectUpdate? updateData, object index)
    {
        ReadMovementUpdateBlock(packet, guid.To128(GetSession().GameState), updateData, index);
    }

    void ReadMovementUpdateBlock(WorldPacket packet, WowGuid128 guid, ObjectUpdate? updateData, object index)
    {
        MovementInfo? moveInfo = null;

        UpdateFlag flags;
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_1_0_9767))
            flags = (UpdateFlag)packet.ReadUInt16();
        else
            flags = (UpdateFlag)packet.ReadUInt8();

        if (flags.HasAnyFlag(UpdateFlag.Self))
        {
            if (updateData != null)
                updateData.CreateData.ThisIsYou = true;
            GetSession().GameState.CurrentPlayerCreateTime = packet.GetReceivedTime();
        }

        if (flags.HasAnyFlag(UpdateFlag.Living))
        {
            moveInfo = new MovementInfo();
            moveInfo.ReadMovementInfoLegacy(packet, GetSession().GameState);

            // JimsProxy (Tallstrider-Fix): cache the creature's current facing for the
            // angle-change check in MovementHandler.HandleMonsterMove. Updated on every
            // ObjectUpdate movement block (spawn, position correction, heartbeat-style
            // refresh) so the value is reasonably fresh when the next MONSTER_MOVE
            // arrives.
            if (!guid.IsEmpty())
                GetSession().GameState.LastKnownOrientation[guid] = moveInfo.Orientation;

            // Vanilla 1.12 carries hover state via MovementFlagVanilla.FixedZ. Seed our
            // hover registry from it, since some 1.12 cores never populate UNIT_FIELD_HOVERHEIGHT.
            // No synth: this runs mid-create-parse and the create block already carries the PlayHoverAnim bit.
            if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180) && moveInfo.Hover)
                SetHoverState(guid, true, "fixedz", synthesize: false);

            // MIRASU (swim-mob basketball-bounce 2026-05-23): vanilla NPCs in water
            // carry MovementFlagVanilla.Swimming on their MovementInfo. Modern 1.14 client
            // wants UNIT_BYTES_1.AnimTier=Swim, spline flags without SmoothGroundPath, and
            // the modern Swimming bit (0x100000) instead of WotLK's Swimming bit (0x200000)
            // — otherwise it ground-snaps to the water surface, plays walk anim, and
            // basketball-bounces (Rotgrip in Maraudon, naga in Desolace). Seed the swim
            // registry from this flag — same shape as the hover seed above. The actual
            // flag-bit fixup is in ApplySwimOverrideIfNeeded called below. The detection
            // checks the WotLK-format flag (post-CastFlags) since info.Flags has already
            // been normalized to WotLK by ReadMovementInfoLegacy.
            // MIRASU (swim debug 2026-05-23): restrict to creatures only so that
            // other players, pets, and tamed mobs aren't permanently flagged as
            // swimming after a single observation. Hunter pets and other players
            // legitimately transition between water and land — applying persistent
            // swim overrides to them would make them visually float on land.
            // Stationary aquatic creatures (Rotgrip, naga) remain in water so the
            // one-shot Add is still correct for them.
            if (((MovementFlagWotLK)moveInfo.Flags).HasAnyFlag(MovementFlagWotLK.Swimming) &&
                guid.GetHighType() == HighGuidType.Creature)
            {
                if (GetSession().GameState.KnownSwimmingMobs.Add(guid))
                {
                    Framework.Logging.Log.Event("swim.detect_swimming_flag", new
                    {
                        guid = guid.ToString(),
                        z = moveInfo.Position.Z,
                    });
                }
            }

            ApplyHoverOverrideIfNeeded(guid, moveInfo);
            ApplySwimOverrideIfNeeded(guid, moveInfo);

            // JimsProxy (zep-relog-diag 2026-05-15): emit a diagnostic on the
            // player's own UpdateObject only when transport state transitions
            // (first observation at login, on→off, off→on, or guid swap).
            // Skips steady-state refreshes so log volume stays low. Persistent
            // hook for triaging zep / boat transport bugs from JSONL bundles.
            if (guid == GetSession().GameState.CurrentPlayerGuid)
            {
                var prevTransport = GetSession().GameState.LastObservedPlayerTransportGuid;
                if (prevTransport == null || prevTransport.Value != moveInfo.TransportGuid)
                {
                    Framework.Logging.Log.Event("movement.player_update.transport_state", new
                    {
                        prev_transport_guid = prevTransport?.ToString() ?? "<unobserved>",
                        transport_guid = moveInfo.TransportGuid.ToString(),
                        on_transport_flag = ((MovementFlagWotLK)moveInfo.Flags).HasAnyFlag(MovementFlagWotLK.OnTransport),
                        raw_flags = moveInfo.Flags,
                        position = $"{moveInfo.Position.X:F2},{moveInfo.Position.Y:F2},{moveInfo.Position.Z:F2}",
                        orientation = moveInfo.Orientation,
                        transport_offset = $"{moveInfo.TransportOffset.X:F2},{moveInfo.TransportOffset.Y:F2},{moveInfo.TransportOffset.Z:F2}",
                        transport_seat = moveInfo.TransportSeat,
                        map_id = GetSession().GameState.CurrentMapId,
                    });

                    GetSession().GameState.LastObservedPlayerTransportGuid = moveInfo.TransportGuid;
                }

                // JimsProxy (carried-root cure 2026-08-03, THE FIX for the BG-exit
                // movement lockup): a spam-clicked Leave departs while the BG-end
                // root is being removed; the server's unroot fires between maps and
                // is silently discarded (cmangos Unit.cpp:751, deterministic — R40
                // (a)), so the client arrives still force-rooted while the server
                // considers it mobile. Harness-proven equivalence: root minus unroot
                // = the exact reported symptom incl. /reload cure (R2). Decide here
                // on the server's authoritative destination movement state; deliver
                // at end-of-UPDATE_OBJECT (stuck-stun pattern) so the unroot can
                // never race ahead of the create it cures.
                if (GetSession().GameState.WorldEntryPendingCarriedRootCheck)
                {
                    GetSession().GameState.WorldEntryPendingCarriedRootCheck = false;
                    if (Framework.Settings.WorldEntryCarriedRootCure &&
                        WorldEntryCeremonyTracker.ShouldCureCarriedRoot(GetSession().GameState.ClientBelievesRooted))
                    {
                        GetSession().GameState.WorldEntryCarriedRootCureArmed = true;
                        if (Framework.Settings.DebugOutput)
                        {
                            Framework.Logging.Log.Event("worldentry.carried_root.armed", new
                            {
                                path = "new_world",
                                // echo of the client's own state, telemetry only
                                destination_flags_rooted = ((MovementFlagWotLK)moveInfo.Flags).HasAnyFlag(MovementFlagWotLK.Root),
                            });
                        }
                    }
                }
            }

            var moveFlags = moveInfo.Flags;

            moveInfo.WalkSpeed = packet.ReadFloat();
            moveInfo.RunSpeed = packet.ReadFloat();
            // JimsProxy (speed-stuck-{fear,bg-end}-while-mounted): seed the cache the regain-control restore reads.
            // P1-2: the post-teleport run-speed reassert that also fired here is deleted. It copied this same
            // run speed, which the create already carries to the client, and it left ahead of that create.
            if (guid == GetSession().GameState.CurrentPlayerGuid && moveInfo.RunSpeed > 0)
                GetSession().GameState.LastKnownPlayerRunSpeed = moveInfo.RunSpeed;
            moveInfo.RunBackSpeed = packet.ReadFloat();
            moveInfo.SwimSpeed = packet.ReadFloat();
            moveInfo.SwimBackSpeed = packet.ReadFloat();
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            {
                moveInfo.FlightSpeed = packet.ReadFloat();
                moveInfo.FlightBackSpeed = packet.ReadFloat();
            }
            else
            { // Convenience in vanilla to use SwimSpeed as FlySpeed
                moveInfo.FlightSpeed = moveInfo.SwimSpeed;
                moveInfo.FlightBackSpeed = moveInfo.SwimBackSpeed;
            }
            moveInfo.TurnRate = packet.ReadFloat();
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
                moveInfo.PitchRate = packet.ReadFloat();

            if (moveFlags.HasAnyFlag(MovementFlagWotLK.SplineEnabled))
            {
                moveInfo.HasSplineData = true;
                ServerSideMovement monsterMove = new ServerSideMovement();

                if (moveInfo.TransportGuid != default)
                    monsterMove.TransportGuid = moveInfo.TransportGuid;
                monsterMove.TransportSeat = moveInfo.TransportSeat;

                bool hasTaxiFlightFlags;
                monsterMove.SplineFlags = SplineFlagModern.None;
                monsterMove.SplineType = SplineTypeModern.None;
                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
                {
                    SplineFlagWotLK splineFlags = (SplineFlagWotLK)packet.ReadUInt32();
                    monsterMove.SplineFlags = splineFlags.CastFlags<SplineFlagModern>();
                    hasTaxiFlightFlags = splineFlags == (SplineFlagWotLK.WalkMode | SplineFlagWotLK.Flying);

                    if (splineFlags.HasAnyFlag(SplineFlagWotLK.FinalTarget))
                    {
                        monsterMove.FinalFacingGuid = packet.ReadGuid().To128(GetSession().GameState);
                        monsterMove.SplineType = SplineTypeModern.FacingTarget;
                    }
                    else if (splineFlags.HasAnyFlag(SplineFlagWotLK.FinalOrientation))
                    {
                        monsterMove.FinalOrientation = packet.ReadFloat();
                        MovementInfo.ClampOrientation(ref monsterMove.FinalOrientation);
                        monsterMove.SplineType = SplineTypeModern.FacingAngle;
                    }
                    else if (splineFlags.HasAnyFlag(SplineFlagWotLK.FinalPoint))
                    {
                        monsterMove.FinalFacingSpot = packet.ReadVector3();
                        monsterMove.SplineType = SplineTypeModern.FacingSpot;
                    }
                }
                else if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                {
                    SplineFlagTBC splineFlags = (SplineFlagTBC)packet.ReadUInt32();
                    monsterMove.SplineFlags = splineFlags.CastFlags<SplineFlagModern>();
                    hasTaxiFlightFlags = splineFlags == (SplineFlagTBC.Runmode | SplineFlagTBC.Flying);

                    if (splineFlags.HasAnyFlag(SplineFlagTBC.FinalTarget))
                    {
                        monsterMove.FinalFacingGuid = packet.ReadGuid().To128(GetSession().GameState);
                        monsterMove.SplineType = SplineTypeModern.FacingTarget;
                    }
                    else if (splineFlags.HasAnyFlag(SplineFlagTBC.FinalOrientation))
                    {
                        monsterMove.FinalOrientation = packet.ReadFloat();
                        MovementInfo.ClampOrientation(ref monsterMove.FinalOrientation);
                        monsterMove.SplineType = SplineTypeModern.FacingAngle;
                    }
                    else if (splineFlags.HasAnyFlag(SplineFlagTBC.FinalPoint))
                    {
                        monsterMove.FinalFacingSpot = packet.ReadVector3();
                        monsterMove.SplineType = SplineTypeModern.FacingSpot;
                    }
                }
                else
                {
                    SplineFlagVanilla splineFlags = (SplineFlagVanilla)packet.ReadUInt32();
                    monsterMove.SplineFlags = splineFlags.CastFlags<SplineFlagModern>();
                    hasTaxiFlightFlags = splineFlags == (SplineFlagVanilla.Runmode | SplineFlagVanilla.Flying);

                    if (splineFlags.HasAnyFlag(SplineFlagVanilla.FinalTarget))
                    {
                        monsterMove.FinalFacingGuid = packet.ReadGuid().To128(GetSession().GameState);
                        monsterMove.SplineType = SplineTypeModern.FacingTarget;
                    }
                    else if (splineFlags.HasAnyFlag(SplineFlagVanilla.FinalOrientation))
                    {
                        monsterMove.FinalOrientation = packet.ReadFloat();
                        MovementInfo.ClampOrientation(ref monsterMove.FinalOrientation);
                        monsterMove.SplineType = SplineTypeModern.FacingAngle;
                    }
                    else if (splineFlags.HasAnyFlag(SplineFlagVanilla.FinalPoint))
                    {
                        monsterMove.FinalFacingSpot = packet.ReadVector3();
                        monsterMove.SplineType = SplineTypeModern.FacingSpot;
                    }
                }

                if (hasTaxiFlightFlags && guid.IsPlayer() &&
                    flags.HasAnyFlag(UpdateFlag.Self))
                {
                    monsterMove.SplineFlags = SplineFlagModern.Flying |
                                              SplineFlagModern.CatmullRom |
                                              SplineFlagModern.CanSwim |
                                              SplineFlagModern.UncompressedPath |
                                              SplineFlagModern.Unknown5 |
                                              SplineFlagModern.Steering |
                                              SplineFlagModern.Unknown10;
                }

                monsterMove.SplineTime = packet.ReadUInt32();
                monsterMove.SplineTimeFull = packet.ReadUInt32();
                monsterMove.SplineId = packet.ReadUInt32();

                // JimsProxy (taxi-resume-control-stuck #330): a taxi resumed across login arrives only as this CREATE-block flight spline (no per-leg SMSG_ON_MONSTER_MOVE reaches the player, so HandleMonsterMove's dismount never schedules) and the vanilla server sends no flag-clear/teleport/control-update at flight end; schedule the dismount from the spline's own remaining duration, the only reliable landing signal. Create only (updateData != null), local player, vanilla. See memory.
                if (updateData != null && hasTaxiFlightFlags && guid.IsPlayer() && flags.HasAnyFlag(UpdateFlag.Self) &&
                    LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                {
                    uint remainingMs = monsterMove.SplineTimeFull > monsterMove.SplineTime
                        ? monsterMove.SplineTimeFull - monsterMove.SplineTime
                        : monsterMove.SplineTimeFull;
                    ScheduleTaxiResumeDismount(guid, remainingMs);
                }
                
                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_1_0_9767))
                {
                    packet.ReadFloat(); // Spline Duration Multiplier
                    packet.ReadFloat(); // Spline Duration Multiplier Next
                    packet.ReadInt32(); // Spline Vertical Acceleration
                    packet.ReadInt32(); // Spline Start Time
                }

                var splineCount = packet.ReadUInt32();
                monsterMove.SplineCount = splineCount;
                monsterMove.SplinePoints = new List<Vector3>();

                for (var i = 0; i < splineCount; i++)
                {
                    Vector3 vec = packet.ReadVector3();
                    monsterMove.SplinePoints.Add(vec);
                }

                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_8_9464))
                    monsterMove.SplineMode = packet.ReadUInt8();

                monsterMove.EndPosition = packet.ReadVector3();

                if (updateData != null)
                    updateData.CreateData.MoveSpline = monsterMove;
            }
        }
        else // !UpdateFlag.Living
        {
            if (flags.HasAnyFlag(UpdateFlag.GOPosition))
            {
                moveInfo = new MovementInfo();
                moveInfo.TransportGuid = packet.ReadPackedGuid().To128(GetSession().GameState);

                moveInfo.Position = packet.ReadVector3();
                moveInfo.TransportOffset = packet.ReadVector3();

                moveInfo.Orientation = packet.ReadFloat();
                moveInfo.TransportOrientation = moveInfo.Orientation;

                moveInfo.CorpseOrientation = packet.ReadFloat();
            }
            else if (flags.HasAnyFlag(UpdateFlag.StationaryObject))
            {
                moveInfo = new MovementInfo();
                moveInfo.Position = packet.ReadVector3();
                moveInfo.Orientation = packet.ReadFloat();
            }
        }

        if (flags.HasAnyFlag(UpdateFlag.LowGuid))
            packet.ReadUInt32();

        if (flags.HasAnyFlag(UpdateFlag.HighGuid))
            packet.ReadUInt32();

        if (flags.HasAnyFlag(UpdateFlag.AttackingTarget))
        {
            WowGuid64 attackGuid = packet.ReadPackedGuid();
            if (updateData != null)
                updateData.CreateData.AutoAttackVictim = attackGuid.To128(GetSession().GameState);
        }

        if (flags.HasAnyFlag(UpdateFlag.Transport))
        {
            uint transportPathTimer = packet.ReadUInt32();
            if (moveInfo != null)
                moveInfo.TransportPathTimer = transportPathTimer;
        }

        if (flags.HasAnyFlag(UpdateFlag.Vehicle))
        {
            uint vehicleId = packet.ReadUInt32();
            float vehicleOrientation = packet.ReadFloat();
            if (moveInfo != null)
            {
                moveInfo.VehicleId = vehicleId;
                moveInfo.VehicleOrientation = vehicleOrientation;
            }
        }

        if (flags.HasAnyFlag(UpdateFlag.GORotation))
        {
            var rotation = packet.ReadPackedQuaternion();
            if (moveInfo != null)
                moveInfo.Rotation = rotation;
        }

        if (updateData != null && moveInfo != null)
        {
            moveInfo.Flags = (uint)(((MovementFlagWotLK)moveInfo.Flags).CastFlags<MovementFlagModern>());
            moveInfo.ValidateMovementInfo();
            updateData.CreateData.MoveInfo = moveInfo;
        }

    }

    private WowGuid64 GetGuidValue64<T>(Dictionary<int, UpdateField> UpdateFields, T field) where T : System.Enum
    {
        var parts = UpdateFields.GetArray<T, uint>(field, 2);
        return new WowGuid64(MathFunctions.MakePair64(parts[0], parts[1]));
    }

    private WowGuid128 GetGuidValue128<T>(Dictionary<int, UpdateField> UpdateFields, T field) where T : System.Enum
    {
        var parts = UpdateFields.GetArray<T, uint>(field, 4);
        return new WowGuid128(MathFunctions.MakePair64(parts[2], parts[3]), MathFunctions.MakePair64(parts[0], parts[1]));
    }

    private WowGuid128 GetGuidValue<T>(Dictionary<int, UpdateField> UpdateFields, T field) where T : System.Enum
    {
        if (!LegacyVersion.AddedInVersion(ClientVersionBuild.V6_0_2_19033))
            return GetGuidValue64(UpdateFields, field).To128(GetSession().GameState);
        else
            return GetGuidValue128(UpdateFields, field);
    }

    private WowGuid64 GetGuidValue64(Dictionary<int, UpdateField> UpdateFields, int field)
    {
        var parts = UpdateFields.GetArray<uint>(field, 2);
        return new WowGuid64(MathFunctions.MakePair64(parts[0], parts[1]));
    }

    private WowGuid128 GetGuidValue128(Dictionary<int, UpdateField> UpdateFields, int field)
    {
        var parts = UpdateFields.GetArray<uint>(field, 4);
        return new WowGuid128(MathFunctions.MakePair64(parts[2], parts[3]), MathFunctions.MakePair64(parts[0], parts[1]));
    }

    private WowGuid128 GetGuidValue(Dictionary<int, UpdateField> UpdateFields, int field)
    {
        if (!LegacyVersion.AddedInVersion(ClientVersionBuild.V6_0_2_19033))
            return GetGuidValue64(UpdateFields, field).To128(GetSession().GameState);
        else
            return GetGuidValue128(UpdateFields, field);
    }

    public QuestLog? ReadQuestLogEntry(int i, BitArray? updateMaskArray, Dictionary<int, UpdateField> updates)
    {
        int PLAYER_QUEST_LOG_1_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_QUEST_LOG_1_1);
        int sizePerEntry = LegacyVersion.AddedInVersion(ClientVersionBuild.V2_4_0_8089) ? 4 : 3;
        int stateOffset = 1;
        int progressOffset = LegacyVersion.AddedInVersion(ClientVersionBuild.V2_4_0_8089) ? 2 : -1;
        int timerOffset = LegacyVersion.AddedInVersion(ClientVersionBuild.V2_4_0_8089) ? 3 : 2;
        QuestLog? questLog = null;

        int index = PLAYER_QUEST_LOG_1_1 + i * sizePerEntry;
        if ((updateMaskArray != null && updateMaskArray[index]) ||
            (updateMaskArray == null && updates.ContainsKey(index)))
        {
            if (questLog == null)
                questLog = new QuestLog();

            questLog.QuestID = updates[index].Int32Value;
        }
        if ((updateMaskArray != null && updateMaskArray[index + stateOffset]) ||
            (updateMaskArray == null && updates.ContainsKey(index + stateOffset)))
        {
            if (questLog == null)
                questLog = new QuestLog();

            if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_4_0_8089))
            {
                // first 3 bytes are objective progress, each counter is 6 bits long, total 4 counters
                uint rawValue = updates[index + stateOffset].UInt32Value;
                questLog.ObjectiveProgress[0] = (byte)(rawValue & 0x3F);
                questLog.ObjectiveProgress[1] = (byte)((rawValue & (0x3F << 6)) >> 6);
                questLog.ObjectiveProgress[2] = (byte)((rawValue & (0x3F << 12)) >> 12);
                questLog.ObjectiveProgress[3] = (byte)((rawValue & (0x3F << 18)) >> 18);
                questLog.StateFlags = ((rawValue >> 24) & 0xFF);
            }
            else
                questLog.StateFlags = updates[index + stateOffset].UInt32Value;
        }
        if (progressOffset != -1 &&
           ((updateMaskArray != null && updateMaskArray[index + progressOffset]) ||
           (updateMaskArray == null && updates.ContainsKey(index + progressOffset))))
        {
            if (questLog == null)
                questLog = new QuestLog();

            questLog.ObjectiveProgress[0] = (byte)(updates[index + progressOffset].UInt32Value & 0xFF);
            questLog.ObjectiveProgress[1] = (byte)((updates[index + progressOffset].UInt32Value >> 8) & 0xFF);
            questLog.ObjectiveProgress[2] = (byte)((updates[index + progressOffset].UInt32Value >> 16) & 0xFF);
            questLog.ObjectiveProgress[3] = (byte)((updates[index + progressOffset].UInt32Value >> 24) & 0xFF);
        }
        if ((updateMaskArray != null && updateMaskArray[index + timerOffset]) ||
            (updateMaskArray == null && updates.ContainsKey(index + timerOffset)))
        {
            if (questLog == null)
                questLog = new QuestLog();

            questLog.EndTime = updates[index + timerOffset].UInt32Value;
        }

        if (questLog != null && questLog.QuestID != null && questLog.QuestID != 0)
        {
            // Overlay item-objective progress that vmangos never makes available via this
            // log slot. vmangos's SendQuestUpdateAddItem writes item counters to
            // SetQuestSlotCounter(slot + GOcount, item_idx, count) — a DIFFERENT log slot
            // than the quest occupies (Player.cpp:14583-14586). In vanilla 1.12 the native
            // client recomputes item progress from inventory so the misrouted counter
            // doesn't matter, but the modern 1.14 client trusts the ObjectiveProgress array
            // verbatim — so without this overlay, mixed-objective quests like #358
            // "Graverobbers" (2 kills + Embalming Ichor x8) render the item objective
            // perpetually at 0/N even when the server allows turn-in via its separate
            // m_itemcount[] tracking. Preference order: proxy's running-total dict (kept in
            // sync by SMSG_QUEST_UPDATE_ADD_ITEM) → inventory count fallback (mirrors what
            // vmangos's GetItemCount() returns for the same input).
            var template = GameData.GetQuestTemplate((uint)questLog.QuestID);
            if (template != null)
            {
                var itemProgress = GetSession().GameState.QuestItemObjectiveProgress;
                foreach (var obj in template.Objectives)
                {
                    if (obj.Type != QuestObjectiveType.Item)
                        continue;
                    if (obj.StorageIndex < 0 || obj.StorageIndex >= questLog.ObjectiveProgress.Length)
                        continue;

                    uint resolved = 0;
                    bool fromDict = false;
                    var key = ((uint)questLog.QuestID, obj.StorageIndex);
                    if (itemProgress.TryGetValue(key, out uint dictCount))
                    {
                        resolved = dictCount;
                        fromDict = true;
                    }
                    else if (obj.ObjectID > 0)
                    {
                        // Inventory-walk fallback whenever the running-total dict
                        // doesn't yet have an entry for this objective. The dict
                        // is populated by SMSG_QUEST_UPDATE_ADD_ITEM credit packets,
                        // but those NEVER fire for items the player logged in already
                        // holding (e.g. quest items collected in a prior session) —
                        // so a player relogging mid-quest with N items in bag would
                        // otherwise render 0/N forever once IsFirstEnterWorld flipped
                        // false on the first zone/teleport. Tester report 2026-05-13:
                        // quest #546 "Souvenirs of Death" stuck at 0/30 with 30 skulls
                        // in bag. The walk is ~60 slot reads × item-objective count,
                        // and only runs when an OBJECT_UPDATE touches PLAYER_QUEST_LOG
                        // fields (login + quest pickup/abandon/progress) — that's
                        // sparse, not per-frame.
                        resolved = GetSession().GameState.CountItemsByEntry((uint)obj.ObjectID);
                    }

                    if (resolved > 0 || fromDict)
                    {
                        short clamped = (short)Math.Min(resolved, (uint)(obj.Amount > 0 ? obj.Amount : (int)resolved));
                        questLog.ObjectiveProgress[obj.StorageIndex] = clamped;
                    }
                }
            }
        }

        return questLog;
    }

    // MIRASU (stack-aura-decrement): build a fresh AuraDataInfo for a stack-only
    // change. Vanilla servers transmit Lightning Shield charges / Sunder Armor
    // stacks / Devouring Plague ticks via UNIT_FIELD_AURAAPPLICATIONS only — the
    // spell ID and flags stay constant. We mirror the cached AuraDataInfo and
    // recompute Applications via the same offset ReadAuraSlot applies on a full
    // update so the modern client sees a consistent value.
    private static AuraDataInfo CloneAuraDataForStackChange(AuraDataInfo src, byte wireApps)
    {
        byte appsAdjusted = wireApps;
        if (GameData.StackableAuras.Contains(src.SpellID))
            appsAdjusted++;
        if (appsAdjusted == 0)
            appsAdjusted = 1;

        return new AuraDataInfo
        {
            CastID = src.CastID,
            SpellID = src.SpellID,
            SpellXSpellVisualID = src.SpellXSpellVisualID,
            Flags = src.Flags,
            ActiveFlags = src.ActiveFlags,
            CastLevel = src.CastLevel,
            Applications = appsAdjusted,
            ContentTuningID = src.ContentTuningID,
            CastUnit = src.CastUnit,
            Duration = src.Duration,
            Remaining = src.Remaining,
        };
    }

    public AuraDataInfo? ReadAuraSlot(byte i, WowGuid128 guid, Dictionary<int, UpdateField> updates)
    {
        int UNIT_FIELD_AURA = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURA);
        int UNIT_FIELD_AURAFLAGS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURAFLAGS);
        int UNIT_FIELD_AURALEVELS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURALEVELS);
        int UNIT_FIELD_AURAAPPLICATIONS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURAAPPLICATIONS);

        if (!updates.ContainsKey(UNIT_FIELD_AURA + i))
            return null;

        uint spellId = updates[UNIT_FIELD_AURA + i].UInt32Value;
        if (spellId == 0)
            return null;

        // Translate SoM-renumbered spell ids (e.g. Diamond Flask 24427 → 363880) so the modern
        // client recognizes the aura and shows the buff icon.
        uint modernSpellId = GameData.GetModernSpellId(spellId);

        // Unique CastID per aura application — guid.GetCounter() produces duplicates when
        // auras are refreshed (e.g. PW:S recast), which crashes the modern client.
        uint uniqueCastCounter = (uint)System.Guid.NewGuid().GetHashCode();

        AuraDataInfo data = new AuraDataInfo();
        data.CastID = WowGuid128.Create(HighGuidType703.Cast, World.Enums.SpellCastSource.Aura, (uint)GetSession().GameState.CurrentMapId!, modernSpellId, uniqueCastCounter);
        data.SpellID = modernSpellId;
        data.SpellXSpellVisualID = GameData.GetSpellVisual(modernSpellId);

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            int flagsIndex = UNIT_FIELD_AURAFLAGS + i / 4;
            if (updates.ContainsKey(flagsIndex))
            {
                ushort flags = (ushort)((updates[flagsIndex].UInt32Value >> ((i % 4) * 8)) & 0xFF);
                ModernVersion.ConvertAuraFlags(flags, i, out data.Flags, out data.ActiveFlags);
            }
        }
        else
        {
            int flagsIndex = UNIT_FIELD_AURAFLAGS + i / 8;
            if (updates.ContainsKey(flagsIndex))
            {
                ushort flags = (ushort)((updates[flagsIndex].UInt32Value >> ((i % 8) * 4)) & 0xF);
                ModernVersion.ConvertAuraFlags(flags, i, out data.Flags, out data.ActiveFlags);
            }
        }

        int levelsIndex = UNIT_FIELD_AURALEVELS + i / 4;
        if (updates.ContainsKey(levelsIndex))
            data.CastLevel = (ushort)((updates[levelsIndex].UInt32Value >> ((i % 4) * 8)) & 0xFF);
        else
            data.CastLevel = 0;

        int stacksIndex = UNIT_FIELD_AURAAPPLICATIONS + i / 4;
        if (updates.ContainsKey(stacksIndex))
            data.Applications = (byte)((updates[stacksIndex].UInt32Value >> ((i % 4) * 8)) & 0xFF);
        else
            data.Applications = 0;

        if (GameData.StackableAuras.Contains(spellId))
            data.Applications++;

        //MIRASU: Stealth idle animation fix (and likely other toggle-aura animation/UI bugs).
        //MIRASU: Vanilla encodes non-stackable toggle auras (Stealth, Shadowmeld, Prowl, etc.)
        //MIRASU: with Applications=0 - its clients treat 0 as "present, not stacked". The modern
        //MIRASU: 1.14.2 client inherits retail semantics where Applications=0 means "aura not
        //MIRASU: actually active", so it's discarded from the visible-auras animation gate.
        //MIRASU: That leaves VisFlags.STEALTHED set on the unit with no backing aura the client
        //MIRASU: can find, so the stealth crouch idle animation never engages.
        //MIRASU: Clamp to a minimum of 1 so non-stackable auras we forward are seen as active.
        if (data.Applications == 0)
            data.Applications = 1;

        if (GameData.SpellEffectPoints.TryGetValue(spellId, out var basePoints))
            data.Points = basePoints;
        // JimsProxy (#513): no duration pre-fill here. Whether a remaining time goes on the
        // wire is decided by provenance in the emit paths (see AuraTimerProvenance). A full
        // duration written here for a buff first seen already running was a guess presented
        // as known, and it was then recorded and served again as if it were.
        return data;
    }

    public byte ReadPvPFlags(WowGuid128 guid, Dictionary<int, UpdateField> updates)
    {
        byte flags = 0;

        // --- Mirasu PvP Cache Fix ---
        // If the server didn't send flags in this specific update, pull them from Hermes' memory cache
        var cachedFields = GetSession().GameState.GetCachedObjectFieldsLegacy(guid);

        int UNIT_FIELD_FLAGS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_FLAGS);
        if (UNIT_FIELD_FLAGS >= 0)
        {
            if (updates.ContainsKey(UNIT_FIELD_FLAGS))
            {
                if (updates[UNIT_FIELD_FLAGS].UInt32Value.HasAnyFlag(UnitFlags.Pvp))
                    flags |= (byte)PvPFlags.PvP;
            }
            else if (cachedFields != null && cachedFields.ContainsKey(UNIT_FIELD_FLAGS))
            {
                if (cachedFields[UNIT_FIELD_FLAGS].UInt32Value.HasAnyFlag(UnitFlags.Pvp))
                    flags |= (byte)PvPFlags.PvP;
            }
        }

        int PLAYER_FLAGS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FLAGS);
        if (PLAYER_FLAGS >= 0)
        {
            if (updates.ContainsKey(PLAYER_FLAGS))
            {
                if (updates[PLAYER_FLAGS].UInt32Value.HasAnyFlag(PlayerFlagsLegacy.FreeForAllPvP))
                    flags |= (byte)PvPFlags.FFAPvp;
                if (updates[PLAYER_FLAGS].UInt32Value.HasAnyFlag(PlayerFlagsLegacy.Sanctuary))
                    flags |= (byte)PvPFlags.Sanctuary;
            }
            else if (cachedFields != null && cachedFields.ContainsKey(PLAYER_FLAGS))
            {
                if (cachedFields[PLAYER_FLAGS].UInt32Value.HasAnyFlag(PlayerFlagsLegacy.FreeForAllPvP))
                    flags |= (byte)PvPFlags.FFAPvp;
                if (cachedFields[PLAYER_FLAGS].UInt32Value.HasAnyFlag(PlayerFlagsLegacy.Sanctuary))
                    flags |= (byte)PvPFlags.Sanctuary;
            }
        }

        return flags;
    }

    // JimsProxy (map exploration reset 2026-09-01): compose modern 64-bit explored-zone
    // elements from the legacy 32-bit field pair. The modern builder always writes the WHOLE
    // ulong element, and a mid-session discovery dirties exactly ONE legacy field — so the
    // paired half must come from the cumulative `updates` dict (the values path merges into
    // the session's cached fields in place), never from the outgoing update being staged.
    // Composing against the outgoing update zeroed the paired 32 zones on every new
    // discovery, wiping chunks of the explored map until relog (the WowLegacyCore/HermesProxy#331
    // revert, still reachable through partial updates; not this repo's #331).
    internal static void TranslateExploredZones(int legacyBaseField, int legacyFieldCount, BitArray updateMaskArray, Dictionary<int, UpdateField> updates, ulong?[] modernExploredZones)
    {
        for (int i = 0; i < legacyFieldCount; i += 2)
        {
            if (updateMaskArray[legacyBaseField + i] || updateMaskArray[legacyBaseField + i + 1])
            {
                uint low = updates.TryGetValue(legacyBaseField + i, out var lowField) ? lowField.UInt32Value : 0;
                uint high = updates.TryGetValue(legacyBaseField + i + 1, out var highField) ? highField.UInt32Value : 0;
                modernExploredZones[i / 2] = ((ulong)high << 32) | low;
            }
        }
    }

    public void StoreObjectUpdate(WowGuid128 guid, ObjectType objectType, BitArray updateMaskArray, Dictionary<int, UpdateField> updates, AuraUpdate auraUpdate, PowerUpdate? powerUpdate, bool isCreate, ObjectUpdate updateData, BitArray actuallyChangedValuesMaskArray)
    {
        StoreObjectUpdateInternal(guid, objectType, updateMaskArray, updates, auraUpdate, powerUpdate, isCreate, updateData);
        AfterStoreObjectUpdateHook(guid, objectType, updateMaskArray, updates, auraUpdate, powerUpdate, isCreate, updateData, actuallyChangedValuesMaskArray);
    }

    // JimsProxy (Kronos Chronoboon alias): re-create an item object on the client from the proxy's
    // merged legacy field cache so the alias substitution (OBJECT_FIELD_ENTRY) takes effect and the
    // client re-fetches the template. The modern client ignores a create for an object it already
    // has (see the CreateObject1 note in HandleUpdateObject) and ignores a Values entry change, so
    // we DESTROY then re-CREATE. Same GUID, so the bag-slot reference (in the player/container
    // update) survives. Items carry no MoveInfo, so this is a minimal, valid create.
    private void RecreateItemObjectForClient(WowGuid128 guid)
    {
        var cachedFields = GetSession().GameState.GetCachedObjectFieldsLegacy(guid);
        if (cachedFields == null || cachedFields.Count == 0)
            return;

        // Mask must span the full item field range so StoreObjectUpdateInternal's per-field
        // updateMaskArray[FIELD] probes (e.g. enchantment slots near ITEM_END) stay in bounds.
        int maskLen = LegacyVersion.GetUpdateField(ItemField.ITEM_END);
        foreach (var fieldIndex in cachedFields.Keys)
            if (fieldIndex + 1 > maskLen) maskLen = fieldIndex + 1;
        BitArray createMask = new BitArray(maskLen);
        foreach (var fieldIndex in cachedFields.Keys)
            createMask[fieldIndex] = true;

        ObjectUpdate recreate = new ObjectUpdate(guid, UpdateTypeModern.CreateObject2, GetSession());
        recreate.CreateData.ObjectType = ObjectType.Item;
        StoreObjectUpdateInternal(guid, ObjectType.Item, createMask, cachedFields, new AuraUpdate(guid, true), null, true, recreate);

        // Destroy + re-create in ONE SMSG_UPDATE_OBJECT to avoid a visible flash. The wire order is
        // [destroy block] then [object updates] (UpdateObject.Write), so the client processes the
        // destroy before the create and replaces the item atomically in a single frame — sending two
        // separate packets dropped the item for a frame between them. Destroy-first also means the
        // create isn't dropped as a "create for an existing object".
        UpdateObject packet = new UpdateObject(GetSession().GameState);
        packet.DestroyedGuids.Add(guid);
        packet.ObjectUpdates.Add(recreate);
        SendPacketToClient(packet);
    }

    // JimsProxy (feared-while-sitting, issue #479): CC-onset fallback for INSTANT fears —
    // the local player's UNIT_FIELD_FLAGS gain Fleeing/Confused while seated. Cast-time
    // fears are handled earlier and better (pre-stand at SPELL_START, guaranteed honored);
    // this fallback's stand request reaches the server after the fear already applied, and
    // whether the lineage server honors it mid-fear is untested (asked in #479) — worst
    // case it is one ignored packet. Edge-tracked via LastLocalFearConfuseFlags so a held
    // fear costs at most one synth regardless of FLAGS churn.
    private void SynthStandOnFearCcOnset(WowGuid128 guid, Dictionary<int, UpdateField> updates)
    {
        if (guid.IsEmpty() || guid != GetSession().GameState.CurrentPlayerGuid)
            return;
        int flagsIndex = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_FLAGS);
        if (flagsIndex < 0 || !updates.TryGetValue(flagsIndex, out var flagsField))
            return;
        uint newCcFlags = flagsField.UInt32Value & FearStandSynth.FearConfuseUnitFlagsMask;
        uint previousCcFlags = GetSession().GameState.LastLocalFearConfuseFlags;
        GetSession().GameState.LastLocalFearConfuseFlags = newCcFlags;

        // Prefer the stand state carried in this very block — the legacy field cache
        // lags on creates (see the create-miss note above).
        int bytes1Index = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_BYTES_1);
        uint standState = bytes1Index >= 0 && updates.TryGetValue(bytes1Index, out var bytes1)
            ? bytes1.UInt32Value & 0xFF
            : GetSession().GameState.GetLocalPlayerStandState();

        if (FearStandSynth.ShouldStandOnCcOnset(Framework.Settings.SynthStandOnFear, previousCcFlags, newCcFlags, standState))
            SendSynthStandUp("cc_onset", 0);
    }

    private void AfterStoreObjectUpdateHook(WowGuid128 guid, ObjectType objectType, BitArray updateMaskArray, Dictionary<int, UpdateField> updates, AuraUpdate auraUpdate, PowerUpdate? powerUpdate, bool isCreate, ObjectUpdate updateData, BitArray changedValuesMask)
    {
        DetectStuckLogoutStunAtSelfCreate(guid, updates, isCreate, updateData);
        ArmHeldCooldownsAtSelfCreate(guid, updates, isCreate);
        SynthStandOnFearCcOnset(guid, updates);

        // JimsProxy (fishing recast wedge): remember our newest bobber so a recast's
        // CHANNEL_START can tell whether the previous one is still alive.
        if (isCreate && objectType == ObjectType.GameObject &&
            updateData.GameObjectData.TypeID == GameData.FishingNodeGameObjectType &&
            updateData.GameObjectData.CreatedBy == GetSession().GameState.CurrentPlayerGuid)
            GetSession().GameState.LocalFishingBobberGuid = guid;

        // JimsProxy: comprehensive pet diagnostics for the Hunter-Pet-Stealth-Stuck
        // investigation. Fires on every UPDATE_OBJECT block targeting a pet GUID
        // OR the current pet (covers quest-tamed creatures which have a Creature/
        // Unit GUID encoding rather than HighGuidType.Pet).
        var currentPetGuid = GetSession().GameState.CurrentPetGuid;
        bool isPetGuid = guid.GetHighType() == HighGuidType.Pet
                         || (!currentPetGuid.IsEmpty() && guid == currentPetGuid);
        if (isPetGuid)
        {
            {
                var auraSummary = new System.Collections.Generic.List<object>();
                if (auraUpdate != null && auraUpdate.Auras != null)
                {
                    foreach (var a in auraUpdate.Auras)
                    {
                        auraSummary.Add(new
                        {
                            slot = a.Slot,
                            spell_id = a.AuraData != null ? a.AuraData.SpellID : 0,
                            removed = a.AuraData == null,
                            applications = a.AuraData != null ? a.AuraData.Applications : (byte)0,
                        });
                    }
                }
                Log.Event("pet.update_object", new
                {
                    guid = guid.ToString(),
                    is_create = isCreate,
                    entry_id = updateData.ObjectData.EntryID,
                    display_id = updateData.UnitData.DisplayID,
                    vis_flags = updateData.UnitData.VisFlags,
                    stand_state = updateData.UnitData.StandState,
                    shapeshift_form = updateData.UnitData.ShapeshiftForm,
                    flags = updateData.UnitData.Flags,
                    health = updateData.UnitData.Health,
                    max_health = updateData.UnitData.MaxHealth,
                    aura_full_update = auraUpdate?.UpdateAll ?? false,
                    aura_count = auraSummary.Count,
                    auras = auraSummary,
                });
            }
        }

        if (objectType == ObjectType.Player || objectType == ObjectType.ActivePlayer)
        {
            int UNIT_FIELD_NATIVEDISPLAYID = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_NATIVEDISPLAYID);
            int UNIT_FIELD_DISPLAYID = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_DISPLAYID);
            int UNIT_FIELD_MOUNTDISPLAYID = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MOUNTDISPLAYID);
            int OBJECT_FIELD_SCALE_X = LegacyVersion.GetUpdateField(ObjectField.OBJECT_FIELD_SCALE_X);
            if (UNIT_FIELD_NATIVEDISPLAYID >= 0 && UNIT_FIELD_DISPLAYID >= 0 && UNIT_FIELD_MOUNTDISPLAYID >= 0 && OBJECT_FIELD_SCALE_X >= 0)
            {
                // JimsProxy (unit-scale): the drawn model (DISPLAYID: a form or a costume) changes
                // the height and the translated scale, so it re-sends the packet too.
                if (!changedValuesMask.Get(UNIT_FIELD_NATIVEDISPLAYID) && !changedValuesMask.Get(UNIT_FIELD_DISPLAYID)
                    && !changedValuesMask.Get(UNIT_FIELD_MOUNTDISPLAYID) && !changedValuesMask.Get(OBJECT_FIELD_SCALE_X))
                    return; // No need for an update

                // Reads UNIT_FIELD_DISPLAYID (the currently rendered, form-aware model), not
                // NATIVEDISPLAYID — the collision cylinder must track what is on screen (#359).
                int currentDisplayId = Session.GameState.GetLegacyFieldValueInt32(guid, UnitField.UNIT_FIELD_DISPLAYID);
                int mountDisplayId = Session.GameState.GetLegacyFieldValueInt32(guid, UnitField.UNIT_FIELD_MOUNTDISPLAYID);
                float rawScaleX = Session.GameState.GetLegacyFieldValueFloat(guid, ObjectField.OBJECT_FIELD_SCALE_X);

                if (rawScaleX == 0.0f)
                    return;

                // JimsProxy (unit-scale): this packet's Scale lands in the same client slot as
                // ObjectData.Scale (the last one to arrive wins), so for a translated unit it must
                // carry the translated value, or a mount or dismount would snap the unit back to the
                // doubled size until its next scale update. Untranslated units keep the #359 formula.
                float clientScale = ComputeClientUnitScale(objectType, updates, out float displayFactor);
                float scaledHeight = clientScale != rawScaleX || displayFactor != 1.0f
                    ? ComputeTranslatedCollisionHeight(currentDisplayId, mountDisplayId, clientScale, displayFactor)
                    : ComputeVisualCollisionHeight(currentDisplayId, mountDisplayId, rawScaleX);
                if (scaledHeight == 0)
                    scaledHeight = mountDisplayId != 0 ? PlayerHeight.Mounted : PlayerHeight.Normal;

                var reason = changedValuesMask.Get(UNIT_FIELD_MOUNTDISPLAYID)
                    ? MoveSetCollisionHeight.UpdateCollisionHeightReason.Mount
                    : MoveSetCollisionHeight.UpdateCollisionHeightReason.Force;

                MoveSetCollisionHeight height = new()
                {
                    MoverGUID = guid,
                    Height = scaledHeight,
                    Scale = clientScale,
                    Reason = reason,
                    MountDisplayID = (uint) mountDisplayId,
                };
                SendPacketToClient(height, Opcode.SMSG_UPDATE_OBJECT);
                // JimsProxy (collision-visual-parity #359): field-verifiable without a .pkt.
                if (Framework.Settings.DebugOutput)
                    Log.Event("unit.collision_height.sent", new
                    {
                        guid = guid.ToString(),
                        display_id = currentDisplayId,
                        mount_display_id = mountDisplayId,
                        raw_scale = rawScaleX,
                        client_scale = clientScale,
                        height = scaledHeight,
                        reason = reason.ToString(),
                    });
            }
        }
    }

    // JimsProxy (collision-visual-parity #359): the height the modern client's collision
    // cylinder must have to agree with the model it is rendering. The invariant is
    // collision ≡ visible height in every state, before and after any form/mount change:
    //
    //     height = CollisionHeight(model) × ModelScale(model) × CMS_effective(display) × wire scale
    //
    // CreatureModelData.CollisionHeight is Blizzard's authored collision for the mesh at
    // scale 1.0, and (wire × CMS × ModelScale) is exactly the render scale the 1.14 client
    // applies (established by direct DB2 parse, 52ab6f88). CMS_effective is hotfix-aware:
    // when we push a CreatureDisplayInfo CMS override (tauren K=0.75), the client renders
    // with it, so collision must use it too — the May 2026 render hotfix without this was
    // the root of #359 (♀ tauren sent 3.299 while rendering at 2.474; Tarren Mill doorway
    // measured in (3.012, 3.299) — 1.12-native-sized geometry that the inflated cylinder
    // failed while the visibly taller dire bear at a truthful 3.000 passed).
    //
    // Deliberately NOT ported from the upstream formula (_BLU 2023): the
    // Max(scale, displaySize) hitbox floor — it inflated every CMS<1 form (travel/NE cat/
    // NE moonkin) above its visible size — and the displayId-keyed GetModelData lookup.
    // Zero-height models fall back to PlayerHeight at the call site.
    public static float ComputeVisualCollisionHeight(int displayId, int mountDisplayId, float rawScaleX)
    {
        var displayInfo = GameData.GetDisplayInfo((uint)displayId);
        var model = GameData.GetModelData(displayInfo.ModelId);
        float cms = GameData.GetClientEffectiveDisplayScale((uint)displayId);

        if (mountDisplayId != 0 && LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
        { // in vanilla there were no mount collisions
            var mountDisplayInfo = GameData.GetDisplayInfo((uint)mountDisplayId);
            var mountModel = GameData.GetModelData(mountDisplayInfo.ModelId);
            float mountCms = GameData.GetClientEffectiveDisplayScale((uint)mountDisplayId);
            return rawScaleX * (mountModel.MountHeight * mountCms + model.Height * model.ModelScale * cms * 0.5f);
        }

        return rawScaleX * cms * model.Height * model.ModelScale;
    }

    // JimsProxy (stuck-logout-stun 2026-07-17): vanilla cores implement the logout countdown by
    // writing a raw UNIT_FLAG_STUNNED + root + sit onto the player — no aura carries it (vmangos
    // calls the state "artificially stunned"). When a session dies abruptly while in combat,
    // Kronos keeps the body in-world, schedules its internal logout (applying that artificial
    // stun), and a fast same-character relogin re-attaches the new session to the live object.
    // vmangos's reconnect path removes the flag, unroots and stands the player back up; Kronos's
    // demonstrably does only the unroot half (2026-07-17 incident: FORCE_MOVE_ROOT + UNROOT
    // within 1 s of both re-logins, stunned flag never cleared, no aura beyond Battle Stance +
    // Find Minerals). The orphaned flag blocks casting and turning client-side ("You can't do
    // that while stunned") for the rest of the session; only a character switch — which forces
    // the lingering object out of the world — clears it.
    //
    // Detection is one-shot per world login, on the FIRST create block for the local player,
    // and only when the stunned flag arrives with no debuff beyond the known-benign login set
    // (Resurrection Sickness, Deserter): every genuine vanilla stun is a MOD_STUN debuff
    // occupying one of slots 32-47 of the same create block, so a stunned flag whose only
    // debuffs are certainly-not-stuns has exactly one producer — the logout machinery. A
    // genuine stun at re-attach (its debuff is not on the allow-list) leaves the gate closed:
    // a false negative is safe (no cure this login), a false positive is structurally
    // impossible.
    //
    // Three layers, the last two individually toggleable:
    //   tripwire — login.self_create_state always logs the raw wire state, gate hit or not
    //   cure     — synthesize a legacy CMSG_LOGOUT_CANCEL (Settings.StuckLogoutStunCancelFix):
    //              lineage cores' HandleLogoutCancelOpcode is the one client-reachable path that
    //              removes the artificial stun (RemoveFlag + unroot + stand) — the same handler
    //              every ordinary cancelled logout exercises. Armed here, sent after the whole
    //              UPDATE_OBJECT finishes processing (end of HandleUpdateObject); the unsolicited
    //              SMSG_LOGOUT_CANCEL_ACK is swallowed (CharacterHandler.HandleLogoutCancelAck).
    //   strip    — clear the stunned bit from the create block we forward
    //              (Settings.StuckLogoutStunClientStrip) so turn/cast input isn't locked
    //              client-side even if the server ignores the cancel. The server still rejects
    //              real casts until ITS state clears; the strip only restores input.
    // JimsProxy (stealth cooldown after a stealthed login): a native server lists a held
    // cooldown (Stealth, Prowl, Shadowmeld: the cooldown starts when the aura ends) in the login
    // spell history, OnHold set, so the client has an entry for the cooldown event that follows
    // the cancel. The 1.12 login list carries only running cooldowns, so after the local
    // player's create at login send one held-cooldown packet for such auras it carries; the
    // client takes the spell's own duration and shows nothing until the server's cooldown
    // event starts it. Pre-existing on every build before this; field-found 2026-10-12.
    private void ArmHeldCooldownsAtSelfCreate(WowGuid128 guid, Dictionary<int, UpdateField> updates, bool isCreate)
    {
        if (!isCreate || guid != GetSession().GameState.CurrentPlayerGuid)
            return;
        if (!LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
            return;
        int UNIT_FIELD_AURA = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURA);
        if (UNIT_FIELD_AURA < 0)
            return;

        List<uint> auraSpellIds = new();
        for (int i = 0; i < VanillaAuraSlotCount; i++)
        {
            if (updates.TryGetValue(UNIT_FIELD_AURA + i, out var slot) && slot.UInt32Value != 0)
                auraSpellIds.Add(slot.UInt32Value);
        }
        var held = OnHoldCooldownsAtLogin.Select(auraSpellIds, GameData.CooldownStartsOnAuraRemoval);
        if (held.Count == 0)
            return;

        SendPacketToClient(OnHoldCooldownsAtLogin.BuildPacket(guid, held));
        // Fix-working breadcrumb (once per stealthed login): DebugOutput only (review of #551).
        if (Framework.Settings.DebugOutput)
            Log.Event("cooldown.held_armed_at_login", new { spell_ids = held });
    }

    private void DetectStuckLogoutStunAtSelfCreate(WowGuid128 guid, Dictionary<int, UpdateField> updates, bool isCreate, ObjectUpdate updateData)
    {
        if (!isCreate || GetSession().GameState.StuckStunLoginCheckDone)
            return;
        if (guid != GetSession().GameState.CurrentPlayerGuid)
            return;

        // JimsProxy (camp stun lock, step 2): the first self create block this login
        // is the pre-create op hold's release trigger. Mark here (mid-translation,
        // before any legacy-version gate — the hold must release on every server
        // flavor); the actual flush runs at the end of HandleUpdateObject, after the
        // create and its aura updates have been sent.
        GetSession().GameState.PreCreateOpHold.NoteSelfCreateForwarding();

        // Vanilla-only: the slot layout and the incomplete-reconnect behavior are 1.12 facts.
        if (!LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
            return;

        int UNIT_FIELD_FLAGS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_FLAGS);
        int UNIT_FIELD_AURA = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURA);
        int UNIT_FIELD_BYTES_1 = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_BYTES_1);
        if (UNIT_FIELD_FLAGS < 0 || UNIT_FIELD_AURA < 0)
            return;

        GetSession().GameState.StuckStunLoginCheckDone = true;

        uint rawFlags = updates.TryGetValue(UNIT_FIELD_FLAGS, out var flagsField) ? flagsField.UInt32Value : 0;
        uint standState = 0;
        if (UNIT_FIELD_BYTES_1 >= 0 && updates.TryGetValue(UNIT_FIELD_BYTES_1, out var bytes1))
            standState = bytes1.UInt32Value & 0xFF;

        List<uint> buffSpellIds = new();
        List<uint> debuffSpellIds = new();
        for (int i = 0; i < VanillaAuraSlotCount; i++)
        {
            if (updates.TryGetValue(UNIT_FIELD_AURA + i, out var slot) && slot.UInt32Value != 0)
                (i < VanillaFirstDebuffSlot ? buffSpellIds : debuffSpellIds).Add(slot.UInt32Value);
        }

        bool artificial = IsArtificialLogoutStun(rawFlags, debuffSpellIds);

        Log.Event("login.self_create_state", new
        {
            raw_unit_flags = rawFlags,
            stunned = (rawFlags & (uint)UnitFlagsVanilla.Stunned) != 0,
            stand_state = standState,
            buff_spell_ids = buffSpellIds,
            debuff_spell_ids = debuffSpellIds,
            artificial_logout_stun = artificial,
        });

        if (!artificial)
            return;

        GetSession().GameState.StuckStunDetectedThisLogin = true;

        if (Framework.Settings.StuckLogoutStunClientStrip && updateData.UnitData.Flags.HasValue)
        {
            updateData.UnitData.Flags &= ~(uint)UnitFlags.Stunned;
            Log.Event("login.stuck_stun.client_strip", new { forwarded_flags = updateData.UnitData.Flags.Value });
        }

        // JimsProxy (stuck-logout-stun, layer 4 — the ACTUAL latch, 2026-07-19 byte-diff):
        // the re-attach create is serialized while the zombie still carries the logout
        // root, so its movement block ships MovementFlagModern.Root as the client's BASE
        // move state (stuck login create Flags=0x400 vs clean login 0x0, all else equal).
        // Kronos fires the matching FORCE_MOVE_ROOT before the create — the client
        // discards force ops for a mover it hasn't created — so the later
        // FORCE_MOVE_UNROOT has no force-root to cancel and the mover is left in a
        // contradictory half-rooted state: fwd/back/strafe work, facing input and the
        // spell system stay locked for the whole session. Empirically the acked unroot
        // does NOT lift the latch, and stripping the unit-flags stun bit alone did not
        // unlock the client — the create's movement flags are the load-bearing byte.
        // Clear the root from the forwarded create; the server's own unroot ~1 s later
        // is then a no-op (the clean login shows unroot-while-unrooted is harmless).
        if (Framework.Settings.StuckLogoutStunClientStrip &&
            updateData.CreateData?.MoveInfo != null &&
            (updateData.CreateData.MoveInfo.Flags & (uint)MovementFlagModern.Root) != 0)
        {
            updateData.CreateData.MoveInfo.Flags &= ~(uint)MovementFlagModern.Root;
            Log.Event("login.stuck_stun.create_root_strip", new
            {
                forwarded_move_flags = updateData.CreateData.MoveInfo.Flags,
            });
        }

        if (Framework.Settings.StuckLogoutStunCancelFix)
            GetSession().GameState.StuckStunCancelArmed = true;
    }

    // Vanilla aura slot layout: 32 buffs then 16 debuffs (the 2026-07-17 incident's Dazed
    // landed in slot 32, the first debuff slot).
    internal const int VanillaAuraSlotCount = 48;
    internal const int VanillaFirstDebuffSlot = 32;

    // JimsProxy (#431 follow-up, 2026-08-15): vanilla debuffs that (a) persist across a login /
    // re-attach and (b) are certainly not stuns. Their presence must not veto the
    // artificial-logout-stun cure — the original debuffAuraCount==0 gate false-negatived
    // whenever the artificial stun coincided with e.g. Resurrection Sickness, leaving the
    // player half-rooted all session. Kept as an explicit allow-list, NOT a MOD_STUN
    // classification: SpellAuraEffects is a curated stat subset with zero stun rows, so a real
    // stun can never be positively identified from proxy data. Any debuff NOT on this list
    // keeps the gate closed — a genuine stun (whose MOD_STUN debuff we would not recognize)
    // still can never open it. Extend only with ids verified to carry no stun effect.
    internal static readonly FrozenSet<uint> BenignLoginDebuffSpellIds = new uint[]
    {
        15007, // Resurrection Sickness
        26013, // Deserter
    }.ToFrozenSet();

    // Pure gate: the artificial logout stun is the stunned flag whose every present debuff is a
    // known-benign login debuff (empty set = the original 2026-07-17 incident shape). A real
    // stun's MOD_STUN debuff is not on the allow-list, so it keeps the gate closed — a false
    // positive stays structurally impossible; this only removes the false negative when the
    // artificial stun coincides with a benign login debuff.
    internal static bool IsArtificialLogoutStun(uint rawUnitFlags, IReadOnlyList<uint> debuffSpellIds)
    {
        if ((rawUnitFlags & (uint)UnitFlagsVanilla.Stunned) == 0)
            return false;
        foreach (var id in debuffSpellIds)
        {
            if (!BenignLoginDebuffSpellIds.Contains(id))
                return false;
        }
        return true;
    }

    private bool ShouldClearMountDisplayOnDeadNonPlayerUnit(WowGuid128 guid, ObjectType objectType, ObjectUpdate updateData, Dictionary<int, UpdateField> updates, int mountDisplayField)
    {
        if (updateData.UnitData.Health.GetValueOrDefault(-1) != 0)
            return false;

        if (guid.IsPlayer() ||
            guid == GetSession().GameState.CurrentPlayerGuid ||
            objectType == ObjectType.Player ||
            objectType == ObjectType.ActivePlayer)
            return false;

        bool isNonPlayerUnit =
            objectType == ObjectType.Unit ||
            guid.GetHighType() == HighGuidType.Creature ||
            guid.GetHighType() == HighGuidType.Pet ||
            guid.GetHighType() == HighGuidType.Vehicle;
        if (!isNonPlayerUnit)
            return false;

        int mountDisplayId = updateData.UnitData.MountDisplayID.GetValueOrDefault();
        if (mountDisplayId == 0 && mountDisplayField >= 0 && updates.TryGetValue(mountDisplayField, out var cachedMountDisplay))
            mountDisplayId = cachedMountDisplay.Int32Value;

        return mountDisplayId != 0;
    }
    
    private void StoreObjectUpdateInternal(WowGuid128 guid, ObjectType objectType, BitArray updateMaskArray, Dictionary<int, UpdateField> updates, AuraUpdate auraUpdate, PowerUpdate? powerUpdate, bool isCreate, ObjectUpdate updateData)
    {
        // Object Fields
        int OBJECT_FIELD_GUID = LegacyVersion.GetUpdateField(ObjectField.OBJECT_FIELD_GUID);
        if (OBJECT_FIELD_GUID >= 0 && updateMaskArray[OBJECT_FIELD_GUID])
        {
            updateData.ObjectData.Guid = GetGuidValue(updates, ObjectField.OBJECT_FIELD_GUID).To128(GetSession().GameState);
        }
        int OBJECT_FIELD_ENTRY = LegacyVersion.GetUpdateField(ObjectField.OBJECT_FIELD_ENTRY);
        if (OBJECT_FIELD_ENTRY >= 0 && updateMaskArray[OBJECT_FIELD_ENTRY])
        {
            updateData.ObjectData.EntryID = updates[OBJECT_FIELD_ENTRY].Int32Value;

            // JimsProxy (Kronos Chronoboon): login-time tooltip refresh. The boon's state can change where the
            // proxy can't see it (native 1.12 client session), leaving the 1.14 client rendering a stale cached
            // template on the next proxied login. Kronos PUSHES the boon's per-player rebuilt template
            // unsolicited during login — a solicited entry query answers with the BASE template (2026-07-30
            // log: push=858B supercharged vs query reply=479B base), so the push is the ONLY correct source.
            // Mint the alias from it BEFORE the substitution below so this very create carries the fresh id —
            // no destroy+recreate, no extra traffic. Skipped when the existing alias already shows the pushed
            // state. If the push hasn't arrived yet, park the GUID for HandleItemQueryResponse (ordering
            // fallback). Once per GUID per login.
            if (isCreate && objectType == ObjectType.Item &&
                Framework.Settings.ServerType == Framework.ServerFork.Kronos &&
                updates[OBJECT_FIELD_ENTRY].Int32Value == (int)GameData.KronosChronoboonEntry &&
                !GetSession().GameState.ChronoboonLoginRefreshFired.Contains(guid))
            {
                var pushedTemplate = GetSession().GameState.ChronoboonLoginPushTemplate;
                if (pushedTemplate != null)
                {
                    GetSession().GameState.ChronoboonLoginRefreshFired.Add(guid);
                    bool reminted = ChronoboonAliasNeedsRefresh(guid, pushedTemplate);
                    if (reminted)
                    {
                        MintChronoboonAlias(guid, pushedTemplate);
                        GetSession().GameState.ChronoboonRepaintPendingGuid = guid;
                    }
                    Log.Event("item.chronoboon.login_refresh_at_create", new
                    {
                        guid = guid.ToString(),
                        name = pushedTemplate.Name[0],
                        reminted = reminted,
                    });
                }
                else
                {
                    GetSession().GameState.ChronoboonLoginBoonGuids.Add(guid);
                    Log.Event("item.chronoboon.login_refresh_waiting_push", new { guid = guid.ToString() });
                }
            }

            // JimsProxy (Kronos Chronoboon alias): present a throwaway alias entry to the client
            // for items whose tooltip is dynamic server-side, so it re-fetches the template (the
            // modern client caches per-id and won't refresh a cached one). The REAL entry stays in
            // updates[OBJECT_FIELD_ENTRY] / the legacy field cache, so use-item + spell-slot logic
            // (which read GetItemId/GetItemSpellSlot from that cache) are unaffected.
            if (GameData.ItemEntryAlias.TryGetValue(guid, out var aliasEntry))
            {
                updateData.ObjectData.EntryID = (int)aliasEntry;
                // JimsProxy (Kronos Chronoboon): remember this session's aliased boon GUIDs so HandleShowBank
                // can repaint the on-use cooldown sweep when a banked one becomes visible after a relogin.
                GetSession().GameState.ChronoboonItemGuids.Add(guid);
            }
        }
        int OBJECT_FIELD_SCALE_X = LegacyVersion.GetUpdateField(ObjectField.OBJECT_FIELD_SCALE_X);
        if (OBJECT_FIELD_SCALE_X >= 0 && updateMaskArray[OBJECT_FIELD_SCALE_X])
        {
            float wireScale = updates[OBJECT_FIELD_SCALE_X].FloatValue;
            updateData.ObjectData.Scale = wireScale;

            // JimsProxy (npc-scale-vanilla-parity): log per-unit scale context so the
            // "X is smaller in modern than vanilla" reports (Varimathras, etc.) can be
            // diagnosed from a JSONL bundle. Captures wire scale, DisplayID, CMS, and
            // ModelScale so we can reconstruct the rendering math without a repro.
            // Bounds-safe (gates field index against updateMaskArray.Length so Item /
            // GameObject updates whose mask doesn't cover unit fields don't crash).
            bool isUnitLike = objectType == ObjectType.Unit
                              || objectType == ObjectType.Player
                              || objectType == ObjectType.ActivePlayer;
            if (isUnitLike && LegacyVersion.ExpansionVersion == 1)
            {
                int displayId = 0;
                int UNIT_FIELD_DISPLAYID_idx = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_DISPLAYID);
                if (UNIT_FIELD_DISPLAYID_idx >= 0
                    && UNIT_FIELD_DISPLAYID_idx < updateMaskArray.Length
                    && updateMaskArray[UNIT_FIELD_DISPLAYID_idx])
                    displayId = updates[UNIT_FIELD_DISPLAYID_idx].Int32Value;
                else
                    displayId = Session.GameState.GetLegacyFieldValueInt32(guid, UnitField.UNIT_FIELD_DISPLAYID);

                float cms = 0f;
                uint modelId = 0;
                if (displayId > 0)
                {
                    var info = GameData.GetDisplayInfo((uint)displayId);
                    cms = info.DisplayScale;
                    modelId = info.ModelId;
                }
                float modelScale = (modelId > 0) ? GameData.GetModelData(modelId).ModelScale : 0f;

                // Per jim's PR #117 review: per-unit-create event, hot in populated areas
                // (raids, cities, BGs). Gated behind DebugOutput so it doesn't spam JSONL
                // in production bundles unless a tester is actively investigating scale.
                if (Framework.Settings.DebugOutput)
                {
                    Log.Event("unit.scale.context", new
                    {
                        guid = guid.ToString(),
                        entry = updateData.ObjectData.EntryID,
                        object_type = objectType.ToString(),
                        wire_scale = wireScale,
                        display_id = displayId,
                        creature_model_scale = cms,
                        model_id = modelId,
                        model_scale = modelScale,
                        is_create = isCreate,
                    });
                }
            }
        }

        // Item Fields
        if ((objectType == ObjectType.Item) ||
            (objectType == ObjectType.Container))
        {
            int ITEM_FIELD_OWNER = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_OWNER);
            if (ITEM_FIELD_OWNER >= 0 && updateMaskArray[ITEM_FIELD_OWNER])
            {
                updateData.ItemData.Owner = GetGuidValue(updates, ItemField.ITEM_FIELD_OWNER).To128(GetSession().GameState);
            }
            int ITEM_FIELD_CONTAINED = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_CONTAINED);
            if (ITEM_FIELD_CONTAINED >= 0 && updateMaskArray[ITEM_FIELD_CONTAINED])
            {
                updateData.ItemData.ContainedIn = GetGuidValue(updates, ItemField.ITEM_FIELD_CONTAINED).To128(GetSession().GameState);
            }
            int ITEM_FIELD_CREATOR = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_CREATOR);
            if (ITEM_FIELD_CREATOR >= 0 && updateMaskArray[ITEM_FIELD_CREATOR])
            {
                updateData.ItemData.Creator = GetGuidValue(updates, ItemField.ITEM_FIELD_CREATOR).To128(GetSession().GameState);
            }
            int ITEM_FIELD_GIFTCREATOR = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_GIFTCREATOR);
            if (ITEM_FIELD_GIFTCREATOR >= 0 && updateMaskArray[ITEM_FIELD_GIFTCREATOR])
            {
                updateData.ItemData.GiftCreator = GetGuidValue(updates, ItemField.ITEM_FIELD_GIFTCREATOR).To128(GetSession().GameState);
            }
            int ITEM_FIELD_STACK_COUNT = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_STACK_COUNT);
            if (ITEM_FIELD_STACK_COUNT >= 0 && updateMaskArray[ITEM_FIELD_STACK_COUNT])
            {
                updateData.ItemData.StackCount = updates[ITEM_FIELD_STACK_COUNT].UInt32Value;
            }
            int ITEM_FIELD_DURATION = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_DURATION);
            if (ITEM_FIELD_DURATION >= 0 && updateMaskArray[ITEM_FIELD_DURATION])
            {
                updateData.ItemData.Duration = updates[ITEM_FIELD_DURATION].UInt32Value;
            }
            int ITEM_FIELD_SPELL_CHARGES = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_SPELL_CHARGES);
            if (ITEM_FIELD_SPELL_CHARGES >= 0)
            {
                for (int i = 0; i < 5; i++)
                {
                    if (updateMaskArray[ITEM_FIELD_SPELL_CHARGES + i])
                    {
                        updateData.ItemData.SpellCharges[i] = updates[ITEM_FIELD_SPELL_CHARGES + i].Int32Value;
                    }
                }
            }
            int ITEM_FIELD_FLAGS = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_FLAGS);
            if (ITEM_FIELD_FLAGS >= 0 && updateMaskArray[ITEM_FIELD_FLAGS])
            {
                updateData.ItemData.Flags = updates[ITEM_FIELD_FLAGS].UInt32Value;
            }
            int ITEM_FIELD_ENCHANTMENT = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_ENCHANTMENT);
            if (ITEM_FIELD_ENCHANTMENT >= 0)
            {
                int sizePerEntry = 3;

                Func<int, ItemEnchantment?> ReadEnchantData = delegate (int slot)
                {
                    ItemEnchantment? enchantment = null;
                    int idIndex = ITEM_FIELD_ENCHANTMENT + slot * sizePerEntry;
                    int durationIndex = idIndex + 1;
                    int chargesIndex = durationIndex + 1;
                    if (updateMaskArray[idIndex])
                    {
                        if (enchantment == null)
                            enchantment = new ItemEnchantment();

                        enchantment.ID = updates[idIndex].Int32Value;
                    }
                    if (updateMaskArray[durationIndex])
                    {
                        if (enchantment == null)
                            enchantment = new ItemEnchantment();

                        enchantment.Duration = updates[durationIndex].UInt32Value;
                    }
                    if (updateMaskArray[chargesIndex])
                    {
                        if (enchantment == null)
                            enchantment = new ItemEnchantment();

                        enchantment.Charges = (ushort)updates[chargesIndex].UInt32Value;
                    }
                    return enchantment;
                };

                if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                {
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Perm] = ReadEnchantData(Enums.Vanilla.EnchantmentSlot.Perm);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Temp] = ReadEnchantData(Enums.Vanilla.EnchantmentSlot.Temp);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop0] = ReadEnchantData(Enums.Vanilla.EnchantmentSlot.Prop0);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop1] = ReadEnchantData(Enums.Vanilla.EnchantmentSlot.Prop1);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop2] = ReadEnchantData(Enums.Vanilla.EnchantmentSlot.Prop2);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop3] = ReadEnchantData(Enums.Vanilla.EnchantmentSlot.Prop3);
                }
                else if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V3_0_2_9056))
                {
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Perm] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Perm);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Temp] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Temp);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Sock1] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Sock1);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Sock2] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Sock2);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Sock3] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Sock3);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Bonus] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Bonus);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop0] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Prop0);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop1] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Prop1);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop2] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Prop2);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop3] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Prop3);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop4] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Prop4);

                }
                else
                {
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Perm] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Perm);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Temp] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Temp);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Sock1] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Sock1);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Sock2] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Sock2);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Sock3] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Sock3);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Bonus] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Bonus);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prismatic] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Prismatic);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop0] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Prop0);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop1] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Prop1);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop2] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Prop2);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop3] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Prop3);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop4] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Prop4);
                }

                // (temp-enchant-0s-after-relogin): a stashed pre-create
                // SMSG_ITEM_ENCHANT_TIME_UPDATE means this item's enchant timer never
                // reached the client — it discards the push for an unbuilt guid, and
                // that push is the ONLY carrier the weapon-buff countdown reads (the
                // create's duration field is a stale save-time snapshot no client
                // generation uses for the timer; .pkt-proven 2026-08-28: a create
                // carrying 24min in the field still rendered flashing "0s"). Arm a
                // re-emit here; HandleUpdateObject flushes it AFTER this create's
                // packet is sent — the same "must be after add to map" ordering every
                // mangos-lineage core enforces server-side.
                if (isCreate)
                {
                    var pendingEnchants = GetSession().GameState.ConsumePendingItemEnchantDurations(guid, Environment.TickCount);
                    if (pendingEnchants != null)
                    {
                        foreach (var (legacySlot, durationMs) in pendingEnchants)
                            GetSession().GameState.ArmEnchantTimeReemit(guid, TranslateEnchantmentSlotToModern(legacySlot), durationMs);
                    }
                    // JimsProxy (item-time-at-login, #539): a stashed pre-create
                    // SMSG_ITEM_TIME_UPDATE gets the same treatment as the enchant time.
                    if (GetSession().GameState.ConsumePendingItemTimeUpdate(guid, Environment.TickCount) is uint itemTimeSeconds)
                        GetSession().GameState.ArmItemTimeReemit(guid, itemTimeSeconds);
                }

                uint?[] gems = new uint?[ItemConst.MaxGemSockets];
                for (int i = 0; i < ItemConst.MaxGemSockets; i++)
                {
                    int slot = Enums.Classic.EnchantmentSlot.Sock1 + i;
                    if (updateData.ItemData.Enchantment[slot] != null && updateData.ItemData.Enchantment[slot]!.ID != null)
                    {
                        uint itemId = GameData.GetGemFromEnchantId((uint)updateData.ItemData.Enchantment[slot]!.ID!);
                        if (itemId != 0 || updateData.ItemData.Enchantment[slot]!.ID == 0)
                        {
                            gems[i] = itemId;
                            updateData.ItemData.HasGemsUpdate = true;
                        }
                    }
                }
                if (updateData.ItemData.HasGemsUpdate)
                    GetSession().GameState.SaveGemsForItem(guid, gems);
            }
            int ITEM_FIELD_PROPERTY_SEED = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_PROPERTY_SEED);
            if (ITEM_FIELD_PROPERTY_SEED >= 0 && updateMaskArray[ITEM_FIELD_PROPERTY_SEED])
            {
                updateData.ItemData.PropertySeed = updates[ITEM_FIELD_PROPERTY_SEED].UInt32Value;
            }
            int ITEM_FIELD_RANDOM_PROPERTIES_ID = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_RANDOM_PROPERTIES_ID);
            if (ITEM_FIELD_RANDOM_PROPERTIES_ID >= 0 && updateMaskArray[ITEM_FIELD_RANDOM_PROPERTIES_ID])
            {
                updateData.ItemData.RandomProperty = updates[ITEM_FIELD_RANDOM_PROPERTIES_ID].UInt32Value;
            }
            int ITEM_FIELD_DURABILITY = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_DURABILITY);
            if (ITEM_FIELD_DURABILITY >= 0 && updateMaskArray[ITEM_FIELD_DURABILITY])
            {
                updateData.ItemData.Durability = updates[ITEM_FIELD_DURABILITY].UInt32Value;
            }
            int ITEM_FIELD_MAXDURABILITY = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_MAXDURABILITY);
            if (ITEM_FIELD_MAXDURABILITY >= 0 && updateMaskArray[ITEM_FIELD_MAXDURABILITY])
            {
                updateData.ItemData.MaxDurability = updates[ITEM_FIELD_MAXDURABILITY].UInt32Value;
            }
        }

        // Container Fields
        if (objectType == ObjectType.Container)
        {
            int CONTAINER_FIELD_NUM_SLOTS = LegacyVersion.GetUpdateField(ContainerField.CONTAINER_FIELD_NUM_SLOTS);
            if (CONTAINER_FIELD_NUM_SLOTS >= 0 && updateMaskArray[CONTAINER_FIELD_NUM_SLOTS])
            {
                updateData.ContainerData.NumSlots = updates[CONTAINER_FIELD_NUM_SLOTS].UInt32Value;
            }
            int CONTAINER_FIELD_SLOT_1 = LegacyVersion.GetUpdateField(ContainerField.CONTAINER_FIELD_SLOT_1);
            if (CONTAINER_FIELD_SLOT_1 >= 0)
            {
                for (int i = 0; i < 36; i++)
                {
                    if (updateMaskArray[CONTAINER_FIELD_SLOT_1 + i * 2])
                    {
                        updateData.ContainerData.Slots[i] = GetGuidValue(updates, CONTAINER_FIELD_SLOT_1 + i * 2).To128(GetSession().GameState);
                    }
                }
            }
        }

        // Unit Fields
        if ((objectType == ObjectType.Unit) ||
            (objectType == ObjectType.Player) ||
            (objectType == ObjectType.ActivePlayer))
        {
            // JimsProxy (#382 PetInCombat charm strip): set when THIS update block changes a
            // player's player-charm state (apply or clear) — arms the charm-edge flags
            // re-sync below for blocks that carry no flags write of their own.
            bool charmEdgeThisBlock = false;

            int UNIT_FIELD_CHARM = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_CHARM);
            if (UNIT_FIELD_CHARM >= 0 && updateMaskArray[UNIT_FIELD_CHARM])
            {
                updateData.UnitData.Charm = GetGuidValue(updates, UnitField.UNIT_FIELD_CHARM).To128(GetSession().GameState);
            }
            int UNIT_FIELD_SUMMON = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_SUMMON);
            if (UNIT_FIELD_SUMMON >= 0 && updateMaskArray[UNIT_FIELD_SUMMON])
            {
                updateData.UnitData.Summon = GetGuidValue(updates, UnitField.UNIT_FIELD_SUMMON).To128(GetSession().GameState);
            }
            int UNIT_FIELD_CHARMEDBY = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_CHARMEDBY);
            if (UNIT_FIELD_CHARMEDBY >= 0 && updateMaskArray[UNIT_FIELD_CHARMEDBY])
            {
WowGuid128 charmedBy = GetGuidValue(updates, UnitField.UNIT_FIELD_CHARMEDBY).To128(GetSession().GameState);
                updateData.UnitData.CharmedBy = charmedBy;

                // JimsProxy (#382 PetInCombat charm strip): all-perspective tracking (no
                // self/charmer exclusion — the victim's own client drops too, and the
                // charm+0x800 hybrid is wrong from every viewpoint). NPC charmers
                // (Lucifron's Dominate Mind et al.) are excluded by the predicate:
                // long-stable raid content stays untouched.
                var gameState = GetSession().GameState;
                if (IsPlayerCharmedByPlayer(guid, charmedBy))
                {
                    if (gameState.PlayerCharmedByPlayer.Add(guid))
                    {
                        charmEdgeThisBlock = true;
                        Log.Event("charm.petincombat.strip_armed", new
                        {
                            guid_low = guid.GetCounter(),
                            charmed_by_low = charmedBy.GetCounter(),
                        });
                    }
                }
                else if (gameState.PlayerCharmedByPlayer.Remove(guid))
                {
                    charmEdgeThisBlock = true;
                    Log.Event("charm.petincombat.strip_disarmed", new
                    {
                        guid_low = guid.GetCounter(),
                    });
                }
            }
            else if (isCreate)
            {
                // A create block without CHARMEDBY means the unit is not charmed — drop any
                // stale strip entry from a charm that ended while the unit was out of range.
                // (Creates always carry flags, so the normal forwarding below restores the
                // un-stripped value in this block.)
                GetSession().GameState.PlayerCharmedByPlayer.Remove(guid);
            }
            int UNIT_FIELD_SUMMONEDBY = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_SUMMONEDBY);
            if (UNIT_FIELD_SUMMONEDBY >= 0 && updateMaskArray[UNIT_FIELD_SUMMONEDBY])
            {
                updateData.UnitData.SummonedBy = GetGuidValue(updates, UnitField.UNIT_FIELD_SUMMONEDBY).To128(GetSession().GameState);
            }
            int UNIT_FIELD_CREATEDBY = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_CREATEDBY);
            if (UNIT_FIELD_CREATEDBY >= 0 && updateMaskArray[UNIT_FIELD_CREATEDBY])
            {
                updateData.UnitData.CreatedBy = GetGuidValue(updates, UnitField.UNIT_FIELD_CREATEDBY).To128(GetSession().GameState);
            }
            int UNIT_FIELD_TARGET = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_TARGET);
            if (UNIT_FIELD_TARGET >= 0 && updateMaskArray[UNIT_FIELD_TARGET])
            {
                WowGuid128 newTarget = GetGuidValue(updates, UnitField.UNIT_FIELD_TARGET).To128(GetSession().GameState);
                updateData.UnitData.Target = newTarget;
                // JimsProxy (observed-bow retract): a latched shooter that retargets or drops its target has ended the prior series — lower its bow (a still-firing retarget self-heals on the next shot's START).
                RetractObservedShooterOnTargetChange(guid, newTarget);
            }
            int UNIT_FIELD_CHANNEL_OBJECT = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_CHANNEL_OBJECT);
            if (UNIT_FIELD_CHANNEL_OBJECT >= 0 && updateMaskArray[UNIT_FIELD_CHANNEL_OBJECT])
            {
                updateData.UnitData.ChannelObject = GetGuidValue(updates, UnitField.UNIT_FIELD_CHANNEL_OBJECT).To128(GetSession().GameState);
            }
            int UNIT_FIELD_HEALTH = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_HEALTH);
            bool healthUpdated = UNIT_FIELD_HEALTH >= 0 && updateMaskArray[UNIT_FIELD_HEALTH];
            if (healthUpdated)
            {
                updateData.UnitData.Health = updates[UNIT_FIELD_HEALTH].Int32Value;
            }
            int UNIT_FIELD_MAXHEALTH = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MAXHEALTH);
            bool maxHealthUpdated = UNIT_FIELD_MAXHEALTH >= 0 && updateMaskArray[UNIT_FIELD_MAXHEALTH];
            if (maxHealthUpdated)
            {
                updateData.UnitData.MaxHealth = updates[UNIT_FIELD_MAXHEALTH].Int32Value;
            }
            // JimsProxy: feed our HP cache so SpellHandler.HandleSpellHealLog can compute
            // overhealing on 1.12 servers (which don't carry it on the wire). The server
            // is authoritative — every push here resets any drift accumulated by our
            // post-heal optimistic updates.
            if (healthUpdated || maxHealthUpdated)
            {
                var cache = GetSession().GameState.UnitHealthCache;
                cache.AddOrUpdate(guid,
                    _ => (
                        healthUpdated ? updates[UNIT_FIELD_HEALTH].Int32Value : 0,
                        maxHealthUpdated ? updates[UNIT_FIELD_MAXHEALTH].Int32Value : 0),
                    (_, existing) => (
                        healthUpdated ? updates[UNIT_FIELD_HEALTH].Int32Value : existing.Hp,
                        maxHealthUpdated ? updates[UNIT_FIELD_MAXHEALTH].Int32Value : existing.MaxHp));
            }
            // JimsProxy (observed-bow retract): health hitting 0 is a terminal stop edge — retract any observed shooter aimed at this unit, plus the unit itself if it was a shooter (fallback for deaths PARTY_KILL_LOG doesn't cover: DoTs, non-party kills, environment).
            if (healthUpdated && updates[UNIT_FIELD_HEALTH].Int32Value <= 0)
                RetractObservedShootersOnUnitDeath(guid);
            // MIRASU (mc-rune-dousing): track MC rune-boss life edges off creature health (creates carry health too).
            if (healthUpdated && guid.GetHighType() == HighGuidType.Creature && McRuneEntryByBossEntry.ContainsKey(guid.GetEntry()))
                UpdateMcBossLifeState(guid.GetEntry(), updates[UNIT_FIELD_HEALTH].Int32Value > 0);
            int UNIT_FIELD_LEVEL = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_LEVEL);
            if (UNIT_FIELD_LEVEL >= 0 && updateMaskArray[UNIT_FIELD_LEVEL])
            {
                updateData.UnitData.Level = updates[UNIT_FIELD_LEVEL].Int32Value;
                if (guid == GetSession().GameState.CurrentPlayerGuid)
                    GetSession().GameState.CurrentPlayerLevel = (byte)updates[UNIT_FIELD_LEVEL].Int32Value;
            }
            int UNIT_FIELD_FACTIONTEMPLATE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_FACTIONTEMPLATE);
            if (UNIT_FIELD_FACTIONTEMPLATE >= 0 && updateMaskArray[UNIT_FIELD_FACTIONTEMPLATE])
            {
                updateData.UnitData.FactionTemplate = updates[UNIT_FIELD_FACTIONTEMPLATE].Int32Value;
            }

            int UNIT_FIELD_BYTES_0 = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_BYTES_0);
            if (UNIT_FIELD_BYTES_0 >= 0 && updateMaskArray[UNIT_FIELD_BYTES_0])
            {
                updateData.UnitData.RaceId = (byte)(updates[UNIT_FIELD_BYTES_0].UInt32Value & 0xFF);
                updateData.UnitData.ClassId = (byte)((updates[UNIT_FIELD_BYTES_0].UInt32Value >> 8) & 0xFF);
                updateData.UnitData.SexId = (byte)((updates[UNIT_FIELD_BYTES_0].UInt32Value >> 16) & 0xFF);
                updateData.UnitData.DisplayPower = (byte)((updates[UNIT_FIELD_BYTES_0].UInt32Value >> 24) & 0xFF);
                if (guid == GetSession().GameState.CurrentPlayerGuid)
                    GetSession().GameState.CurrentPlayerClass = (byte)((updates[UNIT_FIELD_BYTES_0].UInt32Value >> 8) & 0xFF);

                if (guid.GetHighType() == HighGuidType.Pet && updateData.UnitData.DisplayPower == (uint)PowerType.Focus)
                    GetSession().GameState.HunterPetGuids.Add(guid);

                // Pet ClassId fallback: Vanilla Kronos sends ClassId=0 (or an invalid
                // value outside 1..MAX_CLASSES) for pets. The 1.14 client's
                // PetPaperDollFrame_SetStats does
                //   classFileName = select(2, UnitClass("pet"))   → nil
                //   classStatText = _G[strupper(classFileName)..] → strupper(nil) ERROR
                // killing the paper-doll frame with "bad argument #1 to 'strupper'".
                // Clamp to 1 (Warrior) — guaranteed to resolve to a real class file name.
                // Modern servers (3.0+) send a valid pet class so this only fires on legacy.
                var currentPetGuid = GetSession().GameState.CurrentPetGuid;
                bool isPetUnit = guid.GetHighType() == HighGuidType.Pet
                                 || (!currentPetGuid.IsEmpty() && guid == currentPetGuid)
                                 || GetSession().GameState.HunterPetGuids.Contains(guid);
                byte rawClassId = (byte)((updates[UNIT_FIELD_BYTES_0].UInt32Value >> 8) & 0xFF);
                if (isPetUnit)
                {
                    Log.Event("pet.bytes0.observed", new
                    {
                        guid = guid.ToString(),
                        high_type = guid.GetHighType().ToString(),
                        bytes0_raw = updates[UNIT_FIELD_BYTES_0].UInt32Value,
                        race_id = updateData.UnitData.RaceId,
                        class_id = rawClassId,
                        sex_id = updateData.UnitData.SexId,
                        display_power = updateData.UnitData.DisplayPower,
                    });
                }
                if (isPetUnit && (rawClassId < 1 || rawClassId > 12))
                {
                    Log.Event("pet.class_id.fallback", new
                    {
                        guid = guid.ToString(),
                        original_class_id = rawClassId,
                        defaulted_to = 1,
                        race_id = updateData.UnitData.RaceId,
                        display_power = updateData.UnitData.DisplayPower,
                    });
                    updateData.UnitData.ClassId = 1; // Warrior — guaranteed non-nil class file name
                }

                if (objectType == ObjectType.Unit)
                    GetSession().GameState.StoreCreatureClass(guid.GetEntry(), (Class)updateData.UnitData.ClassId);
                else
                {
                    updateData.PlayerData.ArenaFaction = (byte)(GameData.IsAllianceRace((Race)updateData.UnitData.RaceId) ? 1 : 0);

                    // JimsProxy (class on sight): remember a player's race, class and sex from
                    // seeing them. Until now the player cache learned these only from a name query
                    // (also who, guild and arena rosters), and the client asks for a name only when
                    // it does not already hold it from an earlier login. A group list carries no
                    // class either, so a party member could stand in view all session with no
                    // class on record: the HealComm bridge then took a shaman for a priest.
                    if (guid.IsPlayer() && rawClassId >= (byte)Class.Warrior && rawClassId <= (byte)Class.Druid)
                    {
                        GetSession().GameState.UpdatePlayerCache(guid, new PlayerCache
                        {
                            RaceId = (Race)updateData.UnitData.RaceId,
                            ClassId = (Class)rawClassId,
                            SexId = updateData.UnitData.SexId <= (byte)Gender.Female ? (Gender)updateData.UnitData.SexId : Gender.None,
                        });
                    }
                }
            }

            int UNIT_FIELD_POWER1 = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_POWER1);
            if (UNIT_FIELD_POWER1 >= 0)
            {
                for (int i = 0; i < LegacyVersion.GetPowersCount(); i++)
                {
                    if (updateMaskArray[UNIT_FIELD_POWER1 + i])
                    {
                        if (powerUpdate != null &&
                           (guid == GetSession().GameState.CurrentPlayerGuid || guid == GetSession().GameState.CurrentPetGuid))
                            powerUpdate.Powers.Add(new PowerUpdatePower(updates[UNIT_FIELD_POWER1 + i].Int32Value, (byte)i));

                        sbyte powerSlot;
                        if (GetSession().GameState.HunterPetGuids.Contains(guid))
                            powerSlot = ClassPowerTypes.GetPowerSlotForPet((PowerType)i);
                        else
                        {
                            Class classId;
                            if (updateData.UnitData.ClassId != null)
                                classId = (Class)updateData.UnitData.ClassId;
                            else
                                classId = GetSession().GameState.GetUnitClass(guid.To128(GetSession().GameState));
                            powerSlot = ClassPowerTypes.GetPowerSlotForClass(classId, (PowerType)i);
                        }
                            
                        if (powerSlot >= 0)
                            updateData.UnitData.Power[powerSlot] = updates[UNIT_FIELD_POWER1 + i].Int32Value;
                    }
                }
            }
            int UNIT_FIELD_MAXPOWER1 = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MAXPOWER1);
            if (UNIT_FIELD_MAXPOWER1 >= 0)
            {
                for (int i = 0; i < LegacyVersion.GetPowersCount(); i++)
                {
                    if (updateMaskArray[UNIT_FIELD_MAXPOWER1 + i])
                    {
                        Class classId;
                        if (updateData.UnitData.ClassId != null)
                            classId = (Class)updateData.UnitData.ClassId;
                        else
                            classId = GetSession().GameState.GetUnitClass(guid.To128(GetSession().GameState));

                        sbyte powerSlot;
                        if (GetSession().GameState.HunterPetGuids.Contains(guid))
                            powerSlot = ClassPowerTypes.GetPowerSlotForPet((PowerType)i);
                        else
                            powerSlot = ClassPowerTypes.GetPowerSlotForClass(classId, (PowerType)i);

                        if (powerSlot >= 0)
                            updateData.UnitData.MaxPower[powerSlot] = updates[UNIT_FIELD_MAXPOWER1 + i].Int32Value;

                        if (i == (byte)PowerType.Energy)
                        {
                            powerSlot = ClassPowerTypes.GetPowerSlotForClass(classId, PowerType.ComboPoints);
                            if (powerSlot >= 0)
                                updateData.UnitData.MaxPower[powerSlot] = 5;
                        }
                    }
                }
            }
            int UNIT_VIRTUAL_ITEM_SLOT_DISPLAY = LegacyVersion.GetUpdateField(UnitField.UNIT_VIRTUAL_ITEM_SLOT_DISPLAY);
            if (UNIT_VIRTUAL_ITEM_SLOT_DISPLAY >= 0)
            {
                for (int i = 0; i < 3; i++)
                {
                    if (updateMaskArray[UNIT_VIRTUAL_ITEM_SLOT_DISPLAY + i])
                    {
                        uint itemDisplayId = updates[UNIT_VIRTUAL_ITEM_SLOT_DISPLAY + i].UInt32Value;
                        uint itemId = GameData.GetItemIdWithDisplayId(itemDisplayId);
                        if (itemId != 0)
                        {
                            updateData.UnitData.VirtualItems[i] = new VisibleItem((int)itemId, 0, 0);
                        }
                    }
                }
            }
            int UNIT_VIRTUAL_ITEM_SLOT_ID = LegacyVersion.GetUpdateField(UnitField.UNIT_VIRTUAL_ITEM_SLOT_ID);
            if (UNIT_VIRTUAL_ITEM_SLOT_ID >= 0)
            {
                for (int i = 0; i < 3; i++)
                {
                    if (updateMaskArray[UNIT_VIRTUAL_ITEM_SLOT_ID + i])
                    {
                        updateData.UnitData.VirtualItems[i] = new VisibleItem(updates[UNIT_VIRTUAL_ITEM_SLOT_ID + i].Int32Value, 0, 0);
                    }
                }
            }
            int UNIT_FIELD_FLAGS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_FLAGS);
            if (UNIT_FIELD_FLAGS >= 0 && updateMaskArray[UNIT_FIELD_FLAGS])
            {
                if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                {
                    UnitFlagsVanilla vanillaFlags = (UnitFlagsVanilla)updates[UNIT_FIELD_FLAGS].UInt32Value;
                    updateData.UnitData.Flags = (uint)(vanillaFlags.CastFlags<UnitFlags>());

                    if (vanillaFlags.HasAnyFlag(UnitFlagsVanilla.PetRename))
                    {
                        if (updateData.UnitData.PetFlags == null)
                            updateData.UnitData.PetFlags = (byte)PetFlags.CanBeRenamed;
                        else
                            updateData.UnitData.PetFlags = (byte)(updateData.UnitData.PetFlags.Value | (byte)PetFlags.CanBeRenamed);
                    }
                    if (vanillaFlags.HasAnyFlag(UnitFlagsVanilla.PetAbandon))
                    {
                        if (updateData.UnitData.PetFlags == null)
                            updateData.UnitData.PetFlags = (byte)PetFlags.CanBeAbandoned;
                        else
                            updateData.UnitData.PetFlags = (byte)(updateData.UnitData.PetFlags.Value | (byte)PetFlags.CanBeAbandoned);
                    }
                }
                else
                {
                    updateData.UnitData.Flags = updates[UNIT_FIELD_FLAGS].UInt32Value;
                }

                // MIRASU (swim animation 2026-05-23): vmangos source confirms
                // UNIT_FLAG_USE_SWIM_ANIMATION (0x00008000, = UnitFlags.CanSwim)
                // is THE bit that tells the client to play swim anim — the comment
                // reads "Without it units walk on the sea floor instead of swimming."
                // Twinstar / some vanilla servers don't set CREATURE_STATIC_FLAG_CAN_SWIM
                // on aquatic creatures (Rotgrip, Desolace naga), so this bit never
                // reaches the modern client and the mob ground-walks underwater.
                // When we've registered the mob as swimming via MovementFlag.Swimming,
                // force the bit on so the client picks the swim animation.
                if (Session.GameState.KnownSwimmingMobs.Contains(guid))
                    updateData.UnitData.Flags |= (uint)UnitFlags.CanSwim;

// JimsProxy (#382 PetInCombat charm strip): cache the RAW server flags for
                // players (never the stripped presentation — the charm-edge re-sync below
                // needs the server truth to strip from and restore from), then remove the
                // vanilla-only charm+0x800 hybrid from the forwarded value while the unit
                // is player-charmed. See Charm382StripPetInCombat in Settings for rationale.
                if (guid.IsPlayer())
                    Session.GameState.LastKnownPlayerUnitFlags[guid] = updates[UNIT_FIELD_FLAGS].UInt32Value;
                updateData.UnitData.Flags = ApplyPetInCombatCharmStrip(updateData.UnitData.Flags.Value,
                    Settings.Charm382StripPetInCombat,
                    Session.GameState.PlayerCharmedByPlayer.Contains(guid));

                // Here because of this bullshit in cmangos:
                // https://github.com/cmangos/mangos-tbc/blob/fd093b33071b546545cc5973608304bccc5a041b/src/game/Entities/Object.cpp#L544
                if (updateData.UnitData.Flags.HasAnyFlag(UnitFlags.ServerControlled) && isCreate &&
                    guid == GetSession().GameState.CurrentPlayerGuid && updateData.CreateData.MoveSpline == null)
                    updateData.UnitData.Flags &= ~(uint)UnitFlags.ServerControlled;

                if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V3_0_2_9056) &&
                    updateData.UnitData.PvpFlags == null)
                    updateData.UnitData.PvpFlags = ReadPvPFlags(guid, updates);

                // JimsProxy (threat-wipe-on-combat-drop): vanilla / Kronos never emit SMSG_CANCEL_COMBAT and never
                // emit a per-mob "threat ended" packet, so a unit that drops combat (death, evade, flee, Feign Death,
                // Vanish, fight end) kept its stale threat list — a mob the player died to bled into the next
                // engagement, and a raider's FD/death never cleared their bar. Feed every unit's UNIT_FLAG_IN_COMBAT
                // bit to the tracker; it removes just that threater (or clears the mob, if it evaded) on the
                // set->clear edge. Done for ALL units, not only the local player, so groupmate FD/death is handled too.
                GetSession().ThreatTracker.OnUnitCombatStateObserved(
                    guid, (updates[UNIT_FIELD_FLAGS].UInt32Value & (uint)UnitFlagsVanilla.InCombat) != 0);

                // JimsProxy (stuck-logout-stun): adjudication breadcrumb — after a detection,
                // the first self flags write WITHOUT the stunned bit is the server curing the
                // artificial stun (canonically in response to our synthesized CMSG_LOGOUT_CANCEL).
                // Also retires the raw CAST_RESULT capture in HandleCastFailed.
                if (!isCreate && GetSession().GameState.StuckStunDetectedThisLogin &&
                    guid == GetSession().GameState.CurrentPlayerGuid &&
                    (updates[UNIT_FIELD_FLAGS].UInt32Value & (uint)UnitFlagsVanilla.Stunned) == 0)
                {
                    GetSession().GameState.StuckStunDetectedThisLogin = false;
                    Log.Event("login.stuck_stun.cleared_by_server", new
                    {
                        raw_unit_flags = updates[UNIT_FIELD_FLAGS].UInt32Value,
                    });
                }
            }
            else if (ShouldSynthPetInCombatFlagsResync(Settings.Charm382StripPetInCombat,
                charmEdgeThisBlock,
                flagsInUpdateMask: false,
                cachedRawHasPetInCombat: GetSession().GameState.LastKnownPlayerUnitFlags.TryGetValue(guid, out uint lastRawUnitFlags) &&
                    (lastRawUnitFlags & (uint)UnitFlagsVanilla.PetInCombat) != 0))
            {
                // JimsProxy (#382, pre-charmed-pet-owner corner): this block flipped the
                // unit's player-charm state but carried NO flags write (real pattern — a
                // charm apply can be CHARMEDBY+faction only), and the client's held flags
                // include PET_IN_COMBAT (e.g. a warlock whose pet was fighting before the
                // cap landed). Re-send the last-known flags so the held state never combines
                // charm + 0x800: stripped while the charm is tracked (apply edge), restored
                // verbatim once it isn't (clear edge). Same name-map as the real path.
                uint synthFlags = (uint)((UnitFlagsVanilla)lastRawUnitFlags).CastFlags<UnitFlags>();
                synthFlags = ApplyPetInCombatCharmStrip(synthFlags,
                    Settings.Charm382StripPetInCombat,
                    Session.GameState.PlayerCharmedByPlayer.Contains(guid));
                updateData.UnitData.Flags = synthFlags;
                Log.Event("charm.petincombat.flags_resynced", new
                {
                    guid_low = guid.GetCounter(),
                    raw_flags = lastRawUnitFlags,
                    synth_flags = synthFlags,
                });
            }
            int UNIT_FIELD_FLAGS_2 = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_FLAGS_2);
            if (UNIT_FIELD_FLAGS_2 >= 0 && updateMaskArray[UNIT_FIELD_FLAGS_2])
            {
                updateData.UnitData.Flags2 = updates[UNIT_FIELD_FLAGS_2].UInt32Value;
            }
            int UNIT_FIELD_AURASTATE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURASTATE);
            if (UNIT_FIELD_AURASTATE >= 0 && updateMaskArray[UNIT_FIELD_AURASTATE])
            {
                updateData.UnitData.AuraState = updates[UNIT_FIELD_AURASTATE].UInt32Value;
            }
            int UNIT_FIELD_BASEATTACKTIME = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_BASEATTACKTIME);
            if (UNIT_FIELD_BASEATTACKTIME >= 0)
            {
                bool isLocalPlayer = guid == GetSession().GameState.CurrentPlayerGuid;
                for (int i = 0; i < 2; i++)
                {
                    if (!updateMaskArray[UNIT_FIELD_BASEATTACKTIME + i])
                        continue;

                    uint raw = updates[UNIT_FIELD_BASEATTACKTIME + i].UInt32Value;

                    // JimsProxy (#320): for the local player, defer mid-swing speed changes
                    // until the next SMSG_ATTACKER_STATE_UPDATE flushes them. See the comment
                    // on LastSentBaseAttackTime in GlobalSessionData for full rationale — the
                    // vanilla server doesn't recalculate m_attackTimer mid-swing, so the
                    // BASEATTACKTIME field changing immediately while the in-flight swing
                    // finishes at the OLD cadence breaks swing-timer addons' rescale math.
                    bool deferred = false;
                    if (isLocalPlayer && raw > 0)
                    {
                        var state = GetSession().GameState;
                        uint lastSent = state.LastSentBaseAttackTime[i];
                        long lastSwingMs = state.LastAttackerStateUpdateMs[i];
                        long nowMs = Environment.TickCount64;
                        // Defer only when the player is actively in an attack cycle. If they
                        // /stopattacked mid-swing then cast SnD before combat times out, we
                        // want the haste change to surface immediately rather than hang
                        // until SMSG_CANCEL_COMBAT — they're not visibly swinging, so the
                        // addon's "rescale on speed change" math can't go wrong.
                        bool isAttacking = state.CurrentAttackTarget != default;
                        bool inFlight = isAttacking &&
                                        lastSent > 0 && lastSwingMs > 0 &&
                                        (nowMs - lastSwingMs) < lastSent;

                        if (inFlight && raw != lastSent)
                        {
                            state.PendingBaseAttackTime[i] = raw;
                            state.HasPendingBaseAttackTime[i] = true;
                            updateData.UnitData.AttackRoundBaseTime[i] = lastSent;
                            deferred = true;
                        }
                        else
                        {
                            state.LastSentBaseAttackTime[i] = raw;
                            state.HasPendingBaseAttackTime[i] = false;
                        }
                    }

                    if (!deferred)
                        updateData.UnitData.AttackRoundBaseTime[i] = raw;
                }
            }
            int UNIT_FIELD_RANGEDATTACKTIME = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_RANGEDATTACKTIME);
            if (UNIT_FIELD_RANGEDATTACKTIME >= 0 && updateMaskArray[UNIT_FIELD_RANGEDATTACKTIME])
            {
                uint rangedAttackTime = updates[UNIT_FIELD_RANGEDATTACKTIME].UInt32Value;
                updateData.UnitData.RangedAttackRoundBaseTime = rangedAttackTime;

                // JimsProxy: keep the hasted base so UnitRangedDamage (paperdoll/swing-timer addons) reads the real speed; Classic Era ignores ModRangedHaste for that API, so send ModRangedHaste = resting/current only to scale the bow-draw animation.
                if (rangedAttackTime > 0)
                {
                    WowGuid128 rangedUnitGuid = guid.To128(GetSession().GameState);
                    uint restingRangedAttackTime = GetSession().GameState.RestingRangedAttackTime.AddOrUpdate(
                        rangedUnitGuid, rangedAttackTime,
                        (_, prev) => Math.Max(prev, rangedAttackTime));
                    float modRangedHaste = (float)restingRangedAttackTime / rangedAttackTime;
                    updateData.UnitData.ModRangedHaste = modRangedHaste;
                    if (modRangedHaste > 1.0f)
                        Log.Event("ranged.haste.synth", new
                        {
                            guid = rangedUnitGuid.ToString(),
                            resting_ms = restingRangedAttackTime,
                            current_ms = rangedAttackTime,
                            mod_ranged_haste = modRangedHaste,
                        });
                }
            }
            int UNIT_FIELD_BOUNDINGRADIUS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_BOUNDINGRADIUS);
            if (UNIT_FIELD_BOUNDINGRADIUS >= 0 && updateMaskArray[UNIT_FIELD_BOUNDINGRADIUS])
            {
                updateData.UnitData.BoundingRadius = updates[UNIT_FIELD_BOUNDINGRADIUS].FloatValue;
            }
            int UNIT_FIELD_COMBATREACH = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_COMBATREACH);
            if (UNIT_FIELD_COMBATREACH >= 0 && updateMaskArray[UNIT_FIELD_COMBATREACH])
            {
                updateData.UnitData.CombatReach = updates[UNIT_FIELD_COMBATREACH].FloatValue;
            }
            int UNIT_FIELD_DISPLAYID = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_DISPLAYID);
            if (UNIT_FIELD_DISPLAYID >= 0 && updateMaskArray[UNIT_FIELD_DISPLAYID])
            {
                updateData.UnitData.DisplayID = updates[UNIT_FIELD_DISPLAYID].Int32Value;
            }
            int UNIT_FIELD_NATIVEDISPLAYID = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_NATIVEDISPLAYID);
            if (UNIT_FIELD_NATIVEDISPLAYID >= 0 && updateMaskArray[UNIT_FIELD_NATIVEDISPLAYID])
            {
                updateData.UnitData.NativeDisplayID = updates[UNIT_FIELD_NATIVEDISPLAYID].Int32Value;
            }
            int UNIT_FIELD_MOUNTDISPLAYID = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MOUNTDISPLAYID);
            // JimsProxy (#417 symptom 2): for another player, the same mount again after the player came
            // back into view unmounted is held back from this update and sent after it, preceded by a 0
            // (MountCacheResetTracker). Every update, mounted or not, is tracked, creates included.
            bool holdMountForCacheReset = false;
            if (UNIT_FIELD_MOUNTDISPLAYID >= 0 && Framework.Settings.MountCacheResetSynth &&
                objectType == ObjectType.Player && guid != Session.GameState.CurrentPlayerGuid)
            {
                bool mountInBlock = updateMaskArray[UNIT_FIELD_MOUNTDISPLAYID];
                int mountValue = mountInBlock ? updates[UNIT_FIELD_MOUNTDISPLAYID].Int32Value : 0;
                holdMountForCacheReset = Session.GameState.MountCacheResets.OnUpdate(guid, isCreate, mountInBlock, mountValue);
            }
            if (UNIT_FIELD_MOUNTDISPLAYID >= 0 && updateMaskArray[UNIT_FIELD_MOUNTDISPLAYID])
            {
                // JimsProxy (mount-and-quest-diagnostics): log mount display transitions so
                // open bugs like the Aean Swiftriver Outrunner cat-mount persistence (cat
                // doesn't dismount on rider aggro) can be triaged from a single JSONL
                // bundle. Reads cached old value before overwriting; flags transitions as
                // mounted (0→non-zero), dismounted (non-zero→0), or swapped (non-zero→
                // different non-zero). Vanilla's cmangos `m_dismountOnAggro` is observed
                // wire-side as a values update writing MOUNTDISPLAYID = 0 on the rider.
                int oldMountDisplayId = Session.GameState.GetLegacyFieldValueInt32(guid, UnitField.UNIT_FIELD_MOUNTDISPLAYID);
                int newMountDisplayId = updates[UNIT_FIELD_MOUNTDISPLAYID].Int32Value;
                updateData.UnitData.MountDisplayID = newMountDisplayId;
                if (holdMountForCacheReset)
                {
                    updateData.UnitData.MountDisplayID = null;
                    _pendingMountCacheResets.Add((guid, newMountDisplayId));
                }

                if (oldMountDisplayId != newMountDisplayId)
                {
                    // Per jim's PR #117 review: fires per UNIT update with mount-id field
                    // present, hot in populated areas. Gated behind DebugOutput.
                    if (Framework.Settings.DebugOutput)
                    {
                        string transition = (oldMountDisplayId == 0 && newMountDisplayId != 0) ? "mounted"
                                          : (oldMountDisplayId != 0 && newMountDisplayId == 0) ? "dismounted"
                                          : "swapped";
                        Log.Event("unit.mount.changed", new
                        {
                            guid = guid.ToString(),
                            entry = updateData.ObjectData.EntryID,
                            old_mount_display_id = oldMountDisplayId,
                            new_mount_display_id = newMountDisplayId,
                            transition = transition,
                            is_create = isCreate,
                        });
                    }
                }
            }
            if (ShouldClearMountDisplayOnDeadNonPlayerUnit(guid, objectType, updateData, updates, UNIT_FIELD_MOUNTDISPLAYID))
            {
                updateData.UnitData.MountDisplayID = 0;
                if (UNIT_FIELD_MOUNTDISPLAYID >= 0)
                    updates[UNIT_FIELD_MOUNTDISPLAYID] = new UpdateField(0);
            }
            int UNIT_FIELD_MINDAMAGE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MINDAMAGE);
            if (UNIT_FIELD_MINDAMAGE >= 0 && updateMaskArray[UNIT_FIELD_MINDAMAGE])
            {
                updateData.UnitData.MinDamage = updates[UNIT_FIELD_MINDAMAGE].FloatValue;
            }
            int UNIT_FIELD_MAXDAMAGE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MAXDAMAGE);
            if (UNIT_FIELD_MAXDAMAGE >= 0 && updateMaskArray[UNIT_FIELD_MAXDAMAGE])
            {
                updateData.UnitData.MaxDamage = updates[UNIT_FIELD_MAXDAMAGE].FloatValue;
            }
            int UNIT_FIELD_MINOFFHANDDAMAGE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MINOFFHANDDAMAGE);
            if (UNIT_FIELD_MINOFFHANDDAMAGE >= 0 && updateMaskArray[UNIT_FIELD_MINOFFHANDDAMAGE])
            {
                updateData.UnitData.MinOffHandDamage = updates[UNIT_FIELD_MINOFFHANDDAMAGE].FloatValue;
            }
            int UNIT_FIELD_MAXOFFHANDDAMAGE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MAXOFFHANDDAMAGE);
            if (UNIT_FIELD_MAXOFFHANDDAMAGE >= 0 && updateMaskArray[UNIT_FIELD_MAXOFFHANDDAMAGE])
            {
                updateData.UnitData.MaxOffHandDamage = updates[UNIT_FIELD_MAXOFFHANDDAMAGE].FloatValue;
            }
            int UNIT_FIELD_BYTES_1 = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_BYTES_1);
            if (UNIT_FIELD_BYTES_1 >= 0 && updateMaskArray[UNIT_FIELD_BYTES_1])
            {
                updateData.UnitData.StandState = (byte)(updates[UNIT_FIELD_BYTES_1].UInt32Value & 0xFF);

                byte petLoyaltyIndex = (byte)((updates[UNIT_FIELD_BYTES_1].UInt32Value >> 8) & 0xFF);
                if (petLoyaltyIndex != 238)
                    updateData.UnitData.PetLoyaltyIndex = petLoyaltyIndex;

                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_4_0_8089))
                {
                    updateData.UnitData.VisFlags = (byte)((updates[UNIT_FIELD_BYTES_1].UInt32Value >> 16) & 0xFF);
                    updateData.UnitData.AnimTier = (byte)((updates[UNIT_FIELD_BYTES_1].UInt32Value >> 24) & 0xFF);
                }
                else
                {
                    updateData.UnitData.ShapeshiftForm = (byte)((updates[UNIT_FIELD_BYTES_1].UInt32Value >> 16) & 0xFF);
                    updateData.UnitData.VisFlags = (byte)((updates[UNIT_FIELD_BYTES_1].UInt32Value >> 24) & 0xFF);
                }
                // Hovering mobs need AnimTier=Hover(2) on the modern client, otherwise
                // the unit's anim falls back to Ground when not actively splined and
                // basketball-bounces between flight legs. Vanilla doesn't carry AnimTier
                // in BYTES_1, so we synthesize it from either UNIT_FIELD_HOVERHEIGHT (when
                // the core sets it) or the KnownHoveringMobs registry (seeded from
                // SplineFlagVanilla.Flying / MovementFlagVanilla.FixedZ).
                float hoverHeight = 0.0f;
                int hoverField = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_HOVERHEIGHT);
                if (hoverField >= 0 && updateMaskArray[hoverField])
                    hoverHeight = updates[hoverField].FloatValue;
                else
                    hoverHeight = Session.GameState.GetLegacyFieldValueFloat(guid, UnitField.UNIT_FIELD_HOVERHEIGHT);

                bool isHovering = hoverHeight > 0.0f || Session.GameState.KnownHoveringMobs.Contains(guid);
                if (isHovering)
                {
                    updateData.UnitData.AnimTier = 2;
                    if (hoverHeight > 0.0f)
                        updateData.UnitData.HoverHeight = hoverHeight;
                }
                // MIRASU (swim-mob basketball-bounce 2026-05-23): mirror the hover synth —
                // when we've registered this mob as swimming (MovementFlag.Swimming on
                // its MovementInfo), set AnimTier=Swim so the modern client plays the
                // swim animation and stops ground-snapping the unit.
                else if (Session.GameState.KnownSwimmingMobs.Contains(guid))
                {
                    updateData.UnitData.AnimTier = 1; // AnimTier.Swim
                }
                // MIRASU (onyxia-landed-still-hovering): vanilla never carries AnimTier, so repaint Ground(0) once no registry matches — else the client's cached Hover(2) survives landing.
                else if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_4_0_8089))
                {
                    updateData.UnitData.AnimTier = 0;
                }
            }
            int UNIT_FIELD_PETNUMBER = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_PETNUMBER);
            if (UNIT_FIELD_PETNUMBER >= 0 && updateMaskArray[UNIT_FIELD_PETNUMBER])
            {
                updateData.UnitData.PetNumber = updates[UNIT_FIELD_PETNUMBER].UInt32Value;
                if (guid.GetHighType() == HighGuidType.Pet && updateData.UnitData.PetNumber != 0)
                    GetSession().GameState.CachedPetNumbers[(uint)updateData.UnitData.PetNumber] = guid;
            }
            int UNIT_FIELD_PET_NAME_TIMESTAMP = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_PET_NAME_TIMESTAMP);
            if (UNIT_FIELD_PET_NAME_TIMESTAMP >= 0 && updateMaskArray[UNIT_FIELD_PET_NAME_TIMESTAMP])
            {
                updateData.UnitData.PetNameTimestamp = updates[UNIT_FIELD_PET_NAME_TIMESTAMP].UInt32Value;
            }
            int UNIT_FIELD_PETEXPERIENCE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_PETEXPERIENCE);
            if (UNIT_FIELD_PETEXPERIENCE >= 0 && updateMaskArray[UNIT_FIELD_PETEXPERIENCE])
            {
                updateData.UnitData.PetExperience = updates[UNIT_FIELD_PETEXPERIENCE].UInt32Value;
            }
            int UNIT_FIELD_PETNEXTLEVELEXP = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_PETNEXTLEVELEXP);
            if (UNIT_FIELD_PETNEXTLEVELEXP >= 0 && updateMaskArray[UNIT_FIELD_PETNEXTLEVELEXP])
            {
                updateData.UnitData.PetNextLevelExperience = updates[UNIT_FIELD_PETNEXTLEVELEXP].UInt32Value;
            }
            int UNIT_DYNAMIC_FLAGS = LegacyVersion.GetUpdateField(UnitField.UNIT_DYNAMIC_FLAGS);
            if (UNIT_DYNAMIC_FLAGS >= 0 && updateMaskArray[UNIT_DYNAMIC_FLAGS])
            {
                // JimsProxy (mount-and-quest-diagnostics): log dynamic-flag transitions —
                // these carry quest-relevant state (Lootable, Dead, TrackUnit, ReferAFriend,
                // SpecialInfo). Useful for triaging "kill credit didn't fire", "loot icon
                // missing", "quest objective marker absent" reports from JSONL bundles.
                uint oldDynFlags = (uint)Session.GameState.GetLegacyFieldValueInt32(guid, UnitField.UNIT_DYNAMIC_FLAGS);
                uint newDynFlagsRaw = updates[UNIT_DYNAMIC_FLAGS].UInt32Value;

                UnitDynamicFlagsLegacy flags = (UnitDynamicFlagsLegacy)newDynFlagsRaw;
                if (flags.HasFlag(UnitDynamicFlagsLegacy.Tapped) && flags.HasFlag(UnitDynamicFlagsLegacy.TappedByPlayer))
                    flags &= ~(UnitDynamicFlagsLegacy.Tapped | UnitDynamicFlagsLegacy.TappedByPlayer);
                updateData.ObjectData.DynamicFlags = (uint)flags.CastFlags<UnitDynamicFlagsModern>();

                if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                {
                    if (updateData.UnitData.Flags2 == null)
                        updateData.UnitData.Flags2 = (uint)UnitFlags2.RegeneratePower;
                    if (flags.HasAnyFlag(UnitDynamicFlagsLegacy.AppearDead))
                        updateData.UnitData.Flags2 |= (uint)UnitFlags2.FeignDeath;
                }

                if (oldDynFlags != newDynFlagsRaw)
                {
                    // Per jim's PR #117 review: gated behind DebugOutput; fires per UNIT update
                    // with dynamic-flags field present, hot in populated areas.
                    if (Framework.Settings.DebugOutput)
                    {
                        Log.Event("unit.dynamic_flags.changed", new
                        {
                            guid = guid.ToString(),
                            entry = updateData.ObjectData.EntryID,
                            old_flags = oldDynFlags,
                            new_flags = newDynFlagsRaw,
                            is_create = isCreate,
                        });
                    }
                }
            }
            int UNIT_CHANNEL_SPELL = LegacyVersion.GetUpdateField(UnitField.UNIT_CHANNEL_SPELL);
            if (UNIT_CHANNEL_SPELL >= 0 && updateMaskArray[UNIT_CHANNEL_SPELL])
            {
                int spellId = updates[UNIT_CHANNEL_SPELL].Int32Value;
                uint spellVisual = GameData.GetSpellVisual((uint)spellId);
                updateData.UnitData.ChannelData = new UnitChannel(spellId, (int)spellVisual);

                // #383: ritual participants get UNIT_CHANNEL_SPELL but no channel object
                // from Kronos, so the client has the channel spell yet no portal to face
                // and never poses. Restore the object from the GO that cast this same
                // spell's SPELL_GO. Rides the channel lifecycle (cleared on channel end).
                if (spellId != 0 &&
                    updateData.UnitData.ChannelObject == null &&
                    guid != GetSession().GameState.CurrentPlayerGuid &&
                    GetSession().GameState.ChannelSourceObjectByUnit.TryGetValue(guid, out var ritualSource) &&
                    ritualSource.SpellId == spellId)
                {
                    updateData.UnitData.ChannelObject = ritualSource.SourceObject;
                }

                if (guid != GetSession().GameState.CurrentPlayerGuid)
                {
                    var channelSpells = GetSession().GameState.UnitChannelSpells;
                    int oldSpellId = channelSpells.GetValueOrDefault(guid, 0);

                    // JimsProxy (observer self-channel visual): Kronos leaves the channel object at 0
                    // when a unit channels on itself (Evocation, Hellfire, Tranquility, a bandage on
                    // itself), so this client got the channel spell with no channel object and drew no
                    // channel visual on the caster. A native server lists the caster as its own channel
                    // object for a self-channeled spell; do the same, and clear it when that channel
                    // ends. An object the server sent, or one set by an earlier update, is kept.
                    if (updateData.UnitData.ChannelObject == null &&
                        GetGuidValue64(updates, UnitField.UNIT_FIELD_CHANNEL_OBJECT).IsEmpty())
                    {
                        if (spellId != 0 && GameData.IsSelfChanneledSpell((uint)spellId))
                            updateData.UnitData.ChannelObject = guid;
                        else if (oldSpellId != 0 && GameData.IsSelfChanneledSpell((uint)oldSpellId))
                            updateData.UnitData.ChannelObject = WowGuid128.Empty;
                    }

                    if (spellId != oldSpellId)
                    {
                        string guidStr = guid.ToClientGuidString();
                        Log.Print(LogType.Server, $"UNIT_CHANNEL_SPELL {guidStr}: {oldSpellId} -> {spellId}");
                        if (spellId != 0)
                        {
                            channelSpells[guid] = spellId;
                            if (GetSession().GameState.IsJimsPlusSidebandActive())
                            {
                                var chatPkt = new ChatPkt(GetSession(), ChatMessageTypeModern.System,
                                    $"JP_CH:S:{guidStr}:{spellId}");
                                SendPacketToClient(chatPkt);
                            }
                        }
                        else
                        {
                            channelSpells.TryRemove(guid, out _);
                            GetSession().GameState.ChannelSourceObjectByUnit.TryRemove(guid, out _); // #383
                            if (GetSession().GameState.IsJimsPlusSidebandActive())
                            {
                                var chatPkt = new ChatPkt(GetSession(), ChatMessageTypeModern.System,
                                    $"JP_CH:X:{guidStr}");
                                SendPacketToClient(chatPkt);
                            }
                        }
                    }
                }
            }
            int UNIT_MOD_CAST_SPEED = LegacyVersion.GetUpdateField(UnitField.UNIT_MOD_CAST_SPEED);
            if (UNIT_MOD_CAST_SPEED >= 0 && updateMaskArray[UNIT_MOD_CAST_SPEED])
            {
                updateData.UnitData.ModCastSpeed = updates[UNIT_MOD_CAST_SPEED].FloatValue;
            }
            int UNIT_CREATED_BY_SPELL = LegacyVersion.GetUpdateField(UnitField.UNIT_CREATED_BY_SPELL);
            if (UNIT_CREATED_BY_SPELL >= 0 && updateMaskArray[UNIT_CREATED_BY_SPELL])
            {
                updateData.UnitData.CreatedBySpell = updates[UNIT_CREATED_BY_SPELL].Int32Value;

                if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180) &&
                    isCreate && updateData.UnitData.CreatedBy != null && updateData.UnitData.CreatedBy.Value == GetSession().GameState.CurrentPlayerGuid)
                {
                    int totemSlot = GameData.GetTotemSlotForSpell((uint)updateData.UnitData.CreatedBySpell);
                    if (totemSlot >= 0)
                    {
                        TotemCreated totem = new();
                        totem.Slot = (byte)totemSlot;
                        totem.Totem = guid;
                        totem.Duration = 120000;
                        totem.SpellId = (uint)updateData.UnitData.CreatedBySpell;
                        totem.CannotDismiss = true;
                        SendPacketToClient(totem);
                    }
                }
            }
            int UNIT_NPC_FLAGS = LegacyVersion.GetUpdateField(UnitField.UNIT_NPC_FLAGS);
            if (UNIT_NPC_FLAGS >= 0 && updateMaskArray[UNIT_NPC_FLAGS])
            {
                // JimsProxy (mount-and-quest-diagnostics): log NPC-flag transitions. These
                // bits control gossip availability, quest-giver status (QuestGiver, Vendor,
                // Trainer, FlightMaster, etc). When a quest report says "I can't talk to
                // the NPC" or "no quest exclamation showing", a flag transition log line
                // tells us whether the legacy server even sent the gossip/quest bit.
                uint oldNpcFlags = (uint)Session.GameState.GetLegacyFieldValueInt32(guid, UnitField.UNIT_NPC_FLAGS);
                uint newNpcFlagsRaw = updates[UNIT_NPC_FLAGS].UInt32Value;

                if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                {
                    NPCFlagsVanilla vanillaFlags = (NPCFlagsVanilla)newNpcFlagsRaw;
                    updateData.UnitData.NpcFlags[0] = (uint)(vanillaFlags.CastFlags<NPCFlags>());
                }
                else
                {
                    updateData.UnitData.NpcFlags[0] = newNpcFlagsRaw;
                }

                if (oldNpcFlags != newNpcFlagsRaw)
                {
                    // Per jim's PR #117 review: gated behind DebugOutput; fires per UNIT update
                    // with NPC-flags field present, hot in populated areas.
                    if (Framework.Settings.DebugOutput)
                    {
                        Log.Event("unit.npc_flags.changed", new
                        {
                            guid = guid.ToString(),
                            entry = updateData.ObjectData.EntryID,
                            old_flags = oldNpcFlags,
                            new_flags = newNpcFlagsRaw,
                            translated_modern_flags = updateData.UnitData.NpcFlags[0],
                            is_create = isCreate,
                        });
                    }
                }
            }
            int UNIT_NPC_EMOTESTATE = LegacyVersion.GetUpdateField(UnitField.UNIT_NPC_EMOTESTATE);
            if (UNIT_NPC_EMOTESTATE >= 0 && updateMaskArray[UNIT_NPC_EMOTESTATE])
            {
                updateData.UnitData.EmoteState = updates[UNIT_NPC_EMOTESTATE].Int32Value;
                // JimsProxy (emote-state-diag 2026-05-07): user reports /dance staying active
                // through movement on Kronos. Capture every EMOTESTATE update so we can see
                // whether the server sends EMOTESTATE=0 on move (proxy is dropping it) or never
                // sends it at all (server-side bug, fix via proxy synthesis on movement).
                Framework.Logging.Log.Event("emote.state.update", new
                {
                    target_low = guid.GetCounter(),
                    is_player_target = guid == GetSession().GameState.CurrentPlayerGuid,
                    new_emote_state = updateData.UnitData.EmoteState,
                    is_create = isCreate,
                });
            }
            int UNIT_TRAINING_POINTS = LegacyVersion.GetUpdateField(UnitField.UNIT_TRAINING_POINTS);
            if (UNIT_TRAINING_POINTS >= 0 && updateMaskArray[UNIT_TRAINING_POINTS])
            {
                updateData.UnitData.TrainingPointsUsed = (ushort)(updates[UNIT_TRAINING_POINTS].UInt32Value & 0xFFFF);
                updateData.UnitData.TrainingPointsTotal = (ushort)((updates[UNIT_TRAINING_POINTS].UInt32Value >> 16) & 0xFFFF);
            }
            int UNIT_FIELD_STAT0 = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_STAT0);
            if (UNIT_FIELD_STAT0 >= 0)
            {
                for (int i = 0; i < 5; i++)
                {
                    if (updateMaskArray[UNIT_FIELD_STAT0 + i])
                    {
                        updateData.UnitData.Stats[i] = updates[UNIT_FIELD_STAT0 + i].Int32Value;
                        if (i == 3 && guid == GetSession().GameState.CurrentPlayerGuid)
                            GetSession().GameState.CurrentPlayerIntellect = updates[UNIT_FIELD_STAT0 + i].Int32Value;
                    }
                }
            }
            int UNIT_FIELD_POSSTAT0 = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_POSSTAT0);
            if (UNIT_FIELD_POSSTAT0 >= 0)
            {
                for (int i = 0; i < 5; i++)
                {
                    if (updateMaskArray[UNIT_FIELD_POSSTAT0 + i])
                        updateData.UnitData.StatPosBuff[i] = updates[UNIT_FIELD_POSSTAT0 + i].Int32Value;
                }
            }
            int UNIT_FIELD_NEGSTAT0 = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_NEGSTAT0);
            if (UNIT_FIELD_NEGSTAT0 >= 0)
            {
                for (int i = 0; i < 5; i++)
                {
                    if (updateMaskArray[UNIT_FIELD_NEGSTAT0 + i])
                        updateData.UnitData.StatNegBuff[i] = updates[UNIT_FIELD_NEGSTAT0 + i].Int32Value;
                }
            }
            int UNIT_FIELD_RESISTANCES = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_RESISTANCES);
            if (UNIT_FIELD_RESISTANCES >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[UNIT_FIELD_RESISTANCES + i])
                        updateData.UnitData.Resistances[i] = updates[UNIT_FIELD_RESISTANCES + i].Int32Value;
                }
            }
            int UNIT_FIELD_RESISTANCEBUFFMODSPOSITIVE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_RESISTANCEBUFFMODSPOSITIVE);
            if (UNIT_FIELD_RESISTANCEBUFFMODSPOSITIVE >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[UNIT_FIELD_RESISTANCEBUFFMODSPOSITIVE + i])
                        updateData.UnitData.ResistanceBuffModsPositive[i] = updates[UNIT_FIELD_RESISTANCEBUFFMODSPOSITIVE + i].Int32Value;
                }
            }
            int UNIT_FIELD_RESISTANCEBUFFMODSNEGATIVE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_RESISTANCEBUFFMODSNEGATIVE);
            if (UNIT_FIELD_RESISTANCEBUFFMODSNEGATIVE >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[UNIT_FIELD_RESISTANCEBUFFMODSNEGATIVE + i])
                        updateData.UnitData.ResistanceBuffModsNegative[i] = updates[UNIT_FIELD_RESISTANCEBUFFMODSNEGATIVE + i].Int32Value;
                }
            }
            int UNIT_FIELD_BASE_MANA = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_BASE_MANA);
            if (UNIT_FIELD_BASE_MANA >= 0 && updateMaskArray[UNIT_FIELD_BASE_MANA])
            {
                updateData.UnitData.BaseMana = updates[UNIT_FIELD_BASE_MANA].Int32Value;
            }
            int UNIT_FIELD_BASE_HEALTH = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_BASE_HEALTH);
            if (UNIT_FIELD_BASE_HEALTH >= 0 && updateMaskArray[UNIT_FIELD_BASE_HEALTH])
            {
                updateData.UnitData.BaseHealth = updates[UNIT_FIELD_BASE_HEALTH].Int32Value;
            }
            int UNIT_FIELD_BYTES_2 = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_BYTES_2);
            if (UNIT_FIELD_BYTES_2 >= 0 && updateMaskArray[UNIT_FIELD_BYTES_2])
            {
                updateData.UnitData.SheatheState = (byte)(updates[UNIT_FIELD_BYTES_2].UInt32Value & 0xFF);

                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
                    updateData.UnitData.PvpFlags = (byte)((updates[UNIT_FIELD_BYTES_2].UInt32Value >> 8) & 0xFF);

                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                    updateData.UnitData.PetFlags = (byte)((updates[UNIT_FIELD_BYTES_2].UInt32Value >> 16) & 0xFF);

                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_4_0_8089))
                    updateData.UnitData.ShapeshiftForm = (byte)((updates[UNIT_FIELD_BYTES_2].UInt32Value >> 24) & 0xFF);
            }
            int UNIT_FIELD_ATTACK_POWER = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_ATTACK_POWER);
            if (UNIT_FIELD_ATTACK_POWER >= 0 && updateMaskArray[UNIT_FIELD_ATTACK_POWER])
            {
                updateData.UnitData.AttackPower = updates[UNIT_FIELD_ATTACK_POWER].Int32Value;
            }
            int UNIT_FIELD_ATTACK_POWER_MODS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_ATTACK_POWER_MODS);
            if (UNIT_FIELD_ATTACK_POWER_MODS >= 0 && updateMaskArray[UNIT_FIELD_ATTACK_POWER_MODS])
            {
                updateData.UnitData.AttackPowerModNeg = (updates[UNIT_FIELD_ATTACK_POWER_MODS].Int32Value & 0xFFFF);
                updateData.UnitData.AttackPowerModPos = ((updates[UNIT_FIELD_ATTACK_POWER_MODS].Int32Value >> 16) & 0xFFFF);
            }
            // The melee attack power multiplier (a percentage effect on attack power, such as the
            // orc racial Blood Fury). It is a 1.12 field and the 1.14 writer already sends it when
            // set; it was never read, so the client's copy stayed at its default. The ranged
            // multiplier below was read all along.
            int UNIT_FIELD_ATTACK_POWER_MULTIPLIER = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_ATTACK_POWER_MULTIPLIER);
            if (UNIT_FIELD_ATTACK_POWER_MULTIPLIER >= 0 && updateMaskArray[UNIT_FIELD_ATTACK_POWER_MULTIPLIER])
            {
                updateData.UnitData.AttackPowerMultiplier = updates[UNIT_FIELD_ATTACK_POWER_MULTIPLIER].FloatValue;
            }
            int UNIT_FIELD_RANGED_ATTACK_POWER = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_RANGED_ATTACK_POWER);
            if (UNIT_FIELD_RANGED_ATTACK_POWER >= 0 && updateMaskArray[UNIT_FIELD_RANGED_ATTACK_POWER])
            {
                updateData.UnitData.RangedAttackPower = updates[UNIT_FIELD_RANGED_ATTACK_POWER].Int32Value;
            }
            int UNIT_FIELD_RANGED_ATTACK_POWER_MODS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_RANGED_ATTACK_POWER_MODS);
            if (UNIT_FIELD_RANGED_ATTACK_POWER_MODS >= 0 && updateMaskArray[UNIT_FIELD_RANGED_ATTACK_POWER_MODS])
            {
                updateData.UnitData.RangedAttackPowerModNeg = (updates[UNIT_FIELD_RANGED_ATTACK_POWER_MODS].Int32Value & 0xFFFF);
                updateData.UnitData.RangedAttackPowerModPos = ((updates[UNIT_FIELD_RANGED_ATTACK_POWER_MODS].Int32Value >> 16) & 0xFFFF);
            }
            int UNIT_FIELD_RANGED_ATTACK_POWER_MULTIPLIER = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_RANGED_ATTACK_POWER_MULTIPLIER);
            if (UNIT_FIELD_RANGED_ATTACK_POWER_MULTIPLIER >= 0 && updateMaskArray[UNIT_FIELD_RANGED_ATTACK_POWER_MULTIPLIER])
            {
                updateData.UnitData.RangedAttackPowerMultiplier = updates[UNIT_FIELD_RANGED_ATTACK_POWER_MULTIPLIER].FloatValue;
            }
            int UNIT_FIELD_MINRANGEDDAMAGE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MINRANGEDDAMAGE);
            if (UNIT_FIELD_MINRANGEDDAMAGE >= 0 && updateMaskArray[UNIT_FIELD_MINRANGEDDAMAGE])
            {
                updateData.UnitData.MinRangedDamage = updates[UNIT_FIELD_MINRANGEDDAMAGE].FloatValue;
            }
            int UNIT_FIELD_MAXRANGEDDAMAGE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MAXRANGEDDAMAGE);
            if (UNIT_FIELD_MAXRANGEDDAMAGE >= 0 && updateMaskArray[UNIT_FIELD_MAXRANGEDDAMAGE])
            {
                updateData.UnitData.MaxRangedDamage = updates[UNIT_FIELD_MAXRANGEDDAMAGE].FloatValue;
            }
            int UNIT_FIELD_POWER_COST_MODIFIER = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_POWER_COST_MODIFIER);
            if (UNIT_FIELD_POWER_COST_MODIFIER >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[UNIT_FIELD_POWER_COST_MODIFIER + i])
                        updateData.UnitData.PowerCostModifier[i] = updates[UNIT_FIELD_POWER_COST_MODIFIER + i].Int32Value;
                }
            }
            int UNIT_FIELD_POWER_COST_MULTIPLIER = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_POWER_COST_MULTIPLIER);
            if (UNIT_FIELD_POWER_COST_MULTIPLIER >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[UNIT_FIELD_POWER_COST_MULTIPLIER + i])
                        updateData.UnitData.PowerCostMultiplier[i] = updates[UNIT_FIELD_POWER_COST_MULTIPLIER + i].FloatValue;
                }
            }
            int UNIT_FIELD_MAXHEALTHMODIFIER = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MAXHEALTHMODIFIER);
            if (UNIT_FIELD_MAXHEALTHMODIFIER >= 0 && updateMaskArray[UNIT_FIELD_MAXHEALTHMODIFIER])
            {
                updateData.UnitData.MaxHealthModifier = updates[UNIT_FIELD_MAXHEALTHMODIFIER].FloatValue;
            }
            int UNIT_FIELD_AURA = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURA);
            int UNIT_FIELD_AURAFLAGS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURAFLAGS);
            int UNIT_FIELD_AURALEVELS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURALEVELS);
            int UNIT_FIELD_AURAAPPLICATIONS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURAAPPLICATIONS);
            if (UNIT_FIELD_AURA > 0 && UNIT_FIELD_AURAFLAGS > 0 && UNIT_FIELD_AURALEVELS > 0 && UNIT_FIELD_AURAAPPLICATIONS > 0)
            {
                int aurasCount = LegacyVersion.GetAuraSlotsCount();
                // JimsProxy (#513, rule 4): the spells a create lists, so records of spells it
                // does not list (buffs that ended while the unit was out of view) can be dropped.
                HashSet<int>? createAuraSpellIds = isCreate ? new HashSet<int>() : null;
                // JimsProxy (#513, rule 5): a party member coming back from a relog may be created
                // before their online status arrives; shift their records by the offline interval
                // before any slot below reads them.
                if (isCreate && GetSession().GameState.ShiftAuraExpiriesIfReturning(guid) is var (offlineMs, shifted))
                {
                    // Fix-working breadcrumb: DebugOutput only (review of #547).
                    if (Framework.Settings.DebugOutput)
                        Framework.Logging.Log.Event("party.aura.offline_shift", new
                        {
                            member_low = guid.GetCounter(),
                            offline_ms = offlineMs,
                            shifted,
                            source = "create",
                        });
                }
                for (byte i = 0; i < aurasCount; i++)
                {
                    // Process slot i when EITHER:
                    //  (a) UNIT_FIELD_AURA + i fires — the slot's spell ID itself changed
                    //      (apply / refresh / clear). This is per-slot so it's unambiguous.
                    //  (b) UNIT_FIELD_AURAAPPLICATIONS + i/4 fires AND the per-slot byte
                    //      within that quad differs from what we last emitted for slot i —
                    //      a stack count change with no spell-ID change (Lightning Shield
                    //      charge consumed, Sunder Armor stack added, Devouring Plague tick
                    //      stacked, etc.).
                    // The quad mask alone can't gate processing because UNIT_FIELD_AURALEVELS
                    // and UNIT_FIELD_AURAAPPLICATIONS pack 4 slots into one uint32 — its mask
                    // fires whenever ANY of those 4 slots in the quad changes. Triggering on
                    // the quad without per-byte diffing caused the "warlock recasts one DoT
                    // and all 4 visible DoTs refresh simultaneously" bug — adjacent slots
                    // that didn't actually change still got re-emitted. We compare against
                    // the cached AuraDataInfo for this slot so only the slot whose byte
                    // actually changed re-emits.
                    bool _maskAura = updateMaskArray[UNIT_FIELD_AURA + i];
                    bool _maskLevels = updateMaskArray[UNIT_FIELD_AURALEVELS + i / 4];
                    bool _maskApps = updateMaskArray[UNIT_FIELD_AURAAPPLICATIONS + i / 4];

                    AuraDataInfo? cachedAuraForApps = null;
                    byte newWireApps = 0;
                    bool appsOnlyChanged = false;
                    if (!_maskAura && _maskApps && updates.TryGetValue(UNIT_FIELD_AURAAPPLICATIONS + i / 4, out var _appsQuad))
                    {
                        newWireApps = (byte)((_appsQuad.UInt32Value >> ((i % 4) * 8)) & 0xFF);
                        cachedAuraForApps = GetSession().GameState.GetLastEmittedAura(guid, i);
                        if (cachedAuraForApps != null)
                        {
                            // The cached Applications is post-ReadAuraSlot adjustment:
                            //   wire + (1 if StackableAuras), then clamped to >=1.
                            // Reverse both adjustments to recover the actual wire byte the server
                            // would have written for THIS slot. Without the clamp reversal, every
                            // non-stackable aura at wire-byte=0 (e.g. Kidney Shot, Cheap Shot, any
                            // single-application debuff) gets a phantom re-emit whenever a *different*
                            // slot in the same UNIT_FIELD_AURAAPPLICATIONS quad changes — because
                            // the quad's mask fires for all 4 slots and the byte-diff check sees
                            // cached=1 vs wire=0. Symptom: Hemorrhage cast on a target with Kidney
                            // Shot in an adjacent slot triggered a Flicker refresh of the Kidney
                            // Shot timer on every Hemorrhage proc.
                            byte expectedWire = cachedAuraForApps.Applications;
                            bool isStackable = GameData.StackableAuras.Contains(cachedAuraForApps.SpellID);
                            if (isStackable && expectedWire > 0)
                                expectedWire = (byte)(expectedWire - 1);
                            else if (!isStackable && expectedWire == 1)
                                expectedWire = 0;
                            if (newWireApps != expectedWire)
                                appsOnlyChanged = true;
                        }
                    }

                    if (_maskAura || appsOnlyChanged)
                    {
                        // JimsProxy (Rupture-DoT-Lingering-Icon): log every aura-slot touch on units
                        // so we can see the exact packet timing of aura apply/remove vs SPELL_PERIODIC ticks.
                        // Targeting Rupture-on-enemy lingering bug. Remove once root cause is confirmed.
                        uint _slotSpellId = (_maskAura && updates.TryGetValue(UNIT_FIELD_AURA + i, out var _auraField)) ? _auraField.UInt32Value : 0;

                        AuraInfo aura = new AuraInfo();
                        aura.Slot = i;
                        if (appsOnlyChanged && cachedAuraForApps != null)
                        {
                            // Stack count changed without a spell-ID restate — synthesize the
                            // aura update from the cached AuraDataInfo so flags / CastID / level /
                            // CastUnit stay intact. Recompute Applications via the same offset
                            // ReadAuraSlot would apply.
                            aura.AuraData = CloneAuraDataForStackChange(cachedAuraForApps, newWireApps);
                        }
                        else
                        {
                            aura.AuraData = ReadAuraSlot(i, guid, updates)!;
                        }
                        if (aura.AuraData != null)
                        {
                            // JimsProxy (#513): decide the timer by provenance. A KNOWN remaining
                            // time carries the Duration flag with both values, is recorded in the
                            // expiry map and seeds the per-slot cache; an UNKNOWN one carries no
                            // flag and no values and records nothing. The same rule covers the
                            // stack/charge re-emits (clones), which used to re-send the previous
                            // values undecayed. See AuraTimerProvenance.
                            uint auraSpellId = (uint)aura.AuraData.SpellID;
                            bool isSelf = guid == GetSession().GameState.CurrentPlayerGuid;
                            var prevEmitted = GetSession().GameState.GetLastEmittedAura(guid, i);
                            bool slotOccupantChanged = prevEmitted == null || prevEmitted.SpellID != aura.AuraData.SpellID;
                            // A create, and a values update promoted to a full aura refresh after
                            // an out-of-range leave, list auras that may have been running for any
                            // length of time: not applications.
                            bool listsRunningAuras = isCreate || auraUpdate.UpdateAll;
                            // A new spell in a slot of a unit already in view is a fresh application.
                            bool freshApplication = !isSelf && !listsRunningAuras && !appsOnlyChanged && slotOccupantChanged;
                            var timerClass = AuraStartClass.Unknown;
                            var timerSource = AuraDurationSource.None;
                            int durationLeft = 0;
                            int durationFull = 0;
                            int boundMs = 0;
                            WowGuid128 castUnit = default;
                            if (isCreate)
                                createAuraSpellIds?.Add((int)auraSpellId);

                            // JimsProxy (Rupture-DoT-Lingering-Icon): for vanilla CP-scaling
                            // finishers, the snapshot must win over the cache. Each Rupture
                            // recast can consume a different CP count and overwrites the
                            // existing debuff with a new (potentially shorter) duration.
                            // GetAuraDuration would return the previous cast's value, so a
                            // 3 CP refresh after a 5 CP cast would inherit a stale 16 s.
                            // Snapshot returns null for non-finishers (hot path bypasses).
                            int? finisherMs = GetSession().GameState.TryGetPendingFinisherDurationMs(
                                aura.AuraData.SpellID, guid);
                            if (finisherMs is int snapMs && snapMs > 0)
                            {
                                // The local player's own finisher: start and duration both known.
                                timerClass = AuraStartClass.ObservedGo;
                                timerSource = AuraDurationSource.Local;
                                durationFull = snapMs;
                                durationLeft = snapMs;
                                GetSession().GameState.StoreAuraDurationFull(guid, i, snapMs);
                                GetSession().GameState.StoreAuraDurationLeft(guid, i, snapMs, Environment.TickCount);
                            }
                            else
                            {
                                // Slot occupant swapped spells without passing through 0 (Y→X in
                                // one tick) — Y's decayed duration must not be served, or worse
                                // persisted, under X.
                                //
                                // JimsProxy (res-sickness-swap-race): EXCEPT when a server duration
                                // push for this exact slot arrived within the last second — vanilla
                                // cores send SMSG_UPDATE_AURA_DURATION immediately at apply while the
                                // field update batches at end of tick, so on a direct swap the NEW
                                // occupant's duration precedes the swap by a few ms. Canonical case:
                                // Ghost → Resurrection Sickness at a spirit-healer res; wiping here
                                // left the sickness debuff with no timer for the whole session
                                // (jimsproxy-20260802-182258.jsonl, duration stored then cleared 8 ms
                                // later). Only push-path stores arm this window, so stale-Y durations
                                // (stored at Y's cast/emit, always older than a second at swap time)
                                // are still wiped.
                                if (prevEmitted != null && prevEmitted.SpellID != aura.AuraData.SpellID)
                                {
                                    if (GetSession().GameState.HasFreshAuraDurationPush(guid, i, Environment.TickCount))
                                    {
                                        Framework.Logging.Log.Event("aura.duration.preserved_on_swap", new
                                        {
                                            target_low = guid.GetCounter(),
                                            slot = i,
                                            prev_spell_id = prevEmitted.SpellID,
                                            spell_id = aura.AuraData.SpellID,
                                        });
                                    }
                                    else
                                    {
                                        GetSession().GameState.ClearAuraDuration(guid, i);
                                    }
                                    // The previous occupant's caster must not be read as this spell's.
                                    GetSession().GameState.ClearAuraCaster(guid, i);
                                }
                                GetSession().GameState.GetAuraDuration(guid, i, out int cachedLeft, out int cachedFull);
                                if (cachedLeft > 0 && cachedFull > 0)
                                {
                                    // A warm per-slot cache is written only by known paths: the
                                    // server's duration pushes for the local player, a seen recast,
                                    // a fresh in-view application, or an earlier known emit.
                                    var cachedRecord = GetSession().GameState.TryGetAuraExpiry(guid, (int)auraSpellId);
                                    timerClass = isSelf ? AuraStartClass.Self
                                        : cachedRecord?.StartClass ?? AuraStartClass.Restored;
                                    timerSource = cachedRecord?.Source
                                        ?? (isSelf ? AuraDurationSource.Local : AuraDurationSource.Fixed);
                                    boundMs = cachedRecord?.BoundMs ?? 0;
                                    durationLeft = Math.Min(cachedLeft, cachedFull);
                                    durationFull = cachedFull;
                                }
                                else if (freshApplication)
                                {
                                    // OBSERVED_SLOT: a new spell in a slot of a unit already in view
                                    // is a fresh application, so the full duration runs from now
                                    // when it is knowable: fixed by the spell id, or talent-modified
                                    // by a cast the proxy saw the local player (or their pet) make
                                    // (rule 3: a talent-modified spell or a finisher from another
                                    // caster is not knowable). A create is not an application: the
                                    // buff may have been running for any length of time. Decided
                                    // BEFORE the expiry map is consulted: an older record of this
                                    // spell on the unit is stale by definition here.
                                    castUnit = GetSession().GameState.GetAuraCaster(guid, i, aura.AuraData.SpellID);
                                    bool localPlayerCast = castUnit != default &&
                                        (castUnit == GetSession().GameState.CurrentPlayerGuid || castUnit == GetSession().GameState.CurrentPetGuid);
                                    bool talentSpell = GameData.TalentDurationModifiers.ContainsKey(auraSpellId);
                                    bool finisher = GameData.IsComboPointFinisher(auraSpellId);
                                    int fixedMs = GameData.GetAuraSpellDuration(auraSpellId);
                                    timerSource = AuraTimerProvenance.DurationSourceFor(fixedMs > 0, localPlayerCast, talentSpell, finisher);
                                    int fullMs = timerSource switch
                                    {
                                        AuraDurationSource.Fixed => fixedMs,
                                        AuraDurationSource.Local => GameData.TryGetTalentDuration(auraSpellId, GetSession().GameState.CurrentPlayerKnownSpells) ?? fixedMs,
                                        _ => 0,
                                    };
                                    if (fullMs > 0)
                                    {
                                        timerClass = AuraStartClass.ObservedSlot;
                                        durationFull = fullMs;
                                        durationLeft = fullMs;
                                        GetSession().GameState.StoreAuraDurationFull(guid, i, fullMs);
                                        GetSession().GameState.StoreAuraDurationLeft(guid, i, fullMs, Environment.TickCount);
                                    }
                                    else
                                    {
                                        GetSession().GameState.ClearAuraExpiry(guid, (int)auraSpellId);
                                    }
                                }
                                else if (GetSession().GameState.TryGetAuraExpiry(guid, (int)auraSpellId) is AuraExpiryRecord known)
                                {
                                    // Cold slot with a recorded start (a re-create after a leave or
                                    // a relog, or a slot the cache lost): serve the decayed value on
                                    // any emit, or drop the entry when it has run out while the
                                    // spell is still in the slot (rule 1: a same-caster refresh the
                                    // proxy did not see).
                                    int? toServe = AuraTimerProvenance.RemainingToServe(known, Environment.TickCount64);
                                    if (toServe is int remaining)
                                    {
                                        timerClass = known.StartClass;
                                        timerSource = known.Source;
                                        boundMs = known.BoundMs;
                                        durationFull = known.FullMs;
                                        durationLeft = remaining;
                                        GetSession().GameState.StoreAuraDurationFull(guid, i, durationFull);
                                        GetSession().GameState.StoreAuraDurationLeft(guid, i, remaining, Environment.TickCount);
                                        // The record also carries who applied it: a re-created member
                                        // keeps the viewer's own buffs listed on the raid frame.
                                        if (known.Caster != default && GetSession().GameState.GetAuraCaster(guid, i) == default)
                                            GetSession().GameState.StoreAuraCaster(guid, i, known.Caster);
                                        Framework.Logging.Log.Event("aura.duration.restored_from_expiry", new
                                        {
                                            target_low = guid.GetCounter(),
                                            slot = i,
                                            spell_id = aura.AuraData.SpellID,
                                            remaining_ms = remaining,
                                            start_class = known.StartClass.ToString(),
                                            is_create = isCreate,
                                        });
                                    }
                                    else
                                    {
                                        GetSession().GameState.ClearAuraExpiry(guid, (int)auraSpellId);
                                        Framework.Logging.Log.Event("aura.duration.expired_but_present", new
                                        {
                                            target_low = guid.GetCounter(),
                                            slot = i,
                                            spell_id = aura.AuraData.SpellID,
                                            start_class = known.StartClass.ToString(),
                                        });
                                    }
                                }
                            }

                            if (castUnit == default)
                                castUnit = GetSession().GameState.GetAuraCaster(guid, i, aura.AuraData.SpellID);
                            bool timerKnown = durationLeft > 0 &&
                                AuraTimerProvenance.IsKnown(timerClass, timerSource, durationFull, boundMs);
                            if (timerKnown)
                            {
                                aura.AuraData.Flags |= AuraFlagsModern.Duration;
                                aura.AuraData.Duration = durationFull;
                                aura.AuraData.Remaining = durationLeft;
                                GetSession().GameState.RecordAuraExpiry(guid, (int)auraSpellId, durationLeft,
                                    timerClass, timerSource, durationFull, boundMs, castUnit);
                            }
                            else
                            {
                                // Unknown: no flag, no values, nothing recorded. A 1.12 client
                                // showed no timer here either; addons run their own estimate.
                                aura.AuraData.Flags &= ~AuraFlagsModern.Duration;
                                aura.AuraData.Duration = null;
                                aura.AuraData.Remaining = null;
                                durationFull = 0;
                                durationLeft = 0;
                            }
                            // Per emitted slot on every unit update: DebugOutput only (review of #547; was always-on).
                            if (Framework.Settings.DebugOutput)
                                Framework.Logging.Log.Event("aura.slot.set", new
                                {
                                    target_low = guid.GetCounter(),
                                    slot = i,
                                    spell_id = aura.AuraData.SpellID,
                                    slot_field_value = _slotSpellId,
                                    duration_full = durationFull,
                                    duration_left = durationLeft,
                                    timer_class = timerClass.ToString(),
                                    timer_source = timerSource.ToString(),
                                    timer_on_wire = timerKnown,
                                    mask_aura = _maskAura,
                                    mask_levels = _maskLevels,
                                    mask_apps = _maskApps,
                                    is_player_target = guid == GetSession().GameState.CurrentPlayerGuid,
                                });
                            //MIRASU: Set NoCaster flag when caster lookup fails, or the 1.14.2 client's
                            //MIRASU: UI buff-bar treats the aura as malformed-for-display (icon hidden)
                            //MIRASU: even though the effect engine still applies stat mods from the spell
                            //MIRASU: ID alone. Symptom: on a fresh session or after /reload, the player's
                            //MIRASU: own auras (Power Word: Fortitude, Stealth, class passives, etc.) have
                            //MIRASU: no icon — HP bonus is still applied, stealth still hides — but the
                            //MIRASU: buff bar is empty until some later packet refreshes the slot. Other
                            //MIRASU: units' auras are fine because those get populated in UnitAuraCaster
                            //MIRASU: when we see the cast happen in-session. The player's own pre-login
                            //MIRASU: auras never had that event, so GetAuraCaster returns empty, CastUnit
                            //MIRASU: gets serialized without data, and AuraDataInfo.Write sets bit
                            //MIRASU: (CastUnit != default) to false — which the modern client reads as
                            //MIRASU: "missing caster info, not display-safe" unless NoCaster flag is set.
                            //MIRASU: The WotLK branch in VersionChecker.ConvertAuraFlags already sets
                            //MIRASU: NoCaster from a wire bit; 1.12's AuraFlagsVanilla has no such bit,
                            //MIRASU: so we infer it here from the caster-lookup result.
                            aura.AuraData.CastUnit = castUnit;
                            if (castUnit == default)
                                aura.AuraData.Flags |= AuraFlagsModern.NoCaster;
                        }
                        else
                        {
                            // Slot cleared (UNIT_FIELD_AURA + i is in the mask with spellId == 0).
                            // Forward the empty AuraInfo so the client removes the icon, and drop
                            // the cached per-slot state so a later refresh doesn't inherit stale
                            // duration / caster from the previous occupant.
                            var clearedAura = GetSession().GameState.GetLastEmittedAura(guid, i);
                            if (clearedAura != null &&
                                !GetSession().GameState.IsSpellEmittedInAnotherSlot(guid, i, clearedAura.SpellID))
                                GetSession().GameState.ClearAuraExpiry(guid, (int)clearedAura.SpellID);
                            GetSession().GameState.ClearAuraDuration(guid, i);
                            GetSession().GameState.ClearAuraCaster(guid, i);
                            GetSession().GameState.ClearLastEmittedAura(guid, i);
                            Framework.Logging.Log.Event("aura.slot.cleared", new
                            {
                                target_low = guid.GetCounter(),
                                slot = i,
                                slot_field_value = _slotSpellId,
                                mask_aura = _maskAura,
                                mask_levels = _maskLevels,
                                mask_apps = _maskApps,
                                is_player_target = guid == GetSession().GameState.CurrentPlayerGuid,
                            });
                        }
                        if (aura.AuraData != null && ShouldDropModScaleAura(guid, (uint)aura.AuraData.SpellID))
                        {
                            Framework.Logging.Log.Event("aura.slot.dropped_mod_scale_npc", new
                            {
                                target_low = guid.GetCounter(),
                                high_type = guid.GetHighType().ToString(),
                                slot = i,
                                spell_id = aura.AuraData.SpellID,
                                source = "object_update",
                            });
                        }
                        else
                        {
                            auraUpdate.Auras.Add(aura);
                        }

                        // MIRASU (stack-aura-decrement): remember what we just emitted so the
                        // next AURAAPPLICATIONS-quad-only update can detect a per-slot byte
                        // change and re-emit without spuriously refreshing the other three
                        // slots packed into the same uint32.
                        if (aura.AuraData != null)
                            GetSession().GameState.StoreLastEmittedAura(guid, i, aura.AuraData);

                        // JimsProxy (vanilla synthesized spell stats): mirror active aura spell
                        // ids for the player so the synthesis pass can walk them alongside
                        // equipped items. Covers raid/party buffs and set-bonus auras that add
                        // +healing/+damage but aren't equipment-triggered passives.
                        if (guid == GetSession().GameState.CurrentPlayerGuid && i < GetSession().GameState.CurrentPlayerAuraSpellIds.Length)
                        {
                            GetSession().GameState.CurrentPlayerAuraSpellIds[i] =
                                aura.AuraData != null ? aura.AuraData.SpellID : 0u;
                        }
                    }
                }
                // Only group members and the local player can carry a record of a buff that ended
                // out of view; a mob's records expire on their own, so the whole-map scan is not
                // paid on every unit create (review of #547).
                if (createAuraSpellIds != null &&
                    (guid == GetSession().GameState.CurrentPlayerGuid || GetSession().GameState.IsGroupMemberGuid(guid)))
                    GetSession().GameState.DropAuraExpiriesForUnitExcept(guid, createAuraSpellIds);
            }
        }

        // Player Fields
        if ((objectType == ObjectType.Player) ||
            (objectType == ObjectType.ActivePlayer))
        {
            int PLAYER_DUEL_ARBITER = LegacyVersion.GetUpdateField(PlayerField.PLAYER_DUEL_ARBITER);
            if (PLAYER_DUEL_ARBITER >= 0 && updateMaskArray[PLAYER_DUEL_ARBITER])
            {
                updateData.PlayerData.DuelArbiter = GetGuidValue(updates, PlayerField.PLAYER_DUEL_ARBITER).To128(GetSession().GameState);
            }
            int PLAYER_FLAGS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FLAGS);
            if (PLAYER_FLAGS >= 0 && updateMaskArray[PLAYER_FLAGS])
            {
                PlayerFlagsLegacy legacyFlags = (PlayerFlagsLegacy)updates[PLAYER_FLAGS].UInt32Value;
                var flags = legacyFlags.CastFlags<PlayerFlags>();
                if (updateData.Guid == GetSession().GameState.CurrentPlayerGuid)
                    GetSession().GameState.CurrentPlayerStorage.Settings.PatchFlags(ref flags); // Some patches like auto guild inv decline
                updateData.PlayerData.PlayerFlags = (uint)flags;

                if (updateData.PlayerData.PlayerFlagsEx == null)
                    updateData.PlayerData.PlayerFlagsEx = 0;
                if (legacyFlags.HasAnyFlag(PlayerFlagsLegacy.HideHelm))
                    updateData.PlayerData.PlayerFlagsEx |= (uint)PlayerFlagsEx.HideHelm;
                if (legacyFlags.HasAnyFlag(PlayerFlagsLegacy.HideCloak))
                    updateData.PlayerData.PlayerFlagsEx |= (uint)PlayerFlagsEx.HideCloak;

                if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V3_0_2_9056) &&
                    updateData.UnitData.PvpFlags == null)
                    updateData.UnitData.PvpFlags = ReadPvPFlags(guid, updates);
            }
            else if (updateData.Guid == GetSession().GameState.CurrentPlayerGuid && GetSession().GameState.CurrentPlayerStorage.Settings.NeedToForcePatchFlags)
            {   // If we did not patch the PlayerFlags the first time, we need to force include the field
                PlayerFlags flags = GetSession().GameState.CurrentPlayerStorage.Settings.CreateNewFlags();
                updateData.PlayerData.PlayerFlags = (uint)flags;
            }

            int PLAYER_GUILDID = LegacyVersion.GetUpdateField(PlayerField.PLAYER_GUILDID);
            if (PLAYER_GUILDID >= 0 && updateMaskArray[PLAYER_GUILDID])
            {
                GetSession().GameState.StorePlayerGuildId(guid, updates[PLAYER_GUILDID].UInt32Value);
                updateData.UnitData.GuildGUID = WowGuid128.Create(HighGuidType703.Guild, updates[PLAYER_GUILDID].UInt32Value);
            }
            int PLAYER_GUILDRANK = LegacyVersion.GetUpdateField(PlayerField.PLAYER_GUILDRANK);
            if (PLAYER_GUILDRANK >= 0 && updateMaskArray[PLAYER_GUILDRANK])
            {
                updateData.PlayerData.GuildLevel = 25;
                updateData.PlayerData.GuildRankID = updates[PLAYER_GUILDRANK].UInt32Value;
            }
            int PLAYER_GUILD_TIMESTAMP = LegacyVersion.GetUpdateField(PlayerField.PLAYER_GUILD_TIMESTAMP);
            if (PLAYER_GUILD_TIMESTAMP >= 0 && updateMaskArray[PLAYER_GUILD_TIMESTAMP])
            {
                updateData.PlayerData.GuildTimeStamp = updates[PLAYER_GUILD_TIMESTAMP].Int32Value;
            }
            int PLAYER_QUEST_LOG_1_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_QUEST_LOG_1_1);
            if (PLAYER_QUEST_LOG_1_1 >= 0)
            {
                int questsCount = LegacyVersion.GetQuestLogSize();
                for (int i = 0; i < questsCount; i++)
                {
                    var entry = ReadQuestLogEntry(i, updateMaskArray, updates)!;
                    updateData.PlayerData.QuestLog[i] = entry;

                    // Proactive template query for quests in the log without a cached
                    // template (mirrors the pet-scale CMSG_QUERY_CREATURE path). The 1.14
                    // client caches quest templates in WDB and will not re-query for
                    // quests it already knows, so ReadQuestLogEntry's item-objective
                    // overlay can't populate ObjectiveProgress[item_storage] without the
                    // template. Without this, mixed-objective quests (e.g. #358
                    // "Graverobbers" — 2 kills + Embalming Ichor x8) render the item
                    // objective at 0/N on the modern client even though the server
                    // permits turn-in. The response will land in QueryHandler, populate
                    // the template, and the next OBJECT_UPDATE for the player (typically
                    // any combat tick or quest-state change) will overlay the correct
                    // item progress.
                    if (entry != null && entry.QuestID != null && entry.QuestID > 0 &&
                        GameData.GetQuestTemplate((uint)entry.QuestID) == null &&
                        GetSession().GameState.ProxyIssuedQuestInfoQueries.Add((uint)entry.QuestID))
                    {
                        WorldPacket queryPacket = new WorldPacket(Opcode.CMSG_QUERY_QUEST_INFO);
                        queryPacket.WriteUInt32((uint)entry.QuestID);
                        SendPacketToServer(queryPacket);
                    }
                }
            }
            int PLAYER_CHOSEN_TITLE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_CHOSEN_TITLE);
            if (PLAYER_CHOSEN_TITLE >= 0 && updateMaskArray[PLAYER_CHOSEN_TITLE])
            {
                updateData.PlayerData.ChosenTitle = updates[PLAYER_CHOSEN_TITLE].Int32Value;
            }
            int PLAYER_VISIBLE_ITEM_1_0 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_VISIBLE_ITEM_1_0);
            if (PLAYER_VISIBLE_ITEM_1_0 >= 0) // vanilla and tbc
            {
                if (!GetSession().GameState.CachedPlayerEnchants.ContainsKey(guid))
                    GetSession().GameState.CachedPlayerEnchants[guid] = new uint[19];

                int offset = LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180) ? 16 : 12;
                for (int i = 0; i < 19; i++)
                {
                    int itemIdIndex = PLAYER_VISIBLE_ITEM_1_0 + i * offset;
                    int permEnchantIndex = PLAYER_VISIBLE_ITEM_1_0 + 1 + i * offset;
                    int tempEnchantIndex = PLAYER_VISIBLE_ITEM_1_0 + 2 + i * offset;
                    if (updateMaskArray[itemIdIndex] || updateMaskArray[permEnchantIndex] || updateMaskArray[tempEnchantIndex])
                    {
                        int itemId = updates.ContainsKey(itemIdIndex) ? updates[itemIdIndex].Int32Value : 0;
                        // Perm takes visual priority; fall back to temp only when perm has no glow.
                        ushort itemVisual = 0;
                        if (updates.ContainsKey(permEnchantIndex))
                            itemVisual = (ushort)GameData.GetItemEnchantVisual(updates[permEnchantIndex].UInt32Value);
                        if (itemVisual == 0 && updates.ContainsKey(tempEnchantIndex))
                            itemVisual = (ushort)GameData.GetItemEnchantVisual(updates[tempEnchantIndex].UInt32Value);

                        // Cache permanent enchant for inspect display
                        if (updates.ContainsKey(permEnchantIndex))
                            GetSession().GameState.CachedPlayerEnchants[guid][i] = updates[permEnchantIndex].UInt32Value;

                        updateData.PlayerData.VisibleItems[i] = new VisibleItem(itemId, 0, itemVisual);
                        // JimsProxy (vanilla synthesized spell stats): mirror the active player's
                        // equipped item ids into session state so the synthesis pass can walk all
                        // 19 slots even on partial updates that only touch one slot.
                        if (guid == GetSession().GameState.CurrentPlayerGuid && i < 19)
                            GetSession().GameState.CurrentEquippedItemIds[i] = itemId;
                    }
                }
            }
            int PLAYER_VISIBLE_ITEM_1_ENTRYID = LegacyVersion.GetUpdateField(PlayerField.PLAYER_VISIBLE_ITEM_1_ENTRYID);
            if (PLAYER_VISIBLE_ITEM_1_ENTRYID >= 0) // wotlk
            {
                int offset = 2;
                for (int i = 0; i < 19; i++)
                {
                    if (updateMaskArray[PLAYER_VISIBLE_ITEM_1_ENTRYID + i * offset])
                    {
                        int itemId = updates[PLAYER_VISIBLE_ITEM_1_ENTRYID + i * offset].Int32Value;
                        updateData.PlayerData.VisibleItems[i] = new VisibleItem(itemId, 0, 0);
                        if (guid == GetSession().GameState.CurrentPlayerGuid && i < 19)
                            GetSession().GameState.CurrentEquippedItemIds[i] = itemId;
                    }
                }
            }
            int PLAYER_FIELD_INV_SLOT_HEAD = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_INV_SLOT_HEAD);
            if (PLAYER_FIELD_INV_SLOT_HEAD >= 0)
            {
                for (int i = 0; i < 23; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_INV_SLOT_HEAD + i * 2])
                        updateData.ActivePlayerData.InvSlots[i] = GetGuidValue(updates, PLAYER_FIELD_INV_SLOT_HEAD + i * 2).To128(GetSession().GameState);
                }
            }
            int PLAYER_FIELD_PACK_SLOT_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_PACK_SLOT_1);
            if (PLAYER_FIELD_PACK_SLOT_1 >= 0)
            {
                for (int i = 0; i < 16; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_PACK_SLOT_1 + i * 2])
                        updateData.ActivePlayerData.PackSlots[i] = GetGuidValue(updates, PLAYER_FIELD_PACK_SLOT_1 + i * 2).To128(GetSession().GameState);
                }
            }
            int PLAYER_FIELD_BANK_SLOT_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_BANK_SLOT_1);
            if (PLAYER_FIELD_BANK_SLOT_1 >= 0)
            {
                int bankSlots = LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180) ? 28 : 24; // 2.0.0.5965 Alpha 
                for (int i = 0; i < bankSlots; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_BANK_SLOT_1 + i * 2])
                        updateData.ActivePlayerData.BankSlots[i] = GetGuidValue(updates, PLAYER_FIELD_BANK_SLOT_1 + i * 2).To128(GetSession().GameState);
                }
            }
            int PLAYER_FIELD_BANKBAG_SLOT_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_BANKBAG_SLOT_1);
            if (PLAYER_FIELD_BANKBAG_SLOT_1 >= 0)
            {
                int bankBagSlots = LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180) ? 7 : 6; // 2.0.0.5965 Alpha 
                for (int i = 0; i < bankBagSlots; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_BANKBAG_SLOT_1 + i * 2])
                        updateData.ActivePlayerData.BankBagSlots[i] = GetGuidValue(updates, PLAYER_FIELD_BANKBAG_SLOT_1 + i * 2).To128(GetSession().GameState);
                }
            }
            int PLAYER_FIELD_VENDORBUYBACK_SLOT_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_VENDORBUYBACK_SLOT_1);
            if (PLAYER_FIELD_VENDORBUYBACK_SLOT_1 >= 0)
            {
                for (int i = 0; i < 12; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_VENDORBUYBACK_SLOT_1 + i * 2])
                        updateData.ActivePlayerData.BuyBackSlots[i] = GetGuidValue(updates, PLAYER_FIELD_VENDORBUYBACK_SLOT_1 + i * 2).To128(GetSession().GameState);
                }
            }
            int PLAYER_FIELD_KEYRING_SLOT_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_KEYRING_SLOT_1);
            if (PLAYER_FIELD_KEYRING_SLOT_1 >= 0)
            {
                for (int i = 0; i < 32; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_KEYRING_SLOT_1 + i * 2])
                        updateData.ActivePlayerData.KeyringSlots[i] = GetGuidValue(updates, PLAYER_FIELD_KEYRING_SLOT_1 + i * 2).To128(GetSession().GameState);
                }
            }

            byte? skin = null;
            byte? face = null;
            byte? hairStyle = null;
            byte? hairColor = null;
            byte? facialHair = null;

            int PLAYER_BYTES = LegacyVersion.GetUpdateField(PlayerField.PLAYER_BYTES);
            if (PLAYER_BYTES >= 0 && updateMaskArray[PLAYER_BYTES])
            {
                skin = (byte)(updates[PLAYER_BYTES].UInt32Value & 0xFF);
                face = (byte)((updates[PLAYER_BYTES].UInt32Value >> 8) & 0xFF);
                hairStyle = (byte)((updates[PLAYER_BYTES].UInt32Value >> 16) & 0xFF);
                hairColor = (byte)((updates[PLAYER_BYTES].UInt32Value >> 24) & 0xFF);
            }

            RestInfo? restInfo = isCreate && guid == GetSession().GameState.CurrentPlayerGuid ? new RestInfo() : null;
            if (restInfo != null)
                restInfo.StateID = (uint)RestState.Normal;

            int PLAYER_BYTES_2 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_BYTES_2);
            if (PLAYER_BYTES_2 >= 0 && updateMaskArray[PLAYER_BYTES_2])
            {
                facialHair = (byte)(updates[PLAYER_BYTES_2].UInt32Value & 0xFF);
                updateData.PlayerData.NumBankSlots = (byte)((updates[PLAYER_BYTES_2].UInt32Value >> 16) & 0xFF);

                if (restInfo == null && guid == GetSession().GameState.CurrentPlayerGuid)
                    restInfo = new RestInfo();
                if (restInfo != null)
                    restInfo.StateID = (byte)((updates[PLAYER_BYTES_2].UInt32Value >> 24) & 0xFF);
            }

            if (skin != null && face != null && hairStyle != null && hairColor != null && facialHair != null)
            {
                Race raceId = Race.None;
                Gender sexId = Gender.None;

                if (updateData.UnitData.RaceId != null)
                    raceId = (Race)updateData.UnitData.RaceId;
                if (updateData.UnitData.SexId != null)
                    sexId = (Gender)updateData.UnitData.SexId;

                if (raceId == Race.None || sexId == Gender.None)
                {
                    PlayerCache? cache;
                    if (GetSession().GameState.CachedPlayers.TryGetValue(guid.To128(GetSession().GameState), out cache))
                    {
                        raceId = cache.RaceId;
                        sexId = cache.SexId;
                    }
                }
                
                if (raceId != Race.None && sexId != Gender.None)
                {
                    var customizations = CharacterCustomizations.ConvertLegacyCustomizationsToModern(raceId, sexId, (byte)skin, (byte)face, (byte)hairStyle, (byte)hairColor, (byte)facialHair);
                    for (int i = 0; i < 5; i++)
                    {
                        updateData.PlayerData.Customizations[i] = customizations[i];
                    }
                }
            }

            int PLAYER_REST_STATE_EXPERIENCE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_REST_STATE_EXPERIENCE);
            if (PLAYER_REST_STATE_EXPERIENCE >= 0 && updateMaskArray[PLAYER_REST_STATE_EXPERIENCE])
            {
                if (restInfo == null && guid == GetSession().GameState.CurrentPlayerGuid)
                    restInfo = new RestInfo();
                if (restInfo != null)
                    restInfo.Threshold = updates[PLAYER_REST_STATE_EXPERIENCE].UInt32Value;
            }

            if (restInfo != null)
                updateData.ActivePlayerData.RestInfo[(byte)RestType.XP] = restInfo;

            int PLAYER_BYTES_3 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_BYTES_3);
            if (PLAYER_BYTES_3 >= 0 && updateMaskArray[PLAYER_BYTES_3])
            {
                ushort genderAndInebriation = (ushort)(updates[PLAYER_BYTES_3].UInt32Value & 0xFFFF);
                updateData.PlayerData.NativeSex = (byte)(genderAndInebriation & 0x1);
                updateData.PlayerData.Inebriation = (byte)(genderAndInebriation & 0xFFFE);
                updateData.PlayerData.PvpTitle = (byte)((updates[PLAYER_BYTES_3].UInt32Value >> 16) & 0xFF); // city protector
                updateData.PlayerData.PvPRank = (byte)((updates[PLAYER_BYTES_3].UInt32Value >> 24) & 0xFF); // honor rank
            }
            int PLAYER_DUEL_TEAM = LegacyVersion.GetUpdateField(PlayerField.PLAYER_DUEL_TEAM);
            if (PLAYER_DUEL_TEAM >= 0 && updateMaskArray[PLAYER_DUEL_TEAM])
            {
                updateData.PlayerData.DuelTeam = updates[PLAYER_DUEL_TEAM].UInt32Value;
            }
            int PLAYER_FARSIGHT = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FARSIGHT);
            if (PLAYER_FARSIGHT >= 0 && updateMaskArray[PLAYER_FARSIGHT])
            {
                updateData.ActivePlayerData.FarsightObject = GetGuidValue(updates, PlayerField.PLAYER_FARSIGHT).To128(GetSession().GameState);
            }
            int PLAYER_FIELD_COMBO_TARGET = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_COMBO_TARGET);
            if (PLAYER_FIELD_COMBO_TARGET >= 0 && updateMaskArray[PLAYER_FIELD_COMBO_TARGET])
            {
                WowGuid128 newComboTarget = GetGuidValue(updates, PlayerField.PLAYER_FIELD_COMBO_TARGET).To128(GetSession().GameState);
                updateData.ActivePlayerData.ComboTarget = newComboTarget;
                // JimsProxy (Rupture-DoT-Lingering-Icon): vanilla 1.12 has no
                // SMSG_UPDATE_COMBO_POINTS opcode; CP and combo target both come through
                // PLAYER_FIELD_* unit-field updates. Mirror the value into our finisher
                // snapshot cache so the SMSG_SPELL_GO snapshot path knows the real CP.
                if (guid == GetSession().GameState.CurrentPlayerGuid)
                    GetSession().GameState.CurrentComboTarget = newComboTarget;
            }
            int PLAYER_FIELD_KNOWN_TITLES = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_KNOWN_TITLES);
            if (PLAYER_FIELD_KNOWN_TITLES >= 0)
            {
                int count = LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056) ? 3 : 2;
                for (int i = 0; i < count; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_KNOWN_TITLES + i])
                        updateData.ActivePlayerData.KnownTitles[i] = updates[PLAYER_FIELD_KNOWN_TITLES + i].UInt32Value;
                }
            }
            int PLAYER_XP = LegacyVersion.GetUpdateField(PlayerField.PLAYER_XP);
            if (PLAYER_XP >= 0 && updateMaskArray[PLAYER_XP])
            {
                updateData.ActivePlayerData.XP = updates[PLAYER_XP].Int32Value;
            }
            int PLAYER_NEXT_LEVEL_XP = LegacyVersion.GetUpdateField(PlayerField.PLAYER_NEXT_LEVEL_XP);
            if (PLAYER_NEXT_LEVEL_XP >= 0 && updateMaskArray[PLAYER_NEXT_LEVEL_XP])
            {
                updateData.ActivePlayerData.NextLevelXP = updates[PLAYER_NEXT_LEVEL_XP].Int32Value;
            }
            int PLAYER_SKILL_INFO_1_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_SKILL_INFO_1_1);
            if (PLAYER_SKILL_INFO_1_1 >= 0)
            {
                for (int i = 0; i < 128; i++)
                {
                    int idIndex = PLAYER_SKILL_INFO_1_1 + i * 3;
                    if (updateMaskArray[idIndex])
                    {
                        updateData.ActivePlayerData.Skill.SkillLineID[i] = (ushort)(updates[idIndex].UInt32Value & 0xFFFF);
                        updateData.ActivePlayerData.Skill.SkillStep[i] = (ushort)((updates[idIndex].UInt32Value >> 16) & 0xFFFF);
            }
                    int valueIndex = idIndex + 1;
                    if (updateMaskArray[valueIndex])
                    {
                        updateData.ActivePlayerData.Skill.SkillRank[i] = (ushort)(updates[valueIndex].UInt32Value & 0xFFFF);
                        updateData.ActivePlayerData.Skill.SkillMaxRank[i] = (ushort)((updates[valueIndex].UInt32Value >> 16) & 0xFFFF);
                    }
                    int bonusIndex = valueIndex + 1;
                    if (updateMaskArray[bonusIndex])
                    {
                        updateData.ActivePlayerData.Skill.SkillTempBonus[i] = (short)(updates[bonusIndex].Int32Value & 0xFFFF);
                        updateData.ActivePlayerData.Skill.SkillPermBonus[i] = (ushort)((updates[bonusIndex].UInt32Value >> 16) & 0xFFFF);
                    }
                }
            }
            int PLAYER_CHARACTER_POINTS1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_CHARACTER_POINTS1);
            if (PLAYER_CHARACTER_POINTS1 >= 0 && updateMaskArray[PLAYER_CHARACTER_POINTS1])
            {
                updateData.ActivePlayerData.CharacterPoints = updates[PLAYER_CHARACTER_POINTS1].Int32Value;
            }
            int PLAYER_TRACK_CREATURES = LegacyVersion.GetUpdateField(PlayerField.PLAYER_TRACK_CREATURES);
            if (PLAYER_TRACK_CREATURES >= 0 && updateMaskArray[PLAYER_TRACK_CREATURES])
            {
                updateData.ActivePlayerData.TrackCreatureMask = updates[PLAYER_TRACK_CREATURES].UInt32Value;
            }
            int PLAYER_TRACK_RESOURCES = LegacyVersion.GetUpdateField(PlayerField.PLAYER_TRACK_RESOURCES);
            if (PLAYER_TRACK_RESOURCES >= 0 && updateMaskArray[PLAYER_TRACK_RESOURCES])
            {
                updateData.ActivePlayerData.TrackResourceMask[0] = updates[PLAYER_TRACK_RESOURCES].UInt32Value;
            }
            int PLAYER_BLOCK_PERCENTAGE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_BLOCK_PERCENTAGE);
            if (PLAYER_BLOCK_PERCENTAGE >= 0 && updateMaskArray[PLAYER_BLOCK_PERCENTAGE])
            {
                updateData.ActivePlayerData.BlockPercentage = updates[PLAYER_BLOCK_PERCENTAGE].FloatValue;
            }
            int PLAYER_DODGE_PERCENTAGE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_DODGE_PERCENTAGE);
            if (PLAYER_DODGE_PERCENTAGE >= 0 && updateMaskArray[PLAYER_DODGE_PERCENTAGE])
            {
                updateData.ActivePlayerData.DodgePercentage = updates[PLAYER_DODGE_PERCENTAGE].FloatValue;
            }
            int PLAYER_PARRY_PERCENTAGE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_PARRY_PERCENTAGE);
            if (PLAYER_PARRY_PERCENTAGE >= 0 && updateMaskArray[PLAYER_PARRY_PERCENTAGE])
            {
                updateData.ActivePlayerData.ParryPercentage = updates[PLAYER_PARRY_PERCENTAGE].FloatValue;
            }
            int PLAYER_EXPERTISE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_EXPERTISE);
            if (PLAYER_EXPERTISE >= 0 && updateMaskArray[PLAYER_EXPERTISE])
            {
                updateData.ActivePlayerData.MainhandExpertise = updates[PLAYER_EXPERTISE].Int32Value;
            }
            int PLAYER_OFFHAND_EXPERTISE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_OFFHAND_EXPERTISE);
            if (PLAYER_OFFHAND_EXPERTISE >= 0 && updateMaskArray[PLAYER_OFFHAND_EXPERTISE])
            {
                updateData.ActivePlayerData.OffhandExpertise = updates[PLAYER_OFFHAND_EXPERTISE].Int32Value;
            }
            int PLAYER_CRIT_PERCENTAGE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_CRIT_PERCENTAGE);
            if (PLAYER_CRIT_PERCENTAGE >= 0 && updateMaskArray[PLAYER_CRIT_PERCENTAGE])
            {
                updateData.ActivePlayerData.CritPercentage = updates[PLAYER_CRIT_PERCENTAGE].FloatValue;
            }
            int PLAYER_RANGED_CRIT_PERCENTAGE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_RANGED_CRIT_PERCENTAGE);
            if (PLAYER_RANGED_CRIT_PERCENTAGE >= 0 && updateMaskArray[PLAYER_RANGED_CRIT_PERCENTAGE])
            {
                updateData.ActivePlayerData.RangedCritPercentage = updates[PLAYER_RANGED_CRIT_PERCENTAGE].FloatValue;
            }
            int PLAYER_OFFHAND_CRIT_PERCENTAGE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_OFFHAND_CRIT_PERCENTAGE);
            if (PLAYER_OFFHAND_CRIT_PERCENTAGE >= 0 && updateMaskArray[PLAYER_OFFHAND_CRIT_PERCENTAGE])
            {
                updateData.ActivePlayerData.OffhandCritPercentage = updates[PLAYER_OFFHAND_CRIT_PERCENTAGE].FloatValue;
            }
            int PLAYER_SPELL_CRIT_PERCENTAGE1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_SPELL_CRIT_PERCENTAGE1);
            if (PLAYER_SPELL_CRIT_PERCENTAGE1 >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[PLAYER_SPELL_CRIT_PERCENTAGE1 + i])
                        updateData.ActivePlayerData.SpellCritPercentage[i] = updates[PLAYER_SPELL_CRIT_PERCENTAGE1 + i].FloatValue;
                }
            }
            int PLAYER_SHIELD_BLOCK = LegacyVersion.GetUpdateField(PlayerField.PLAYER_SHIELD_BLOCK);
            if (PLAYER_SHIELD_BLOCK >= 0 && updateMaskArray[PLAYER_SHIELD_BLOCK])
            {
                updateData.ActivePlayerData.ShieldBlock = updates[PLAYER_SHIELD_BLOCK].Int32Value;
            }
            int PLAYER_EXPLORED_ZONES_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_EXPLORED_ZONES_1);
            if (PLAYER_EXPLORED_ZONES_1 >= 0)
            {
                // JimsProxy (map exploration reset 2026-09-01): see TranslateExploredZones.
                int maxZones = LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180) ? 128 : 64;
                TranslateExploredZones(PLAYER_EXPLORED_ZONES_1, maxZones, updateMaskArray, updates, updateData.ActivePlayerData.ExploredZones);
            }
            int PLAYER_FIELD_COINAGE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_COINAGE);
            if (PLAYER_FIELD_COINAGE >= 0 && updateMaskArray[PLAYER_FIELD_COINAGE])
            {
                updateData.ActivePlayerData.Coinage = updates[PLAYER_FIELD_COINAGE].UInt32Value;
            }
            int PLAYER_FIELD_POSSTAT0 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_POSSTAT0);
            if (PLAYER_FIELD_POSSTAT0 >= 0)
            {
                for (int i = 0; i < 5; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_POSSTAT0 + i])
                    {
                        updateData.UnitData.StatPosBuff[i] = updates[PLAYER_FIELD_POSSTAT0 + i].Int32Value;
                    }
                }
            }
            int PLAYER_FIELD_NEGSTAT0 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_NEGSTAT0);
            if (PLAYER_FIELD_NEGSTAT0 >= 0)
            {
                for (int i = 0; i < 5; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_NEGSTAT0 + i])
                    {
                        updateData.UnitData.StatNegBuff[i] = updates[PLAYER_FIELD_NEGSTAT0 + i].Int32Value;
                    }
                }
            }
            int PLAYER_FIELD_RESISTANCEBUFFMODSPOSITIVE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_RESISTANCEBUFFMODSPOSITIVE);
            if (PLAYER_FIELD_RESISTANCEBUFFMODSPOSITIVE >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_RESISTANCEBUFFMODSPOSITIVE + i])
                    {
                        updateData.UnitData.ResistanceBuffModsPositive[i] = updates[PLAYER_FIELD_RESISTANCEBUFFMODSPOSITIVE + i].Int32Value;
                    }
                }
            }
            int PLAYER_FIELD_RESISTANCEBUFFMODSNEGATIVE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_RESISTANCEBUFFMODSNEGATIVE);
            if (PLAYER_FIELD_RESISTANCEBUFFMODSNEGATIVE >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_RESISTANCEBUFFMODSNEGATIVE + i])
                    {
                        updateData.UnitData.ResistanceBuffModsNegative[i] = updates[PLAYER_FIELD_RESISTANCEBUFFMODSNEGATIVE + i].Int32Value;
                    }
                }
            }
            int PLAYER_FIELD_MOD_DAMAGE_DONE_POS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_MOD_DAMAGE_DONE_POS);
            if (PLAYER_FIELD_MOD_DAMAGE_DONE_POS >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_MOD_DAMAGE_DONE_POS + i])
                        updateData.ActivePlayerData.ModDamageDonePos[i] = updates[PLAYER_FIELD_MOD_DAMAGE_DONE_POS + i].Int32Value;
                }
            }
            int PLAYER_FIELD_MOD_DAMAGE_DONE_NEG = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_MOD_DAMAGE_DONE_NEG);
            if (PLAYER_FIELD_MOD_DAMAGE_DONE_NEG >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_MOD_DAMAGE_DONE_NEG + i])
                        updateData.ActivePlayerData.ModDamageDoneNeg[i] = updates[PLAYER_FIELD_MOD_DAMAGE_DONE_NEG + i].Int32Value;
                }
            }
            int PLAYER_FIELD_MOD_DAMAGE_DONE_PCT = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_MOD_DAMAGE_DONE_PCT);
            if (PLAYER_FIELD_MOD_DAMAGE_DONE_PCT >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_MOD_DAMAGE_DONE_PCT + i])
                        updateData.ActivePlayerData.ModDamageDonePercent[i] = updates[PLAYER_FIELD_MOD_DAMAGE_DONE_PCT + i].FloatValue;
                }
            }
            int PLAYER_FIELD_MOD_HEALING_DONE_POS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_MOD_HEALING_DONE_POS);
            if (PLAYER_FIELD_MOD_HEALING_DONE_POS >= 0 && updateMaskArray[PLAYER_FIELD_MOD_HEALING_DONE_POS])
                updateData.ActivePlayerData.ModHealingDonePos = updates[PLAYER_FIELD_MOD_HEALING_DONE_POS].Int32Value;

            // JimsProxy: synthesize Spell Healing and per-school Spell Damage from equipment-
            // triggered passive auras for vanilla. The vanilla 1.12 protocol has no
            // PLAYER_FIELD_MOD_HEALING_DONE_POS field at all, so the modern client's character
            // sheet "Spell Healing" row would always show 0 without this. Per-school +damage
            // is normally pushed by the legacy server, but Kronos drops fields whose values are
            // zero from the update mask, so a healing-focused class (priest, druid resto) gets
            // null arrays — we fill those gaps here. We never overwrite a server-pushed non-null
            // value to keep the legacy server authoritative when it does push.
            // Inbound updates carry the active player as ObjectType.Player; the conversion to
            // ActivePlayer happens at output-encode time in ObjectUpdateBuilder. So gate on the
            // guid match alone — checking objectType==ActivePlayer here would never fire.
            if (LegacyVersion.ExpansionVersion == 1
                && guid == GetSession().GameState.CurrentPlayerGuid
                && !guid.IsEmpty())
            {
                // The computation lives in SynthesizeVanillaPlayerStats (SynthesizedPlayerStats.cs) so
                // the item-template arrival path can re-emit the same fields.
                SynthesizeVanillaPlayerStats(updateData.ActivePlayerData, fillDamageGaps: true);
            }
            int PLAYER_FIELD_MOD_TARGET_RESISTANCE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_MOD_TARGET_RESISTANCE);
            if (PLAYER_FIELD_MOD_TARGET_RESISTANCE >= 0 && updateMaskArray[PLAYER_FIELD_MOD_TARGET_RESISTANCE])
            {
                updateData.ActivePlayerData.ModTargetResistance = updates[PLAYER_FIELD_MOD_TARGET_RESISTANCE].Int32Value;
            }
            int PLAYER_FIELD_MOD_TARGET_PHYSICAL_RESISTANCE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_MOD_TARGET_PHYSICAL_RESISTANCE);
            if (PLAYER_FIELD_MOD_TARGET_PHYSICAL_RESISTANCE >= 0 && updateMaskArray[PLAYER_FIELD_MOD_TARGET_PHYSICAL_RESISTANCE])
            {
                updateData.ActivePlayerData.ModTargetPhysicalResistance = updates[PLAYER_FIELD_MOD_TARGET_PHYSICAL_RESISTANCE].Int32Value;
            }
            int PLAYER_FIELD_BYTES = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_BYTES);
            if (PLAYER_FIELD_BYTES >= 0 && updateMaskArray[PLAYER_FIELD_BYTES])
            {
                updateData.ActivePlayerData.LocalFlags = (byte)(updates[PLAYER_FIELD_BYTES].UInt32Value & 0xFF);

                if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                {
                    byte comboPoints = (byte)((updates[PLAYER_FIELD_BYTES].UInt32Value >> 8) & 0xFF);
                    Class classId = Class.None;
                    if (updateData.UnitData.ClassId != null)
                        classId = (Class)updateData.UnitData.ClassId;
                    else
                        classId = GetSession().GameState.GetUnitClass(guid.To128(GetSession().GameState));
                    sbyte powerSlot = ClassPowerTypes.GetPowerSlotForClass(classId, PowerType.ComboPoints);
                    if (powerSlot >= 0)
                    {
                        if (powerUpdate != null && guid == GetSession().GameState.CurrentPlayerGuid)
                            powerUpdate.Powers.Add(new PowerUpdatePower(comboPoints, (byte)PowerType.ComboPoints));
                        updateData.UnitData.Power[powerSlot] = comboPoints;
                    }
                    // JimsProxy (Rupture-DoT-Lingering-Icon): vanilla CP source — no
                    // SMSG_UPDATE_COMBO_POINTS opcode exists in 1.12.1, so this is the
                    // only place CurrentComboPoints gets refreshed for vanilla servers.
                    // Cache regardless of class (non-rogue/druid will always read 0).
                    if (guid == GetSession().GameState.CurrentPlayerGuid)
                        GetSession().GameState.CurrentComboPoints = comboPoints;
                }
                else
                    updateData.ActivePlayerData.GrantableLevels = (byte)((updates[PLAYER_FIELD_BYTES].UInt32Value >> 8) & 0xFF);
                
                updateData.ActivePlayerData.MultiActionBars = (byte)((updates[PLAYER_FIELD_BYTES].UInt32Value >> 16) & 0xFF);
                updateData.ActivePlayerData.LifetimeMaxRank = (byte)((updates[PLAYER_FIELD_BYTES].UInt32Value >> 24) & 0xFF);
            }
            int PLAYER_AMMO_ID = LegacyVersion.GetUpdateField(PlayerField.PLAYER_AMMO_ID);
            if (PLAYER_AMMO_ID >= 0 && updateMaskArray[PLAYER_AMMO_ID])
            {
                updateData.ActivePlayerData.AmmoID = updates[PLAYER_AMMO_ID].UInt32Value;
            }
            int PLAYER_SELF_RES_SPELL = LegacyVersion.GetUpdateField(PlayerField.PLAYER_SELF_RES_SPELL);
            if (PLAYER_SELF_RES_SPELL >= 0 && updateMaskArray[PLAYER_SELF_RES_SPELL])
            {
                uint spellId = updates[PLAYER_SELF_RES_SPELL].UInt32Value;
                updateData.ActivePlayerData.SelfResSpells = new List<uint>();
                updateData.ActivePlayerData.SelfResSpells.Add(spellId);
            }
            int PLAYER_FIELD_PVP_MEDALS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_PVP_MEDALS);
            if (PLAYER_FIELD_PVP_MEDALS >= 0 && updateMaskArray[PLAYER_FIELD_PVP_MEDALS])
            {
                updateData.ActivePlayerData.PvpMedals = updates[PLAYER_FIELD_PVP_MEDALS].UInt32Value;
            }
            int PLAYER_FIELD_BUYBACK_PRICE_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_BUYBACK_PRICE_1);
            if (PLAYER_FIELD_BUYBACK_PRICE_1 >= 0)
            {
                for (int i = 0; i < 12; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_BUYBACK_PRICE_1 + i])
                    {
                        updateData.ActivePlayerData.BuybackPrice[i] = updates[PLAYER_FIELD_BUYBACK_PRICE_1 + i].UInt32Value;
                    }
                }
            }
            int PLAYER_FIELD_BUYBACK_TIMESTAMP_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_BUYBACK_TIMESTAMP_1);
            if (PLAYER_FIELD_BUYBACK_TIMESTAMP_1 >= 0)
            {
                for (int i = 0; i < 12; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_BUYBACK_TIMESTAMP_1 + i])
                    {
                        updateData.ActivePlayerData.BuybackTimestamp[i] = updates[PLAYER_FIELD_BUYBACK_TIMESTAMP_1 + i].UInt32Value;
                    }
                }
            }
            int PLAYER_FIELD_SESSION_KILLS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_SESSION_KILLS);
            if (PLAYER_FIELD_SESSION_KILLS >= 0 && updateMaskArray[PLAYER_FIELD_SESSION_KILLS]) // vanilla
            {
                updateData.ActivePlayerData.TodayHonorableKills = (ushort)(updates[PLAYER_FIELD_SESSION_KILLS].UInt32Value & 0xFFFF);
                updateData.ActivePlayerData.TodayDishonorableKills = (ushort)((updates[PLAYER_FIELD_SESSION_KILLS].UInt32Value >> 16) & 0xFFFF);
            }
            int PLAYER_FIELD_KILLS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_KILLS);
            if (PLAYER_FIELD_KILLS >= 0 && updateMaskArray[PLAYER_FIELD_KILLS]) // tbc
            {
                updateData.ActivePlayerData.TodayHonorableKills = (ushort)(updates[PLAYER_FIELD_KILLS].UInt32Value & 0xFFFF);
                updateData.ActivePlayerData.YesterdayHonorableKills = (ushort)((updates[PLAYER_FIELD_KILLS].UInt32Value >> 16) & 0xFFFF);
            }
            int PLAYER_FIELD_YESTERDAY_KILLS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_YESTERDAY_KILLS);
            if (PLAYER_FIELD_YESTERDAY_KILLS >= 0 && updateMaskArray[PLAYER_FIELD_YESTERDAY_KILLS]) // vanilla
            {
                updateData.ActivePlayerData.YesterdayHonorableKills = (ushort)(updates[PLAYER_FIELD_YESTERDAY_KILLS].UInt32Value & 0xFFFF);
                updateData.ActivePlayerData.YesterdayDishonorableKills = (ushort)((updates[PLAYER_FIELD_YESTERDAY_KILLS].UInt32Value >> 16) & 0xFFFF);
            }
            int PLAYER_FIELD_LAST_WEEK_KILLS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_LAST_WEEK_KILLS);
            if (PLAYER_FIELD_LAST_WEEK_KILLS >= 0 && updateMaskArray[PLAYER_FIELD_LAST_WEEK_KILLS]) // vanilla
            {
                updateData.ActivePlayerData.LastWeekHonorableKills = (ushort)(updates[PLAYER_FIELD_LAST_WEEK_KILLS].UInt32Value & 0xFFFF);
                updateData.ActivePlayerData.LastWeekDishonorableKills = (ushort)((updates[PLAYER_FIELD_LAST_WEEK_KILLS].UInt32Value >> 16) & 0xFFFF);
            }
            int PLAYER_FIELD_THIS_WEEK_KILLS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_THIS_WEEK_KILLS);
            if (PLAYER_FIELD_THIS_WEEK_KILLS >= 0 && updateMaskArray[PLAYER_FIELD_THIS_WEEK_KILLS]) // vanilla
            {
                updateData.ActivePlayerData.ThisWeekHonorableKills = (ushort)(updates[PLAYER_FIELD_THIS_WEEK_KILLS].UInt32Value & 0xFFFF);
                updateData.ActivePlayerData.ThisWeekDishonorableKills = (ushort)((updates[PLAYER_FIELD_THIS_WEEK_KILLS].UInt32Value >> 16) & 0xFFFF);
            }
            int PLAYER_FIELD_THIS_WEEK_CONTRIBUTION = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_THIS_WEEK_CONTRIBUTION); // vanilla
            if (PLAYER_FIELD_THIS_WEEK_CONTRIBUTION < 0)
                PLAYER_FIELD_THIS_WEEK_CONTRIBUTION = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_TODAY_CONTRIBUTION); // tbc
            if (PLAYER_FIELD_THIS_WEEK_CONTRIBUTION >= 0 && updateMaskArray[PLAYER_FIELD_THIS_WEEK_CONTRIBUTION])
            {
                updateData.ActivePlayerData.ThisWeekContribution = updates[PLAYER_FIELD_THIS_WEEK_CONTRIBUTION].UInt32Value;
            }
            int PLAYER_FIELD_LIFETIME_HONORABLE_KILLS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_LIFETIME_HONORABLE_KILLS);
            if (PLAYER_FIELD_LIFETIME_HONORABLE_KILLS >= 0 && updateMaskArray[PLAYER_FIELD_LIFETIME_HONORABLE_KILLS])
            {
                updateData.ActivePlayerData.LifetimeHonorableKills = updates[PLAYER_FIELD_LIFETIME_HONORABLE_KILLS].UInt32Value;
            }
            int PLAYER_FIELD_LIFETIME_DISHONORABLE_KILLS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_LIFETIME_DISHONORABLE_KILLS);
            if (PLAYER_FIELD_LIFETIME_DISHONORABLE_KILLS >= 0 && updateMaskArray[PLAYER_FIELD_LIFETIME_DISHONORABLE_KILLS]) // vanilla
            {
                updateData.ActivePlayerData.LifetimeDishonorableKills = updates[PLAYER_FIELD_LIFETIME_DISHONORABLE_KILLS].UInt32Value;
            }
            int PLAYER_FIELD_YESTERDAY_CONTRIBUTION = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_YESTERDAY_CONTRIBUTION);
            if (PLAYER_FIELD_YESTERDAY_CONTRIBUTION >= 0 && updateMaskArray[PLAYER_FIELD_YESTERDAY_CONTRIBUTION])
            {
                updateData.ActivePlayerData.YesterdayContribution = updates[PLAYER_FIELD_YESTERDAY_CONTRIBUTION].UInt32Value;
            }
            int PLAYER_FIELD_LAST_WEEK_CONTRIBUTION = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_LAST_WEEK_CONTRIBUTION);
            if (PLAYER_FIELD_LAST_WEEK_CONTRIBUTION >= 0 && updateMaskArray[PLAYER_FIELD_LAST_WEEK_CONTRIBUTION]) // vanilla
            {
                updateData.ActivePlayerData.LastWeekContribution = updates[PLAYER_FIELD_LAST_WEEK_CONTRIBUTION].UInt32Value;
            }
            int PLAYER_FIELD_LAST_WEEK_RANK = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_LAST_WEEK_RANK);
            if (PLAYER_FIELD_LAST_WEEK_RANK >= 0 && updateMaskArray[PLAYER_FIELD_LAST_WEEK_RANK]) // vanilla
            {
                updateData.ActivePlayerData.LastWeekRank = updates[PLAYER_FIELD_LAST_WEEK_RANK].UInt32Value;
            }
            int PLAYER_FIELD_BYTES2 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_BYTES2);
            if (PLAYER_FIELD_BYTES2 >= 0 && updateMaskArray[PLAYER_FIELD_BYTES2])
            {
                updateData.ActivePlayerData.PvPRankProgress = (byte)(updates[PLAYER_FIELD_BYTES2].UInt32Value & 0xFF);
                updateData.ActivePlayerData.AuraVision = (byte)((updates[PLAYER_FIELD_BYTES2].UInt32Value >> 8) & 0xFF);
            }
            int PLAYER_FIELD_WATCHED_FACTION_INDEX = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_WATCHED_FACTION_INDEX);
            if (PLAYER_FIELD_WATCHED_FACTION_INDEX >= 0 && updateMaskArray[PLAYER_FIELD_WATCHED_FACTION_INDEX])
            {
                updateData.ActivePlayerData.WatchedFactionIndex = updates[PLAYER_FIELD_WATCHED_FACTION_INDEX].Int32Value;
            }
            int PLAYER_FIELD_COMBAT_RATING_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_COMBAT_RATING_1);
            if (PLAYER_FIELD_COMBAT_RATING_1 >= 0)
            {
                for (int i = 0; i < 20; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_COMBAT_RATING_1 + i])
                    {
                        updateData.ActivePlayerData.CombatRatings[i] = updates[PLAYER_FIELD_COMBAT_RATING_1 + i].Int32Value;
                    }
                }
            }
            int PLAYER_FIELD_ARENA_TEAM_INFO_1_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_ARENA_TEAM_INFO_1_1);
            if (PLAYER_FIELD_ARENA_TEAM_INFO_1_1 >= 0)
            {
                int teamIdOffset = 0;
                //int teamMemberOffset = 1;
                int teamGamesWeekOffset = 2;
                int teamGamesSeasonOffset = 3;
                int teamWinsSeasonOffset = 4;
                int teamPersonalRatingOffset = 5;
                int sizePerEntry = 6;
                for (int i = 0; i < 3; i++)
                {
                    int startOffset = PLAYER_FIELD_ARENA_TEAM_INFO_1_1 + i * sizePerEntry;
                    
                    if (updateMaskArray[startOffset + teamIdOffset] &&
                        guid == GetSession().GameState.CurrentPlayerGuid)
                    {
                        uint teamId = GetSession().GameState.CurrentArenaTeamIds[i] = updates[startOffset + teamIdOffset].UInt32Value;

                        if (teamId != 0)
                        {
                            WorldPacket packet = new WorldPacket(Opcode.CMSG_ARENA_TEAM_QUERY);
                            packet.WriteUInt32(teamId);
                            SendPacketToServer(packet);

                            WorldPacket packet2 = new WorldPacket(Opcode.CMSG_ARENA_TEAM_ROSTER);
                            packet2.WriteUInt32(teamId);
                            SendPacketToServer(packet2);
                        }
                        else
                        {
                            ArenaTeamRosterResponse response = new ArenaTeamRosterResponse();
                            response.TeamSize = ModernVersion.GetArenaTeamSizeFromIndex((uint)i);
                            SendPacketToClient(response);
                        }
                    }
                    
                    /*
                    if (updateMaskArray[startOffset + teamMemberOffset])
                    {
                        if (updateData.ActivePlayerData.PvpInfo[i] == null)
                            updateData.ActivePlayerData.PvpInfo[i] = new PVPInfo();

                        updateData.ActivePlayerData.PvpInfo[i].Captain = updates[startOffset + teamMemberOffset].Int32Value;
                    }
                    */
                    if (updateMaskArray[startOffset + teamGamesWeekOffset])
                    {
                        if (updateData.ActivePlayerData.PvpInfo[i] == null)
                            updateData.ActivePlayerData.PvpInfo[i] = new PVPInfo();

                        updateData.ActivePlayerData.PvpInfo[i].WeeklyPlayed = updates[startOffset + teamGamesWeekOffset].UInt32Value;
                    }
                    if (updateMaskArray[startOffset + teamGamesSeasonOffset])
                    {
                        if (updateData.ActivePlayerData.PvpInfo[i] == null)
                            updateData.ActivePlayerData.PvpInfo[i] = new PVPInfo();

                        updateData.ActivePlayerData.PvpInfo[i].SeasonPlayed = updates[startOffset + teamGamesSeasonOffset].UInt32Value;
                    }
                    if (updateMaskArray[startOffset + teamWinsSeasonOffset])
                    {
                        if (updateData.ActivePlayerData.PvpInfo[i] == null)
                            updateData.ActivePlayerData.PvpInfo[i] = new PVPInfo();

                        updateData.ActivePlayerData.PvpInfo[i].SeasonWon = updates[startOffset + teamWinsSeasonOffset].UInt32Value;
                    }
                    if (updateMaskArray[startOffset + teamPersonalRatingOffset])
                    {
                        if (updateData.ActivePlayerData.PvpInfo[i] == null)
                            updateData.ActivePlayerData.PvpInfo[i] = new PVPInfo();

                        updateData.ActivePlayerData.PvpInfo[i].Rating = updates[startOffset + teamPersonalRatingOffset].UInt32Value;
                    }
                }
            }
            if (guid == GetSession().GameState.CurrentPlayerGuid && ModernVersion.ExpansionVersion > 1)
            {
                int PLAYER_FIELD_HONOR_CURRENCY = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_HONOR_CURRENCY);
                int PLAYER_FIELD_ARENA_CURRENCY = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_ARENA_CURRENCY);
                if (PLAYER_FIELD_HONOR_CURRENCY >= 0 && PLAYER_FIELD_ARENA_CURRENCY >= 0 &&
                   (updateMaskArray[PLAYER_FIELD_HONOR_CURRENCY] || updateMaskArray[PLAYER_FIELD_ARENA_CURRENCY]))
                {
                    SetupCurrency currencies = new SetupCurrency();
                    if (updates.ContainsKey(PLAYER_FIELD_ARENA_CURRENCY))
                    {
                        SetupCurrency.Record honor = new SetupCurrency.Record();
                        honor.Type = (uint)Currency.ArenaPoints;
                        honor.Quantity = updates[PLAYER_FIELD_ARENA_CURRENCY].UInt32Value;
                        currencies.Data.Add(honor);
                    }
                    if (updates.ContainsKey(PLAYER_FIELD_HONOR_CURRENCY))
                    {
                        SetupCurrency.Record honor = new SetupCurrency.Record();
                        honor.Type = (uint)Currency.HonorPoints;
                        honor.Quantity = updates[PLAYER_FIELD_HONOR_CURRENCY].UInt32Value;
                        currencies.Data.Add(honor);
                    }
                    SendPacketToClient(currencies);
                }
            }
            int PLAYER_FIELD_MOD_MANA_REGEN = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_MOD_MANA_REGEN);
            if (PLAYER_FIELD_MOD_MANA_REGEN >= 0 && updateMaskArray[PLAYER_FIELD_MOD_MANA_REGEN])
            {
                updateData.UnitData.ModPowerRegen[0] = updates[PLAYER_FIELD_MOD_MANA_REGEN].FloatValue;
            }
            int PLAYER_FIELD_MAX_LEVEL = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_MAX_LEVEL);
            if (PLAYER_FIELD_MAX_LEVEL >= 0 && updateMaskArray[PLAYER_FIELD_MAX_LEVEL])
            {
                updateData.ActivePlayerData.MaxLevel = updates[PLAYER_FIELD_MAX_LEVEL].Int32Value;
            }
            int PLAYER_FIELD_DAILY_QUESTS_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_DAILY_QUESTS_1);
            if (PLAYER_FIELD_DAILY_QUESTS_1 >= 0 && guid == GetSession().GameState.CurrentPlayerGuid)
            {
                for (int i = 0; i < 25; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_DAILY_QUESTS_1 + i])
                    {
                        GetSession().GameState.SetDailyQuestSlot((uint)i, updates[PLAYER_FIELD_DAILY_QUESTS_1 + i].UInt32Value);
                        updateData.ActivePlayerData.HasDailyQuestsUpdate = true;
                    }
                }
            }
        }

        // GameObject Fields
        if (objectType == ObjectType.GameObject)
        {
            int GAMEOBJECT_FIELD_CREATED_BY = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_FIELD_CREATED_BY);
            if (GAMEOBJECT_FIELD_CREATED_BY >= 0 && updateMaskArray[GAMEOBJECT_FIELD_CREATED_BY])
            {
                updateData.GameObjectData.CreatedBy = GetGuidValue(updates, GameObjectField.GAMEOBJECT_FIELD_CREATED_BY).To128(GetSession().GameState);
            }
            int GAMEOBJECT_DISPLAYID = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_DISPLAYID);
            if (GAMEOBJECT_DISPLAYID >= 0 && updateMaskArray[GAMEOBJECT_DISPLAYID])
            {
                updateData.GameObjectData.DisplayID = updates[GAMEOBJECT_DISPLAYID].Int32Value;
            }
            int GAMEOBJECT_FLAGS = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_FLAGS);
            if (GAMEOBJECT_FLAGS >= 0 && updateMaskArray[GAMEOBJECT_FLAGS])
            {
                uint legacyRaw = updates[GAMEOBJECT_FLAGS].UInt32Value;
                var legacyFlags = (GameObjectFlagsLegacy)legacyRaw;
                var modernFlags = legacyFlags.ToModern();

                // MC Runes of Warding (176951-176957): vanilla GO_FLAG_NO_INTERACT only blocked
                // right-click; modern NOT_SELECTABLE also blocks spell-cursor OPEN_LOCK targeting
                // (Quintessence dousing fails "Out of range" client-side). Strip it — and ONLY it:
                // injecting dyn LO_NO_INTERACT blocks the cast too, and any dynflags-only values
                // update silently cleared it anyway (the May GM test that said otherwise was
                // confounded by exactly that). See HermesProxy issue #374.
                // ObjectData.EntryID is null on values updates (mask lacks OBJECT_FIELD_ENTRY) — derive from guid so the boss-death InUse toggle doesn't re-add NotSelectable.
                uint entry = updateData.ObjectData.EntryID.HasValue ? (uint)updateData.ObjectData.EntryID.Value : guid.GetEntry();
                // Transport guids pack different data into the entry bits — require a real GameObject guid so nothing outside the 7 MC runes can alias into the override.
                bool isMcRune = entry >= 176951 && entry <= 176957 && guid.GetHighType() == HighGuidType.GameObject;
                // Kronos rune flags are identical for boss-alive and boss-dead-undoused (raw 48); InUse (raw 49) means already doused. Targetability is gated on the paired boss's observed life state (see IsMcRuneDouseable) so a consumable Quintessence can't be wasted on a boss-alive rune.
                bool mcRuneDouseable = false;
                if (isMcRune)
                {
                    GetSession().GameState.McRunesSeen[entry] = (guid, legacyRaw);
                    mcRuneDouseable = IsMcRuneDouseable(entry, legacyFlags);
                }
                if (mcRuneDouseable)
                    modernFlags &= ~GameObjectFlagsModern.NotSelectable;

                updateData.GameObjectData.Flags = (uint)modernFlags;

                Log.Event("gameobject.flags.translated", new
                {
                    guid = guid.ToString(),
                    entry = entry,
                    legacy_raw = legacyRaw,
                    legacy_flags = legacyFlags.ToString(),
                    modern_flags = modernFlags.ToString(),
                    is_mc_rune = isMcRune,
                    mc_rune_override_applied = mcRuneDouseable,
                });
            }
            int GAMEOBJECT_ROTATION = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_ROTATION);
            if (GAMEOBJECT_ROTATION >= 0 && updateData.CreateData != null && updateData.CreateData.MoveInfo != null)
            {
                for (int i = 0; i < 4; i++)
                {
                    if (updateMaskArray[GAMEOBJECT_ROTATION + i])
                        updateData.CreateData.MoveInfo.Rotation[i] = updates[GAMEOBJECT_ROTATION + i].FloatValue;
                }

                // Fix for invalid movement of Deeprun Tram, some carts were going through the wall (in the opposite direction)
                // Entry IDs of Trams:
                const int tramSouthEastmost = 176080;
                const int tramNorthMiddle = 176081;
                const int tramSouthMiddle = 176082;
                const int tramSouthWestmost = 176083;
                const int tramNorthWestmost = 176084;
                const int tramNorthEastmost = 176085;
                const int zangarmarshElevator = 183177;

                switch (updateData.ObjectData.EntryID)
                {
                    case tramSouthEastmost:
                    case tramNorthWestmost:
                    case tramNorthEastmost:
                    {
                        var rot = updateData.CreateData.MoveInfo.Rotation.AsEulerAngles();
                        rot.Yaw *= -1; // Rotate the cart content by 180°, so players who stand on the left side of the cart are actually on the left side
                        updateData.CreateData.MoveInfo.Rotation = rot.AsQuaternion();
                        break;
                    }
                }

                switch (updateData.ObjectData.EntryID)
                {
                    case tramSouthEastmost:
                    case tramNorthMiddle:
                    case tramSouthMiddle:
                    case tramSouthWestmost:
                    case tramNorthWestmost:
                    case tramNorthEastmost:
                    {
                        // Quaternion to rotate the pivot point of the transport movement by 180°
                        updateData.GameObjectData.ParentRotation = new float?[] { -4.371139E-08f, 0, 1, 0 };
                        break;
                    }
                    case zangarmarshElevator:
                    {
                        // Super weird angle -88°
                        updateData.GameObjectData.ParentRotation = new float?[] { 0, 0, -0.69465846f, 0.7193397f };
                        break;
                    }
                }
            }
            int GAMEOBJECT_STATE = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_STATE);
            if (GAMEOBJECT_STATE >= 0 && updateMaskArray[GAMEOBJECT_STATE])
            {
                updateData.GameObjectData.State = (sbyte)updates[GAMEOBJECT_STATE].Int32Value;

                // MIRASU (mc-rune-dousing): GO state is the only remaining candidate for distinguishing boss-alive vs boss-dead-undoused on Kronos (flags are identical, circle GO respawns on reload).
                uint goEntry = guid.GetEntry();
                // MIRASU (mc-rune-dousing): circles carry no GAMEOBJECT_FLAGS, so register their guid here (state is always present on creates) for the doused-rune suppression flush.
                if (goEntry >= 178187 && goEntry <= 178193)
                    GetSession().GameState.McCirclesSeen[goEntry] = guid;
                if ((goEntry >= 176951 && goEntry <= 176957) || (goEntry >= 178187 && goEntry <= 178193))
                    Log.Event("gameobject.state.translated", new
                    {
                        guid = guid.ToString(),
                        entry = goEntry,
                        state = updateData.GameObjectData.State,
                        is_create = updateData.CreateData != null,
                    });
            }
            int GAMEOBJECT_DYN_FLAGS = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_DYN_FLAGS);
            if (GAMEOBJECT_DYN_FLAGS >= 0 && updateMaskArray[GAMEOBJECT_DYN_FLAGS])
            {
                uint oldValue = 0;
                if (updateData.ObjectData.DynamicFlags != null)
                    oldValue = (uint)updateData.ObjectData.DynamicFlags;
                else if (!guid.IsTransport())
                    oldValue = 4294901760;

                GameObjectDynamicFlagsLegacy flags = (GameObjectDynamicFlagsLegacy)(updates[GAMEOBJECT_DYN_FLAGS].UInt32Value);
                updateData.ObjectData.DynamicFlags = (oldValue | (uint)flags.CastFlags<GameObjectDynamicFlagsModern>());

                // MIRASU (mc-rune-dousing): MC entries only — Kronos re-sends GO dynflags ~2s per in-range GO, logging all of them bloats the JSONL.
                uint dynEntry = guid.GetEntry();
                if ((dynEntry >= 176951 && dynEntry <= 176957) || (dynEntry >= 178187 && dynEntry <= 178193))
                    Log.Event("gameobject.dynflags.translated", new
                    {
                        guid = guid.ToString(),
                        entry = dynEntry,
                        legacy_raw = updates[GAMEOBJECT_DYN_FLAGS].UInt32Value,
                        old_value = oldValue,
                        new_value = updateData.ObjectData.DynamicFlags,
                    });
            }
            int GAMEOBJECT_FACTION = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_FACTION);
            if (GAMEOBJECT_FACTION >= 0 && updateMaskArray[GAMEOBJECT_FACTION])
            {
                updateData.GameObjectData.FactionTemplate = updates[GAMEOBJECT_FACTION].Int32Value;
            }
            int GAMEOBJECT_TYPE_ID = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_TYPE_ID);
            if (GAMEOBJECT_TYPE_ID >= 0 && updateMaskArray[GAMEOBJECT_TYPE_ID])
            {
                sbyte goType = (sbyte)updates[GAMEOBJECT_TYPE_ID].Int32Value;

                // Rookery Egg (175124): vanilla GO type is TRAP (6), which fires Summon Rookery
                // Whelp on proximity. The 1.14 client won't let you select/spell-target a TRAP, so
                // the Eggscilloscope (Freeze Rookery Egg 15748) finds no valid target. Present it
                // as GOOBER (10) — a selectable "use/activate" quest object — so the client can
                // target it. The whelp-spawn trap is server-side and unaffected. See #387.
                if (updateData.ObjectData.EntryID == 175124 && goType == 6)
                    goType = 10;

                updateData.GameObjectData.TypeID = goType;
            }
            int GAMEOBJECT_LEVEL = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_LEVEL);
            if (GAMEOBJECT_LEVEL >= 0 && updateMaskArray[GAMEOBJECT_LEVEL])
            {
                updateData.GameObjectData.Level = updates[GAMEOBJECT_LEVEL].Int32Value;
            }
            int GAMEOBJECT_ARTKIT = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_ARTKIT);
            if (GAMEOBJECT_ARTKIT >= 0 && updateMaskArray[GAMEOBJECT_ARTKIT])
            {
                updateData.GameObjectData.ArtKit = (byte)updates[GAMEOBJECT_ARTKIT].UInt32Value;
            }
        }

        // DynamicObject Fields
        if (objectType == ObjectType.DynamicObject)
        {
            int DYNAMICOBJECT_CASTER = LegacyVersion.GetUpdateField(DynamicObjectField.DYNAMICOBJECT_CASTER);
            if (DYNAMICOBJECT_CASTER >= 0 && updateMaskArray[DYNAMICOBJECT_CASTER])
            {
                updateData.DynamicObjectData.Caster = GetGuidValue(updates, DynamicObjectField.DYNAMICOBJECT_CASTER).To128(GetSession().GameState);
            }
            int DYNAMICOBJECT_SPELLID = LegacyVersion.GetUpdateField(DynamicObjectField.DYNAMICOBJECT_SPELLID);
            if (DYNAMICOBJECT_SPELLID >= 0 && updateMaskArray[DYNAMICOBJECT_SPELLID])
            {
                updateData.DynamicObjectData.SpellID = updates[DYNAMICOBJECT_SPELLID].Int32Value;
                updateData.DynamicObjectData.SpellXSpellVisualID = (int)GameData.GetSpellVisual((uint)updateData.DynamicObjectData.SpellID);
            }
            int DYNAMICOBJECT_RADIUS = LegacyVersion.GetUpdateField(DynamicObjectField.DYNAMICOBJECT_RADIUS);
            if (DYNAMICOBJECT_RADIUS >= 0 && updateMaskArray[DYNAMICOBJECT_RADIUS])
            {
                updateData.DynamicObjectData.Radius = updates[DYNAMICOBJECT_RADIUS].FloatValue;
            }
        }

        // Corpse Fields
        if (objectType == ObjectType.Corpse)
        {
            int CORPSE_FIELD_OWNER = LegacyVersion.GetUpdateField(CorpseField.CORPSE_FIELD_OWNER);
            if (CORPSE_FIELD_OWNER >= 0 && updateMaskArray[CORPSE_FIELD_OWNER])
            {
                updateData.CorpseData.Owner = GetGuidValue(updates, CorpseField.CORPSE_FIELD_OWNER).To128(GetSession().GameState);
            }
            int CORPSE_FIELD_DISPLAY_ID = LegacyVersion.GetUpdateField(CorpseField.CORPSE_FIELD_DISPLAY_ID);
            if (CORPSE_FIELD_DISPLAY_ID >= 0 && updateMaskArray[CORPSE_FIELD_DISPLAY_ID])
            {
                updateData.CorpseData.DisplayID = updates[CORPSE_FIELD_DISPLAY_ID].UInt32Value;
            }
            int CORPSE_FIELD_ITEM = LegacyVersion.GetUpdateField(CorpseField.CORPSE_FIELD_ITEM);
            if (CORPSE_FIELD_ITEM >= 0)
            {
                for (int i = 0; i < 19; i++)
                {
                    if (updateMaskArray[CORPSE_FIELD_ITEM + i])
                        updateData.CorpseData.Items[i] = updates[CORPSE_FIELD_ITEM + i].UInt32Value;
                }
            }
            int CORPSE_FIELD_BYTES_1 = LegacyVersion.GetUpdateField(CorpseField.CORPSE_FIELD_BYTES_1);
            if (CORPSE_FIELD_BYTES_1 >= 0 && updateMaskArray[CORPSE_FIELD_BYTES_1])
            {
                updateData.CorpseData.RaceId = (byte)((updates[CORPSE_FIELD_BYTES_1].UInt32Value >> 8) & 0xFF);
                updateData.CorpseData.SexId = (byte)((updates[CORPSE_FIELD_BYTES_1].UInt32Value >> 16) & 0xFF);
                byte skin = (byte)((updates[CORPSE_FIELD_BYTES_1].UInt32Value >> 24) & 0xFF);

                int CORPSE_FIELD_BYTES_2 = LegacyVersion.GetUpdateField(CorpseField.CORPSE_FIELD_BYTES_2);
                if (CORPSE_FIELD_BYTES_2 >= 0 && updateMaskArray[CORPSE_FIELD_BYTES_2])
                {
                    byte face = (byte)(updates[CORPSE_FIELD_BYTES_2].UInt32Value & 0xFF);
                    byte hairStyle = (byte)((updates[CORPSE_FIELD_BYTES_2].UInt32Value >> 8) & 0xFF);
                    byte hairColor = (byte)((updates[CORPSE_FIELD_BYTES_2].UInt32Value >> 16) & 0xFF);
                    byte facialHair = (byte)((updates[CORPSE_FIELD_BYTES_2].UInt32Value >> 24) & 0xFF);

                    var customizations = CharacterCustomizations.ConvertLegacyCustomizationsToModern((Race)updateData.CorpseData.RaceId, (Gender)updateData.CorpseData.SexId, (byte)skin, (byte)face, (byte)hairStyle, (byte)hairColor, (byte)facialHair);
                    for (int i = 0; i < 5; i++)
                    {
                        updateData.CorpseData.Customizations[i] = customizations[i];
                    }
                }
            }
            int CORPSE_FIELD_GUILD = LegacyVersion.GetUpdateField(CorpseField.CORPSE_FIELD_GUILD);
            if (CORPSE_FIELD_GUILD >= 0 && updateMaskArray[CORPSE_FIELD_GUILD])
            {
                updateData.CorpseData.GuildGUID = WowGuid128.Create(HighGuidType703.Guild, updates[CORPSE_FIELD_GUILD].UInt32Value);
            }
            int CORPSE_FIELD_FLAGS = LegacyVersion.GetUpdateField(CorpseField.CORPSE_FIELD_FLAGS);
            if (CORPSE_FIELD_FLAGS >= 0 && updateMaskArray[CORPSE_FIELD_FLAGS])
            {
                updateData.CorpseData.Flags = updates[CORPSE_FIELD_FLAGS].UInt32Value;

                // These flags have a different meaning in modern client.
                if (updateData.CorpseData.Flags.HasAnyFlag(CorpseFlags.HideHelm))
                {
                    updateData.CorpseData.Flags &= ~(uint)CorpseFlags.HideHelm;
                    updateData.CorpseData.Items[EquipmentSlot.Head] = null;
                }
                if (updateData.CorpseData.Flags.HasAnyFlag(CorpseFlags.HideCloak))
                {
                    updateData.CorpseData.Flags &= ~(uint)CorpseFlags.HideCloak;
                    updateData.CorpseData.Items[EquipmentSlot.Cloak] = null;
                }
            }
            int CORPSE_FIELD_DYNAMIC_FLAGS = LegacyVersion.GetUpdateField(CorpseField.CORPSE_FIELD_DYNAMIC_FLAGS);
            if (CORPSE_FIELD_DYNAMIC_FLAGS >= 0 && updateMaskArray[CORPSE_FIELD_DYNAMIC_FLAGS])
            {
                updateData.CorpseData.DynamicFlags = updates[CORPSE_FIELD_DYNAMIC_FLAGS].UInt32Value;
            }
        }

        // JimsProxy (unit-scale, v1): players and humanoid NPCs get SCALE_X / the client's own
        // display factor (UnitScaleHandler.cs). Runs first: the May block below keeps sizing pets
        // (its pet branch wins for a pet) and every other creature, and skips humanoid displays.
        TranslateUnitScale(updateMaskArray, updates, objectType, updateData, guid);

        // JimsProxy (pet-scale-vanilla-parity): the local player's pet (warlock
        // or hunter) renders at the wrong size in modern 1.14 Classic vs vanilla
        // 1.12 reference. Modern Classic's per-display CreatureModelScale
        // dropped the intrinsic M_native that vanilla M2 files baked in, so the
        // proxy applies a per-family correction K via inverse-CMS bake-in:
        //
        //   emit (wire / CMS) × K
        //   modern renders emit × CMS × ModelScale = wire × K × ModelScale
        //   ≈ vanilla's wire × M_native when K is chosen per family.
        //
        // K resolution (see pet block below):
        //   1. Primary — CreatureFamily DBC MaxScale (e.g. bat 0.7, boar 1.0,
        //      wolf 1.0, imp 0.5). The vanilla server already lerps level
        //      growth via wire SCALE_X, so we use the family-flat MaxScale.
        //   2. Fallback when CreatureTemplate hasn't been received yet —
        //      legacy K_hunter / K_warlock constants. Pet GUID is recorded in
        //      PetScaleResolvePending so QueryHandler re-emits SCALE_X with
        //      the correct K once the template arrives.
        //
        // Server-side combat reach and bounding radius are untouched, so range
        // checks, melee hit detection, and ability targeting are unchanged.
        // Only the visual scale forwarded to the client is modified; click
        // hitbox grows with the visual.
        //
        // Detection: prefer CurrentPetGuid match (set when SMSG_PET_SPELLS_MESSAGE
        // arrives, typically before the pet's first CREATE_OBJECT). Fallback
        // to SUMMONEDBY in this update matching CurrentPlayerGuid so the first
        // CREATE_OBJECT for a pet (which carries SUMMONEDBY) gets normalized
        // even if CurrentPetGuid hasn't latched yet. Only fires when SCALE_X
        // is present in this update (Scale != null) — a delta values update
        // without SCALE_X leaves the already-normalized scale sticky on the
        // client and avoids compounding multiplications across updates.
        const float K_hunter  = 1.5f;   // fallback only — pre-family-table tuning
        const float K_warlock = 0.75f;  // fallback only — pre-family-table tuning
        if (LegacyVersion.ExpansionVersion == 1
            && updateData.ObjectData.Scale != null
            && (objectType == ObjectType.Unit || objectType == ObjectType.Player || objectType == ObjectType.ActivePlayer))
        {
            var localPlayerGuid = Session.GameState.CurrentPlayerGuid;
            var currentPetGuid = Session.GameState.CurrentPetGuid;
            bool isLocalPet = (currentPetGuid != default && guid == currentPetGuid)
                              || (localPlayerGuid != default
                                  && updateData.UnitData.SummonedBy != null
                                  && (WowGuid128)updateData.UnitData.SummonedBy == localPlayerGuid);

            // DisplayID for CMS lookup. Prefer current update (most up-to-date for
            // shapeshift/morph cases); fall back to GameState cache for delta updates.
            int displayId = 0;
            int UNIT_FIELD_DISPLAYID_idx = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_DISPLAYID);
            if (UNIT_FIELD_DISPLAYID_idx >= 0
                && UNIT_FIELD_DISPLAYID_idx < updateMaskArray.Length
                && updateMaskArray[UNIT_FIELD_DISPLAYID_idx])
                displayId = updates[UNIT_FIELD_DISPLAYID_idx].Int32Value;
            else
                displayId = Session.GameState.GetLegacyFieldValueInt32(guid, UnitField.UNIT_FIELD_DISPLAYID);

            float rawScale = (float)updateData.ObjectData.Scale;
            float cms = 0f;
            if (displayId > 0)
                cms = GameData.GetDisplayInfo((uint)displayId).DisplayScale;

            if (isLocalPet)
            {
                bool isWarlockPet = WarlockPetDisplayIds.Contains(displayId);

                // JimsProxy (pet-scale-family-table): primary K comes from the
                // Classic 1.14 CreatureFamily DBC, using each family's MaxScale
                // value as a flat correction. We deliberately do NOT lerp by
                // pet level — the vanilla server already applies the
                // MinScale→MaxScale lerp via UNIT_FIELD_SCALE_X on the wire
                // (verified empirically: Bruce L16 boar arrived with
                // raw_scale=0.7 = the exact 0.6→1.0 lerp value for boar at L16).
                // Applying the lerp a second time on the proxy would
                // double-multiply and undersize every pet.
                //
                // MaxScale acts as the per-family M_native/ModelScale correction
                // the modern client is missing — Blizzard's 1.14 Classic data
                // dropped the per-model intrinsic scale that vanilla 1.12 baked
                // into M2 files. Validated values: bat 0.7, boar 1.0, wolf 1.0,
                // cat 1.1, voidwalker 0.8, imp 0.5, succubus 1.0.
                //
                // Family lookup chain:
                //   1. petEntry = OBJECT_FIELD_ENTRY (creature_template ID).
                //      For Pet-high-GUIDs, guid.GetEntry() returns the pet
                //      INSTANCE number — different from the template ID.
                //   2. GameData.GetCreatureTemplate(entry).Family — populated
                //      by QueryHandler when the creature is queried (either by
                //      the modern client or by the proxy itself, see below).
                //   3. GameData.GetPetFamilyScale(family) → family.MaxScale.
                //
                // Fallback when CreatureTemplate isn't cached yet: legacy
                // K_hunter=1.5 / K_warlock=0.75 constants, and the pet GUID is
                // recorded in PetScaleResolvePending so the next
                // SMSG_QUERY_CREATURE_RESPONSE for this entry can re-emit
                // SCALE_X with the correct K.
                int petEntry = updateData.ObjectData.EntryID != null
                    ? (int)updateData.ObjectData.EntryID
                    : Session.GameState.GetLegacyFieldValueInt32(guid, ObjectField.OBJECT_FIELD_ENTRY);
                int familyId = 0;
                float? familyTableK = null;
                string? familyName = null;
                if (petEntry > 0)
                {
                    var template = GameData.GetCreatureTemplate((uint)petEntry);
                    if (template != null)
                    {
                        familyId = template.Family;
                        if (familyId > 0 && GameData.CreatureFamilies.TryGetValue(familyId, out var fam))
                        {
                            familyTableK = GameData.GetPetFamilyScale(familyId);
                            familyName = "family-" + familyId;
                        }
                    }
                }

                // Highest-priority K source: vanilla CreatureModelScale per DisplayID.
                // CMS_v is the per-DisplayID correction the modern client is missing —
                // see UpdateHandler comment at the non-pet NPC block for the math
                // (emit = CMS_v² / CMS_m matches what the 1.12 client rendered).
                // For pets specifically, per-DisplayID CMS_v is MORE accurate than
                // per-family MaxScale because different display variants within the
                // same family (e.g. multiple bat skins, multiple cat skins) have
                // different CMS_v values. Falls back to Jim's family table when the
                // DisplayID isn't in the vanilla DBC export (rare — covers post-vanilla
                // additions, custom displays, etc.).
                float? vanillaCmsK = (displayId > 0 && GameData.VanillaCreatureModelScales.TryGetValue((uint)displayId, out var vCms))
                    ? vCms
                    : (float?)null;
                // Per-ModelId M_native compensation: multiply vanilla CMS_v by the
                // model's 1.12-vs-1.14 intrinsic ratio when listed (see M2NativeRatio).
                // Preserves per-DisplayID size relationships from vanilla DBC.
                int modelIdForRatio = displayId > 0
                    ? (int)GameData.GetDisplayInfo((uint)displayId).ModelId
                    : 0;
                float mRatio = 1f;
                bool modelRatioApplied = modelIdForRatio > 0
                                         && vanillaCmsK.HasValue
                                         && M2NativeRatio.TryGetValue(modelIdForRatio, out mRatio);
                float k = modelRatioApplied
                    ? vanillaCmsK!.Value * mRatio
                    : (vanillaCmsK ?? familyTableK ?? (isWarlockPet ? K_warlock : K_hunter));

                // First-sight race: if CreatureTemplate isn't cached yet (creature
                // query hasn't round-tripped), record the pet's data so the next
                // SMSG_QUERY_CREATURE_RESPONSE can re-emit SCALE_X with the
                // family-correct K. Otherwise the pet renders at K_hunter=1.5
                // fallback for one update cycle and the user sees a "big pet"
                // until they resummon.
                if (familyTableK == null && petEntry > 0)
                {
                    Session.GameState.PetScaleResolvePending[guid] = new PendingPetScale(
                        guid, (uint)petEntry, (uint)displayId, rawScale, cms, isWarlockPet);

                    // The modern client caches creature templates in its WDB
                    // folder and skips CMSG_QUERY_CREATURE on subsequent sessions —
                    // which means SMSG_QUERY_CREATURE_RESPONSE never reaches the
                    // proxy and PetScaleResolvePending never drains. Issue our
                    // OWN CMSG_QUERY_CREATURE to the legacy server (the response
                    // path is the same handler — cache + drain pending).
                    // Tracked via PetScaleProxyQueriedEntries to avoid spamming
                    // the server with repeated queries for the same entry.
                    if (Session.GameState.PetScaleProxyQueriedEntries.Add((uint)petEntry))
                    {
                        WorldPacket queryPacket = new WorldPacket(Opcode.CMSG_QUERY_CREATURE);
                        queryPacket.WriteUInt32((uint)petEntry);
                        queryPacket.WriteGuid(new WowGuid64(HighGuidTypeLegacy.Creature, (uint)petEntry, 1));
                        SendPacketToServer(queryPacket);
                    }
                }

                // Server-pre-scaled summons: engineering trinket pets (Mechanical
                // Battle Chicken display 6909, Mithril Dragonling 7908, etc.) have
                // creature_template.display_scale set to CMS_v, so the legacy server
                // sends wire == CMS_v. The 1.12 client renders wire × ModelScale; the
                // 1.14 client *also* applies CreatureModelScale → wire × CMS × ModelScale
                // = CMS_v² — visibly oversized (3×3 chicken). Mirror the NPC path's
                // wire-pre-scaled strip: when wire ≈ CMS_v (and isn't the server-default
                // 1.0), drop wire to 1.0 so the client lands at vanilla baseline.
                // Real hunter/warlock pets are unaffected — their wire is the server-
                // default 1.0, which the `!= 1.0` guard excludes.
                // Gate strictly on wire > 1.0: the double-application bug only renders
                // a creature OVERSIZED when the server pre-scales above 1.0 (chicken 3,
                // dragonling 1.15). Small pets legitimately carry wire < 1.0 (voidwalker
                // 0.8, tamed bats 0.43) and must keep the M2NativeRatio / family-table
                // logic — stripping them to 1.0 wrongly inflates them.
                float effectivePetWire = rawScale;
                bool petWirePreScaled = vanillaCmsK.HasValue
                    && rawScale > 1.01f
                    && rawScale >= vanillaCmsK.Value - 0.01f
                    && rawScale < vanillaCmsK.Value * 1.5f;
                if (petWirePreScaled)
                    effectivePetWire = 1.0f;

                // Skip normalization if CMS data is missing/invalid — fall back to a flat
                // K multiply so the pet still gets a size bump rather than passing through
                // un-modified (and rendering small).
                float emit = (cms > 0)
                    ? (effectivePetWire / cms) * k
                    : effectivePetWire * k;

                updateData.ObjectData.Scale = emit;

                Log.Event("unit.pet_scale.applied", new
                {
                    guid = guid.ToString(),
                    display_id = displayId,
                    creature_model_scale = cms,
                    k = k,
                    family = familyName ?? (isWarlockPet ? "warlock" : "hunter"),
                    family_id = familyId,
                    pet_entry = petEntry,
                    k_source = modelRatioApplied ? "model-native-ratio"
                               : vanillaCmsK.HasValue ? "vanilla-dbc"
                               : familyTableK.HasValue ? "family-table"
                               : (isWarlockPet ? "k-warlock-fallback" : "k-hunter-fallback"),
                    raw_scale = rawScale,
                    wire_pre_scaled = petWirePreScaled,
                    effective_wire = effectivePetWire,
                    emitted_scale = emit,
                    matched_via = (currentPetGuid != default && guid == currentPetGuid) ? "current_pet_guid" : "summoned_by",
                    cms_fallback = cms <= 0,
                });
            }
            else if (objectType == ObjectType.Unit && cms > 0
                     && !(UnitScale.TranslationEnabled && displayId > 0 && UnitScale.IsCharacterModelDisplay((uint)displayId)))
            {
                // JimsProxy (unit-scale, v1): a humanoid display (a race's character model) is
                // sized by TranslateUnitScale above while the tables are loaded; this branch keeps
                // every other creature as before.
                // Non-pet vanilla NPC scale: bridge Kronos (TC-1.12) wire convention to
                // modern Classic 1.14 client rendering. Vanilla 1.12 server-side
                // creature_template.scale equals CreatureModelScale per DisplayID, sent
                // verbatim on the wire. The 1.12 client renders wire × CMS_v × ModelScale.
                // Modern 1.14 client renders wire × CMS_m × ModelScale with its own (often
                // different) CMS_m. Naïve forwarding produces CMS_v × CMS_m × MS — over-
                // or undersized depending on the CMS_v/CMS_m ratio (most visibly: ogres
                // and tigress at 1.5×–3× vanilla size before this fix).
                //
                // Correct emit = CMS_v² / CMS_m, factored as (wire/CMS_m) × CMS_v. When
                // the modern client multiplies by its CMS_m at render, the result is
                // CMS_v² × ModelScale = exactly what the 1.12 client rendered for the
                // same DisplayID. Per-DisplayID, not per-ModelID — different visual
                // variants of the same model can have different CMS_v values.
                //
                // CMS_v source: HermesProxy/CSV/CreatureDisplayInfoVanilla.csv (8,495
                // entries extracted from 1.12.1.5875 CreatureDisplayInfo.dbc via Ladik's
                // MPQ Editor + custom DBC parser). Missing entries fall back to K=1.0
                // (assume no vanilla scale override, matches modern rendering).
                //
                // Players excluded (their wire_scale != CMS, so this math doesn't apply).
                // Pets handled by the K_hunter/K_warlock + family-table + vanilla-CMS
                // chain in the isLocalPet branch above.
                const float K_npc_default = 1.0f;
                float cmsVanilla = 0f;
                bool hasVanillaCms = displayId > 0 && GameData.VanillaCreatureModelScales.TryGetValue((uint)displayId, out cmsVanilla);
                float K_npc = hasVanillaCms ? cmsVanilla : K_npc_default;

                // Twinstar pre-scales wire on creatures whose creature_template.scale
                // column was set to CMS_v in their DB (vs unset = server default 1.0).
                // For those, wire already encodes the vanilla factor; modern client's
                // wire × CMS_m × ModelScale render then yields CMS_v² × ModelScale —
                // ~2.2× too big for ogres at CMS_v=2.2, or ~half-size for Small Crag
                // Boar at CMS_v=0.5. Strip the pre-scaling so the client lands at
                // vanilla baseline.
                //
                // Tolerance is RATIO-based now (was absolute 0.01): Twinstar's data
                // has a +10-20% bias on some entries (sibling creatures sharing a
                // model where one has wire==CMS_v exact, another has wire ≈ CMS_v *
                // 1.1-1.2). Examples in Wetlands: Mottled Raptor variants on model
                // 137 (one entry exact, another at CMS_v * 1.175), Wendigo model 34
                // (one exact, another at CMS_v * 1.109).
                //
                // Upper bound is split by CMS_v magnitude. For CMS_v < 1.0
                // (visibly-small creatures: bats, crocs, wolves, crabs, scorpids),
                // ratios can run much higher (Duskbat wire 0.40 / CMS_v 0.10 = 4.0,
                // Loch Crocolisk 0.70 / 0.40 = 1.75) while still being the genuine
                // vanilla-intended scale; without stripping, modern renders at
                // wire × CMS_m which is too small to interact with (Loch Croc at
                // 0.28, Lava Crab at 0.03). Cap at 5.0 to skip displays with
                // CMS_v ≤ 0.01 (invisible spell-target objects like Andorhal Tower
                // Marks of Detonation — wire 0.10 / CMS_v 0.01 = 10.0, intended
                // invisible).
                //
                // For CMS_v >= 1.0 (boss-class creatures with intentionally large
                // wire bias), keep the tight 1.5 bound so we don't shrink Gri'lek,
                // Crowd Pummeler 9-60, Viscous Fallout etc. below their current
                // bigger-than-CMS_v render.
                float upperRatio = cmsVanilla < 1.0f ? 5.0f : 1.5f;
                // Skip the strip for displays where vanilla server intent is
                // deliberately a +bias over CMS_v (Cairne, Mr. Smite, Lady Onyxia,
                // tauren chiefs, Silithid Flayers, Gnomeregan denizens, etc.).
                // Without this exemption the heuristic shrinks them visibly below
                // their vanilla render. List is sourced from the vmangos
                // display_scale1 audit — see ScaleExemptDeliberateBias above.
                bool isDeliberateBias = displayId > 0
                    && ScaleExemptDeliberateBias.Contains(EncodeScaleBiasKey((uint)displayId, rawScale));
                bool forceStrip = displayId > 0
                    && ScaleForceStripBaseline.ContainsKey(displayId)
                    && MathF.Abs(rawScale - 1.0f) > 0.01f;  // skip server-default wire
                bool wirePreScaled = forceStrip || (hasVanillaCms
                    && !isDeliberateBias
                    && MathF.Abs(cmsVanilla - 1.0f) > 0.01f
                    && MathF.Abs(rawScale - 1.0f) > 0.01f   // skip server-default wire
                    && rawScale >= cmsVanilla - 0.01f       // FP epsilon: server-sent 1.7499995 still matches CMS_v 1.75
                    && rawScale < cmsVanilla * upperRatio);
                float stripTarget = 1.0f;
                if (forceStrip && displayId > 0)
                {
                    if (ScaleForceStripBaseline.TryGetValue(displayId, out var baselineTarget))
                        stripTarget = baselineTarget;
                    if (ScaleForceStripEmitOverride.TryGetValue(EncodeScaleBiasKey((uint)displayId, rawScale), out var overrideTarget))
                        stripTarget = overrideTarget;
                }
                float effectiveWire = wirePreScaled ? stripTarget : rawScale;
                float npcEmit = (effectiveWire / cms) * K_npc;

                // M2 mesh-adjust: per-ModelId compensation now handled via
                // CreatureDisplayInfo CMS hotfix (CSV/Hotfix/CreatureDisplayInfo1.csv)
                // so the modern client's intrinsic CMS already carries the K factor.
                // NPCs render at wire × hotfix_CMS × ModelScale, matching the K-applied
                // target without a proxy wire multiplier. Keeping the variable for the
                // diagnostic event but not applying it here.
                int modelIdForAdjust = displayId > 0 ? (int)GameData.GetDisplayInfo((uint)displayId).ModelId : 0;
                float meshAdjust = 1.0f;
                if (modelIdForAdjust > 0 && M2MeshAdjust.TryGetValue(modelIdForAdjust, out var adj))
                    meshAdjust = adj;
                updateData.ObjectData.Scale = npcEmit;

                Log.Event("unit.npc_scale.applied", new
                {
                    guid = guid.ToString(),
                    entry = updateData.ObjectData.EntryID,
                    display_id = displayId,
                    model_id = modelIdForAdjust,
                    vanilla_cms = K_npc,
                    modern_cms = cms,
                    raw_scale = rawScale,
                    effective_wire = effectiveWire,
                    wire_pre_scaled = wirePreScaled,
                    mesh_adjust = meshAdjust,
                    emitted_scale = npcEmit,
                    k_source = hasVanillaCms ? "vanilla_dbc" : "default",
                });
            }
        }
    }

}
