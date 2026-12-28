using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace HermesProxy.Tests.World;

/// <summary>
/// Round-trip times of the vanilla ships and zeppelins (CSV/Transports1.csv), #582.
///
/// vmangos does not send a transport's round-trip time, so the proxy fills GAMEOBJECT_LEVEL from
/// this table (ObjectUpdate.InitializePlaceholders) and the client takes the server's path timer
/// modulo that value to place the transport. vmangos's timer is not reduced to one round trip: it
/// runs on from server start. A table value that is a few milliseconds off is therefore multiplied
/// by the number of round trips since then. Measured on a server that had been up 83 hours: 3 ms on
/// the Grom'gol to Orgrimmar zeppelin had become 2.9 s, and a player waiting at the tower saw the
/// zeppelin in the wrong place for that long before it snapped onto its route.
///
/// The table had vmangos's values of 2021 and 2022. These pin its current ones for a 1.12.1 server:
/// `transports`.period as migration 20250530110153_world.sql leaves the table. That migration keys
/// the table by client build, and the rows that apply to build 5875 are these nine, Naxxramas
/// included.
///
/// A server that sends GAMEOBJECT_LEVEL itself (Kronos does) keeps its own value; the table is not
/// used for it.
/// </summary>
public class TransportPeriodsTests
{
    private static Dictionary<uint, uint> ShippedTable()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "CSV", "Transports1.csv");
        Assert.True(File.Exists(path), "CSV/Transports1.csv is not in the test output directory");

        return File.ReadAllLines(path)
            .Skip(1)
            .Where(line => line.Length > 0)
            .Select(line => line.Split(','))
            .ToDictionary(cols => uint.Parse(cols[0]), cols => uint.Parse(cols[1]));
    }

    [Theory]
    [InlineData(20808u, 350818u)]    // Ratchet and Booty Bay
    [InlineData(164871u, 356284u)]   // Orgrimmar and Undercity
    [InlineData(175080u, 303463u)]   // Grom'gol and Orgrimmar
    [InlineData(176231u, 329313u)]   // Menethil and Theramore
    [InlineData(176244u, 316251u)]   // Teldrassil and Auberdine
    [InlineData(176310u, 295579u)]   // Menethil and Auberdine
    [InlineData(176495u, 333044u)]   // Grom'gol and Undercity
    [InlineData(177233u, 317040u)]   // Feathermoon ferry
    [InlineData(181056u, 1208014u)]  // Naxxramas
    public void ShippedTable_HasTheCurrentVmangosPeriod(uint entry, uint period)
    {
        Dictionary<uint, uint> table = ShippedTable();

        Assert.True(table.TryGetValue(entry, out uint shipped), $"transport {entry} is missing from CSV/Transports1.csv");
        Assert.Equal(period, shipped);
    }
}
