using System;
using System.Globalization;
using System.Threading;
using Framework.Logging;
using HermesProxy.World.Enums;
using HermesProxy.World.Server.Packets;

namespace HermesProxy.World;

// The mobs in the client's boss1 to boss5 unit slots. Vanilla servers never fill the boss slots, so
// they are free for addons to use (WorldSocket.HandleBossSlotSideband). Everything here goes to the
// client only.
public sealed class BossSlots
{
    public const int Count = 5;

    private readonly Lock _lock = new();
    private readonly WowGuid128[] _mobs = new WowGuid128[Count];

    // Empties the slot (1 to Count), then puts mob in it (an empty guid: leaves it empty). The other
    // slots keep their mobs. The same mob is sent again too: the client may have dropped it since.
    public void Set(GlobalSessionData session, int slot, WowGuid128 mob)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(slot, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(slot, Count);

        lock (_lock)
        {
            var old = _mobs[slot - 1];
            _mobs[slot - 1] = mob;

            if (!old.IsEmpty())
            {
                session.WorldClient?.SendPacketToClient(new InstanceEncounterDisengageUnit { Unit = old });

                // A disengage names the mob, not the slot: put it back in any other slot that has it.
                for (int other = 1; other <= Count; other++)
                    if (other != slot && _mobs[other - 1] == old)
                        Engage(session, other, old);
            }

            if (!mob.IsEmpty())
                Engage(session, slot, mob);

            // Once per change of a slot, which an addon can do on every mouse-over: DebugOutput only.
            if (mob != old && Framework.Settings.DebugOutput)
                Log.Event("boss_slot.set", new { slot, mob = mob.IsEmpty() ? "" : mob.ToClientGuidString() });
        }
    }

    // The priority picks the slot (seen in game on 1.14.2 for 1 and then 2).
    private static void Engage(GlobalSessionData session, int slot, WowGuid128 mob)
    {
        session.WorldClient?.SendPacketToClient(new InstanceEncounterEngageUnit
        {
            Unit = mob,
            TargetFramePriority = (byte)slot,
        });
    }

    // "1" to "5", nothing else.
    public static bool TryParseSlot(string text, out int slot)
    {
        slot = text.Length == 1 ? text[0] - '0' : 0;
        return slot is >= 1 and <= Count;
    }

    // UnitGUID's text for a creature or a pet:
    // "Creature-0-<realm>-<map>-<server>-<entry>-<counter, 10 hex digits>".
    public static bool TryParseMob(string text, out WowGuid128 mob)
    {
        mob = WowGuid128.Empty;
        string[] parts = text.Split('-');
        if (parts.Length != 7)
            return false;

        HighGuidType703 type;
        switch (parts[0])
        {
            case "Creature": type = HighGuidType703.Creature; break;
            case "Pet": type = HighGuidType703.Pet; break;
            default: return false;
        }

        if (!uint.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out uint map) ||
            !uint.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out uint entry) ||
            !ulong.TryParse(parts[6], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong counter))
            return false;

        // Only a guid this proxy made: written out again it must be the same text.
        var guid = WowGuid128.Create(type, map, entry, counter);
        if (text != $"{parts[0]}-0-{guid.GetRealmId()}-{guid.GetMapId()}-{guid.GetServerId()}-{guid.GetEntry()}-{guid.GetCounter():X10}")
            return false;

        mob = guid;
        return true;
    }
}
