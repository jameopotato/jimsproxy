using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using HermesProxy.World;
using HermesProxy.World.Client;
using HermesProxy.World.Enums;
using Xunit;

namespace HermesProxy.Tests.World;

/// <summary>
/// Server-side packet log. With packet logging on, the proxy also records the packets it
/// exchanges with the 1.12 server, exactly as sent and received, in the same container as the
/// client-side capture (PacketsLog\legacy_&lt;build&gt;_&lt;time&gt;.pkt). Until now only the
/// client side was written, so a byte the proxy dropped or rewrote could not be recovered from
/// a session.
///
/// These pin the record layout (so the tools that read modern_*.pkt read legacy_*.pkt too) and
/// the two rules of the hook: nothing is written while logging is off, and a packet sent to
/// the server is recorded with the opcode and body that went on the wire.
/// </summary>
public class ServerSidePacketLogTests
{
    private const int HeaderSize = 47; // 'P' 'K' 'T', u16 version, u16 build, 40 zero bytes

    [Fact]
    public void Records_AreInTheSameContainerAsTheClientSideCapture()
    {
        var stream = new MemoryStream();
        var sniff = new SniffFile(stream, 5875);
        sniff.WriteHeader();

        // From the server: what the receive loop holds, the 2-byte opcode and then the body.
        byte[] fromServer = { 0x63, 0x02, 0xAA, 0xBB, 0xCC };
        sniff.WriteServerSidePacket(0, toServer: false, fromServer);

        // To the server: the opcode travels in the header, the data is the body alone.
        byte[] body = { 0x01, 0x02 };
        sniff.WriteServerSidePacket(0x1ED, toServer: true, body);

        sniff.CloseFile();
        byte[] file = stream.ToArray();

        Assert.Equal((byte)'P', file[0]);
        Assert.Equal((byte)'K', file[1]);
        Assert.Equal((byte)'T', file[2]);
        Assert.Equal(0x201, BitConverter.ToUInt16(file, 3));
        Assert.Equal(5875, BitConverter.ToUInt16(file, 5));

        int p = HeaderSize;
        Assert.Equal(0xFF, file[p]);                                    // to the proxy
        Assert.Equal(5u, BitConverter.ToUInt32(file, p + 9));           // size = opcode + body
        Assert.Equal(fromServer, file.AsSpan(p + 13, 5).ToArray());
        p += 13 + 5;

        Assert.Equal(0x00, file[p]);                                    // to the server
        Assert.Equal(6u, BitConverter.ToUInt32(file, p + 9));           // size = 4-byte opcode + body
        Assert.Equal(0x1EDu, BitConverter.ToUInt32(file, p + 13));
        Assert.Equal(body, file.AsSpan(p + 17, 2).ToArray());
        p += 13 + 6;

        Assert.Equal(file.Length, p);
    }

    [Fact]
    public void AfterTheFileIsClosed_AWriteIsDropped_NotThrown()
    {
        var sniff = new SniffFile(new MemoryStream(), 5875);
        sniff.WriteHeader();
        sniff.CloseFile();

        var ex = Record.Exception(() => sniff.WriteServerSidePacket(1, true, new byte[] { 1 }));

        Assert.Null(ex);
    }

    // A server packet whose handler threw is saved alone, whatever the packet logging setting is,
    // and the count for the run is capped so a failure on every reconnect cannot fill the folder.
    [Fact]
    public void AFailedServerPacket_IsSavedAlone_AndTheRunIsCapped()
    {
        WorldClient.ResetFailedPacketsSavedForTest();
        byte[] fromServer = { 0xA9, 0x00, 0x01, 0x02, 0x03 };
        string? path = null;
        try
        {
            path = WorldClient.SaveFailedServerPacket(fromServer);

            Assert.NotNull(path);
            Assert.StartsWith("legacy_error_", Path.GetFileName(path));
            byte[] file = File.ReadAllBytes(path!);
            int p = HeaderSize;
            Assert.Equal(0xFF, file[p]);                                    // from the server
            Assert.Equal(5u, BitConverter.ToUInt32(file, p + 9));           // opcode + body
            Assert.Equal(fromServer, file.AsSpan(p + 13, 5).ToArray());
            Assert.Equal(file.Length, p + 13 + 5);

            for (int i = 1; i < WorldClient.MaxFailedPacketsSaved; i++)
                WorldClient.SaveFailedServerPacket(fromServer);
            Assert.Null(WorldClient.SaveFailedServerPacket(fromServer));
        }
        finally
        {
            WorldClient.ResetFailedPacketsSavedForTest();
            // The name carries the second it was written, so the loop can have made a second file.
            if (path != null)
                foreach (string made in Directory.GetFiles(Path.GetDirectoryName(path)!, "legacy_error_*.pkt"))
                    File.Delete(made);
        }
    }

    private static (WorldClient client, GlobalSessionData session, Socket peer, IDisposable cleanup) ConnectedClient()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Connect(listener.LocalEndpoint);
        Socket peer = listener.AcceptSocket();
        listener.Stop();

        var wc = new WorldClient();
        wc.EnterConnectPendingForTest(socket);
        wc.MarkAuthenticatedForTest();

        var session = (GlobalSessionData)RuntimeHelpers.GetUninitializedObject(typeof(GlobalSessionData));
        session.GameState = GameSessionData.CreateForTesting();
        session.WorldClient = wc;
        wc.AttachSessionForTest(session);

        return (wc, session, peer, new Sockets(socket, peer));
    }

    private sealed class Sockets(Socket a, Socket b) : IDisposable
    {
        public void Dispose()
        {
            a.Dispose();
            b.Dispose();
        }
    }

    private static WorldPacket QuestQuery(uint questId)
    {
        var packet = new WorldPacket(Opcode.CMSG_QUERY_QUEST_INFO);
        packet.WriteUInt32(questId);
        return packet;
    }

    // The rule that it rides on the existing packet logging setting: with logging off the
    // server-side file is never even created.
    [Fact]
    public void WithLoggingOff_ASendToTheServer_CreatesNoFile()
    {
        var (wc, session, _, cleanup) = ConnectedClient();
        using (cleanup)
        {
            wc.PacketsLogOverrideForTest = false;

            wc.SendPacketToServer(QuestQuery(9197));

            Assert.Equal(1, wc.WriteAttemptsForTest);
            Assert.Null(session.LegacySniff);
        }
    }

    // Through the real send path: the record holds the opcode and the body that went on the wire.
    [Fact]
    public void WithLoggingOn_ASendToTheServer_IsRecordedAsSent()
    {
        var (wc, session, _, cleanup) = ConnectedClient();
        string? path = null;
        try
        {
            wc.PacketsLogOverrideForTest = true;
            WorldPacket packet = QuestQuery(9197);
            uint opcode = packet.GetOpcode();

            wc.SendPacketToServer(packet);

            Assert.Equal(1, wc.WriteAttemptsForTest);
            Assert.NotNull(session.LegacySniff);
            path = session.LegacySniff.FilePath;
            Assert.NotNull(path);
            Assert.StartsWith("legacy_", Path.GetFileName(path));

            session.CloseLegacySniff();
            Assert.Null(session.LegacySniff);

            byte[] file = File.ReadAllBytes(path!);
            int p = HeaderSize;
            Assert.Equal(0x00, file[p]);                                // to the server
            Assert.Equal(8u, BitConverter.ToUInt32(file, p + 9));       // 4-byte opcode + 4-byte body
            Assert.Equal(opcode, BitConverter.ToUInt32(file, p + 13));
            Assert.Equal(9197u, BitConverter.ToUInt32(file, p + 17));
            Assert.Equal(file.Length, p + 13 + 8);
        }
        finally
        {
            session.CloseLegacySniff();
            cleanup.Dispose();
            if (path != null && File.Exists(path))
                File.Delete(path);
        }
    }

    // A 1.12 login packet: the build, the realm index, the account name as a zero-terminated
    // string, the client seed and the 20-byte digest.
    private static byte[] LoginBody(string account)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(5875u);
        writer.Write(1u);
        writer.Write(Encoding.ASCII.GetBytes(account));
        writer.Write((byte)0);
        writer.Write(0x11223344u);
        for (int i = 0; i < 20; i++)
            writer.Write((byte)(0xA0 + i));
        writer.Flush();
        return stream.ToArray();
    }

    // Captures get attached to bug reports, so the record of the login packet does not keep the
    // account name: its bytes become X, and nothing else in the packet changes.
    [Fact]
    public void TheLoginAccountName_IsBlanked_AndNothingElse()
    {
        const string account = "TESTACCOUNT";
        byte[] body = LoginBody(account);
        byte[] original = (byte[])body.Clone();

        WorldClient.BlankLoginAccountName(body);

        int nameAt = WorldClient.LoginAccountNameOffset;
        Assert.Equal(original.AsSpan(0, nameAt).ToArray(), body.AsSpan(0, nameAt).ToArray());
        Assert.Equal(new string('X', account.Length), Encoding.ASCII.GetString(body, nameAt, account.Length));
        Assert.Equal(original.AsSpan(nameAt + account.Length).ToArray(), body.AsSpan(nameAt + account.Length).ToArray());
    }

    // Through the real send path: the server receives the login packet with the real name, and
    // the record holds the same packet with the name blanked.
    [Fact]
    public void TheLoginPacket_ReachesTheServerUnchanged_AndIsRecordedWithoutTheName()
    {
        var (wc, session, peer, cleanup) = ConnectedClient();
        string? path = null;
        try
        {
            wc.PacketsLogOverrideForTest = true;
            const string account = "TESTACCOUNT";
            byte[] body = LoginBody(account);
            var packet = new WorldPacket(Opcode.CMSG_AUTH_SESSION);
            packet.WriteBytes(body);

            wc.SendPacketToServer(packet);

            // What the server received: the 6-byte header, then the body with the real name.
            byte[] wire = new byte[6 + body.Length];
            peer.ReceiveTimeout = 5000;
            int got = 0;
            while (got < wire.Length)
            {
                int n = peer.Receive(wire, got, wire.Length - got, SocketFlags.None);
                Assert.True(n > 0, "the connection closed before the packet arrived");
                got += n;
            }
            Assert.Equal(body, wire.AsSpan(6).ToArray());

            Assert.NotNull(session.LegacySniff);
            path = session.LegacySniff.FilePath;
            session.CloseLegacySniff();

            byte[] file = File.ReadAllBytes(path!);
            int p = HeaderSize;
            Assert.Equal((uint)(body.Length + 4), BitConverter.ToUInt32(file, p + 9));   // opcode + body
            byte[] expected = (byte[])body.Clone();
            WorldClient.BlankLoginAccountName(expected);
            Assert.Equal(expected, file.AsSpan(p + 17, body.Length).ToArray());
            Assert.DoesNotContain(account, Encoding.ASCII.GetString(file));
        }
        finally
        {
            session.CloseLegacySniff();
            cleanup.Dispose();
            if (path != null && File.Exists(path))
                File.Delete(path);
        }
    }
}
