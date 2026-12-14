using System;
using System.Globalization;

namespace HermesProxy.World.Client;

// JimsProxy (#588): the raid leader's proxy shares ready check answers with the other proxies in
// the raid. A 1.12 server forwards each answer to the leader only (vmangos and Kronos alike), so
// without this a member's raid frames can never show anyone else's answer.
//
// The leader's proxy sends one hidden raid (or party) addon message per answer it receives, and
// one when its check ends. Each member's proxy turns them into the answer packet the modern
// client's raid frames draw, and never passes them on as chat. A 1.12 client gets them as an
// ordinary addon message on its own prefix.
//
//   JPRC \t A \t <legacy player guid, hex> \t <1 ready | 0 not ready>
//   JPRC \t E
internal static class ReadyCheckShare
{
    public const string Prefix = "JPRC";

    public enum Kind
    {
        Answer,
        End,
    }

    public static string EncodeAnswer(WowGuid64 player, bool ready)
        => Prefix + "\tA\t" + player.Low.ToString("X", CultureInfo.InvariantCulture) + "\t" + (ready ? "1" : "0");

    public static string EncodeEnd() => Prefix + "\tE";

    // True when the text is a share message at all (it is then never shown as chat). The details
    // are only set for a well-formed one.
    public static bool IsShare(string text)
        => text != null && text.Length > Prefix.Length && text.StartsWith(Prefix, StringComparison.Ordinal) && text[Prefix.Length] == '\t';

    public static bool TryDecode(string text, out Kind kind, out WowGuid64 player, out bool ready)
    {
        kind = Kind.End;
        player = default;
        ready = false;
        if (!IsShare(text))
            return false;

        // 1.12 chat text arrives with its terminating NUL.
        string[] parts = text.TrimEnd('\0').Split('\t');
        if (parts.Length == 2 && parts[1] == "E")
            return true;

        if (parts.Length == 4 && parts[1] == "A"
            && ulong.TryParse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong guid) && guid != 0
            && (parts[3] == "0" || parts[3] == "1"))
        {
            kind = Kind.Answer;
            player = new WowGuid64(guid);
            ready = parts[3] == "1";
            return true;
        }

        return false;
    }
}
