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

// Unit scale through the real SMSG_UPDATE_OBJECT handler: every unit's 1.12 SCALE_X reaches
// the modern client divided by the client's own display factor, so the client draws the
// server's size. One rule for players, NPCs, beasts with a family, pets and summons, and
// the same value for a unit's owner and for an onlooker.
[Collection("GameDataStaticState")]
public class UnitScaleDispatchTests
{
    private static readonly WowGuid64 LegacyPlayer = new(HighGuidTypeLegacy.Player, 10);
    private static readonly WowGuid64 LegacyGnome = new(HighGuidTypeLegacy.Player, 40);
    private static readonly WowGuid64 LegacyGnomeNpc = new(HighGuidTypeLegacy.Creature, 5100, 77);

    private const uint GnomeMale = 1563;        // player race model, CMS 1.15
    private const uint PirateCostume = 7113;    // goblin model, CMS 1.5, race row -> goblin at 1.0
    private const uint GnomeNpcDisplay = 3040;  // Extra row: race gnome -> race model 1563 (1.15)

    // Test-only creature entries (no real creature uses them), each given a template per test.
    private const uint CrocoliskEntry = 9_998_001;
    private const uint CrabEntry = 9_998_002;
    private const uint FelhunterEntry = 9_998_003;
    private const uint MacawEntry = 9_998_004;
    private const uint StandardEntry = 9_998_005;
    private const uint CatEntry = 9_998_006;
    private const uint SpiderBossEntry = 9_998_007;

    private const uint CrocoliskDisplay = 1034; // CMS 0.4; crocolisk family 6: 0.4 at level 1 to 0.6 at 60
    private const uint CrabDisplay = 5560;      // CMS 0.1, no family
    private const uint FelhunterDisplay = 850;  // CMS 0.5; felhunter family 15: 0.7 at every level
    private const uint MacawDisplay = 6192;     // CMS 0.25, a companion: no family
    private const uint StandardDisplay = 14783; // Stormpike Battle Standard, CMS 1.0
    private const uint CatDisplay = 6082;       // CMS 1.5; cat family 2: 0.7 at level 1 to 1.1 at 60
    private const uint SpiderBossDisplay = 15928; // the proxy's own hotfix row gives the client CMS 11

    private const float Eps = 0.0001f;

    static UnitScaleDispatchTests() => UnitScaleTestData.EnsureLoaded();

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

        public void ClearSent()
        {
            lock (_sent) _sent.Clear();
        }

        public void Dispatch(WorldPacket legacy) => Client.DispatchLegacyPacketForTest(legacy);

        // Packets the proxy tried to send to the server. The harness has no server connection,
        // so each attempt is counted where the send path drops it.
        public int SentToServer => Client.DroppedBeforeAuthForTest;

        // The ObjectData.Scale every UPDATE_OBJECT since the last clear gave the unit: null when absent.
        public List<float?> ScalesGiven(WowGuid64 unit)
        {
            List<ServerPacket> sent;
            lock (_sent) sent = new List<ServerPacket>(_sent);
            var guid = unit.To128(State);
            return sent.OfType<UpdateObject>()
                       .SelectMany(p => p.ObjectUpdates.Where(u => u.Guid == guid))
                       .Select(u => u.ObjectData.Scale)
                       .ToList();
        }
    }

    // A template for the entry while the test runs; the store is process-wide.
    private sealed class TemplateScope : IDisposable
    {
        private readonly uint[] _entries;
        public TemplateScope(params (uint Entry, int Family)[] templates)
        {
            _entries = templates.Select(t => t.Entry).ToArray();
            foreach (var (entry, family) in templates)
                GameData.StoreCreatureTemplate(entry, new CreatureTemplate { Family = family });
        }
        public void Dispose()
        {
            foreach (uint entry in _entries)
                GameData.CreatureTemplates.TryRemove(entry, out _);
        }
    }

    private static WorldPacket Legacy(Opcode opcode, Action<WorldPacket> body)
    {
        var writer = new WorldPacket(opcode);
        body(writer);
        return new WorldPacket(writer.GetOpcode(), writer.GetData());
    }

    private static int MaskBlocks(ObjectTypeLegacy type) => type == ObjectTypeLegacy.Player
        ? (LegacyVersion.GetUpdateField(PlayerField.PLAYER_END) + 31) / 32
        : (LegacyVersion.GetUpdateField(UnitField.UNIT_END) + 31) / 32;

    private static void WriteValues(WorldPacket w, ObjectTypeLegacy type, SortedDictionary<int, uint> fields)
    {
        var mask = new uint[MaskBlocks(type)];
        foreach (int field in fields.Keys)
            mask[field / 32] |= 1u << (field % 32);
        w.WriteUInt8((byte)mask.Length);
        foreach (uint block in mask)
            w.WriteUInt32(block);
        foreach (uint value in fields.Values)
            w.WriteUInt32(value);
    }

    private static int Field<T>(T field) where T : Enum => LegacyVersion.GetUpdateField(field);

    // A 1.12 create: a player or a creature, living, with the given display and SCALE_X.
    private static WorldPacket Create(WowGuid64 guid, ObjectTypeLegacy type, uint displayId, float scale, uint entry = 0,
                                      WowGuid64? summonedBy = null, uint level = 30, uint petNumber = 0) => Legacy(Opcode.SMSG_UPDATE_OBJECT, w =>
    {
        w.WriteUInt32(1);
        w.WriteUInt8(0);
        w.WriteUInt8((byte)(guid == LegacyPlayer ? UpdateTypeLegacy.CreateObject2 : UpdateTypeLegacy.CreateObject1));
        w.WritePackedGuid(guid);
        w.WriteUInt8((byte)type);
        w.WriteUInt8((byte)UpdateFlag.Living);
        w.WriteUInt32(0);
        w.WriteUInt32(0);
        w.WriteVector3(new Vector3(-8913.23f, 554.63f, 93.79f));
        w.WriteFloat(0f);
        w.WriteUInt32(0);
        w.WriteFloat(2.5f);
        w.WriteFloat(7.0f);
        w.WriteFloat(4.5f);
        w.WriteFloat(4.722222f);
        w.WriteFloat(2.5f);
        w.WriteFloat(3.141594f);
        var fields = new SortedDictionary<int, uint>
        {
            [Field(ObjectField.OBJECT_FIELD_SCALE_X)] = BitConverter.SingleToUInt32Bits(scale),
            [Field(UnitField.UNIT_FIELD_DISPLAYID)] = displayId,
            [Field(UnitField.UNIT_FIELD_NATIVEDISPLAYID)] = displayId,
            [Field(UnitField.UNIT_FIELD_LEVEL)] = level,
        };
        if (entry != 0)
            fields[Field(ObjectField.OBJECT_FIELD_ENTRY)] = entry;
        if (petNumber != 0)
            fields[Field(UnitField.UNIT_FIELD_PETNUMBER)] = petNumber;
        if (summonedBy != null)
        {
            fields[Field(UnitField.UNIT_FIELD_SUMMONEDBY)] = (uint)(summonedBy.Value.Low & 0xFFFFFFFF);
            fields[Field(UnitField.UNIT_FIELD_SUMMONEDBY) + 1] = (uint)(summonedBy.Value.Low >> 32);
        }
        WriteValues(w, type, fields);
    });

    // A 1.12 values update carrying only the given fields.
    private static WorldPacket Values(WowGuid64 guid, ObjectTypeLegacy type, params (int Field, uint Value)[] fields) => Legacy(Opcode.SMSG_UPDATE_OBJECT, w =>
    {
        w.WriteUInt32(1);
        w.WriteUInt8(0);
        w.WriteUInt8((byte)UpdateTypeLegacy.Values);
        w.WritePackedGuid(guid);
        var sorted = new SortedDictionary<int, uint>();
        foreach (var (field, value) in fields)
            sorted[field] = value;
        WriteValues(w, type, sorted);
    });

    // A 1.12 SMSG_QUERY_CREATURE_RESPONSE for the entry with the given family.
    private static WorldPacket CreatureQueryAnswer(uint entry, int family, uint displayId) => Legacy(Opcode.SMSG_QUERY_CREATURE_RESPONSE, w =>
    {
        w.WriteUInt32(entry);
        w.WriteCString("Test Creature");
        w.WriteCString("");
        w.WriteCString("");
        w.WriteCString("");
        w.WriteCString("");      // title
        w.WriteUInt32(0);        // type flags
        w.WriteInt32(1);         // type: beast
        w.WriteInt32(family);
        w.WriteInt32(0);         // classification
        w.WriteInt32(0);         // unknown
        w.WriteUInt32(0);        // pet spell data
        w.WriteUInt32(displayId);
        w.WriteUInt8(0);         // civilian
        w.WriteUInt8(0);         // leader
    });

    private static float FamilyScale(int family, int level)
        => UnitScale.FamilyLevelScale(GameData.CreatureFamilies[family], level);

    private static void AssertScale(float expected, float? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected, actual!.Value, Eps);
    }

    [Fact]
    public void AGnomePlayerCreate_ReachesTheClientAtTheServersSize()
    {
        var h = new ClientHarness();

        h.Dispatch(Create(LegacyGnome, ObjectTypeLegacy.Player, GnomeMale, 1.15f));

        // 1.15 / 1.15: the client draws its own 1.15 on top.
        AssertScale(1.0f, Assert.Single(h.ScalesGiven(LegacyGnome)));
    }

    [Fact]
    public void AGnomeNpcCreate_ReachesTheClientAtTheServersSize()
    {
        var h = new ClientHarness();

        h.Dispatch(Create(LegacyGnomeNpc, ObjectTypeLegacy.Unit, GnomeNpcDisplay, 1.15f, entry: 5100));

        // Display 3040 is CMS 1.0 with a gnome race row: the client draws 1.15 from the race model.
        AssertScale(1.0f, Assert.Single(h.ScalesGiven(LegacyGnomeNpc)));
        // A character-model display needs no template: nothing is asked of the server.
        Assert.Empty(h.State.UnitScaleQueriedEntries);
    }

    [Fact]
    public void ADisplayOnlyUpdateOnAPlayer_ResendsTheScaleWithTheNewFactor()
    {
        var h = new ClientHarness();
        h.Dispatch(Create(LegacyGnome, ObjectTypeLegacy.Player, GnomeMale, 1.15f));
        h.ClearSent();

        h.Dispatch(Values(LegacyGnome, ObjectTypeLegacy.Player, (Field(UnitField.UNIT_FIELD_DISPLAYID), PirateCostume)));

        // No new SCALE_X, a new display: 1.15 / 1.5.
        AssertScale(1.15f / 1.5f, Assert.Single(h.ScalesGiven(LegacyGnome)));
    }

    [Fact]
    public void ACreatureWithNoFamily_IsDividedByItsDisplayScale()
    {
        using var templates = new TemplateScope((CrabEntry, 0));
        var h = new ClientHarness();
        var crab = new WowGuid64(HighGuidTypeLegacy.Creature, CrabEntry, 81);

        // A Lava Crab as Kronos sends it: SCALE_X 0.3 on a display whose own scale is 0.1.
        h.Dispatch(Create(crab, ObjectTypeLegacy.Unit, CrabDisplay, 0.3f, entry: CrabEntry, level: 1));

        // 0.3 / 0.1: the client multiplies its 0.1 back in and draws 0.3, the 1.12 size.
        AssertScale(3.0f, Assert.Single(h.ScalesGiven(crab)));
        Assert.Empty(h.State.UnitScaleQueriedEntries);
    }

    [Fact]
    public void ABeastWithAFamily_IsDividedByTheFamilyScaleWhenThatIsLarger()
    {
        using var templates = new TemplateScope((CrocoliskEntry, 6));
        var h = new ClientHarness();
        var crocolisk = new WowGuid64(HighGuidTypeLegacy.Creature, CrocoliskEntry, 82);

        // A Loch Crocolisk: SCALE_X 0.7, display scale 0.4, level 14. The client will not draw
        // a crocolisk below its family's level scale, 0.4 + 0.2 x 13/59 = 0.4441.
        h.Dispatch(Create(crocolisk, ObjectTypeLegacy.Unit, CrocoliskDisplay, 0.7f, entry: CrocoliskEntry, level: 14));

        float familyScale = FamilyScale(6, 14);
        Assert.Equal(0.4441f, familyScale, 0.0001f);
        float sent = Assert.Single(h.ScalesGiven(crocolisk))!.Value;
        Assert.Equal(0.7f / familyScale, sent, Eps);
        Assert.Equal(0.7f, sent * familyScale, Eps); // drawn at the server's size
    }

    [Fact]
    public void ABeastWhoseTemplateIsUnknown_AsksTheServer_AndIsResentWhenTheAnswerArrives()
    {
        GameData.CreatureTemplates.TryRemove(CrocoliskEntry, out _);
        try
        {
            var h = new ClientHarness();
            var crocolisk = new WowGuid64(HighGuidTypeLegacy.Creature, CrocoliskEntry, 83);

            h.Dispatch(Create(crocolisk, ObjectTypeLegacy.Unit, CrocoliskDisplay, 0.7f, entry: CrocoliskEntry, level: 14));

            // No family known yet: sized by the display alone, and the proxy asks for the template.
            AssertScale(0.7f / 0.4f, Assert.Single(h.ScalesGiven(crocolisk)));
            Assert.True(h.State.UnitScaleQueriedEntries.ContainsKey(CrocoliskEntry));
            Assert.Equal(CrocoliskEntry, h.State.UnitScaleTemplatePending[crocolisk.To128(h.State)]);

            Assert.Equal(1, h.SentToServer); // one creature query

            // A second unit of the same entry does not ask again while the answer is on its way.
            var second = new WowGuid64(HighGuidTypeLegacy.Creature, CrocoliskEntry, 84);
            h.Dispatch(Create(second, ObjectTypeLegacy.Unit, CrocoliskDisplay, 0.7f, entry: CrocoliskEntry, level: 15));
            Assert.Equal(1, h.SentToServer);
            h.ClearSent();

            h.Dispatch(CreatureQueryAnswer(CrocoliskEntry, family: 6, CrocoliskDisplay));

            // Both waiting units are re-sent with the family in the factor, each at its own level.
            AssertScale(0.7f / FamilyScale(6, 14), Assert.Single(h.ScalesGiven(crocolisk)));
            AssertScale(0.7f / FamilyScale(6, 15), Assert.Single(h.ScalesGiven(second)));
            Assert.Empty(h.State.UnitScaleTemplatePending);
            Assert.False(h.State.UnitScaleQueriedEntries.ContainsKey(CrocoliskEntry));
        }
        finally
        {
            GameData.CreatureTemplates.TryRemove(CrocoliskEntry, out _);
        }
    }

    [Fact]
    public void ABeastTheShippedTableKnows_IsSizedWithItsFamilyAtFirstSight()
    {
        // Loch Crocolisk, the real entry: the shipped table gives it the crocolisk family, so the
        // first unit after a proxy start is already sized the way the client (which keeps creature
        // answers across sessions) will draw it. No resize when the server's answer arrives.
        const uint lochCrocolisk = 1693;
        Assert.Equal(6, UnitScale.DefaultFamily(lochCrocolisk));
        GameData.CreatureTemplates.TryRemove(lochCrocolisk, out _);
        try
        {
            var h = new ClientHarness();
            var crocolisk = new WowGuid64(HighGuidTypeLegacy.Creature, lochCrocolisk, 92);

            h.Dispatch(Create(crocolisk, ObjectTypeLegacy.Unit, CrocoliskDisplay, 0.7f, entry: lochCrocolisk, level: 14));

            AssertScale(0.7f / FamilyScale(6, 14), Assert.Single(h.ScalesGiven(crocolisk)));
            Assert.Equal(1, h.SentToServer); // the server is still asked: its answer is the authority
            h.ClearSent();

            // The answer agrees with the table: nothing is re-sent.
            h.Dispatch(CreatureQueryAnswer(lochCrocolisk, family: 6, CrocoliskDisplay));
            Assert.Empty(h.ScalesGiven(crocolisk));
            Assert.Empty(h.State.UnitScaleTemplatePending);
        }
        finally
        {
            GameData.CreatureTemplates.TryRemove(lochCrocolisk, out _);
        }
    }

    [Fact]
    public void AnAnswerThatDisagreesWithTheShippedTable_Wins()
    {
        const uint lochCrocolisk = 1693;
        GameData.CreatureTemplates.TryRemove(lochCrocolisk, out _);
        try
        {
            var h = new ClientHarness();
            var crocolisk = new WowGuid64(HighGuidTypeLegacy.Creature, lochCrocolisk, 93);
            h.Dispatch(Create(crocolisk, ObjectTypeLegacy.Unit, CrocoliskDisplay, 0.7f, entry: lochCrocolisk, level: 14));
            h.ClearSent();

            // This server says the creature has no family: the display scale alone applies.
            h.Dispatch(CreatureQueryAnswer(lochCrocolisk, family: 0, CrocoliskDisplay));

            AssertScale(0.7f / 0.4f, Assert.Single(h.ScalesGiven(crocolisk)));
        }
        finally
        {
            GameData.CreatureTemplates.TryRemove(lochCrocolisk, out _);
        }
    }

    [Fact]
    public void AnEntryTheServerHasNoTemplateFor_IsNotAskedAgain()
    {
        GameData.CreatureTemplates.TryRemove(CrocoliskEntry, out _);
        var h = new ClientHarness();
        var first = new WowGuid64(HighGuidTypeLegacy.Creature, CrocoliskEntry, 94);
        h.Dispatch(Create(first, ObjectTypeLegacy.Unit, CrocoliskDisplay, 0.7f, entry: CrocoliskEntry, level: 14));
        Assert.Equal(1, h.SentToServer);

        // The server answers "no such creature" (the entry comes back with its top bit set).
        h.Dispatch(Legacy(Opcode.SMSG_QUERY_CREATURE_RESPONSE, w => w.WriteUInt32(CrocoliskEntry | 0x80000000)));

        Assert.Empty(h.State.UnitScaleTemplatePending);

        // Later units of the entry are sized by their display and do not ask again, however long after.
        var later = new WowGuid64(HighGuidTypeLegacy.Creature, CrocoliskEntry, 95);
        h.Dispatch(Create(later, ObjectTypeLegacy.Unit, CrocoliskDisplay, 0.7f, entry: CrocoliskEntry, level: 14));
        AssertScale(0.7f / 0.4f, Assert.Single(h.ScalesGiven(later)));
        Assert.Equal(1, h.SentToServer);
        Assert.False(WorldClient.ShouldQueryCreatureTemplate(h.State.UnitScaleQueriedEntries, CrocoliskEntry, long.MaxValue / 2));
    }

    [Fact]
    public void AWorldChange_ForgetsTheWaitingUnitsAndTheUnansweredAsks()
    {
        GameData.CreatureTemplates.TryRemove(CrocoliskEntry, out _);
        var h = new ClientHarness();
        var crocolisk = new WowGuid64(HighGuidTypeLegacy.Creature, CrocoliskEntry, 96);
        h.Dispatch(Create(crocolisk, ObjectTypeLegacy.Unit, CrocoliskDisplay, 0.7f, entry: CrocoliskEntry, level: 14));
        Assert.NotEmpty(h.State.UnitScaleTemplatePending);
        Assert.NotEmpty(h.State.UnitScaleQueriedEntries);

        WorldClient.ClearUnitScaleAsks(h.State);

        Assert.Empty(h.State.UnitScaleTemplatePending);
        Assert.Empty(h.State.UnitScaleQueriedEntries);

        // An answer that arrives after the transfer finds nobody waiting: nothing is sent for
        // a unit the client no longer has.
        h.ClearSent();
        try
        {
            h.Dispatch(CreatureQueryAnswer(CrocoliskEntry, family: 6, CrocoliskDisplay));
            Assert.Empty(h.ScalesGiven(crocolisk));
        }
        finally
        {
            GameData.CreatureTemplates.TryRemove(CrocoliskEntry, out _);
        }
    }

    [Fact]
    public void ALevelOnlyUpdateOnAFamilyBeast_ResendsTheScaleWithTheNewFactor()
    {
        using var templates = new TemplateScope((CrocoliskEntry, 6));
        var h = new ClientHarness();
        var crocolisk = new WowGuid64(HighGuidTypeLegacy.Creature, CrocoliskEntry, 85);
        h.Dispatch(Create(crocolisk, ObjectTypeLegacy.Unit, CrocoliskDisplay, 0.7f, entry: CrocoliskEntry, level: 14));
        h.ClearSent();

        h.Dispatch(Values(crocolisk, ObjectTypeLegacy.Unit, (Field(UnitField.UNIT_FIELD_LEVEL), 40u)));

        // The client recomputes the family scale from the new level; so does the proxy.
        AssertScale(0.7f / FamilyScale(6, 40), Assert.Single(h.ScalesGiven(crocolisk)));
    }

    [Fact]
    public void APet_IsDividedByItsFamilyScale_NotItsDisplayScale()
    {
        using var templates = new TemplateScope((FelhunterEntry, 15));
        var h = new ClientHarness();
        var felhunter = new WowGuid64(HighGuidTypeLegacy.Pet, 113, 86);

        // A felhunter: SCALE_X 0.7, display scale 0.5, a pet number. For a pet the client takes
        // the family scale (0.7) in place of the display terms.
        h.Dispatch(Create(felhunter, ObjectTypeLegacy.Unit, FelhunterDisplay, 0.7f, entry: FelhunterEntry, level: 60, petNumber: 113));

        AssertScale(1.0f, Assert.Single(h.ScalesGiven(felhunter)));
    }

    [Fact]
    public void ABeastThatBecomesAPet_IsResentWithThePetFactor()
    {
        using var templates = new TemplateScope((CatEntry, 2));
        var h = new ClientHarness();
        var cat = new WowGuid64(HighGuidTypeLegacy.Creature, CatEntry, 87);

        // Wild, level 37: the display's 1.5 is larger than the cat family's scale, so 1.5 rules.
        h.Dispatch(Create(cat, ObjectTypeLegacy.Unit, CatDisplay, 1.5f, entry: CatEntry, level: 37));
        AssertScale(1.0f, Assert.Single(h.ScalesGiven(cat)));
        h.ClearSent();

        // Tamed: the pet number arrives, and with it the server's family-sized SCALE_X.
        float familyScale = FamilyScale(2, 37);
        h.Dispatch(Values(cat, ObjectTypeLegacy.Unit,
            (Field(ObjectField.OBJECT_FIELD_SCALE_X), BitConverter.SingleToUInt32Bits(familyScale)),
            (Field(UnitField.UNIT_FIELD_PETNUMBER), 114u)));
        AssertScale(1.0f, Assert.Single(h.ScalesGiven(cat)));
        h.ClearSent();

        // A pet number alone (no new SCALE_X) still re-sends: the client's factor changed.
        h.Dispatch(Values(cat, ObjectTypeLegacy.Unit, (Field(UnitField.UNIT_FIELD_PETNUMBER), 0u)));
        AssertScale(familyScale / 1.5f, Assert.Single(h.ScalesGiven(cat)));
    }

    public enum Viewer { Onlooker, OwnerBySummonedBy, OwnerByPetGuid }

    public static TheoryData<uint, uint, int, float, uint, uint, float> OwnerAndOnlookerCases()
    {
        var data = new TheoryData<uint, uint, int, float, uint, uint, float>();
        // entry, display, family, server scale, level, pet number, expected scale sent
        data.Add(MacawEntry, MacawDisplay, 0, 0.25f, 1u, 0u, 1.0f);       // companion: 0.25 / 0.25
        data.Add(StandardEntry, StandardDisplay, 0, 1.0f, 60u, 0u, 1.0f); // battle standard: 1.0 / 1.0
        data.Add(FelhunterEntry, FelhunterDisplay, 15, 0.7f, 60u, 113u, 1.0f); // pet: 0.7 / family 0.7
        data.Add(CrabEntry, CrabDisplay, 0, 0.3f, 1u, 0u, 3.0f);          // a summon with a small display
        return data;
    }

    [Theory]
    [MemberData(nameof(OwnerAndOnlookerCases))]
    public void AUnitsOwnerAndAnOnlooker_AreSentTheSameScale(uint entry, uint display, int family, float serverScale, uint level, uint petNumber, float expected)
    {
        using var templates = new TemplateScope((entry, family));
        var sent = new Dictionary<Viewer, float>();
        foreach (Viewer viewer in Enum.GetValues<Viewer>())
        {
            var h = new ClientHarness();
            var unit = new WowGuid64(HighGuidTypeLegacy.Creature, entry, 90);
            if (viewer == Viewer.OwnerByPetGuid)
                h.State.CurrentPetGuid = unit.To128(h.State);

            h.Dispatch(Create(unit, ObjectTypeLegacy.Unit, display, serverScale, entry: entry, level: level, petNumber: petNumber,
                              summonedBy: viewer == Viewer.OwnerBySummonedBy ? LegacyPlayer : null));

            sent[viewer] = Assert.Single(h.ScalesGiven(unit))!.Value;
        }

        Assert.Equal(expected, sent[Viewer.Onlooker], Eps);
        Assert.Equal(sent[Viewer.Onlooker], sent[Viewer.OwnerBySummonedBy]);
        Assert.Equal(sent[Viewer.Onlooker], sent[Viewer.OwnerByPetGuid]);
    }

    [Fact]
    public void ADisplayTheProxyHotfixes_IsDividedByTheHotfixedScale()
    {
        using var templates = new TemplateScope((SpiderBossEntry, 0));
        var h = new ClientHarness();
        var boss = new WowGuid64(HighGuidTypeLegacy.Creature, SpiderBossEntry, 91);

        // Display 15928: the client's own row says 2.5, the row the proxy pushes says 11. The
        // client draws with the pushed row, so that is what the server's 2.5 is divided by.
        h.Dispatch(Create(boss, ObjectTypeLegacy.Unit, SpiderBossDisplay, 2.5f, entry: SpiderBossEntry, level: 63));

        float sent = Assert.Single(h.ScalesGiven(boss))!.Value;
        Assert.Equal(2.5f / 11f, sent, Eps);
        Assert.Equal(2.5f, sent * 11f, Eps);
    }
}
