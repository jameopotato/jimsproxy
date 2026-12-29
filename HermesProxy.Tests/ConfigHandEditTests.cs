using System.Configuration;
using Framework;
using HermesProxy.Configuration;
using Xunit;

namespace HermesProxy.Tests;

/// <summary>
/// Two rules for a config a person edited by hand.
///
/// A config without a PacketsLog line means packet logging is off. It used to mean on, while
/// the shipped config and the launcher both treat a missing line as off, so a config that lost
/// the line wrote captures every session unnoticed.
///
/// ServerType "Standard" is read as "Generic". The launcher shows that protocol as Standard
/// vMaNGOS, and a player who typed the word they saw ran as Kronos.
/// </summary>
public class ConfigHandEditTests
{
    private static ConfigurationParser Config(params (string key, string value)[] lines)
    {
        var settings = new KeyValueConfigurationCollection();
        foreach (var (key, value) in lines)
            settings.Add(key, value);
        return new ConfigurationParser(settings);
    }

    [Fact]
    public void AMissingPacketsLogLine_MeansOff()
    {
        Assert.False(Config().GetBoolean("PacketsLog", Settings.PacketsLogDefault));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void APacketsLogLine_IsReadAsWritten(string value, bool expected)
    {
        Assert.Equal(expected, Config(("PacketsLog", value)).GetBoolean("PacketsLog", Settings.PacketsLogDefault));
    }

    [Theory]
    [InlineData("Generic")]
    [InlineData("generic")]
    [InlineData("GENERIC")]
    [InlineData("Standard")]
    [InlineData("standard")]
    public void GenericAndStandard_AreTheVmangosProtocol(string value)
    {
        Assert.Equal(ServerFork.Generic, Settings.ParseServerType(value));
    }

    [Theory]
    [InlineData("Kronos")]
    [InlineData("kronos")]
    [InlineData("")]
    [InlineData("vmangos")]
    [InlineData(null)]
    public void AnythingElse_IsKronos(string? value)
    {
        Assert.Equal(ServerFork.Kronos, Settings.ParseServerType(value));
    }
}
