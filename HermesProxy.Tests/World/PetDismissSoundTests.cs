using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HermesProxy.World;
using HermesProxy.World.Client;
using HermesProxy.World.Enums;
using HermesProxy.World.Server.Packets;
using Xunit;

namespace HermesProxy.Tests.World;

/// <summary>
/// SMSG_PET_DISMISS_SOUND: sent when the owner dismisses a summoned demon, with the demon's model
/// id and position. The proxy had no handler, so the 1.14 client played no dismiss sound. The 1.14
/// packet takes a creature display id, so the model is mapped to a display of that model. Driven
/// through the real handler.
/// </summary>
public class PetDismissSoundTests
{
    private sealed class ClientHarness
    {
        public readonly WorldClient Client = new();
        public readonly List<ServerPacket> Sent = new();

        public ClientHarness()
        {
            var session = (GlobalSessionData)RuntimeHelpers.GetUninitializedObject(typeof(GlobalSessionData));
            session.GameState = GameSessionData.CreateForTesting();
            session.WorldClient = Client;
            Client.AttachSessionForTest(session);
            Client.ClientSendSpyForTest = packet => { lock (Sent) Sent.Add(packet); };
        }

        public void Dismiss(uint modelId, Vector3 position)
        {
            var writer = new WorldPacket(Opcode.SMSG_PET_DISMISS_SOUND);
            writer.WriteUInt32(modelId);
            writer.WriteVector3(position);
            Client.DispatchLegacyPacketForTest(new WorldPacket(writer.GetOpcode(), writer.GetData()));
        }
    }

    [Theory]
    [InlineData(11u, 268u)]     // imp
    [InlineData(371u, 268u)]    // imp, the warlock's model
    [InlineData(162u, 1132u)]   // voidwalker
    [InlineData(37u, 4162u)]    // succubus
    [InlineData(68u, 1912u)]    // doomguard
    public void DismissedDemon_SoundIsSentWithADisplayOfThatModel(uint modelId, uint displayId)
    {
        var h = new ClientHarness();
        var position = new Vector3(1629.36f, -4373.39f, 31.26f);

        h.Dismiss(modelId, position);

        var sound = Assert.IsType<PetDismissSound>(Assert.Single(h.Sent));
        Assert.Equal(displayId, sound.DisplayId);
        Assert.Equal(position, sound.Position);
    }

    // A model that is not in the table sends nothing, as before.
    [Fact]
    public void UnknownModel_SendsNothing()
    {
        var h = new ClientHarness();

        h.Dismiss(850, new Vector3(1f, 2f, 3f));

        Assert.Empty(h.Sent);
    }

    // The 1.14 packet: the display id, then the position.
    [Fact]
    public void Packet_IsDisplayIdThenPosition()
    {
        var sound = new PetDismissSound { DisplayId = 1132, Position = new Vector3(1f, 2f, 3f) };

        sound.WritePacketData();
        var wire = new WorldPacket(sound.GetOpcode(), sound.GetData()!);

        Assert.Equal(1132u, wire.ReadUInt32());
        Assert.Equal(new Vector3(1f, 2f, 3f), wire.ReadVector3());
        Assert.False(wire.CanRead());
    }
}
