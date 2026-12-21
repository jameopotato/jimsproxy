using System;
using System.IO;
using HermesProxy.World.Server;
using Xunit;

namespace HermesProxy.Tests.World;

/// <summary>
/// The proxy keeps the last character played per account in a small file, "realm,name,guid,lastLogin",
/// and answers the client's "last character played" request at login from it. The reader took the
/// id from the fourth field and the login time from the third, so the client was told the login
/// time as the character's id and the id as the time. The realm and the name were always right.
/// An entry that does not read as the four fields now counts as "no last character" instead of
/// throwing inside the login request.
/// </summary>
public class LastSelectedCharacterFileTests
{
    [Fact]
    public void Parse_ReadsTheFieldsInTheOrderTheyAreWritten()
    {
        var entry = AccountMetaDataManager.ParseLastSelectedCharacter("Testrealm,Newcomer,4242,1797886248");

        Assert.NotNull(entry);
        Assert.Equal("Testrealm", entry.Value.realmName);
        Assert.Equal("Newcomer", entry.Value.charName);
        Assert.Equal(4242ul, entry.Value.charLowerGuid);
        Assert.Equal(1797886248L, entry.Value.lastLoginUnixSec);
    }

    [Theory]
    [InlineData("")]                                    // the state after the entry is invalidated
    [InlineData("Testrealm,Newcomer,4242")]             // a field missing
    [InlineData("Testrealm,Newcomer,4242,1797886248,9")]
    [InlineData("Testrealm,Newcomer,abc,1797886248")]   // the id is not a number
    [InlineData("Testrealm,Newcomer,-1,1797886248")]
    [InlineData("Testrealm,Newcomer,4242,soon")]        // the time is not a number
    public void Parse_AnUnreadableEntry_IsNoLastCharacter(string content)
    {
        Assert.Null(AccountMetaDataManager.ParseLastSelectedCharacter(content));
    }

    // Through the real file: what is saved is what is read back.
    [Fact]
    public void SaveThenGet_ReturnsWhatWasSaved()
    {
        string account = "test-last-character-" + Guid.NewGuid().ToString("N");
        string dir = Path.GetFullPath(Path.Combine("AccountData", account));
        try
        {
            var manager = new AccountMetaDataManager(account);
            manager.SaveLastSelectedCharacter("Testrealm", "Newcomer", 4242, 1797886248);

            var entry = manager.GetLastSelectedCharacter();

            Assert.NotNull(entry);
            Assert.Equal(("Testrealm", "Newcomer", 4242ul, 1797886248L), entry.Value);

            manager.InvalidateLastSelectedCharacter();
            Assert.Null(manager.GetLastSelectedCharacter());
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}
