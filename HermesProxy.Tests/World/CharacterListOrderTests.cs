using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using HermesProxy.World;
using HermesProxy.World.Client;
using HermesProxy.World.Enums;
using HermesProxy.World.Server;
using HermesProxy.World.Server.Packets;
using Xunit;

namespace HermesProxy.Tests.World;

/// <summary>
/// The 1.14 character screen lets the player drag characters into another order, and the client
/// sends the new positions (CMSG_REORDER_CHARACTERS). A 1.12 server has no such request; the proxy
/// had no handler, so the order was the server's again at the next login. The proxy now keeps the
/// positions per account and realm and stamps them on the character list. Nothing is sent to the
/// server.
/// </summary>
public class CharacterListOrderTests
{
    private static WowGuid128 Character(ulong counter) => WowGuid128.Create(HighGuidType703.Player, counter);

    private static EnumCharactersResult.CharacterInfo Listed(ulong counter, byte position = 0) =>
        new() { Guid = Character(counter), ListPosition = position };

    // A manager on its own account folder, removed afterwards.
    private sealed class TempAccount : IDisposable
    {
        public readonly string Account = "test-character-order-" + Guid.NewGuid().ToString("N");
        public const string Realm = "Testrealm";

        public AccountDataManager Manager() => new(Account, Realm);

        public string OrderFile => Path.Combine(Path.GetFullPath(Path.Combine("AccountData", Account, Realm)), "character-order.txt");

        public void Dispose()
        {
            string dir = Path.GetFullPath(Path.Combine("AccountData", Account));
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    // The request as the 1.14 client sends it: a 9-bit count, then a packed GUID and a position each.
    [Fact]
    public void ReorderRequest_IsReadAsGuidsAndPositions()
    {
        var writer = new WorldPacket();
        writer.WriteBits(2u, 9);
        writer.FlushBits();
        writer.WritePackedGuid128(Character(4242));
        writer.WriteUInt8(1);
        writer.WritePackedGuid128(Character(57));
        writer.WriteUInt8(0);
        var reorder = new ReorderCharacters(new WorldPacket(1, writer.GetData()));

        reorder.Read();

        Assert.Equal(2, reorder.Positions.Count);
        Assert.Equal(1, reorder.Positions[Character(4242)]);
        Assert.Equal(0, reorder.Positions[Character(57)]);
    }

    [Fact]
    public void SavedPositions_AreStampedOnTheList()
    {
        var list = new List<EnumCharactersResult.CharacterInfo> { Listed(57), Listed(4242), Listed(900) };
        var saved = new Dictionary<WowGuid128, byte> { [Character(57)] = 2, [Character(4242)] = 0, [Character(900)] = 1 };

        AccountDataManager.ApplyCharacterListOrder(list, saved);

        Assert.Equal(new byte[] { 2, 0, 1 }, list.Select(c => c.ListPosition).ToArray());
    }

    // A deleted character's place is not kept, so whoever gets its id later does not inherit it.
    [Fact]
    public void ACharacterNoLongerOnTheList_IsDropped()
    {
        var list = new List<EnumCharactersResult.CharacterInfo> { Listed(57) };
        var saved = new Dictionary<WowGuid128, byte> { [Character(57)] = 20, [Character(4242)] = 10 };

        Dictionary<WowGuid128, byte> kept = AccountDataManager.ApplyCharacterListOrder(list, saved);

        Assert.Equal(20, Assert.Single(kept).Value);
        Assert.False(kept.ContainsKey(Character(4242)));
    }

    // The shape captured from the 1.14 client: every character, places 10, 20, 30, ... A character
    // made after the order was set has no place yet. It goes after the others, in the order the
    // server lists it, and not in front of everyone as place 0 would put it.
    [Fact]
    public void ACharacterMadeAfterTheOrderWasSet_GoesAfterTheSavedOnes()
    {
        var saved = new Dictionary<WowGuid128, byte>();
        var list = new List<EnumCharactersResult.CharacterInfo>();
        for (uint i = 1; i <= 9; i++)
        {
            saved[Character(i)] = (byte)(100 - i * 10);     // dragged into the reverse order: 90, 80, ... 10
            list.Add(Listed(i));
        }
        list.Insert(0, Listed(500));                        // two new characters, anywhere in the server's list
        list.Add(Listed(600));

        Dictionary<WowGuid128, byte> kept = AccountDataManager.ApplyCharacterListOrder(list, saved);

        Assert.Equal(90, list.Single(c => c.Guid == Character(1)).ListPosition);
        Assert.Equal(10, list.Single(c => c.Guid == Character(9)).ListPosition);
        Assert.Equal(100, list.Single(c => c.Guid == Character(500)).ListPosition);
        Assert.Equal(110, list.Single(c => c.Guid == Character(600)).ListPosition);
        Assert.Equal(11, kept.Count);
        Assert.Equal(100, kept[Character(500)]);
    }

    // Through the real file: a drag is saved, a second partial drag is laid over it, and the
    // next list carries the result.
    [Fact]
    public void ADrag_IsSaved_AndComesBackOnTheNextList()
    {
        using var account = new TempAccount();
        account.Manager().SaveCharacterListOrder(new Dictionary<WowGuid128, byte>
        {
            [Character(57)] = 1, [Character(4242)] = 0, [Character(900)] = 2,
        });
        account.Manager().SaveCharacterListOrder(new Dictionary<WowGuid128, byte>
        {
            [Character(900)] = 0, [Character(4242)] = 2,
        });

        var list = new List<EnumCharactersResult.CharacterInfo> { Listed(57), Listed(4242), Listed(900) };
        account.Manager().StampCharacterListOrder(list);

        Assert.Equal(new byte[] { 1, 2, 0 }, list.Select(c => c.ListPosition).ToArray());
    }

    [Fact]
    public void WithNothingSaved_TheListIsLeftAsItIs_AndNoFileIsWritten()
    {
        using var account = new TempAccount();
        var list = new List<EnumCharactersResult.CharacterInfo> { Listed(57, 0), Listed(4242, 0) };

        account.Manager().StampCharacterListOrder(list);

        Assert.All(list, c => Assert.Equal(0, c.ListPosition));
        Assert.False(File.Exists(account.OrderFile));
    }

    // A damaged file never stops the character list: unreadable lines are skipped.
    [Fact]
    public void ADamagedFile_IsReadAsFarAsItMakesSense()
    {
        using var account = new TempAccount();
        account.Manager().SaveCharacterListOrder(new Dictionary<WowGuid128, byte> { [Character(57)] = 1 });
        File.AppendAllLines(account.OrderFile, new[] { "not a line", "zz,yy,3", ",,", "0800000000000001,0000000000000039" });

        var list = new List<EnumCharactersResult.CharacterInfo> { Listed(57), Listed(4242) };
        var ex = Record.Exception(() => account.Manager().StampCharacterListOrder(list));

        Assert.Null(ex);
        Assert.Equal(1, list[0].ListPosition);
        Assert.Equal(11, list[1].ListPosition);          // no readable place: after the saved one
    }

    // The order is kept per realm.
    [Fact]
    public void AnotherRealm_HasItsOwnOrder()
    {
        using var account = new TempAccount();
        account.Manager().SaveCharacterListOrder(new Dictionary<WowGuid128, byte> { [Character(57)] = 3 });

        var list = new List<EnumCharactersResult.CharacterInfo> { Listed(57) };
        new AccountDataManager(account.Account, "Otherrealm").StampCharacterListOrder(list);

        Assert.Equal(0, list[0].ListPosition);
    }

    // ---- through the real SMSG_CHAR_ENUM handler ----

    private static void WriteListedCharacter(WorldPacket w, uint counter, string name)
    {
        w.WriteGuid(new WowGuid64(HighGuidTypeLegacy.Player, counter));
        w.WriteCString(name);
        w.WriteUInt8(1);                                                // race: human
        w.WriteUInt8(1);                                                // class: warrior
        w.WriteUInt8(0);                                                // sex
        for (int i = 0; i < 5; i++)
            w.WriteUInt8(0);                                            // skin, face, hair style, hair colour, facial hair
        w.WriteUInt8(60);                                               // level
        w.WriteUInt32(12);                                              // zone
        w.WriteUInt32(0);                                               // map
        w.WriteVector3(new Vector3(-8949.95f, -132.49f, 83.53f));
        w.WriteUInt32(0);                                               // guild
        w.WriteUInt32(0);                                               // flags
        w.WriteUInt8(0);                                                // first login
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
    }

    [Fact]
    public void TheCharacterList_GoesToTheClientWithTheSavedPositions()
    {
        using var account = new TempAccount();
        var client = new WorldClient();
        var state = GameSessionData.CreateForTesting();
        var session = (GlobalSessionData)RuntimeHelpers.GetUninitializedObject(typeof(GlobalSessionData));
        session.GameState = state;
        session.WorldClient = client;
        session.RealmManager = new global::RealmManager();
        session.GameAccountInfo = (global::BNetServer.Networking.GameAccountInfo)RuntimeHelpers.GetUninitializedObject(
            typeof(global::BNetServer.Networking.GameAccountInfo));
        session.AccountDataMgr = account.Manager();
        client.AttachSessionForTest(session);
        var sent = new List<ServerPacket>();
        client.ClientSendSpyForTest = packet => { lock (sent) sent.Add(packet); };

        var first = new WowGuid64(HighGuidTypeLegacy.Player, 57).To128(state);
        var second = new WowGuid64(HighGuidTypeLegacy.Player, 4242).To128(state);
        session.AccountDataMgr.SaveCharacterListOrder(new Dictionary<WowGuid128, byte> { [first] = 1, [second] = 0 });

        var writer = new WorldPacket(Opcode.SMSG_ENUM_CHARACTERS_RESULT);
        writer.WriteUInt8(2);
        WriteListedCharacter(writer, 57, "Alpha");
        WriteListedCharacter(writer, 4242, "Beta");
        client.DispatchLegacyPacketForTest(new WorldPacket(writer.GetOpcode(), writer.GetData()));

        var list = sent.OfType<EnumCharactersResult>().Single().Characters;
        Assert.Equal(1, list.Single(c => c.Name == "Alpha").ListPosition);
        Assert.Equal(0, list.Single(c => c.Name == "Beta").ListPosition);
    }
}
