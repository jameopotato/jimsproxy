using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using Framework.Logging;
using HermesProxy.World.Enums;

namespace HermesProxy.World.Server;

/// <summary>
/// The per-character settings the 1.14 client keeps on the server: account data type
/// PerCharacterConfigCache, zlib text with one <c>SET name "value"</c> per line. A 1.12 server
/// has no store for it, so the proxy keeps each character's copy (AccountDataManager) and
/// serves it back at login.
///
/// #584: <c>nameplateMaxDistance</c> is stored per character and is refused from a macro or
/// the chat line ("read-only or secure"), so the launcher's Nameplates option cannot set it
/// for a character on its own. With the NameplateMaxDistance key set, the proxy puts the line
/// into the character's stored copy at login and gives that copy a newer time, so the client
/// asks for it and applies it.
/// </summary>
internal static class PerCharacterConfigCache
{
    internal const string NameplateMaxDistanceName = "nameplateMaxDistance";

    internal enum ApplyResult
    {
        Off,                // the key is 0 or absent
        NothingStored,      // the proxy holds no settings for this character: left alone
        Created,            // nothing stored, the character never entered the world: only the line
        AlreadySet,         // the line is there with this value: data and time left alone
        Applied,            // the line was added or its value changed
        Unreadable,         // the stored copy could not be read: left alone
    }

    /// <summary>
    /// <paramref name="text"/> with <c>SET name "value"</c> in it: the value of an existing line
    /// replaced, or a new line at the end in the text's own line ending. Null when the line is
    /// already there with that value. Setting names are matched without regard to case, as the
    /// game does. Nothing else in the text is touched.
    /// </summary>
    internal static string? WithSetting(string text, string name, string value)
    {
        string prefix = "SET " + name + " \"";
        string wanted = prefix + value + "\"";

        int pos = 0;
        while (pos < text.Length)
        {
            int lineBreak = text.IndexOf('\n', pos);
            int lineEnd = lineBreak < 0 ? text.Length : lineBreak;
            int contentEnd = lineEnd > pos && text[lineEnd - 1] == '\r' ? lineEnd - 1 : lineEnd;
            ReadOnlySpan<char> line = text.AsSpan(pos, contentEnd - pos);

            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                ReadOnlySpan<char> rest = line[prefix.Length..];
                if (rest.Length == value.Length + 1 && rest.StartsWith(value, StringComparison.Ordinal) && rest[^1] == '"')
                    return null;
                return string.Concat(text.AsSpan(0, pos), wanted, text.AsSpan(contentEnd));
            }

            pos = lineBreak < 0 ? text.Length : lineBreak + 1;
        }

        // The client writes CR LF. A bare line feed is kept only where the text already uses it.
        string newLine = text.Contains('\n') && !text.Contains("\r\n", StringComparison.Ordinal) ? "\n" : "\r\n";
        string gap = text.Length == 0 || text[^1] == '\n' ? "" : newLine;
        return text + gap + wanted + newLine;
    }

    /// <summary>
    /// Puts <c>SET nameplateMaxDistance "distance"</c> into the stored per-character settings of
    /// <paramref name="guid"/> and saves them with a time newer than the stored one. Call after
    /// AccountDataManager.LoadAllData and before the times go to the client.
    ///
    /// When the proxy holds no settings for the character, they are not created here, except
    /// for a character that has never entered the world (see <paramref name="neverEnteredWorld"/>).
    /// The client asks for a type whenever the reported time is not the one it has on record,
    /// and puts the served copy in place of its own file. A copy holding only this line, reported
    /// with a time, would therefore replace settings the client holds and has not sent yet, for
    /// instance right after settings were imported. Such a character is left alone: the client
    /// sends its settings when it leaves the world, and the line is added at the next login.
    /// If the client asks for the settings anyway, <see cref="CreateForRequest"/> answers.
    ///
    /// A character that has never entered the world has no settings on the client, so it gets
    /// settings holding only the line and has the value from its first login.
    /// </summary>
    internal static ApplyResult ApplyNameplateMaxDistance(AccountDataManager accountData, WowGuid128 guid, int distance, long now, bool neverEnteredWorld)
    {
        if (distance <= 0)
            return ApplyResult.Off;

        const uint type = (uint)AccountDataType.PerCharacterConfigCache;
        if (guid.IsEmpty() || accountData.Data == null || type >= accountData.Data.Length)
            return ApplyResult.Off;

        string value = distance.ToString(System.Globalization.CultureInfo.InvariantCulture);
        AccountData? stored = accountData.Data[type];
        if (stored?.CompressedData == null || stored.CompressedData.Length == 0)
        {
            if (!neverEnteredWorld)
                return ApplyResult.NothingStored;

            Create(accountData, guid, distance, value, now);
            return ApplyResult.Created;
        }

        string text;
        try
        {
            // Latin-1 keeps every byte of the other lines as it is.
            text = Encoding.Latin1.GetString(Inflate(stored.CompressedData));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Log.Event("accountdata.per_character_config.unreadable", new
            {
                compressed_size = stored.CompressedData.Length,
                uncompressed_size = stored.UncompressedSize,
                exception_type = ex.GetType().Name,
                message = ex.Message,
            });
            return ApplyResult.Unreadable;
        }

        string? updated = WithSetting(text, NameplateMaxDistanceName, value);
        if (updated == null)
            return ApplyResult.AlreadySet;

        byte[] raw = Encoding.Latin1.GetBytes(updated);
        // Never the time the client has on record for its own copy, whatever the two clocks say.
        long time = Math.Max(now, stored.Timestamp + 1);
        accountData.SaveData(guid, time, type, (uint)raw.Length, Deflate(raw));

        if (Framework.Settings.DebugOutput)
        {
            Log.Event("accountdata.nameplate_distance.applied", new
            {
                distance,
                uncompressed_size = raw.Length,
                time,
                created = false,
            });
        }
        return ApplyResult.Applied;
    }

    /// <summary>
    /// The client asked for the per-character settings of <paramref name="guid"/> and the proxy
    /// holds none. Whatever is sent now takes the place of the client's own file, and until now
    /// that was an empty copy. With the key set, settings holding only the nameplate line are
    /// stored and true is returned, so the caller sends those instead.
    /// </summary>
    internal static bool CreateForRequest(AccountDataManager accountData, WowGuid128 guid, uint requestedType, int distance, long now)
    {
        const uint type = (uint)AccountDataType.PerCharacterConfigCache;
        if (distance <= 0 || requestedType != type || guid.IsEmpty())
            return false;
        if (accountData.Data == null || type >= accountData.Data.Length)
            return false;
        if (accountData.Data[type]?.CompressedData is { Length: > 0 })
            return false;

        Create(accountData, guid, distance, distance.ToString(System.Globalization.CultureInfo.InvariantCulture), now);
        return true;
    }

    private static void Create(AccountDataManager accountData, WowGuid128 guid, int distance, string value, long now)
    {
        byte[] created = Encoding.Latin1.GetBytes(WithSetting("", NameplateMaxDistanceName, value)!);
        accountData.SaveData(guid, now, (uint)AccountDataType.PerCharacterConfigCache, (uint)created.Length, Deflate(created));
        if (Framework.Settings.DebugOutput)
            Log.Event("accountdata.nameplate_distance.applied", new { distance, uncompressed_size = created.Length, time = now, created = true });
    }

    internal static byte[] Inflate(byte[] compressed)
    {
        using var input = new ZLibStream(new MemoryStream(compressed, writable: false), CompressionMode.Decompress);
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    internal static byte[] Deflate(byte[] raw)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(raw, 0, raw.Length);
        return output.ToArray();
    }
}
