using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HermesProxy.World;
using HermesProxy.World.Client;
using HermesProxy.World.Enums;
using HermesProxy.World.Objects;
using HermesProxy.World.Server;
using HermesProxy.World.Server.Packets;
using Xunit;

namespace HermesProxy.Tests.World;

// JimsProxy (transport GUIDs with a 0x6000 or 0x8000 high part): vmangos gave its transports these
// high parts on 2026-11-10 (0x6000 elevators and trams, 0x8000 ships and zeppelins) where 0xF120
// and 0x1FC0 were used before. On 2026-12-04 a server that had taken that change sent them; the
// proxy knew no such kind of GUID, gave the create an empty GUID and then failed on the first game
// object field, which ended the session on every login. The values are taken for transports under
// every ServerType except Kronos, which still sends the older ones. The creates here run through
// the real SMSG_UPDATE_OBJECT handler.
[Collection("GameDataStaticState")]
public class LegacyTransportHighGuidTests
{
    // Sets the server type for one test and puts the previous one back (test collections do not
    // run in parallel).
    private sealed class ServerTypeScope : IDisposable
    {
        private readonly global::Framework.ServerFork _previous = global::Framework.Settings.ServerType;

        public ServerTypeScope(global::Framework.ServerFork serverType) => global::Framework.Settings.ServerType = serverType;

        public void Dispose() => global::Framework.Settings.ServerType = _previous;
    }

    private const uint Hearthstone = 6948;
    private const int GameObjectTypeTransport = 11;
    private const int GameObjectTypeMoTransport = 15;

    // The two GUIDs logged on 2026-12-04. 176495 is a zeppelin's entry.
    private const ulong AltTransportGuid = 0x60000050AB00AF5Dul;
    private const ulong AltMoTransportGuid = 0x800000000002B16Ful;

    private static readonly WowGuid64 LegacyPlayer = new(HighGuidTypeLegacy.Player, 125262);
    private static readonly WowGuid64 AltTransport = new(AltTransportGuid);
    private static readonly WowGuid64 AltMoTransport = new(AltMoTransportGuid);
    private static readonly WowGuid64 UsualTransport = new(HighGuidTypeLegacy.Transport, 20651, 44893);
    private static readonly WowGuid64 UsualMoTransport = new(HighGuidTypeLegacy.MOTransport, 176495);
    private static readonly WowGuid64 StandardItem = new(HighGuidTypeLegacy.Item, 4242);
    private static readonly WowGuid64 UnknownKind = new((0x7B00ul << 48) | 9);

    private sealed class ClientHarness
    {
        public readonly WorldClient Client = new();
        public readonly GlobalSessionData Session;
        public readonly GameSessionData State = GameSessionData.CreateForTesting();
        private readonly List<ServerPacket> _sent = new();

        public ClientHarness()
        {
            Session = (GlobalSessionData)RuntimeHelpers.GetUninitializedObject(typeof(GlobalSessionData));
            Session.GameState = State;
            Session.WorldClient = Client;
            Session.ThreatTracker = new ThreatTracker(Session);
            State.CurrentPlayerGuid = LegacyPlayer.To128(State);
            State.CurrentPlayerStorage = new CurrentPlayerStorage(Session);
            typeof(CurrentPlayerStorage).GetProperty(nameof(CurrentPlayerStorage.Settings))!
                .SetValue(State.CurrentPlayerStorage, new PlayerSettings(Session));
            Client.AttachSessionForTest(Session);
            Client.ClientSendSpyForTest = packet => { lock (_sent) _sent.Add(packet); };
        }

        public void Dispatch(WorldPacket legacy) => Client.DispatchLegacyPacketForTest(legacy);

        public List<ObjectUpdate> ObjectUpdatesSent()
        {
            lock (_sent)
                return _sent.OfType<UpdateObject>().SelectMany(p => p.ObjectUpdates).ToList();
        }
    }

    private static WorldPacket Update(uint blocks, Action<WorldPacket> body)
    {
        var writer = new WorldPacket(Opcode.SMSG_UPDATE_OBJECT);
        writer.WriteUInt32(blocks);
        writer.WriteUInt8(0);
        body(writer);
        return new WorldPacket(writer.GetOpcode(), writer.GetData());
    }

    private static void SetGuid(SortedDictionary<int, uint> fields, int field, WowGuid64 guid)
    {
        fields[field] = (uint)(guid.Low & 0xFFFFFFFF);
        fields[field + 1] = (uint)(guid.Low >> 32);
    }

    private static void WriteValues(WorldPacket w, int fieldCount, SortedDictionary<int, uint> fields)
    {
        var mask = new uint[(fieldCount + 31) / 32];
        foreach (int field in fields.Keys)
            mask[field / 32] |= 1u << (field % 32);
        w.WriteUInt8((byte)mask.Length);
        foreach (uint block in mask)
            w.WriteUInt32(block);
        foreach (uint value in fields.Values)
            w.WriteUInt32(value);
    }

    private static SortedDictionary<int, uint> ObjectFields(WowGuid64 guid, uint typeMask, uint entry)
    {
        var fields = new SortedDictionary<int, uint>
        {
            [LegacyVersion.GetUpdateField(ObjectField.OBJECT_FIELD_TYPE)] = typeMask,
            [LegacyVersion.GetUpdateField(ObjectField.OBJECT_FIELD_ENTRY)] = entry,
            [LegacyVersion.GetUpdateField(ObjectField.OBJECT_FIELD_SCALE_X)] = BitConverter.SingleToUInt32Bits(1.0f),
        };
        SetGuid(fields, LegacyVersion.GetUpdateField(ObjectField.OBJECT_FIELD_GUID), guid);
        return fields;
    }

    // A 1.12 create for a transport: a game object with a position and a path timer (update flags
    // 0x52), its entry and its game object type.
    private static void WriteTransportCreate(WorldPacket w, WowGuid64 guid, uint entry, int gameObjectType)
    {
        w.WriteUInt8((byte)UpdateTypeLegacy.CreateObject1);
        w.WritePackedGuid(guid);
        w.WriteUInt8((byte)ObjectTypeLegacy.GameObject);
        w.WriteUInt8((byte)(UpdateFlag.Transport | UpdateFlag.HighGuid | UpdateFlag.StationaryObject));
        w.WriteVector3(new Vector3(-12415.0f, 208.2f, 31.5f));
        w.WriteFloat(-0.2f);
        w.WriteUInt32(1);
        w.WriteUInt32(123456);
        var fields = ObjectFields(guid, 0x21, entry);
        fields[LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_DISPLAYID)] = 3031;
        fields[LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_TYPE_ID)] = (uint)gameObjectType;
        WriteValues(w, LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_END), fields);
    }

    // The head of a 1.12 create for an object that has no position: the two 32-bit values a
    // mangos-lineage server writes for update flags 0x08 and 0x10.
    private static void WriteCreateHead(WorldPacket w, WowGuid64 guid, ObjectTypeLegacy wireType)
    {
        w.WriteUInt8((byte)UpdateTypeLegacy.CreateObject1);
        w.WritePackedGuid(guid);
        w.WriteUInt8((byte)wireType);
        w.WriteUInt8((byte)(UpdateFlag.LowGuid | UpdateFlag.HighGuid));
        w.WriteUInt32((uint)(guid.Low >> 32));
        w.WriteUInt32(1);
    }

    // A 1.12 create for an item the session player owns and carries.
    private static void WriteItemCreate(WorldPacket w, WowGuid64 guid, uint entry)
    {
        WriteCreateHead(w, guid, ObjectTypeLegacy.Item);
        var fields = ObjectFields(guid, 0x3, entry);
        SetGuid(fields, LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_OWNER), LegacyPlayer);
        SetGuid(fields, LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_CONTAINED), LegacyPlayer);
        fields[LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_STACK_COUNT)] = 1;
        WriteValues(w, LegacyVersion.GetUpdateField(ItemField.ITEM_END), fields);
    }

    // A create that calls itself a game object while its GUID is an item's.
    private static void WriteGameObjectCreate(WorldPacket w, WowGuid64 guid, uint entry)
    {
        WriteCreateHead(w, guid, ObjectTypeLegacy.GameObject);
        WriteValues(w, LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_END), ObjectFields(guid, 0x21, entry));
    }

    [Theory]
    [InlineData(AltTransportGuid)]
    [InlineData(AltMoTransportGuid)]
    public void AGuidWithA0x6000Or0x8000HighPart_IsATransport(ulong legacyGuid)
    {
        using var generic = new ServerTypeScope(global::Framework.ServerFork.Generic);
        var state = GameSessionData.CreateForTesting();
        var legacy = new WowGuid64(legacyGuid);

        Assert.True(legacy.IsTransport());
        Assert.Equal(ObjectType.GameObject, legacy.GetObjectType());
        Assert.Equal(HighGuidType.Transport, legacy.To128(state).GetHighType());
    }

    // The client names its transport in every movement packet it sends while aboard, and the server
    // finds the transport by the whole 64-bit GUID: it has to come back exactly as it was sent.
    [Theory]
    [InlineData(AltTransportGuid)]
    [InlineData(AltMoTransportGuid)]
    public void ATransportGuidWithA0x6000Or0x8000HighPart_GoesBackToTheServerUnchanged(ulong legacyGuid)
    {
        using var generic = new ServerTypeScope(global::Framework.ServerFork.Generic);
        var state = GameSessionData.CreateForTesting();
        var legacy = new WowGuid64(legacyGuid);

        Assert.Equal(legacy, legacy.To128(state).To64());
    }

    [Fact]
    public void ATransportWithA0x6000HighPartAndOneWithTheUsualHighPart_AreDifferentObjects()
    {
        using var generic = new ServerTypeScope(global::Framework.ServerFork.Generic);
        var state = GameSessionData.CreateForTesting();

        Assert.False(AltTransport.To128(state).IsEmpty());
        Assert.False(AltMoTransport.To128(state).IsEmpty());
        Assert.NotEqual(UsualTransport.To128(state), AltTransport.To128(state));
        Assert.NotEqual(UsualMoTransport.To128(state), AltMoTransport.To128(state));
    }

    [Theory]
    [InlineData(global::Framework.ServerFork.Kronos)]
    [InlineData(global::Framework.ServerFork.Generic)]
    public void ATransportGuidWithTheUsualHighPart_IsTranslatedAsBefore(global::Framework.ServerFork serverType)
    {
        using var scope = new ServerTypeScope(serverType);
        var state = GameSessionData.CreateForTesting();
        const ulong transportKind = 6ul << 58;

        WowGuid128 elevator = UsualTransport.To128(state);
        WowGuid128 zeppelin = UsualMoTransport.To128(state);

        Assert.Equal(new WowGuid128(0, transportKind | (44893ul << 38) | 20651ul), elevator);
        Assert.Equal(new WowGuid128(0, transportKind | (176495ul << 38)), zeppelin);
        Assert.Equal(UsualTransport, elevator.To64());
        Assert.Equal(UsualMoTransport, zeppelin.To64());
    }

    [Theory]
    [InlineData(AltTransportGuid, 20651u, GameObjectTypeTransport)]
    [InlineData(AltMoTransportGuid, 176495u, GameObjectTypeMoTransport)]
    public void ATransportCreateWithA0x6000Or0x8000Guid_ReachesTheClientAsATransport(ulong legacyGuid, uint entry, int gameObjectType)
    {
        using var generic = new ServerTypeScope(global::Framework.ServerFork.Generic);
        var h = new ClientHarness();
        var legacy = new WowGuid64(legacyGuid);

        h.Dispatch(Update(1, w => WriteTransportCreate(w, legacy, entry, gameObjectType)));

        ObjectUpdate transport = Assert.Single(h.ObjectUpdatesSent());
        Assert.Equal(legacy.To128(h.State), transport.Guid);
        Assert.Equal(HighGuidType.Transport, transport.Guid.GetHighType());
        Assert.Equal(legacy, transport.Guid.To64());
        Assert.Equal(ObjectType.GameObject, transport.CreateData.ObjectType);
        Assert.Equal((int)entry, transport.ObjectData.EntryID);
        Assert.Equal(gameObjectType, (int)transport.GameObjectData.TypeID!);
        Assert.NotNull(transport.CreateData.MoveInfo);
        Assert.Empty(h.State.CreatesLeftOutLogged);
    }

    // Kronos does not send these values. Under ServerType Kronos they are not transports: the GUID
    // stays unknown, as it was before, and a create that carried one is left out.
    [Theory]
    [InlineData(AltTransportGuid, 20651u, GameObjectTypeTransport)]
    [InlineData(AltMoTransportGuid, 176495u, GameObjectTypeMoTransport)]
    public void UnderKronos_A0x6000Or0x8000Guid_StaysUnknown(ulong legacyGuid, uint entry, int gameObjectType)
    {
        using var kronos = new ServerTypeScope(global::Framework.ServerFork.Kronos);
        var h = new ClientHarness();
        var legacy = new WowGuid64(legacyGuid);

        Assert.False(HighGuidLegacy.TryResolve(legacy.GetHighGuidTypeLegacy(), global::Framework.ServerFork.Kronos, out _));
        Assert.True(legacy.To128(h.State).IsEmpty());

        h.Dispatch(Update(2, w =>
        {
            WriteTransportCreate(w, legacy, entry, gameObjectType);
            WriteItemCreate(w, StandardItem, Hearthstone);
        }));

        ObjectUpdate item = Assert.Single(h.ObjectUpdatesSent());
        Assert.Equal(StandardItem.To128(h.State), item.Guid);
        Assert.Contains(((uint)(legacyGuid >> 48), ObjectType.GameObject), h.State.CreatesLeftOutLogged);
    }

    // A kind of GUID the proxy does not know: that one object is left out, and the session and the
    // rest of the packet carry on.
    [Fact]
    public void ACreateWithAnUnknownKindOfGuid_IsLeftOutAndTheRestOfThePacketIsTranslated()
    {
        var h = new ClientHarness();

        h.Dispatch(Update(2, w =>
        {
            WriteItemCreate(w, UnknownKind, Hearthstone);
            WriteItemCreate(w, StandardItem, Hearthstone);
        }));

        ObjectUpdate item = Assert.Single(h.ObjectUpdatesSent());
        Assert.Equal(StandardItem.To128(h.State), item.Guid);
        Assert.DoesNotContain(WowGuid128.Empty, h.State.ObjectCacheLegacy.Keys);
        Assert.Contains((0x7B00u, ObjectType.Item), h.State.CreatesLeftOutLogged);
    }

    [Fact]
    public void ACreateWhoseObjectTypeDoesNotFitItsGuid_IsLeftOutAndTheRestOfThePacketIsTranslated()
    {
        var h = new ClientHarness();
        var misfit = new WowGuid64(HighGuidTypeLegacy.Item, 77);

        h.Dispatch(Update(2, w =>
        {
            WriteGameObjectCreate(w, misfit, 1234);
            WriteItemCreate(w, StandardItem, Hearthstone);
        }));

        ObjectUpdate item = Assert.Single(h.ObjectUpdatesSent());
        Assert.Equal(StandardItem.To128(h.State), item.Guid);
    }
}
