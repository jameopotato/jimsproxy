using HermesProxy.World.Enums;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Framework;
using Framework.Logging;

namespace HermesProxy.World.Server;

public class AccountMetaDataManager
{
    private const string LAST_CHARACTER_FILE = "last_character.txt";
    private const string COMPLETED_QUESTS_FILE = "completed_quests.csv";
    private const string SETTINGS_FILE = "settings.json";
    //MIRASU - per-character disk persistence for quest item running totals so the modern over-head
    //MIRASU   quest toast survives a full proxy restart (close-game-then-relaunch, or crash). The
    //MIRASU   in-memory snapshot in GlobalSessionData covers logout-to-charselect-relog where the
    //MIRASU   proxy stays alive; this disk file is the persistent backstop for the harder case.
    private const string QUEST_ITEM_PROGRESS_FILE = "quest-item-progress.json";

    private readonly string _accountName;

    private string GetAccountMetaDataDirectory()
    {
        string path = Path.GetFullPath(Path.Combine("AccountData", _accountName));

        if (!Directory.Exists(path))
            Directory.CreateDirectory(path);

        return path;
    }

    private string GetAccountCharacterMetaDataDirectory(string realm, string characterName)
    {
        string path = Path.GetFullPath(Path.Combine("AccountData", _accountName, realm, characterName));

        if (!Directory.Exists(path))
            Directory.CreateDirectory(path);

        return path;
    }
    
    public AccountMetaDataManager(string accountName)
    {
        _accountName = accountName;
    }

    public (string realmName, string charName, ulong charLowerGuid, long lastLoginUnixSec)? GetLastSelectedCharacter()
    {
        var path = Path.Combine(GetAccountMetaDataDirectory(), LAST_CHARACTER_FILE);
        if (!File.Exists(path))
            return null;

        var rawContent = File.ReadAllText(path, Encoding.UTF8);
        var entry = ParseLastSelectedCharacter(rawContent);
        // An empty file is the normal "no last character" state (InvalidateLastSelectedCharacter).
        if (entry == null && rawContent.Length != 0)
            Log.Print(LogType.Error, $"Unreadable entry in 'GetLastSelectedCharacter' for account '{_accountName}'");

        return entry;
    }

    // The file is "realm,name,guid,lastLogin", as SaveLastSelectedCharacter writes it. The reader
    // used to take the id from the fourth field and the login time from the third, so the client
    // was told the login time as the character's id and the id as the time. Anything that does
    // not read as the four fields is "no last character": this runs inside a login request, and
    // a damaged file must not throw there.
    internal static (string realmName, string charName, ulong charLowerGuid, long lastLoginUnixSec)? ParseLastSelectedCharacter(string rawContent)
    {
        var content = rawContent.Split(',');
        if (content.Length != 4)
            return null;

        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        if (!ulong.TryParse(content[2], System.Globalization.NumberStyles.None, invariant, out ulong charLowerGuid) ||
            !long.TryParse(content[3], System.Globalization.NumberStyles.AllowLeadingSign, invariant, out long lastLoginUnixSec))
            return null;

        return (content[0], content[1], charLowerGuid, lastLoginUnixSec);
    }

    public void SaveLastSelectedCharacter(string realmName, string charName, ulong charLowerGuid, long lastLoginUnixSec)
    {
        var dir = GetAccountMetaDataDirectory();
        var path = Path.Combine(dir, LAST_CHARACTER_FILE);

        File.WriteAllText(path, $"{realmName},{charName},{charLowerGuid},{lastLoginUnixSec}", Encoding.UTF8);
        Log.Print(LogType.Debug, $"Saved last selected char in '{path}'");
    }

    public void InvalidateLastSelectedCharacter()
    {
        var dir = GetAccountMetaDataDirectory();
        var path = Path.Combine(dir, LAST_CHARACTER_FILE);

        if (!File.Exists(path))
            return;

        File.WriteAllText(path, "");
        Log.Print(LogType.Debug, $"Invalidated last selected character entry in '{path}'");
    }

    public List<uint> GetAllCompletedQuests(string realmName, string charName)
    {
        var dir = GetAccountCharacterMetaDataDirectory(realmName, charName);
        var path = Path.Combine(dir, COMPLETED_QUESTS_FILE);

        if (!File.Exists(path))
            return new List<uint>();

        string[] rawLines;
        try
        {
            rawLines = File.ReadAllLines(path);
        }
        catch (Exception ex)
        {
            // Degrade gracefully instead of crashing login: this runs on the login path
            // (CompletedQuestTracker.Reload -> HandlePlayerLogin), so a transient IOException here
            // -- an AV scan hold or sharing violation on the file -- would otherwise kill the login
            // outright. Same crash class as #408, which only hardened the parse, not the read
            // itself. Returning empty means the completed-quest bits aren't restored for this
            // session; they re-populate as quests are turned in and the file self-heals on the next
            // clean read.
            Log.Print(LogType.Error, $"Failed to read completed_quests.csv for '{charName}@{realmName}' " +
                                     $"({ex.GetType().Name}: {ex.Message}); treating as no completed quests this session.");
            return new List<uint>();
        }

        var completedQuestIds = ParseCompletedQuestLines(rawLines, out var compactLines, out var needsRewrite);

        // Self-heal: the old code called uint.Parse on every line, so a single corrupt line (a
        // crash/kill mid-append can leave NUL bytes) threw FormatException and terminated the
        // whole proxy on login. We now skip corrupt lines and de-duplicate repeated quest IDs
        // (repeatable turn-ins append a line each completion; the file is only meaningful as a
        // set). When anything was dropped, atomically rewrite the file so it can't recur or grow.
        if (needsRewrite)
        {
            Log.Print(LogType.Warn, $"Compacting completed_quests.csv for '{charName}@{realmName}': " +
                                    $"kept {compactLines.Count} distinct quest(s), dropped corrupt/duplicate line(s).");
            try
            {
                var tmp = path + ".tmp";
                File.WriteAllLines(tmp, compactLines);
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception ex)
            {
                Log.Print(LogType.Error, $"Failed to rewrite completed_quests.csv at '{path}': {ex.GetType().Name}: {ex.Message}");
            }
        }

        return completedQuestIds;
    }

    // Parses completed_quests.csv content. A valid line is "<questId>,<unixSeconds>"; only the
    // first field is used. Lines whose first field isn't a uint are skipped (corruption, e.g. a
    // crash-truncated append that left NUL bytes) and repeated quest IDs collapse to their first
    // occurrence. Returns the distinct quest IDs in first-seen order; compactLines is the matching
    // raw lines to rewrite the file with. needsRewrite is true when any non-empty line was dropped
    // (corruption) or any duplicate was collapsed.
    internal static List<uint> ParseCompletedQuestLines(IReadOnlyList<string> lines,
                                                        out List<string> compactLines, out bool needsRewrite)
    {
        var ids = new List<uint>(lines.Count);
        compactLines = new List<string>(lines.Count);
        var seen = new HashSet<uint>();
        bool droppedCorrupt = false;
        bool droppedDuplicate = false;

        foreach (var line in lines)
        {
            if (uint.TryParse(line.Split(',').FirstOrDefault(), out var questId))
            {
                if (seen.Add(questId))
                {
                    ids.Add(questId);
                    compactLines.Add(line);
                }
                else
                {
                    droppedDuplicate = true;
                }
            }
            else if (!string.IsNullOrWhiteSpace(line))
            {
                droppedCorrupt = true;
            }
        }

        needsRewrite = droppedCorrupt || droppedDuplicate;
        return ids;
    }

    public void MarkQuestAsCompleted(string realmName, string charName, uint questId)
    {
        var dir = GetAccountCharacterMetaDataDirectory(realmName, charName);
        var path = Path.Combine(dir, COMPLETED_QUESTS_FILE);

        try
        {
            // Guard against a glued line: if a prior append was torn by a kill mid-write (the
            // launcher force-kills the proxy on game close) the file can end without a newline. A
            // plain AppendAllLines would then concatenate onto that partial last line, yielding a
            // *parseable* wrong line whose first field is the OLD id -- silently dropping this quest
            // and evading the corrupt-line self-heal (the glued line parses fine, so needsRewrite
            // stays false). Normalise the trailing newline first.
            EnsureTrailingNewline(path);

            var when = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            File.AppendAllLines(path, new[]{$"{questId},{when}"}, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            // A locked file (AV hold / sharing violation) must not crash the quest turn-in path.
            // The in-memory CompletedQuestTracker set already reflects this completion for the
            // session; only cross-restart persistence is lost until the next successful append.
            Log.Print(LogType.Error, $"Failed to append completed_quests.csv (quest {questId}) for " +
                                     $"'{charName}@{realmName}': {ex.GetType().Name}: {ex.Message}");
        }
    }

    // Ensures the file ends with a newline so the next append starts on its own line. No-op when the
    // file is absent (the append will create it) or already ends in '\n'. Reads only the final byte.
    // Internal for unit-testing the torn-append (glued-line) guard.
    internal static void EnsureTrailingNewline(string path)
    {
        if (!File.Exists(path))
            return;

        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (fs.Length == 0)
            return;

        fs.Seek(-1, SeekOrigin.End);
        if (fs.ReadByte() != '\n')
        {
            fs.Seek(0, SeekOrigin.End);
            fs.WriteByte((byte)'\n');
        }
    }

    public void MarkQuestAsNotCompleted(string realmName, string charName, uint questId)
    {
        var dir = GetAccountCharacterMetaDataDirectory(realmName, charName);
        var path = Path.Combine(dir, COMPLETED_QUESTS_FILE);

        // Nothing persisted yet (e.g. a quest abandoned before any completion on a fresh character)
        // -> nothing to remove. Without this guard File.ReadAllLines throws FileNotFoundException on
        // the missing file.
        if (!File.Exists(path))
            return;

        try
        {
            string needle = questId.ToString();
            List<string> lines = File.ReadAllLines(path).ToList();
            if (lines.RemoveAll(l => l.Split(',').FirstOrDefault()?.Equals(needle) ?? false) == 0)
                return; // quest wasn't recorded -- don't rewrite the file needlessly

            // Atomic rewrite (temp + move) so a kill mid-write (launcher force-kill on game close)
            // can't truncate/corrupt the file -- matches GetAllCompletedQuests' self-heal and
            // SaveQuestItemProgress. This was the last non-atomic writer of this file.
            var tmp = path + ".tmp";
            File.WriteAllLines(tmp, lines);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Print(LogType.Error, $"Failed to rewrite completed_quests.csv (unmark {questId}) for " +
                                     $"'{charName}@{realmName}': {ex.GetType().Name}: {ex.Message}");
        }
    }

    public void SaveCharacterSettingsStorage(string realmName, string charName, PlayerSettings.InternalStorage settings)
    {
        var dir = GetAccountCharacterMetaDataDirectory(realmName, charName);
        var path = Path.Combine(dir, SETTINGS_FILE);

        var options = new JsonSerializerOptions { WriteIndented = true };
        var jsonString = JsonSerializer.Serialize(settings, options);
        File.WriteAllText(path, jsonString, Encoding.UTF8);
    }

    public PlayerSettings.InternalStorage LoadCharacterSettingsStorage(string realmName, string charName)
    {
        var dir = GetAccountCharacterMetaDataDirectory(realmName, charName);
        var path = Path.Combine(dir, SETTINGS_FILE);

        if (!File.Exists(path))
        {
            var fallback = new PlayerSettings.InternalStorage();
            SaveCharacterSettingsStorage(realmName, charName, fallback);
            return fallback; // Default fallback
        }

        var jsonString = File.ReadAllText(path, Encoding.UTF8);
        var loadedJson = JsonSerializer.Deserialize<PlayerSettings.InternalStorage>(jsonString);

        return loadedJson!;
    }

    //MIRASU - serializes concurrent calls to SaveQuestItemProgress so the temp-file/rename pair
    //MIRASU   isn't interleaved between the WorldClient thread (item credit) and the server thread
    //MIRASU   (abandon-clear). One static lock per process is fine: file I/O is fast and contention
    //MIRASU   is low (only this character's session writes through here per proxy instance).
    private static readonly object _questItemProgressFileLock = new();

    //MIRASU - persist quest item running totals to disk for this character. Atomic write via
    //MIRASU   temp-file + rename so a crash mid-write can't corrupt the file. Called eagerly from
    //MIRASU   GlobalSessionData on every pickup increment and on COMPLETE/FAILED/abandon so the
    //MIRASU   disk file always reflects the latest state -- the proxy can be killed mid-session
    //MIRASU   (launcher kill on game close) and the next start sees an up-to-date file.
    public void SaveQuestItemProgress(string realmName, string charName, IEnumerable<KeyValuePair<(uint QuestID, sbyte StorageIndex), uint>> entries)
    {
        var dir = GetAccountCharacterMetaDataDirectory(realmName, charName);
        var path = Path.Combine(dir, QUEST_ITEM_PROGRESS_FILE);
        var tmp = path + ".tmp";

        var dto = new QuestItemProgressFile
        {
            SchemaVersion = 1,
            Entries = entries.Select(kvp => new QuestItemProgressEntry
            {
                QuestId = kvp.Key.QuestID,
                StorageIndex = kvp.Key.StorageIndex,
                Count = kvp.Value,
            }).ToList(),
        };
        var jsonString = JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true });
        lock (_questItemProgressFileLock)
        {
            File.WriteAllText(tmp, jsonString, Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }
    }

    //MIRASU - load quest item running totals from disk for this character. Returns null if no
    //MIRASU   file exists or the file is corrupt / from a future schema; caller treats null as
    //MIRASU   "no saved progress" (which is also the cold-start state).
    public Dictionary<(uint QuestID, sbyte StorageIndex), uint>? LoadQuestItemProgress(string realmName, string charName)
    {
        var dir = GetAccountCharacterMetaDataDirectory(realmName, charName);
        var path = Path.Combine(dir, QUEST_ITEM_PROGRESS_FILE);
        if (!File.Exists(path))
            return null;

        try
        {
            var jsonString = File.ReadAllText(path, Encoding.UTF8);
            var dto = JsonSerializer.Deserialize<QuestItemProgressFile>(jsonString);
            if (dto == null || dto.SchemaVersion != 1)
                return null;
            var result = new Dictionary<(uint QuestID, sbyte StorageIndex), uint>(dto.Entries.Count);
            foreach (var entry in dto.Entries)
                result[(entry.QuestId, entry.StorageIndex)] = entry.Count;
            return result;
        }
        catch (Exception ex)
        {
            Log.Print(LogType.Error, $"Failed to load quest item progress for '{charName}@{realmName}': {ex.Message}");
            return null;
        }
    }
}

//MIRASU - DTOs for quest item progress disk persistence. Kept as a flat list rather than a dict
//MIRASU   because System.Text.Json doesn't natively serialize tuple-keyed dictionaries.
public class QuestItemProgressFile
{
    public int SchemaVersion { get; set; }
    public List<QuestItemProgressEntry> Entries { get; set; } = new();
}

public class QuestItemProgressEntry
{
    public uint QuestId { get; set; }
    public sbyte StorageIndex { get; set; }
    public uint Count { get; set; }
}

public class AccountData
{
    public WowGuid128 Guid;
    public long Timestamp;
    public uint Type;
    public uint UncompressedSize;
    public byte[] CompressedData = null!;
}
public class AccountDataManager
{
    public AccountData[] Data = null!;
    string _accountName;
    string _realmName;
    
    public AccountDataManager(string accountName, string realmName)
    {
        _accountName = accountName;
        _realmName = realmName.Trim();
    }

    public static bool IsGlobalDataType(uint type)
    {
        switch ((AccountDataType)type)
        {
            case AccountDataType.GlobalConfigCache:
            case AccountDataType.GlobalBindingsCache:
            case AccountDataType.GlobalMacrosCache:
            case AccountDataType.GlobalTTSCache:
            case AccountDataType.GlobalFlaggedCache:
                return true;
        }
        return false;
    }

    public string GetAccountDataDirectory()
    {
        string path = Path.GetFullPath(Path.Combine("AccountData", _accountName, _realmName));

        if (!Directory.Exists(path))
            Directory.CreateDirectory(path);

        return path;
    }

    // ---- Character list order ----
    // The order the player drags the characters into on the 1.14 character screen, kept in
    // AccountData/<account>/<realm>/character-order.txt as one "<guid high>,<guid low>,<position>"
    // line per character (hex, hex, decimal).
    private const string CHARACTER_ORDER_FILE = "character-order.txt";
    // The list arrives on the server's thread and a drag on the client's.
    private readonly object _characterOrderLock = new();

    internal static Dictionary<WowGuid128, byte> ParseCharacterListOrder(IEnumerable<string> lines)
    {
        var order = new Dictionary<WowGuid128, byte>();
        foreach (string line in lines)
        {
            string[] parts = line.Split(',');
            if (parts.Length != 3)
                continue;
            var invariant = System.Globalization.CultureInfo.InvariantCulture;
            if (!ulong.TryParse(parts[0], System.Globalization.NumberStyles.AllowHexSpecifier, invariant, out ulong high) ||
                !ulong.TryParse(parts[1], System.Globalization.NumberStyles.AllowHexSpecifier, invariant, out ulong low) ||
                !byte.TryParse(parts[2], System.Globalization.NumberStyles.None, invariant, out byte position))
                continue;
            order[new WowGuid128(low, high)] = position;
        }
        return order;
    }

    // The 1.14 client numbers the places 10, 20, 30, ... and sends every character with its place
    // after a drag (captured: nine characters, 10 to 90).
    internal const byte CharacterListPositionStep = 10;

    // Puts the saved positions on a character list and returns what should be saved afterwards:
    // the positions of the characters that are on the list, and nothing else. A character that
    // is not on the list any more is dropped, so a deleted character's place is not kept for
    // whoever gets its id next. A character with no saved position (one made after the order
    // was set) goes after the saved ones, in the order the server lists them; left at 0 it
    // would sort in front of everyone.
    internal static Dictionary<WowGuid128, byte> ApplyCharacterListOrder(
        List<Packets.EnumCharactersResult.CharacterInfo> characters, Dictionary<WowGuid128, byte> saved)
    {
        var kept = new Dictionary<WowGuid128, byte>(characters.Count);
        int last = 0;
        foreach (var character in characters)
        {
            if (saved.TryGetValue(character.Guid, out byte position))
            {
                character.ListPosition = position;
                kept[character.Guid] = position;
                if (position > last)
                    last = position;
            }
        }
        foreach (var character in characters)
        {
            if (kept.ContainsKey(character.Guid))
                continue;
            last = Math.Min(byte.MaxValue, last + CharacterListPositionStep);
            character.ListPosition = (byte)last;
            kept[character.Guid] = character.ListPosition;
        }
        return kept;
    }

    private Dictionary<WowGuid128, byte> ReadCharacterListOrder()
    {
        string path = Path.Combine(GetAccountDataDirectory(), CHARACTER_ORDER_FILE);
        if (!File.Exists(path))
            return new Dictionary<WowGuid128, byte>();
        return ParseCharacterListOrder(File.ReadAllLines(path));
    }

    private void WriteCharacterListOrder(Dictionary<WowGuid128, byte> order)
    {
        string path = Path.Combine(GetAccountDataDirectory(), CHARACTER_ORDER_FILE);
        File.WriteAllLines(path, order.Select(entry => $"{entry.Key.High:X16},{entry.Key.Low:X16},{entry.Value}"));
    }

    // Called with the character list on its way to the client. A problem with the file must
    // never stop the list from being sent, so it is reported once and the list goes out as it is.
    public void StampCharacterListOrder(List<Packets.EnumCharactersResult.CharacterInfo> characters)
    {
        try
        {
            lock (_characterOrderLock)
            {
                Dictionary<WowGuid128, byte> saved = ReadCharacterListOrder();
                if (saved.Count == 0)
                    return;

                Dictionary<WowGuid128, byte> kept = ApplyCharacterListOrder(characters, saved);
                if (kept.Count != saved.Count || kept.Any(entry => !saved.TryGetValue(entry.Key, out byte was) || was != entry.Value))
                    WriteCharacterListOrder(kept);
            }
        }
        catch (Exception ex)
        {
            // Always on: it fires only when the file cannot be read or written, and it is the only
            // trace of why an order was lost.
            Framework.Logging.Log.Event("charlist.order.failed", new
            {
                step = "stamp",
                exception_type = ex.GetType().Name,
                message = ex.Message,
            });
        }
    }

    // Called with the positions the client sent after a drag. The client may send only the
    // characters that moved, so they are laid over what is already saved.
    public void SaveCharacterListOrder(Dictionary<WowGuid128, byte> positions)
    {
        try
        {
            int kept;
            lock (_characterOrderLock)
            {
                Dictionary<WowGuid128, byte> saved = ReadCharacterListOrder();
                foreach (var entry in positions)
                    saved[entry.Key] = entry.Value;
                WriteCharacterListOrder(saved);
                kept = saved.Count;
            }
            // With Debug Output only: this records an ordinary drag.
            if (Framework.Settings.DebugOutput)
            {
                Framework.Logging.Log.Event("charlist.order.saved", new
                {
                    sent = positions.Count,
                    kept,
                });
            }
        }
        catch (Exception ex)
        {
            // Always on: it fires only when the file cannot be read or written, and it is the only
            // trace of why an order was lost.
            Framework.Logging.Log.Event("charlist.order.failed", new
            {
                step = "save",
                exception_type = ex.GetType().Name,
                message = ex.Message,
            });
        }
    }

    public string GetFullFileName(WowGuid128 guid, uint type)
    {
        string file;
        if (IsGlobalDataType(type))
            file = $"data-{type}.bin";
        else
            file = $"data-{type}-{guid.GetLowValue()}-{guid.GetHighValue()}.bin";

        string path = GetAccountDataDirectory();
        path = Path.Combine(path, file);
        return path;
    }

    public void LoadAllData(WowGuid128 guid)
    {
        Data = new AccountData[ModernVersion.GetAccountDataCount()];

        for (uint i = 0; i < ModernVersion.GetAccountDataCount(); i++)
        {
            Data[i] = LoadData(guid, i)!;
        }
    }

    public AccountData? LoadData(WowGuid128 guid, uint type)
    {
        string fileName = GetFullFileName(guid, type);
        if (!File.Exists(fileName))
            return null;

        try
        {
            using BinaryReader reader = new BinaryReader(File.OpenRead(fileName));
            AccountData data = new();
            ulong guidLow = reader.ReadUInt64();
            ulong guidHigh = reader.ReadUInt64();
            data.Guid = new WowGuid128(guidLow, guidHigh);

            if (!IsGlobalDataType(type) && guid != data.Guid)
            {
                Log.Print(LogType.Warn, $"AccountData cache '{fileName}' has wrong GUID ({data.Guid} vs expected {guid}); discarding.");
                return null;
            }

            data.Timestamp = reader.ReadInt64();
            data.Type = reader.ReadUInt32();
            if (type != data.Type)
            {
                Log.Print(LogType.Warn, $"AccountData cache '{fileName}' has wrong type ({data.Type} vs expected {type}); discarding.");
                return null;
            }
            data.UncompressedSize = reader.ReadUInt32();

            int compressedSize = reader.ReadInt32();
            data.CompressedData = reader.ReadBytes(compressedSize);
            return data;
        }
        catch (Exception ex)
        {
            Log.Print(LogType.Warn, $"AccountData cache '{fileName}' is corrupt or unreadable ({ex.GetType().Name}: {ex.Message}); discarding. A fresh file will be written on next save.");
            return null;
        }
    }

    public void SaveData(WowGuid128 guid, long timestamp, uint type, uint uncompressedSize, byte[] compressedData)
    {
        if (compressedData == null)
            return;
        if (Data[type] == null)
            Data[type] = new();

        Data[type].Guid = guid;
        Data[type].Timestamp = timestamp;
        Data[type].Type = type;
        Data[type].UncompressedSize = uncompressedSize;
        Data[type].CompressedData = compressedData;

        string finalPath = GetFullFileName(guid, type);
        string tempPath = finalPath + ".tmp";

        using (BinaryWriter writer = new BinaryWriter(File.Open(tempPath, FileMode.Create)))
        {
            writer.Write(guid.GetLowValue());
            writer.Write(guid.GetHighValue());
            writer.Write(timestamp);
            writer.Write(type);
            writer.Write(uncompressedSize);
            writer.Write(compressedData.Length);
            writer.Write(compressedData);
        }
        File.Move(tempPath, finalPath, overwrite: true);
    }

    public byte[] LoadCUFProfiles()
    {
        string fileName = Path.Combine(GetAccountDataDirectory(), "cuf.bin");

        if (File.Exists(fileName))
        {
            using (FileStream file = File.OpenRead(fileName))
            {
                using (BinaryReader reader = new BinaryReader(file))
                {
                    return File.ReadAllBytes(fileName);
                }
            }
        }

        return new byte[4];
    }

    public void SaveCUFProfiles(byte[] data)
    {
        string fileName = Path.Combine(GetAccountDataDirectory(), "cuf.bin");

        using (BinaryWriter writer = new BinaryWriter(File.Open(fileName, FileMode.Create)))
        {
            writer.Write(data);
        }
    }
}
