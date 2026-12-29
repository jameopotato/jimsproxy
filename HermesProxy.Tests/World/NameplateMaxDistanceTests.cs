using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using HermesProxy.World;
using HermesProxy.World.Client;
using HermesProxy.World.Enums;
using HermesProxy.World.Server;
using Xunit;
using ApplyResult = HermesProxy.World.Server.PerCharacterConfigCache.ApplyResult;

namespace HermesProxy.Tests.World;

/// <summary>
/// The nameplate distance for every character (#584). The 1.14 client keeps
/// <c>nameplateMaxDistance</c> per character and refuses it from a macro, so with the
/// NameplateMaxDistance key set the proxy writes the line into the per-character settings it
/// stores for the character, with a newer time, before it reports the times at login.
/// </summary>
public class NameplateMaxDistanceTests : IDisposable
{
    private const uint ConfigType = (uint)AccountDataType.PerCharacterConfigCache;
    private const uint BindingsType = (uint)AccountDataType.PerCharacterBindingsCache;

    // What a 1.14 client sends: one SET per line, CR LF line ends.
    private const string ClientText =
        "SET trackedQuests \"v11\"\r\n" +
        "SET cameraSavedDistance \"5.550000\"\r\n" +
        "SET autoQuestProgress \"1\"\r\n";

    private static readonly WowGuid128 Character = new(10, 576465150349934592);

    private readonly string _account = "nameplate-test-" + Guid.NewGuid().ToString("N");
    private readonly AccountDataManager _accountData;

    public NameplateMaxDistanceTests()
    {
        _accountData = new AccountDataManager(_account, "Realm");
        _accountData.LoadAllData(Character);
    }

    public void Dispose()
    {
        string dir = Path.GetFullPath(Path.Combine("AccountData", _account));
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }

    private void Store(string text, long time, uint type = ConfigType)
    {
        byte[] raw = Encoding.Latin1.GetBytes(text);
        _accountData.SaveData(Character, time, type, (uint)raw.Length, PerCharacterConfigCache.Deflate(raw));
    }

    private string StoredText(AccountDataManager? from = null)
    {
        AccountData data = (from ?? _accountData).Data[ConfigType];
        byte[] raw = PerCharacterConfigCache.Inflate(data.CompressedData);
        Assert.Equal((uint)raw.Length, data.UncompressedSize);
        return Encoding.Latin1.GetString(raw);
    }

    // ---- the text ----

    [Fact]
    public void WithSetting_AddsTheLineAtTheEnd_InTheTextsOwnLineEnding()
    {
        string? updated = PerCharacterConfigCache.WithSetting(ClientText, "nameplateMaxDistance", "41");

        Assert.Equal(ClientText + "SET nameplateMaxDistance \"41\"\r\n", updated);
    }

    [Fact]
    public void WithSetting_ReplacesAnotherValue_AndTouchesNothingElse()
    {
        string text = "SET trackedQuests \"v11\"\r\nSET nameplateMaxDistance \"20\"\r\nSET autoQuestProgress \"1\"\r\n";

        string? updated = PerCharacterConfigCache.WithSetting(text, "nameplateMaxDistance", "41");

        Assert.Equal("SET trackedQuests \"v11\"\r\nSET nameplateMaxDistance \"41\"\r\nSET autoQuestProgress \"1\"\r\n", updated);
    }

    [Fact]
    public void WithSetting_SameValue_ReturnsNull()
    {
        string text = ClientText + "SET nameplateMaxDistance \"41\"\r\n";

        Assert.Null(PerCharacterConfigCache.WithSetting(text, "nameplateMaxDistance", "41"));
    }

    // "4" is not "41", and "410" is not "41".
    [Theory]
    [InlineData("4")]
    [InlineData("410")]
    [InlineData("")]
    public void WithSetting_AValueThatOnlyStartsTheSame_IsReplaced(string storedValue)
    {
        string text = "SET nameplateMaxDistance \"" + storedValue + "\"\r\n";

        Assert.Equal("SET nameplateMaxDistance \"41\"\r\n", PerCharacterConfigCache.WithSetting(text, "nameplateMaxDistance", "41"));
    }

    [Fact]
    public void WithSetting_MatchesTheNameWithoutRegardToCase()
    {
        string text = "SET NamePlateMaxDistance \"20\"\r\n";

        Assert.Equal("SET nameplateMaxDistance \"41\"\r\n", PerCharacterConfigCache.WithSetting(text, "nameplateMaxDistance", "41"));
    }

    [Fact]
    public void WithSetting_ALongerNameIsAnotherSetting()
    {
        string text = "SET nameplateMaxDistanceScale \"1\"\r\n";

        Assert.Equal(text + "SET nameplateMaxDistance \"41\"\r\n", PerCharacterConfigCache.WithSetting(text, "nameplateMaxDistance", "41"));
    }

    [Theory]
    [InlineData("", "SET nameplateMaxDistance \"41\"\r\n")]
    [InlineData("SET a \"1\"", "SET a \"1\"\r\nSET nameplateMaxDistance \"41\"\r\n")]            // one line, no line end at all
    [InlineData("SET a \"1\"\nSET b \"2\"", "SET a \"1\"\nSET b \"2\"\nSET nameplateMaxDistance \"41\"\n")]
    [InlineData("SET a \"1\"\n", "SET a \"1\"\nSET nameplateMaxDistance \"41\"\n")]
    public void WithSetting_TextWithoutAFinalLineEnd_OrWithBareLineFeeds(string text, string expected)
    {
        Assert.Equal(expected, PerCharacterConfigCache.WithSetting(text, "nameplateMaxDistance", "41"));
    }

    // ---- the stored settings ----

    [Fact]
    public void StoredSettings_GainTheLine_AndANewerTime()
    {
        Store(ClientText, time: 1000);

        ApplyResult result = PerCharacterConfigCache.ApplyNameplateMaxDistance(_accountData, Character, 41, now: 5000, neverEnteredWorld: false);

        Assert.Equal(ApplyResult.Applied, result);
        Assert.Equal(ClientText + "SET nameplateMaxDistance \"41\"\r\n", StoredText());
        Assert.Equal(5000, _accountData.Data[ConfigType].Timestamp);

        // And it is on disk: a fresh load, as at the next login, sees the same.
        var reloaded = new AccountDataManager(_account, "Realm");
        reloaded.LoadAllData(Character);
        Assert.Equal(ClientText + "SET nameplateMaxDistance \"41\"\r\n", StoredText(reloaded));
        Assert.Equal(5000, reloaded.Data[ConfigType].Timestamp);
    }

    // Once the line is there with this value, nothing is rewritten: the time the client knows
    // stays, so it has no reason to fetch the settings again at every login.
    [Fact]
    public void TheSameValueAlreadyStored_LeavesDataAndTimeAlone()
    {
        Store(ClientText + "SET nameplateMaxDistance \"41\"\r\n", time: 1000);
        byte[] before = _accountData.Data[ConfigType].CompressedData;

        ApplyResult result = PerCharacterConfigCache.ApplyNameplateMaxDistance(_accountData, Character, 41, now: 5000, neverEnteredWorld: false);

        Assert.Equal(ApplyResult.AlreadySet, result);
        Assert.Same(before, _accountData.Data[ConfigType].CompressedData);
        Assert.Equal(1000, _accountData.Data[ConfigType].Timestamp);
    }

    [Fact]
    public void AnotherStoredValue_IsReplaced()
    {
        Store(ClientText + "SET nameplateMaxDistance \"41\"\r\n", time: 1000);

        ApplyResult result = PerCharacterConfigCache.ApplyNameplateMaxDistance(_accountData, Character, 25, now: 5000, neverEnteredWorld: false);

        Assert.Equal(ApplyResult.Applied, result);
        Assert.Equal(ClientText + "SET nameplateMaxDistance \"25\"\r\n", StoredText());
    }

    // The client's copy carries the client's clock. The served time must be newer than it even
    // when the proxy's clock is behind.
    [Fact]
    public void AStoredTimeAheadOfTheProxyClock_StillGetsANewerTime()
    {
        Store(ClientText, time: 9000);

        PerCharacterConfigCache.ApplyNameplateMaxDistance(_accountData, Character, 41, now: 5000, neverEnteredWorld: false);

        Assert.Equal(9001, _accountData.Data[ConfigType].Timestamp);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void KeyOff_ChangesNothing(int distance)
    {
        Store(ClientText, time: 1000);

        ApplyResult result = PerCharacterConfigCache.ApplyNameplateMaxDistance(_accountData, Character, distance, now: 5000, neverEnteredWorld: false);

        Assert.Equal(ApplyResult.Off, result);
        Assert.Equal(ClientText, StoredText());
        Assert.Equal(1000, _accountData.Data[ConfigType].Timestamp);
    }

    // A character the proxy holds no settings for is left alone: a copy holding only the line,
    // reported with a time, would take the place of settings the client holds and has not sent
    // yet (right after an import, for instance). It gets the line once its settings are stored.
    [Fact]
    public void NothingStoredForAnOlderCharacter_IsLeftAlone()
    {
        ApplyResult result = PerCharacterConfigCache.ApplyNameplateMaxDistance(_accountData, Character, 41, now: 5000, neverEnteredWorld: false);

        Assert.Equal(ApplyResult.NothingStored, result);
        Assert.Null(_accountData.Data[ConfigType]);
        Assert.False(File.Exists(_accountData.GetFullFileName(Character, ConfigType)));
    }

    // A character that has never entered the world has no settings on the client either, so it
    // gets settings holding only the line and has the value from its first login.
    [Fact]
    public void NothingStoredForACharacterThatNeverEnteredTheWorld_CreatesSettingsWithOnlyTheLine()
    {
        ApplyResult result = PerCharacterConfigCache.ApplyNameplateMaxDistance(_accountData, Character, 41, now: 5000, neverEnteredWorld: true);

        Assert.Equal(ApplyResult.Created, result);
        Assert.Equal("SET nameplateMaxDistance \"41\"\r\n", StoredText());
        Assert.Equal(5000, _accountData.Data[ConfigType].Timestamp);
        Assert.Equal(Character, _accountData.Data[ConfigType].Guid);
        Assert.Equal(ConfigType, _accountData.Data[ConfigType].Type);

        var reloaded = new AccountDataManager(_account, "Realm");
        reloaded.LoadAllData(Character);
        Assert.Equal("SET nameplateMaxDistance \"41\"\r\n", StoredText(reloaded));
        Assert.Equal(5000, reloaded.Data[ConfigType].Timestamp);
    }

    // The mark only matters while nothing is stored: stored settings are never replaced by the
    // one-line form.
    [Fact]
    public void StoredSettingsOfACharacterThatNeverEnteredTheWorld_AreKept()
    {
        Store(ClientText, time: 1000);

        ApplyResult result = PerCharacterConfigCache.ApplyNameplateMaxDistance(_accountData, Character, 41, now: 5000, neverEnteredWorld: true);

        Assert.Equal(ApplyResult.Applied, result);
        Assert.Equal(ClientText + "SET nameplateMaxDistance \"41\"\r\n", StoredText());
    }

    // Off means off: with the key at 0 nothing is created either. A line with 0 would hide every
    // nameplate, so the proxy never writes one.
    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void KeyOff_CreatesNothing(int distance)
    {
        ApplyResult result = PerCharacterConfigCache.ApplyNameplateMaxDistance(_accountData, Character, distance, now: 5000, neverEnteredWorld: true);

        Assert.Equal(ApplyResult.Off, result);
        Assert.Null(_accountData.Data[ConfigType]);
        Assert.False(File.Exists(_accountData.GetFullFileName(Character, ConfigType)));
        Assert.False(PerCharacterConfigCache.CreateForRequest(_accountData, Character, ConfigType, distance, now: 5000));
        Assert.Null(_accountData.Data[ConfigType]);
    }

    // ---- the client asks for settings the proxy does not hold ----

    // Whatever is sent then takes the place of the client's own file. It used to be an empty copy;
    // with the key set it is the nameplate line.
    [Fact]
    public void ClientAsksForSettingsTheProxyDoesNotHold_TheyAreCreatedWithTheLine()
    {
        bool created = PerCharacterConfigCache.CreateForRequest(_accountData, Character, ConfigType, 41, now: 5000);

        Assert.True(created);
        Assert.Equal("SET nameplateMaxDistance \"41\"\r\n", StoredText());
        Assert.Equal(5000, _accountData.Data[ConfigType].Timestamp);
        Assert.True(File.Exists(_accountData.GetFullFileName(Character, ConfigType)));
    }

    [Fact]
    public void ClientAsksForAnotherType_NothingIsCreated()
    {
        bool created = PerCharacterConfigCache.CreateForRequest(_accountData, Character, BindingsType, 41, now: 5000);

        Assert.False(created);
        Assert.Null(_accountData.Data[BindingsType]);
        Assert.Null(_accountData.Data[ConfigType]);
    }

    [Fact]
    public void ClientAsksForSettingsTheProxyHolds_TheyAreNotReplaced()
    {
        Store(ClientText, time: 1000);

        bool created = PerCharacterConfigCache.CreateForRequest(_accountData, Character, ConfigType, 41, now: 5000);

        Assert.False(created);
        Assert.Equal(ClientText, StoredText());
        Assert.Equal(1000, _accountData.Data[ConfigType].Timestamp);
    }

    // ---- where "never entered the world" comes from ----

    // The 1.12 character list carries a first-login byte per character. The real handler keeps
    // it on the account's character entry, which is what the login reads.
    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public void CharacterList_FirstLoginByte_IsKeptForTheCharacter(byte firstLogin, bool expected)
    {
        var client = new WorldClient();
        var state = GameSessionData.CreateForTesting();
        var session = (GlobalSessionData)RuntimeHelpers.GetUninitializedObject(typeof(GlobalSessionData));
        session.GameState = state;
        session.WorldClient = client;
        session.RealmManager = new global::RealmManager();
        session.GameAccountInfo = (global::BNetServer.Networking.GameAccountInfo)RuntimeHelpers.GetUninitializedObject(
            typeof(global::BNetServer.Networking.GameAccountInfo));
        client.AttachSessionForTest(session);
        client.ClientSendSpyForTest = _ => { };

        client.DispatchLegacyPacketForTest(CharEnum(firstLogin));

        Assert.Equal(expected, state.OwnCharacters.Single().FirstLogin);
    }

    // One character in the 1.12 SMSG_CHAR_ENUM layout.
    private static WorldPacket CharEnum(byte firstLogin)
    {
        var w = new WorldPacket(Opcode.SMSG_ENUM_CHARACTERS_RESULT);
        w.WriteUInt8(1);                                                // characters
        w.WriteGuid(new WowGuid64(HighGuidTypeLegacy.Player, 4242));
        w.WriteCString("Newcomer");
        w.WriteUInt8(1);                                                // race: human
        w.WriteUInt8(1);                                                // class: warrior
        w.WriteUInt8(0);                                                // sex
        for (int i = 0; i < 5; i++)
            w.WriteUInt8(0);                                            // skin, face, hair style, hair colour, facial hair
        w.WriteUInt8(1);                                                // level
        w.WriteUInt32(12);                                              // zone
        w.WriteUInt32(0);                                               // map
        w.WriteVector3(new Vector3(-8949.95f, -132.49f, 83.53f));
        w.WriteUInt32(0);                                               // guild
        w.WriteUInt32(0);                                               // flags
        w.WriteUInt8(firstLogin);
        w.WriteUInt32(0);                                               // pet display
        w.WriteUInt32(0);                                               // pet level
        w.WriteUInt32(0);                                               // pet family
        for (int slot = EquipmentSlot.Start; slot < EquipmentSlot.End; slot++)
        {
            w.WriteUInt32(0);                                           // display
            w.WriteUInt8(0);                                            // inventory type
        }
        w.WriteUInt32(0);                                               // first bag: display
        w.WriteUInt8(0);                                                // first bag: inventory type
        return new WorldPacket(w.GetOpcode(), w.GetData());
    }

    [Fact]
    public void SettingsThatCannotBeRead_AreLeftAlone()
    {
        byte[] notZlib = { 1, 2, 3, 4, 5, 6, 7, 8 };
        _accountData.SaveData(Character, 1000, ConfigType, 100, notZlib);

        ApplyResult result = PerCharacterConfigCache.ApplyNameplateMaxDistance(_accountData, Character, 41, now: 5000, neverEnteredWorld: false);

        Assert.Equal(ApplyResult.Unreadable, result);
        Assert.Same(notZlib, _accountData.Data[ConfigType].CompressedData);
        Assert.Equal(1000, _accountData.Data[ConfigType].Timestamp);
    }

    [Fact]
    public void OtherAccountDataOfTheCharacter_IsNotTouched()
    {
        Store(ClientText, time: 1000);
        Store("bind W MOVEFORWARD\r\n", time: 2000, type: BindingsType);
        byte[] bindingsBefore = _accountData.Data[BindingsType].CompressedData;

        PerCharacterConfigCache.ApplyNameplateMaxDistance(_accountData, Character, 41, now: 5000, neverEnteredWorld: false);

        Assert.Same(bindingsBefore, _accountData.Data[BindingsType].CompressedData);
        Assert.Equal(2000, _accountData.Data[BindingsType].Timestamp);
    }

    // Bytes above 127 in another line (a name in a tracked list, say) come back as they went in.
    [Fact]
    public void BytesOfOtherLines_SurviveUnchanged()
    {
        byte[] other = { (byte)'S', (byte)'E', (byte)'T', (byte)' ', (byte)'x', (byte)' ', (byte)'"', 0xC3, 0x84, 0xFF, (byte)'"', 13, 10 };
        _accountData.SaveData(Character, 1000, ConfigType, (uint)other.Length, PerCharacterConfigCache.Deflate(other));

        PerCharacterConfigCache.ApplyNameplateMaxDistance(_accountData, Character, 41, now: 5000, neverEnteredWorld: false);

        byte[] raw = PerCharacterConfigCache.Inflate(_accountData.Data[ConfigType].CompressedData);
        Assert.Equal(other, raw.AsSpan(0, other.Length).ToArray());
        Assert.Equal("SET nameplateMaxDistance \"41\"\r\n", Encoding.ASCII.GetString(raw, other.Length, raw.Length - other.Length));
    }

    // The stored form is the zlib form the client sends and reads back (header byte 0x78).
    [Fact]
    public void StoredData_IsZlib()
    {
        Store(ClientText, time: 1000);

        PerCharacterConfigCache.ApplyNameplateMaxDistance(_accountData, Character, 41, now: 5000, neverEnteredWorld: false);

        Assert.Equal(0x78, _accountData.Data[ConfigType].CompressedData[0]);
    }
}
