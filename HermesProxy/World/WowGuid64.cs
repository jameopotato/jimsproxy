using HermesProxy.World.Enums;

namespace HermesProxy.World;

/// <summary>
/// 64-bit GUID used in legacy WoW versions (pre-7.0.3)
/// </summary>
public readonly record struct WowGuid64(ulong Low)
{
    public static WowGuid64 Empty => default;

    public WowGuid64(HighGuidTypeLegacy hi, uint counter) : this(
        counter != 0 ? (ulong)counter | ((ulong)hi << 48) : 0)
    {
    }

    public WowGuid64(HighGuidTypeLegacy hi, uint entry, uint counter) : this(
        counter != 0 ? (ulong)counter | ((ulong)entry << 24) | ((ulong)hi << 48) : 0)
    {
    }

    #region Static Factory Methods

    public static WowGuid64 Create(WowGuid128 guid) => guid.GetHighType() switch
    {
        HighGuidType.Uniq => WowGuid128.ConvertUniqGuid(guid),
        HighGuidType.Player => new WowGuid64(HighGuidTypeLegacy.Player, (uint)guid.GetCounter()),
        HighGuidType.Item => new WowGuid64(HighGuidTypeLegacy.Item, (uint)guid.GetCounter()),
        // A transport whose legacy GUID was kept whole (see KeepsWholeValue) goes back as it came.
        HighGuidType.Transport => guid.Low != 0
                            ? new WowGuid64(guid.Low)
                            : guid.GetEntry() != 0
                            ? new WowGuid64(HighGuidTypeLegacy.Transport, guid.GetEntry(), (uint)guid.GetCounter())
                            : new WowGuid64(HighGuidTypeLegacy.MOTransport, (uint)guid.GetCounter()),
        HighGuidType.RaidGroup => new WowGuid64(HighGuidTypeLegacy.Group, (uint)guid.GetCounter()),
        HighGuidType.GameObject => new WowGuid64(HighGuidTypeLegacy.GameObject, guid.GetEntry(), (uint)guid.GetCounter()),
        HighGuidType.Creature => new WowGuid64(HighGuidTypeLegacy.Creature, guid.GetEntry(), (uint)guid.GetCounter()),
        HighGuidType.Pet => new WowGuid64(HighGuidTypeLegacy.Pet, guid.GetEntry(), (uint)guid.GetCounter()),
        HighGuidType.Vehicle => new WowGuid64(HighGuidTypeLegacy.Vehicle, guid.GetEntry(), (uint)guid.GetCounter()),
        HighGuidType.DynamicObject => new WowGuid64(HighGuidTypeLegacy.DynamicObject, guid.GetEntry(), (uint)guid.GetCounter()),
        HighGuidType.Corpse => new WowGuid64(HighGuidTypeLegacy.Corpse, guid.GetEntry(), (uint)guid.GetCounter()),
        HighGuidType.LootObject => new WowGuid64((HighGuidTypeLegacy)guid.GetServerId(), guid.GetEntry(), (uint)guid.GetCounter()),
        _ => WowGuid64.Empty,
    };

    #endregion

    public HighGuidTypeLegacy GetHighGuidTypeLegacy()
    {
        if (Low == 0)
            return HighGuidTypeLegacy.None;

        return (HighGuidTypeLegacy)((Low >> 48) & 0x0000FFFF);
    }

    // JimsProxy (transport GUIDs with a 0x6000 or 0x8000 high part): the client names its transport
    // in every movement packet it sends while aboard, and the server looks that transport up by the
    // whole 64-bit GUID. Rebuilding the GUID from the modern one would give it the older high part
    // (0xF120 or 0x1FC0), which a server that sends these no longer uses. The low half of the modern
    // transport GUID is otherwise zero, so a transport with one of these high parts carries its
    // legacy GUID there and goes back to the server unchanged. Transports with the older high parts
    // keep the form they always had. Only reached when HighGuidLegacy takes the value for a
    // transport, which it does not under ServerType Kronos.
    public bool KeepsWholeValue() => GetHighGuidTypeLegacy() is HighGuidTypeLegacy.TransportAlt or HighGuidTypeLegacy.MOTransportAlt;
}
