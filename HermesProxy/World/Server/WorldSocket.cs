/*
 * Copyright (C) 2012-2020 CypherCore <http://github.com/CypherCore>
 * 
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <http://www.gnu.org/licenses/>.
 */

using System;
using System.Diagnostics;
using System.Net.Sockets;
using System.Collections.Generic;
using System.Reflection;
using System.Collections.Concurrent;
using System.Threading;

using Framework.Constants;
using Framework.Cryptography;
using Framework.IO;
using Framework.Logging;
using Framework.Networking;
using Framework.Realm;

using HermesProxy.World.Enums;
using HermesProxy.World.Server.Packets;
using HermesProxy.World; // JimsProxy: KnownBenignOpcodes
using static HermesProxy.World.Server.Packets.AuthResponse;
using System.Net;
using BNetServer;
using BNetServer.Services;
using Google.Protobuf;

namespace HermesProxy.World.Server;

public partial class WorldSocket : SocketBase, BnetServices.INetwork
{
    static readonly string ClientConnectionInitialize = "WORLD OF WARCRAFT CONNECTION - CLIENT TO SERVER - V2";
    static readonly string ServerConnectionInitialize = "WORLD OF WARCRAFT CONNECTION - SERVER TO CLIENT - V2";

    static readonly byte[] AuthCheckSeed = { 0xC5, 0xC6, 0x98, 0x95, 0x76, 0x3F, 0x1D, 0xCD, 0xB6, 0xA1, 0x37, 0x28, 0xB3, 0x12, 0xFF, 0x8A };
    static readonly byte[] SessionKeySeed = { 0x58, 0xCB, 0xCF, 0x40, 0xFE, 0x2E, 0xCE, 0xA6, 0x5A, 0x90, 0xB8, 0x01, 0x68, 0x6C, 0x28, 0x0B };
    static readonly byte[] ContinuedSessionSeed = { 0x16, 0xAD, 0x0C, 0xD4, 0x46, 0xF9, 0x4F, 0xB2, 0xEF, 0x7D, 0xEA, 0x2A, 0x17, 0x66, 0x4D, 0x2F };
    static readonly byte[] EncryptionKeySeed = { 0xE9, 0x75, 0x3C, 0x50, 0x90, 0x93, 0x61, 0xDA, 0x3B, 0x07, 0xEE, 0xFA, 0xFF, 0x9D, 0x41, 0xB8 };

    static readonly int HeaderSize = 16;

    SocketBuffer _headerBuffer;
    SocketBuffer _packetBuffer;

    ConnectionType _connectType;
    ulong _key;

    byte[] _serverChallenge;
    WorldCrypt _worldCrypt;
    byte[] _sessionKey = null!;
    byte[] _encryptKey;
    ConnectToKey _instanceConnectKey;
    RealmId _realmId;

    ZLib.z_stream _compressionStream = null!;
    ConcurrentDictionary<Opcode, PacketHandler> _clientPacketTable = new();
    GlobalSessionData _globalSession = null!;
    readonly Lock _sendLock = new();

    private BnetServices.ServiceManager _bnetRpc = null!;

    public WorldSocket(Socket socket) : base(socket)
    {
        // JimsProxy (client-socket delivery restore): apply the NoDelay policy HERE, on the live
        // accept path — the generic SocketManager<T> accept chain sets no socket options, and
        // WorldSocketManager (which reads as if it applies NoDelay=true) is dead code that nothing
        // instantiates since upstream 55e9fca8 (2022-11-26). The prior value is logged so every
        // session carries runtime proof of the socket state — this exact belief-vs-reality gap went
        // unnoticed for 3.5 years because nothing ever measured it. See Settings.ClientTcpNoDelay.
        try
        {
            bool prior = socket.NoDelay;
            socket.NoDelay = Framework.Settings.ClientTcpNoDelay;
            Framework.Logging.Log.Event("client_socket.nodelay", new { prior, now = socket.NoDelay });
        }
        catch (Exception e)
        {
            Framework.Logging.Log.Event("client_socket.nodelay_error", new { error = e.Message });
        }

        _connectType = ConnectionType.Realm;
        _serverChallenge = Array.Empty<byte>().GenerateRandomKey(16);
        _worldCrypt = new WorldCrypt();

        _encryptKey = new byte[16];

        _headerBuffer = new SocketBuffer(HeaderSize);
        _packetBuffer = new SocketBuffer(0);

        InitializePacketHandlers();
    }

    public override void Dispose()
    {
        _serverChallenge = null!;
        _sessionKey = null!;
        _compressionStream = null!;

        base.Dispose();
    }

    public GlobalSessionData GetSession()
    {
        return _globalSession;
    }

    public GlobalSessionData Session => _globalSession;

    // Test seam (#388, WorldConnectPreAuthGuardTests): a WorldSocket bound to a session with no
    // real socket, for driving Server-side handlers that only need GetSession().
    internal static WorldSocket CreateForTest(GlobalSessionData session)
    {
        var socket = (WorldSocket)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WorldSocket));
        socket._globalSession = session;
        return socket;
    }

    // Test seam (next-melee slot handler tests): observe every packet this socket sends the modern
    // client, in emission order, instead of writing it to a socket (a CreateForTest socket has none).
    // Same convention as WorldClient.ClientSendSpyForTest.
    internal Action<ServerPacket>? ClientSendSpyForTest;

    public override void Accept()
    {
        string ip_address = GetRemoteIpAddress()!.ToString();

        // JimsProxy: modern client TCP-connected to our world listener
        Log.Event("world.client.connect", new
        {
            remote = ip_address,
        });

        _packetBuffer.Resize(ClientConnectionInitialize.Length + 1);

        AsyncReadWithCallback(InitializeHandler);

        ByteBuffer packet = new();
        packet.WriteString(ServerConnectionInitialize);
        packet.WriteString("\n");
        AsyncWrite(packet.GetData());
    }

    void InitializeHandler(SocketAsyncEventArgs args)
    {
        if (args.SocketError != SocketError.Success)
        {
            CloseSocket();
            return;
        }

        if (args.BytesTransferred > 0)
        {
            if (_packetBuffer.GetRemainingSpace() > 0)
            {
                // need to receive the header
                int readHeaderSize = Math.Min(args.BytesTransferred, _packetBuffer.GetRemainingSpace());
                _packetBuffer.Write(args.Buffer!,0, readHeaderSize);

                if (_packetBuffer.GetRemainingSpace() > 0)
                {
                    // Couldn't receive the whole header this time.
                    AsyncReadWithCallback(InitializeHandler);
                    return;
                }

                ByteBuffer buffer = new(_packetBuffer.GetData());
                string initializer = buffer.ReadString((uint)ClientConnectionInitialize.Length);
                if (initializer != ClientConnectionInitialize)
                {
                    CloseSocket();
                    return;
                }

                byte terminator = buffer.ReadUInt8();
                if (terminator != '\n')
                {
                    CloseSocket();
                    return;
                }

                // Initialize the zlib stream
                _compressionStream = new ZLib.z_stream();

                // Initialize the deflate algo...
                var z_res1 = ZLib.deflateInit2(_compressionStream, 1, 8, -15, 8, 0);
                if (z_res1 != 0)
                {
                    CloseSocket();
                    Log.Print(LogType.Error, $"Can't initialize packet compression (zlib: deflateInit2_) Error code: {z_res1}");
                    return;
                }

                _packetBuffer.Resize(0);
                _packetBuffer.Reset();
                HandleSendAuthSession();
                AsyncRead();
                return;
            }
        }
    }

    public override void ReadHandler(SocketAsyncEventArgs args)
    {
        if (!IsOpen())
            return;

        int currentReadIndex = 0;
        while (currentReadIndex < args.BytesTransferred)
        {
            if (_headerBuffer.GetRemainingSpace() > 0)
            {
                // need to receive the header
                int readHeaderSize = Math.Min(args.BytesTransferred - currentReadIndex, _headerBuffer.GetRemainingSpace());
                _headerBuffer.Write(args.Buffer!,currentReadIndex, readHeaderSize);
                currentReadIndex += readHeaderSize;

                if (_headerBuffer.GetRemainingSpace() > 0)
                    break; // Couldn't receive the whole header this time.

                // We just received nice new header
                if (!ReadHeader())
                {
                    CloseSocket();
                    return;
                }
            }

            // We have full read header, now check the data payload
            if (_packetBuffer.GetRemainingSpace() > 0)
            {
                // need more data in the payload
                int readDataSize = Math.Min(args.BytesTransferred - currentReadIndex, _packetBuffer.GetRemainingSpace());
                _packetBuffer.Write(args.Buffer!,currentReadIndex, readDataSize);
                currentReadIndex += readDataSize;

                if (_packetBuffer.GetRemainingSpace() > 0)
                    break; // Couldn't receive the whole data this time.
            }

            // just received fresh new payload
            ReadDataHandlerResult result = ReadData();
            _headerBuffer.Reset();
            if (result != ReadDataHandlerResult.Ok)
            {
                CloseSocket();
                return;
            }
        }

        AsyncRead();
    }

    bool ReadHeader()
    {
        PacketHeader header = new();
        header.Read(_headerBuffer.GetData());

        _packetBuffer.Resize(header.Size);
        return true;
    }

    ReadDataHandlerResult ReadData()
    {
        PacketHeader header = new();
        header.Read(_headerBuffer.GetData());

        byte[] payloadData = _packetBuffer.GetData();

        if (!_worldCrypt.Decrypt(payloadData, header.Tag))
        {
            Log.Print(LogType.Error, $"WorldSocket.ReadData(): client {GetRemoteIpAddress()} failed to decrypt packet (size: {header.Size})");
            return ReadDataHandlerResult.Error;
        }

        WorldPacket packet = new(_packetBuffer.GetData());
        _packetBuffer.Reset();

        Opcode opcode = packet.GetUniversalOpcode(true);

        Log.PrintNet(LogType.Debug, LogNetDir.C2P, $"Received opcode {opcode.ToString()} ({packet.GetOpcode()}).");

        if (opcode != Opcode.CMSG_HOTFIX_REQUEST && !header.IsValidSize())
        {
            Log.Print(LogType.Error, $"WorldSocket.ReadHeaderHandler(): client {GetRemoteIpAddress()} sent malformed packet (size: {header.Size})");
            return ReadDataHandlerResult.Error;
        }

        // JimsProxy: emit packet.in once here so ALL c2s opcodes are visible in the JSONL,
        // including the ones handled inline in the switch below (CMSG_PING, CMSG_KEEP_ALIVE,
        // CMSG_AUTH_SESSION, etc.) that previously bypassed HandlePacket's instrumentation.
        // This closed a blindspot we hit in Block 1: couldn't see CMSG_PING timing when
        // diagnosing the 17-min AFK-kick.
        bool _jpInlineHandled = opcode == Opcode.CMSG_PING ||
                                opcode == Opcode.CMSG_AUTH_SESSION ||
                                opcode == Opcode.CMSG_AUTH_CONTINUED_SESSION ||
                                opcode == Opcode.CMSG_KEEP_ALIVE ||
                                opcode == Opcode.CMSG_LOG_DISCONNECT ||
                                opcode == Opcode.CMSG_ENABLE_NAGLE ||
                                opcode == Opcode.CMSG_CONNECT_TO_FAILED ||
                                opcode == Opcode.CMSG_ENTER_ENCRYPTED_MODE_ACK ||
                                opcode == Opcode.CMSG_SERVER_TIME_OFFSET_REQUEST ||
                                opcode == Opcode.CMSG_QUERY_REALM_NAME;
        if (Framework.Settings.DebugOutput)
            Log.Event("packet.in", new
            {
                direction = "c2s",
                opcode_universal = opcode.ToString(),
                opcode_raw = packet.GetOpcode(),
                size = packet.GetSize(),
                has_handler = _jpInlineHandled || _clientPacketTable.ContainsKey(opcode),
                path = _jpInlineHandled ? "inline" : "dispatch",
            });

        switch (opcode)
        {
            case Opcode.CMSG_PING:
                Ping ping = new(packet);
                ping.Read();
                // JimsProxy m_OverSpeedPings antiflood fix:
                // Previously when _connectType==Realm we ALSO forwarded the modern client's
                // ping to the legacy server (in addition to responding locally). Combined
                // with WorldClient's own _keepAliveTimer (KeepAliveIntervalMs=30s) this
                // delivered TWO CMSG_PING per ~30s cycle to the legacy server, both anchored
                // to ~connect time so they arrived within milliseconds of each other. Vanilla
                // mangos-derived servers (Twinstar, Kronos) track over-speed pings via a
                // counter (vmangos m_OverSpeedPings — confirmed by Kronos dev) and kick when
                // it exceeds threshold; the kick presents as "Socket Closed By GameWorldServer
                // (header)" some minutes into a session and is one of the three delayed-kick
                // sources Kronos dev called out (the other two: malformed packet, Warden 90s).
                // Modern client pings two TCP sockets (Realm + Instance) ~every 30s; both
                // arrive here within 1ms of each other (visible as paired path:inline events
                // in JSONL bundles). The proxy's own keepalive timer suffices to keep the
                // legacy connection alive — never forward client pings to legacy. The client's
                // own latency value was never useful anyway: it measures its pings against this
                // proxy, which answers them locally, so it is near zero. The keepalive reports the
                // proxy's measured round trip to the server instead (#418, see
                // GameSessionData.GetPingLatencyMs); the server reads that value.
                HandlePing(ping);
                break;
            case Opcode.CMSG_AUTH_SESSION:
                AuthSession authSession = new(packet);
                authSession.Read();
                HandleAuthSession(authSession);
                break;
            case Opcode.CMSG_AUTH_CONTINUED_SESSION:
                AuthContinuedSession authContinuedSession = new(packet);
                authContinuedSession.Read();
                HandleAuthContinuedSession(authContinuedSession);
                break;
            case Opcode.CMSG_KEEP_ALIVE:
                break;
            case Opcode.CMSG_LOG_DISCONNECT:
                uint reason = packet.ReadUInt32();
                Log.Print(LogType.Server, $"Client disconnected with reason {reason}.");
                if (_connectType == ConnectionType.Realm)
                {
                    GetSession().SetLogoutIntentional();
                    if (GetSession().AuthClient != null)
                        GetSession().AuthClient.Disconnect();
                    if (GetSession().WorldClient != null)
                        GetSession().WorldClient!.Disconnect();
                }
                if (GetSession().ModernSniff != null)
                {
                    GetSession().ModernSniff!.CloseFile();
                    GetSession().ModernSniff = null!;
                }
                GetSession().CloseLegacySniff();

                break;
            case Opcode.CMSG_ENABLE_NAGLE:
                // Deliberately process-without-obeying — with the CORRECT rationale this time
                // (2026-07-25). The old comment claimed "the proxy always needs TCP_NODELAY=true",
                // which described configuration dead since upstream 55e9fca8 (2022-11); ignoring was
                // then a no-op. But ignore IS the right policy for this leg: the checkbox's intent
                // ("Optimize Network for Speed" unchecked = trade latency for less traffic on MY
                // internet link) maps to the WAN leg in our topology — proxy->server, which keeps
                // its own pinned NODELAY (WorldClient; the preserved half of 73ba505d). This socket
                // is the LOOPBACK leg: Nagle conserves nothing on 127.0.0.1 and only re-enters the
                // kernel-batched delivery regime that shipped the 2022-2026 bad era — silently, for
                // exactly the users fiddling with network settings because something already feels
                // off. The opcode is advisory (TCP options are not negotiated on the wire), so the
                // client cannot observe non-compliance. The legitimate "I want batched delivery"
                // escape hatch is ClientTcpNoDelay=false — explicit and logged — not a client
                // checkbox that means something else in a proxied setup. The packet still flows
                // through decryption so the AES-GCM nonce counter stays in sync (Xian55 2960e779),
                // and receipt is logged for visibility into how many users actually uncheck the box.
                Log.Event("client_socket.nagle_requested", new { honored = false, connection = _connectType.ToString() });
                break;
            case Opcode.CMSG_CONNECT_TO_FAILED:
                ConnectToFailed connectToFailed = new(packet);
                connectToFailed.Read();
                HandleConnectToFailed(connectToFailed);
                break;
            case Opcode.CMSG_ENTER_ENCRYPTED_MODE_ACK:
                HandleEnterEncryptedModeAck();
                break;
            case Opcode.CMSG_SERVER_TIME_OFFSET_REQUEST:
                SendServerTimeOffset();
                break;
            case Opcode.CMSG_QUERY_REALM_NAME:
                HandleQueryRealmName(packet);
                break;
            default:
                HandlePacket(packet);
                break;
        }

        return ReadDataHandlerResult.Ok;
    }

    public void HandlePacket(WorldPacket packet)
    {
        Opcode universalOpcode = packet.GetUniversalOpcode(isModern: true);
        var handler = GetHandler(universalOpcode);

        // JimsProxy: packet.in is now emitted upstream at the ReadDataHandler switch
        // entry (see ReadData) so we capture ALL opcodes including those handled
        // inline before reaching here. Don't duplicate the event here.
        uint packetSize = packet.GetSize();
        uint rawOpcode = packet.GetOpcode();

        if (handler != null)
        {
            // JimsProxy: wrap handler dispatch in try/catch so packet.error is
            // emitted for any handler exception, and still let Xian55's metrics
            // collector record per-opcode latency when --metrics is enabled.
            long startTimestamp = Stopwatch.GetTimestamp();
            try
            {
                handler.Invoke(this, packet);
                long elapsedTicks = Stopwatch.GetElapsedTime(startTimestamp).Ticks;
                if (HermesProxy.Server.MetricsEnabled)
                    HermesProxy.Server.Metrics.RecordClientToServerLatency(universalOpcode, elapsedTicks);

                if (Framework.Settings.DebugOutput)
                    Log.Event("packet.translated", new
                    {
                        direction = "c2s",
                        opcode_universal = universalOpcode.ToString(),
                        opcode_raw = rawOpcode,
                        duration_us = elapsedTicks / (TimeSpan.TicksPerMillisecond / 1000),
                    });
            }
            catch (Exception exJP)
            {
                Log.Event("packet.error", new
                {
                    direction = "c2s",
                    opcode_universal = universalOpcode.ToString(),
                    opcode_raw = rawOpcode,
                    exception_type = exJP.GetType().FullName,
                    message = exJP.Message,
                    stack_first_line = exJP.StackTrace?.Split('\n')[0]?.Trim(),
                });
                throw;
            }
        }
        else if (KnownBenignOpcodes.IsModernOnly(universalOpcode))
        {
            // Modern-only subsystem (Battle Pay, Calendar v2, LFG v2, etc.) —
            // never had a 1.12 equivalent, safe to drop silently.
            Log.Event("packet.ignored", new
            {
                direction = "c2s",
                opcode_universal = universalOpcode.ToString(),
                opcode_raw = rawOpcode,
                size = packetSize,
                reason = "modern_only",
            });
        }
        else
        {
            Log.Event("packet.untranslated", new
            {
                direction = "c2s",
                opcode_universal = universalOpcode.ToString(),
                opcode_raw = rawOpcode,
                size = packetSize,
            });
            Log.PrintNet(LogType.Warn, LogNetDir.C2P, $"No handler for opcode {universalOpcode} ({packet.GetOpcode()}) (Got unknown packet from ModernClient)");
        }
    }

    // JimsProxy: counters for c2s packets dropped while WorldClient is disconnected.
    // The modern client keeps spamming movement (60+ Hz) during the dead window
    // between TCP close and the reconnect's WorldClient reassignment. Each drop
    // used to log a separate Log.Print line — under a 7-second DC window with a
    // moving player that's hundreds of lines of noise drowning the actual
    // disconnect cause in JSONL bundles. We now suppress per-packet logs after
    // the first few and emit a single structured summary, then reset on next
    // successful c2s send.
    private int _disconnectedDropCount;
    private long _disconnectedFirstDropMs;
    private const int DropLogVerboseLimit = 3;

    private void SendPacketToServer(WorldPacket packet, Opcode delayUntilOpcode = Opcode.MSG_NULL_ACTION)
    {
        // JimsProxy (mount speed kept after Will of the Forsaken): while the client's release of a
        // unit waits for its acknowledgement of that unit's speed change, what it sends is held in
        // order and goes out right after that acknowledgement (ControlReleaseAckOrder).
        if (delayUntilOpcode == Opcode.MSG_NULL_ACTION &&
            GetSession()?.GameState?.ReleaseAckOrder.TryHold(packet, out var overflow) == true)
        {
            if (overflow != null)
            {
                // Unexpected edge: the acknowledgement never came.
                Log.Event("movement.release_hold_overflow", new { held = overflow.Count });
                foreach (var held in overflow)
                    SendPacketToServerNow(held);
            }
            return;
        }
        SendPacketToServerNow(packet, delayUntilOpcode);
    }

    private void SendPacketToServerNow(WorldPacket packet, Opcode delayUntilOpcode = Opcode.MSG_NULL_ACTION)
    {
        // JimsProxy (teardown TOCTOU): read the field ONCE. The teardown paths (silent-stall
        // watchdog, modern-death watchdog) null session.WorldClient cross-thread, and this
        // method also runs on ThreadPool callbacks with no try/catch above it (the GCD
        // hold-release timer via ForwardHeldGcdCast, knock loops) — a null landing between
        // a re-checked read and the dereference would NRE and kill the whole process.
        var worldClient = GetSession().WorldClient;
        if (worldClient != null)
        {
            // Reset the drop-window counter on first successful send after a DC,
            // emit a final summary so the JSONL shows the size of the gap.
            if (_disconnectedDropCount > 0)
            {
                int finalCount = _disconnectedDropCount;
                long firstMs = _disconnectedFirstDropMs;
                _disconnectedDropCount = 0;
                _disconnectedFirstDropMs = 0;
                Log.Event("c2s.dropped_during_disconnect.summary", new
                {
                    total_dropped = finalCount,
                    window_ms = firstMs == 0 ? 0 : Environment.TickCount64 - firstMs,
                });
            }
            worldClient.SendPacketToServer(packet, delayUntilOpcode);
            return;
        }

        // WorldClient is null: drop the packet. Log verbose for the first few
        // (still useful diagnostics for one-off issues) then go quiet, but keep
        // structured-event accounting so a DC investigation can see the rate.
        int dropIdx = Interlocked.Increment(ref _disconnectedDropCount);
        if (dropIdx == 1)
            _disconnectedFirstDropMs = Environment.TickCount64;
        var opcode = packet.GetUniversalOpcode(false);
        Log.Event("c2s.dropped_during_disconnect", new
        {
            opcode = opcode.ToString(),
            opcode_raw = packet.GetOpcode(),
            drop_index = dropIdx,
        });
        if (dropIdx <= DropLogVerboseLimit)
            Log.Print(LogType.Error, $"Attempt to send opcode {opcode} ({packet.GetOpcode()}) while WorldClient is disconnected!");
        else if (dropIdx == DropLogVerboseLimit + 1)
            Log.Print(LogType.Error, $"... further per-packet drop logs suppressed (see c2s.dropped_during_disconnect events for full count)");
    }

    public PacketHandler? GetHandler(Opcode opcode)
    {
        return _clientPacketTable.LookupByKey(opcode);
    }

    // C<P S: Sends data to modern client
    public void SendPacket(ServerPacket packet)
    {
        if (ClientSendSpyForTest is { } spy)
        {
            spy(packet);
            return;
        }

        if (!IsOpen())
        {
            Log.PrintNet(LogType.Error, LogNetDir.P2C, $"Can't send {packet.GetUniversalOpcode()}, socket is closed!");
            if (GetSession() != null)
            {
                bool wasRealmSocket = GetSession().RealmSocket == this;
                bool wasInstanceSocket = GetSession().InstanceSocket == this;
                if (wasRealmSocket)
                    GetSession().RealmSocket = null!;
                else if (wasInstanceSocket)
                    GetSession().InstanceSocket = null!;
                // JimsProxy realm-swap fix: previously GetSession().OnDisconnect() ran
                // unconditionally here, tearing down AuthClient + WorldClient + GameState
                // whenever ANY per-realm socket entered its send-on-closed path. The
                // 2026-04-26 bundle showed this firing 153ms after the new realm's
                // WorldClient came up during a PTR↔Live swap, killing the new connection
                // mid-handshake. Per-realm-socket closure no longer cascades to global
                // teardown; the BNet account session lives on so the swap can complete.
                // Legitimate full-session teardown still runs from BnetSessionTicketStorage
                // when the BNet TCP itself disconnects.
                Log.Event("session.ondisconnect.suppressed", new
                {
                    reason = "worldsocket_send_on_closed",
                    was_realm_socket = wasRealmSocket,
                    was_instance_socket = wasInstanceSocket,
                    packet = packet.GetUniversalOpcode().ToString(),
                });
            }
            return;
        }

        packet.WritePacketData();
        if (GetSession() != null)
            packet.LogPacket(ref GetSession().ModernSniff);

        // JimsProxy (worldentry stage-0 tripwire 2026-08-02): record everything sent
        // to the modern client while a world-transfer loading screen is up
        // (TRANSFER_PENDING → WORLD_PORT_RESPONSE). The client silently discards
        // state addressed to movers it hasn't created yet (documented precedent:
        // stuck-logout-stun create-baked root), so the window's contents are the
        // candidate discard set for the whole stuck-state family. Cost when idle is
        // the DebugOutput check plus two bool reads; this is the sole choke point
        // for every packet to the modern client (legacy-forwarded, synthesized, and
        // the pre-instance-socket queue flush all end here).
        if (Framework.Settings.DebugOutput && GetSession() != null)
        {
            var gameState = GetSession().GameState;
            if (gameState != null && (gameState.IsWaitingForNewWorld || gameState.IsWaitingForWorldPortAck))
                LogWorldEntryWindowForward(gameState, packet);
            // JimsProxy (cast-id breadcrumbs): every local cast id as it leaves for the client, at the sole send choke point.
            if (gameState != null && CastIdBreadcrumbs.Describe(packet, gameState.CurrentPlayerGuid) is { } breadcrumb)
                Log.Event("cast.wire", breadcrumb);
        }

        lock (_sendLock)
        {
            var data = packet.GetData()!;
            Opcode universalOpcode = packet.GetUniversalOpcode();
            ushort opcode = (ushort)packet.GetOpcode();

            Log.PrintNet(LogType.Debug, LogNetDir.P2C, $"Sending opcode {universalOpcode} ({(uint)opcode}).");

            ByteBuffer buffer = new();

            int packetSize = data.Length;
            if (packetSize > 0x400 && _worldCrypt.IsInitialized)
            {
                buffer.WriteInt32(packetSize + 2);
                buffer.WriteUInt32(ZLib.adler32(ZLib.adler32(0x9827D8F1, BitConverter.GetBytes(opcode), 2), data, (uint)packetSize));

                byte[] compressedData;
                uint compressedSize = CompressPacket(data, opcode, out compressedData);
                buffer.WriteUInt32(ZLib.adler32(0x9827D8F1, compressedData, compressedSize));
                buffer.WriteBytes(compressedData, compressedSize);

                packetSize = (int)(compressedSize + 12);
                opcode = (ushort)ModernVersion.GetCurrentOpcode(Opcode.SMSG_COMPRESSED_PACKET);
                System.Diagnostics.Trace.Assert(opcode != 0);

                data = buffer.GetData();
            }

            buffer = new ByteBuffer();
            buffer.WriteUInt16(opcode);
            buffer.WriteBytes(data);
            packetSize += 2 /*opcode*/;

            data = buffer.GetData();

            PacketHeader header = new();
            header.Size = packetSize;
            _worldCrypt.Encrypt(data, header.Tag);

            ByteBuffer byteBuffer = new();
            header.Write(byteBuffer);
            byteBuffer.WriteBytes(data);

            AsyncWrite(byteBuffer.GetData());
        }
    }

    // JimsProxy (worldentry stage-0 tripwire): per-window cap on individual forward
    // lines; window.closed reports how many were suppressed so the truncation is
    // never silent. Keeps a pathological window from flooding the JSONL.
    internal const int WorldEntryForwardLineCap = 1000;

    // Cached per-packet-type lookup of the conventional `public WowGuid128 MoverGUID`
    // field carried by the movement/force packet classes. Reflection runs once per
    // type, and only inside a transfer window with DebugOutput on — never on the
    // normal-play hot path.
    static readonly ConcurrentDictionary<Type, FieldInfo?> _worldEntryMoverGuidFields = new();

    void LogWorldEntryWindowForward(GameSessionData gameState, ServerPacket packet)
    {
        int line = Interlocked.Increment(ref gameState.WorldEntryWindowForwardCount);
        if (line > WorldEntryForwardLineCap)
        {
            if (line == WorldEntryForwardLineCap + 1)
            {
                Log.Event("worldentry.window.forward_cap", new
                {
                    seq = gameState.WorldEntryWindowSeq,
                    cap = WorldEntryForwardLineCap,
                });
            }
            return;
        }

        bool preNewWorld = gameState.IsWaitingForNewWorld;
        long anchor = preNewWorld ? gameState.WorldEntryTransferPendingTick : gameState.WorldEntryNewWorldTick;

        var moverField = _worldEntryMoverGuidFields.GetOrAdd(packet.GetType(),
            static t => t.GetField("MoverGUID", BindingFlags.Public | BindingFlags.Instance));
        WowGuid128? mover = moverField?.GetValue(packet) is WowGuid128 guid ? guid : null;

        Log.Event("worldentry.window.forward", new
        {
            seq = gameState.WorldEntryWindowSeq,
            phase = preNewWorld ? "pre_new_world" : "awaiting_ack",
            conn = packet.GetConnection().ToString(),
            opcode = packet.GetUniversalOpcode().ToString(),
            size = packet.GetData()?.Length ?? 0,
            ms = anchor != 0 ? Environment.TickCount64 - anchor : -1,
            mover_low = mover?.GetCounter(),
            mover_is_self = mover.HasValue ? mover.Value == gameState.CurrentPlayerGuid : (bool?)null,
        });
    }

    // JimsProxy (worldentry stage-0 tripwire): client-side readiness signals with
    // window-relative timing — answers whether WORLD_PORT_RESPONSE is the right
    // replay trigger for a future hold-and-replay contract, or whether readiness
    // actually lands later (LOADING_SCREEN_NOTIFY / INIT_ACTIVE_MOVER_COMPLETE).
    internal void LogWorldEntryClientSignal(string signal, object? detail = null)
    {
        if (!Framework.Settings.DebugOutput)
            return;
        var gameState = GetSession()?.GameState;
        if (gameState == null)
            return;
        Log.Event("worldentry.client_signal", new
        {
            signal,
            seq = gameState.WorldEntryWindowSeq,
            window_open = gameState.IsWaitingForNewWorld || gameState.IsWaitingForWorldPortAck,
            ms_since_new_world = gameState.WorldEntryNewWorldTick != 0
                ? Environment.TickCount64 - gameState.WorldEntryNewWorldTick
                : -1,
            detail,
        });
    }

    public uint CompressPacket(byte[] data, ushort opcode, out byte[] outData)
    {
        byte[] uncompressedData = new byte[2 + data.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(uncompressedData, opcode);
        data.CopyTo(uncompressedData.AsSpan(2));

        uint bufferSize = ZLib.deflateBound(_compressionStream, (uint)data.Length);
        outData = new byte[bufferSize];

        _compressionStream.next_out = 0;
        _compressionStream.avail_out = bufferSize;
        _compressionStream.out_buf = outData;

        _compressionStream.next_in = 0;
        _compressionStream.avail_in = (uint)uncompressedData.Length;
        _compressionStream.in_buf = uncompressedData;

        int z_res = ZLib.deflate(_compressionStream, 2);
        if (z_res != 0)
        {
            Log.PrintNet(LogType.Error, LogNetDir.P2C, $"Can't compress packet data (zlib: deflate) Error code: {z_res} msg: {_compressionStream.msg}");
            return 0;
        }

        return bufferSize - _compressionStream.avail_out;
    }

    public override bool Update()
    {
        if (!base.Update())
            return false;

        return true;
    }

    public override void OnClose()
    {
        base.OnClose();
    }

    void HandleSendAuthSession()
    {
        AuthChallenge challenge = new();
        challenge.Challenge = _serverChallenge;
        challenge.DosChallenge = new byte[32].GenerateRandomKey(32);
        challenge.DosZeroBits = 1;

        SendPacket(challenge);
    }

    void HandleAuthSession(AuthSession authSession)
    {
        _globalSession = BnetSessionTicketStorage.SessionsByName[authSession.RealmJoinTicket];
        _bnetRpc = new BnetServices.ServiceManager("WorldSocket", this, _globalSession);
        HandleAuthSessionCallback(authSession);
    }

    void HandleAuthSessionCallback(AuthSession authSession)
    {
        RealmBuildInfo? buildInfo = GetSession().RealmManager.GetBuildInfo(GetSession().Build);
        if (buildInfo == null)
        {
            SendAuthResponseError(BattlenetRpcErrorCode.BadVersion);
            Log.Print(LogType.Error, $"WorldSocket.HandleAuthSessionCallback: Missing auth seed for realm build {GetSession().Build} ({GetRemoteIpAddress()}).");
            CloseSocket();
            // JimsProxy realm-swap fix: per-realm auth failure no longer tears down the
            // BNet account session — modern client gets BadVersion and can pick a different
            // realm without losing the BNet socket. See WorldSocket.SendPacket fix.
            Log.Event("session.ondisconnect.suppressed", new
            {
                reason = "auth_session_missing_buildinfo",
                realm_build = GetSession().Build,
            });
            return;
        }

        // For hook purposes, we get Remoteaddress at this point.
        var address = GetRemoteIpAddress();

        bool TrySeed(byte[] seed)
        {
            Sha256 digestKeyHash = new();
            digestKeyHash.Process(GetSession().SessionKey, GetSession().SessionKey.Length);
            digestKeyHash.Finish(seed);
            HmacSha256 hmac = new(digestKeyHash.Digest!);
            hmac.Process(authSession.LocalChallenge, authSession.LocalChallenge.Length);
            hmac.Process(_serverChallenge, 16);
            hmac.Finish(AuthCheckSeed, 16);

            // Check that Key and account name are the same on client and server
            return hmac.Digest!.Compare(authSession.Digest);
        }

        if (GetSession().OS != "Wn64" && GetSession().OS != "Mc64" && GetSession().OS != "MacA" /*TODO what is windows arm?*/)
        {
            Log.Print(LogType.Error, $"WorldSocket.HandleAuthSession: Unknown OS for account: {GetSession().GameAccountInfo.Id} ('{authSession.RealmJoinTicket}') address: {address}");
            CloseSocket();
            // JimsProxy realm-swap fix: see WorldSocket.SendPacket fix.
            Log.Event("session.ondisconnect.suppressed", new
            {
                reason = "auth_session_unknown_os",
                reported_os = GetSession().OS,
            });
            return;
        }
        
        byte[]? platformSeed = buildInfo.BuildSeeds.GetValueOrDefault(GetSession().OS);
        if (platformSeed == null || !TrySeed(platformSeed))
        {
            Log.Print(LogType.Debug, $"WorldSocket.HandleAuthSession: Fallback to static seed");
            if (!TrySeed(buildInfo.FallbackStaticSeed))
            {
                Log.Print(LogType.Error, $"WorldSocket.HandleAuthSession: Authentication failed for account: {GetSession().GameAccountInfo.Id} ('{authSession.RealmJoinTicket}') address: {address}");
                CloseSocket();
                // JimsProxy realm-swap fix: see WorldSocket.SendPacket fix.
                Log.Event("session.ondisconnect.suppressed", new
                {
                    reason = "auth_session_hmac_failed",
                });
                return;
            }
        }

        Sha256 keyData = new();
        keyData.Finish(GetSession().SessionKey);

        HmacSha256 sessionKeyHmac = new(keyData.Digest!);
        sessionKeyHmac.Process(_serverChallenge, 16);
        sessionKeyHmac.Process(authSession.LocalChallenge, authSession.LocalChallenge.Length);
        sessionKeyHmac.Finish(SessionKeySeed, 16);

        _sessionKey = new byte[40];
        var sessionKeyGenerator = new SessionKeyGenerator(sessionKeyHmac.Digest!, 32);
        sessionKeyGenerator.Generate(_sessionKey, 40);

        HmacSha256 encryptKeyGen = new(_sessionKey);
        encryptKeyGen.Process(authSession.LocalChallenge, authSession.LocalChallenge.Length);
        encryptKeyGen.Process(_serverChallenge, 16);
        encryptKeyGen.Finish(EncryptionKeySeed, 16);

        // only first 16 bytes of the hmac are used
        Buffer.BlockCopy(encryptKeyGen.Digest!, 0, _encryptKey, 0, 16);

        GetSession().SessionKey = _sessionKey;

        Log.Print(LogType.Server, $"WorldSocket:HandleAuthSession: Client '{authSession.RealmJoinTicket}' authenticated successfully from {address}.");

        _realmId = new RealmId((byte)authSession.RegionID, (byte)authSession.BattlegroupID, authSession.RealmID);

        // JimsProxy: realm-swap diagnostics. If a previous WorldClient is still attached
        // to the session at this point, the proxy is creating a second one alongside it
        // — the old one isn't disconnected anywhere on the swap path, so it lingers until
        // GC or the legacy server times out. Surface this so the bundle shows whether
        // orphan WorldClients are happening on real swaps.
        var previousWorldClient = GetSession().WorldClient;
        if (previousWorldClient != null)
        {
            Log.Event("realm.swap.worldclient_orphan", new
            {
                previous_was_connected = previousWorldClient.IsConnected(),
                previous_was_authenticated = previousWorldClient.IsAuthenticated(),
                new_realm_index = (uint)_realmId.Index,
            });
            previousWorldClient.Disconnect();
        }

        GetSession().WorldClient = new Client.WorldClient();
        if (!GetSession().WorldClient!.ConnectToWorldServer(GetSession().RealmManager.GetRealm(_realmId)!, GetSession()))
        {
            SendAuthResponseError(BattlenetRpcErrorCode.BadServer);
            Log.Print(LogType.Error, "The WorldClient failed to connect to the selected world server!");
            Session.AccountMetaDataMgr.InvalidateLastSelectedCharacter();
            CloseSocket();
            // JimsProxy realm-swap fix: dead WorldClient just got nulled in-place; don't
            // tear down the rest of the BNet session. Modern client gets BadServer and
            // can pick a different realm. See WorldSocket.SendPacket fix.
            GetSession().WorldClient = null;
            Log.Event("session.ondisconnect.suppressed", new
            {
                reason = "worldclient_connect_failed",
                realm_index = (uint)_realmId.Index,
            });
            return;
        }

        SendPacket(new EnterEncryptedMode(_encryptKey, true));
    }

    public struct ConnectToKey
    {
        public ulong Raw
        {
            get { return ((ulong)AccountId | ((ulong)connectionType << 32) | (Key << 33)); }
            set
            {
                AccountId = (uint)(value & 0xFFFFFFFF);
                connectionType = (ConnectionType)((value >> 32) & 1);
                Key = (value >> 33);
            }
        }

        public uint AccountId;
        public ConnectionType connectionType;
        public ulong Key;
    }

    void HandleAuthContinuedSession(AuthContinuedSession authSession)
    {
        ConnectToKey key = new();
        _key = key.Raw = authSession.Key;

        _connectType = key.connectionType;
        if (_connectType != ConnectionType.Instance)
        {
            SendAuthResponseError(BattlenetRpcErrorCode.Denied);
            CloseSocket();
            return;
        }

        HandleAuthContinuedSessionCallback(authSession);
    }

    void HandleAuthContinuedSessionCallback(AuthContinuedSession authSession)
    {
        ConnectToKey key = new();
        _key = key.Raw = authSession.Key;

        _globalSession = BnetSessionTicketStorage.SessionsByKey[_key];

        uint accountId = key.AccountId;
        string login = GetSession().AccountInfo.Login;
        _sessionKey = GetSession().SessionKey;

        HmacSha256 hmac = new(_sessionKey);
        hmac.Process(BitConverter.GetBytes(authSession.Key), 8);
        hmac.Process(authSession.LocalChallenge, authSession.LocalChallenge.Length);
        hmac.Process(_serverChallenge, 16);
        hmac.Finish(ContinuedSessionSeed, 16);

        if (!hmac.Digest!.Compare(authSession.Digest))
        {
            Log.Print(LogType.Error, $"WorldSocket.HandleAuthContinuedSession: Authentication failed for account: {accountId} ('{login}') address: {GetRemoteIpAddress()}");
            CloseSocket();
            return;
        }

        HmacSha256 encryptKeyGen = new(_sessionKey);
        encryptKeyGen.Process(authSession.LocalChallenge, authSession.LocalChallenge.Length);
        encryptKeyGen.Process(_serverChallenge, 16);
        encryptKeyGen.Finish(EncryptionKeySeed, 16);

        // only first 16 bytes of the hmac are used
        Buffer.BlockCopy(encryptKeyGen.Digest!, 0, _encryptKey, 0, 16);

        SendPacket(new EnterEncryptedMode(_encryptKey, true));
    }

    public void SendConnectToInstance(ConnectToSerial serial)
    {
        IPAddress externalIp = IPAddress.Parse(Framework.Settings.ExternalAddress);
        IPEndPoint instanceAddress = new IPEndPoint(externalIp, Framework.Settings.InstancePort);
        
        _instanceConnectKey.AccountId = GetSession().AccountInfo.Id;
        _instanceConnectKey.connectionType = ConnectionType.Instance;
        _instanceConnectKey.Key = RandomHelper.URand(0, 0x7FFFFFFF);

        BnetSessionTicketStorage.AddNewSessionByKey(_instanceConnectKey.Raw, GetSession());

        ConnectTo connectTo = new();
        connectTo.Key = _instanceConnectKey.Raw;
        connectTo.Serial = serial;
        connectTo.Payload.Port = (ushort)Framework.Settings.InstancePort;
        connectTo.Con = (byte)ConnectionType.Instance;

        if (instanceAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            connectTo.Payload.Where.IPv4 = instanceAddress.Address.GetAddressBytes();
            connectTo.Payload.Where.Type = ConnectTo.AddressType.IPv4;
        }
        else
        {
            connectTo.Payload.Where.IPv6 = instanceAddress.Address.GetAddressBytes();
            connectTo.Payload.Where.Type = ConnectTo.AddressType.IPv6;
        }

        SendPacket(connectTo);
    }
    public class CharacterLoginFailed : ServerPacket
    {
        public CharacterLoginFailed(LoginFailureReason code) : base(Opcode.SMSG_CHARACTER_LOGIN_FAILED)
        {
            Code = code;
        }

        public override void Write()
        {
            _worldPacket.WriteUInt8((byte)Code);
        }

        LoginFailureReason Code;
    }
    public void AbortLogin(LoginFailureReason reason)
    {
        SendPacket(new CharacterLoginFailed(reason));

    }
    void HandleConnectToFailed(ConnectToFailed connectToFailed)
    {
        switch (connectToFailed.Serial)
        {
            case ConnectToSerial.WorldAttempt1:
                SendConnectToInstance(ConnectToSerial.WorldAttempt2);
                break;
            case ConnectToSerial.WorldAttempt2:
                SendConnectToInstance(ConnectToSerial.WorldAttempt3);
                break;
            case ConnectToSerial.WorldAttempt3:
                SendConnectToInstance(ConnectToSerial.WorldAttempt4);
                break;
            case ConnectToSerial.WorldAttempt4:
                SendConnectToInstance(ConnectToSerial.WorldAttempt5);
                break;
            case ConnectToSerial.WorldAttempt5:
            {
                Log.Print(LogType.Error, "Failed to connect 5 times to world socket, aborting login");
                AbortLogin(LoginFailureReason.NoWorld);
                break;
            }
            default:
                return;
        }
    }

    void HandleEnterEncryptedModeAck()
    {
        _worldCrypt.Initialize(_encryptKey);
        if (_connectType == ConnectionType.Realm)
        {
            //MIRASU: During a realm swap, ConnectToWorldServer can fail (e.g. stale AuthClient on the session)
            //        and tear down GetSession().WorldClient before the modern client's EnterEncryptedModeAck
            //        arrives. Without this guard we NRE on GetSession().WorldClient!.GetQueuePosition()
            //        and the client hangs on "Logging in to game server". Send a clean auth error so the
            //        client bounces back to realm select instead.
            if (GetSession().WorldClient == null || !GetSession().WorldClient!.IsConnected())
            {
                Log.Event("world.encrypted_mode_ack.no_worldclient", new
                {
                    username = GetSession().Username,
                    had_worldclient = GetSession().WorldClient != null,
                    was_connected = GetSession().WorldClient?.IsConnected() ?? false,
                });
                Log.Print(LogType.Error, "HandleEnterEncryptedModeAck: WorldClient is null or disconnected, sending auth error.");
                SendAuthResponseError(BattlenetRpcErrorCode.BadServer);
                return;
            }

            SendAuthResponse(BattlenetRpcErrorCode.Ok, GetSession().WorldClient!.GetQueuePosition());
            SendSetTimeZoneInformation();
            SendFeatureSystemStatusGlueScreen();
            SendClientCacheVersion(0);
            SendAvailableHotfixes();
            SendBnetConnectionState(1);
            GetSession().AccountDataMgr = new AccountDataManager(GetSession().Username, GetSession().RealmManager.GetRealm(_realmId)!.Name);
            GetSession().RealmSocket = this;
        }
        else
        {
            Log.Print(LogType.Server, "Client has connected to the instance server.");
            SendPacket(new ResumeComms(ConnectionType.Instance));
            GetSession().InstanceSocket = this;
        }
    }

    public void SendAuthResponseError(BattlenetRpcErrorCode code)
    {
        AuthResponse response = new();
        response.SuccessInfo = null!;
        response.WaitInfo = null!;
        response.Result = code;
        SendPacket(response);
    }

    public void SendAuthResponse(BattlenetRpcErrorCode code, uint queuePos = 0)
    {
        AuthResponse response = new();
        response.Result = code;

        if (code == BattlenetRpcErrorCode.Ok)
        {
            response.SuccessInfo = new AuthResponse.AuthSuccessInfo();
            response.SuccessInfo.ActiveExpansionLevel = (byte)(LegacyVersion.ExpansionVersion - 1);
            response.SuccessInfo.AccountExpansionLevel = (byte)0;
            response.SuccessInfo.VirtualRealmAddress = _realmId.GetAddress();
            response.SuccessInfo.Time = (uint)Time.UnixTime;

            var realm = GetSession().RealmManager.GetRealm(_realmId)!;

            // Send current home realm. Also there is no need to send it later in realm queries.
            response.SuccessInfo!.VirtualRealms.Add(new VirtualRealmInfo(realm.Id.GetAddress(), true, false, realm.Name, realm.NormalizedName));

            List<RaceClassAvailability> availableRaces = new List<RaceClassAvailability>();
            RaceClassAvailability race = new RaceClassAvailability();

            race.RaceID = 1;
            race.Classes.Add(new ClassAvailability(1, 0, 0));
            race.Classes.Add(new ClassAvailability(2, 0, 0));
            race.Classes.Add(new ClassAvailability(4, 0, 0));
            race.Classes.Add(new ClassAvailability(5, 0, 0));
            race.Classes.Add(new ClassAvailability(8, 0, 0));
            race.Classes.Add(new ClassAvailability(9, 0, 0));
            availableRaces.Add(race);

            race = new RaceClassAvailability();
            race.RaceID = 2;
            race.Classes.Add(new ClassAvailability(1, 0, 0));
            race.Classes.Add(new ClassAvailability(3, 0, 0));
            race.Classes.Add(new ClassAvailability(4, 0, 0));
            race.Classes.Add(new ClassAvailability(7, 0, 0));
            race.Classes.Add(new ClassAvailability(9, 0, 0));
            availableRaces.Add(race);

            race = new RaceClassAvailability();
            race.RaceID = 3;
            race.Classes.Add(new ClassAvailability(1, 0, 0));
            race.Classes.Add(new ClassAvailability(2, 0, 0));
            race.Classes.Add(new ClassAvailability(3, 0, 0));
            race.Classes.Add(new ClassAvailability(5, 0, 0));
            race.Classes.Add(new ClassAvailability(4, 0, 0));
            availableRaces.Add(race);

            race = new RaceClassAvailability();
            race.RaceID = 4;
            race.Classes.Add(new ClassAvailability(1, 0, 0));
            race.Classes.Add(new ClassAvailability(3, 0, 0));
            race.Classes.Add(new ClassAvailability(4, 0, 0));
            race.Classes.Add(new ClassAvailability(5, 0, 0));
            race.Classes.Add(new ClassAvailability(11, 0, 0));
            availableRaces.Add(race);

            race = new RaceClassAvailability();
            race.RaceID = 5;
            race.Classes.Add(new ClassAvailability(1, 0, 0));
            race.Classes.Add(new ClassAvailability(4, 0, 0));
            race.Classes.Add(new ClassAvailability(5, 0, 0));
            race.Classes.Add(new ClassAvailability(8, 0, 0));
            race.Classes.Add(new ClassAvailability(9, 0, 0));
            availableRaces.Add(race);

            race = new RaceClassAvailability();
            race.RaceID = 6;
            race.Classes.Add(new ClassAvailability(1, 0, 0));
            race.Classes.Add(new ClassAvailability(3, 0, 0));
            race.Classes.Add(new ClassAvailability(7, 0, 0));
            race.Classes.Add(new ClassAvailability(11, 0, 0));
            availableRaces.Add(race);

            race = new RaceClassAvailability();
            race.RaceID = 7;
            race.Classes.Add(new ClassAvailability(1, 0, 0));
            race.Classes.Add(new ClassAvailability(4, 0, 0));
            race.Classes.Add(new ClassAvailability(8, 0, 0));
            race.Classes.Add(new ClassAvailability(9, 0, 0));
            availableRaces.Add(race);

            race = new RaceClassAvailability();
            race.RaceID = 8;
            race.Classes.Add(new ClassAvailability(1, 0, 0));
            race.Classes.Add(new ClassAvailability(4, 0, 0));
            race.Classes.Add(new ClassAvailability(3, 0, 0));
            race.Classes.Add(new ClassAvailability(5, 0, 0));
            race.Classes.Add(new ClassAvailability(7, 0, 0));
            race.Classes.Add(new ClassAvailability(8, 0, 0));
            availableRaces.Add(race);

            if (ModernVersion.ExpansionVersion >= 2 &&
                LegacyVersion.ExpansionVersion >= 2)
            {
                race = new RaceClassAvailability();
                race.RaceID = 10;
                race.Classes.Add(new ClassAvailability(3, 0, 0));
                race.Classes.Add(new ClassAvailability(4, 0, 0));
                race.Classes.Add(new ClassAvailability(5, 0, 0));
                race.Classes.Add(new ClassAvailability(8, 0, 0));
                race.Classes.Add(new ClassAvailability(9, 0, 0));
                race.Classes.Add(new ClassAvailability(2, 0, 0));
                availableRaces.Add(race);

                race = new RaceClassAvailability();
                race.RaceID = 11;
                race.Classes.Add(new ClassAvailability(1, 0, 0));
                race.Classes.Add(new ClassAvailability(2, 0, 0));
                race.Classes.Add(new ClassAvailability(3, 0, 0));
                race.Classes.Add(new ClassAvailability(5, 0, 0));
                race.Classes.Add(new ClassAvailability(8, 0, 0));
                race.Classes.Add(new ClassAvailability(7, 0, 0));
                availableRaces.Add(race);
            }

            response.SuccessInfo.AvailableClasses = availableRaces;
        }

        if (queuePos != 0)
        {
            response.WaitInfo = new AuthWaitInfo();
            response.WaitInfo.WaitCount = queuePos;
        }

        Log.Event("auth.response_sent", new
        {
            result = code.ToString(),
            queue_position = queuePos,
            has_wait_info = response.WaitInfo != null,
        });
        SendPacket(response);
    }

    public void SendAuthWaitQue(uint position)
    {
        if (position != 0)
        {
            WaitQueueUpdate waitQueueUpdate = new();
            waitQueueUpdate.WaitInfo.WaitCount = position;
            waitQueueUpdate.WaitInfo.WaitTime = 0;
            waitQueueUpdate.WaitInfo.HasFCM = false;
            Log.Event("auth.queue.update_sent", new { position = position });
            SendPacket(waitQueueUpdate);
        }
        else
        {
            Log.Event("auth.queue.finish_sent", new { });
            SendPacket(new WaitQueueFinish());
        }
    }

    public void SendSetTimeZoneInformation()
    {
        // @todo: replace dummy values
        SetTimeZoneInformation packet = new();
        packet.ServerTimeTZ = "Europe/Paris";
        packet.GameTimeTZ = "Europe/Paris";

        SendPacket(packet);//enabled it
    }

    public void SendFeatureSystemStatusGlueScreen()
    {
        FeatureSystemStatusGlueScreen features = new();
        features.BpayStoreAvailable = false;
        features.BpayStoreDisabledByParentalControls = false;
        features.CharUndeleteEnabled = false;
        features.BpayStoreEnabled = false;
        features.MaxCharactersPerRealm = 10;
        features.MinimumExpansionLevel = 5;
        features.MaximumExpansionLevel = 8;
        features.Unk14 = true;

        var europaTicketConfig = new EuropaTicketConfig();
        europaTicketConfig.ThrottleState.MaxTries = 10;
        europaTicketConfig.ThrottleState.PerMilliseconds = 60000;
        europaTicketConfig.ThrottleState.TryCount = 1;
        europaTicketConfig.ThrottleState.LastResetTimeBeforeNow = 111111;
        europaTicketConfig.TicketsEnabled = true;
        europaTicketConfig.BugsEnabled = true;
        europaTicketConfig.ComplaintsEnabled = true;
        europaTicketConfig.SuggestionsEnabled = true;

        features.EuropaTicketSystemStatus = europaTicketConfig;

        SendPacket(features);
    }

    public void SendFeatureSystemStatus()
    {
        FeatureSystemStatus features = new();
        features.ComplaintStatus = 2;
        features.ScrollOfResurrectionRequestsRemaining = 1;
        features.ScrollOfResurrectionMaxRequestsPerDay = 1;
        features.CfgRealmID = 1;
        features.CfgRealmRecID = 1;
        features.TwitterPostThrottleLimit = 60;
        features.TwitterPostThrottleCooldown = 20;
        features.TokenPollTimeSeconds = 300;
        features.KioskSessionMinutes = 30;
        features.BpayStoreProductDeliveryDelay = 180;
        features.HiddenUIClubsPresenceUpdateTimer = 60000;
        features.VoiceEnabled = false;
        features.BrowserEnabled = false;

        features.EuropaTicketSystemStatus = new EuropaTicketConfig();
        features.EuropaTicketSystemStatus.ThrottleState.MaxTries = 10;
        features.EuropaTicketSystemStatus.ThrottleState.PerMilliseconds = 60000;
        features.EuropaTicketSystemStatus.ThrottleState.TryCount = 1;
        features.EuropaTicketSystemStatus.ThrottleState.LastResetTimeBeforeNow = 111111;

        features.TutorialsEnabled = true;
        features.Unk67 = true;
        features.QuestSessionEnabled = true;
        features.BattlegroundsEnabled = true;

        features.QuickJoinConfig.ToastDuration = 7;
        features.QuickJoinConfig.DelayDuration = 10;
        features.QuickJoinConfig.QueueMultiplier = 1;
        features.QuickJoinConfig.PlayerMultiplier = 1;
        features.QuickJoinConfig.PlayerFriendValue = 5;
        features.QuickJoinConfig.PlayerGuildValue = 1;
        features.QuickJoinConfig.ThrottleDecayTime = 60;
        features.QuickJoinConfig.ThrottlePrioritySpike = 20;
        features.QuickJoinConfig.ThrottlePvPPriorityNormal = 50;
        features.QuickJoinConfig.ThrottlePvPPriorityLow = 1;
        features.QuickJoinConfig.ThrottlePvPHonorThreshold = 10;
        features.QuickJoinConfig.ThrottleLfgListPriorityDefault = 50;
        features.QuickJoinConfig.ThrottleLfgListPriorityAbove = 100;
        features.QuickJoinConfig.ThrottleLfgListPriorityBelow = 50;
        features.QuickJoinConfig.ThrottleLfgListIlvlScalingAbove = 1;
        features.QuickJoinConfig.ThrottleLfgListIlvlScalingBelow = 1;
        features.QuickJoinConfig.ThrottleRfPriorityAbove = 100;
        features.QuickJoinConfig.ThrottleRfIlvlScalingAbove = 1;
        features.QuickJoinConfig.ThrottleDfMaxItemLevel = 850;
        features.QuickJoinConfig.ThrottleDfBestPriority = 80;

        features.Squelch.IsSquelched = false;
        features.Squelch.BnetAccountGuid = WowGuid128.Create(HighGuidType703.BNetAccount, GetSession().AccountInfo.Id);
        features.Squelch.GuildGuid = WowGuid128.Empty;

        features.EuropaTicketSystemStatus.TicketsEnabled = true;
        features.EuropaTicketSystemStatus.BugsEnabled = true;
        features.EuropaTicketSystemStatus.ComplaintsEnabled = true;
        features.EuropaTicketSystemStatus.SuggestionsEnabled = true;

        features.EuropaTicketSystemStatus.ThrottleState.MaxTries = 10;
        features.EuropaTicketSystemStatus.ThrottleState.PerMilliseconds = 60000;
        features.EuropaTicketSystemStatus.ThrottleState.TryCount = 1;
        features.EuropaTicketSystemStatus.ThrottleState.LastResetTimeBeforeNow = 10627480;
        SendPacket(features);
    }

    public void SendSeasonInfo()
    {
        SeasonInfo seasonInfo = new();
        if (LegacyVersion.ExpansionVersion > 1 &&
            ModernVersion.ExpansionVersion > 1)
        {
            seasonInfo.CurrentSeason = 2;
            seasonInfo.PreviousSeason = 1;
        }
        SendPacket(seasonInfo);
    }

    public void SendMotd()
    {
        MOTD motd = new();
        SendPacket(motd);
    }

    public void SendClientCacheVersion(uint version)
    {
        ClientCacheVersion cache = new();
        cache.CacheVersion = version;
        SendPacket(cache);
    }

    public void SendAvailableHotfixes()
    {
        AvailableHotfixes hotfixes = new AvailableHotfixes();
        hotfixes.VirtualRealmAddress = GetSession().RealmId.GetAddress();
        SendPacket(hotfixes);
    }

    public void SendBnetConnectionState(byte state)
    {
        ConnectionStatus bnetConnected = new();
        bnetConnected.State = state;
        SendPacket(bnetConnected);
    }

    public void SendServerTimeOffset()
    {
        ServerTimeOffset response = new();
        response.Time = Time.UnixTime;
        SendPacket(response);
    }

    void HandleQueryRealmName(WorldPacket packet)
    {
        uint realmAddress = packet.ReadUInt32();
        var realm = GetSession().RealmManager.GetRealm(new Framework.Realm.RealmId(realmAddress));

        RealmQueryResponse response = new();
        response.VirtualRealmAddress = realmAddress;
        if (realm != null)
        {
            response.LookupState = 0; // success
            response.NameInfo = new VirtualRealmNameInfo(
                realmAddress == GetSession().RealmId.GetAddress(),
                false,
                realm.Name,
                realm.NormalizedName);
        }
        else
        {
            response.LookupState = 1; // failure
            response.NameInfo = new VirtualRealmNameInfo(false, false, "", "");
        }
        SendPacket(response);
    }

    void HandlePing(Ping ping)
    {
        SendPacket(new Pong(ping.Serial));
    }

    public void SendAccountDataTimes()
    {
        System.Diagnostics.Trace.Assert(_connectType == ConnectionType.Realm);

        WowGuid128 guid = GetSession().GameState.CurrentPlayerGuid;
        GetSession().AccountDataMgr.LoadAllData(guid);

        // #584: with the NameplateMaxDistance key set, this character's stored settings get the
        // nameplate distance line and a newer time before the times below are reported.
        bool neverEnteredWorld = GetSession().GameState.CurrentPlayerInfo is { FirstLogin: true } current && current.CharacterGuid == guid;
        PerCharacterConfigCache.ApplyNameplateMaxDistance(GetSession().AccountDataMgr, guid, Framework.Settings.NameplateMaxDistance, Time.UnixTime, neverEnteredWorld);

        AccountDataTimes accountData = new AccountDataTimes();
        accountData.PlayerGuid = guid;
        accountData.ServerTime = Time.UnixTime;

        int count = ModernVersion.GetAccountDataCount();
        accountData.AccountTimes = new long[count];
        for (int i = 0; i < count; i++)
            accountData.AccountTimes[i] = GetSession().AccountDataMgr.Data[i] != null ? GetSession().AccountDataMgr.Data[i].Timestamp : 0;

        SendPacket(accountData);
    }

    public void SendRpcMessage(uint serviceId, OriginalHash service, uint methodId, uint token, BattlenetRpcErrorCode status, IMessage? message)
    {
        var methodInfo = new MethodCall();
        methodInfo.SetServiceHash((uint)service);
        methodInfo.SetMethodId(methodId);
        methodInfo.Token = token;
        methodInfo.ObjectId = serviceId;

        byte[] bytes = message == null ? Array.Empty<byte>() : message.ToByteArray();
        BattlenetResponse response = new()
        {
            Method = methodInfo,
            Status = status,
            Data   = new ByteBuffer(bytes),
        };

        SendPacket(response);
    }

    public IPEndPoint GetRemoteIpEndPoint()
    {
        return GetRemoteIpAddress()!;
    }

    public void InitializePacketHandlers()
    {
        foreach (var methodInfo in typeof(WorldSocket).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic))
        {
            foreach (var msgAttr in methodInfo.GetCustomAttributes<PacketHandlerAttribute>())
            {
                if (msgAttr == null)
                    continue;

                if (msgAttr.Opcode == Opcode.MSG_NULL_ACTION)
                    continue;

                if (_clientPacketTable.ContainsKey(msgAttr.Opcode))
                {
                    Log.Print(LogType.Error, $"Tried to override OpcodeHandler of {_clientPacketTable[msgAttr.Opcode].ToString()} with {methodInfo.Name} (Opcode {msgAttr.Opcode})");
                    continue;
                }

                var parameters = methodInfo.GetParameters();
                if (parameters.Length == 0)
                {
                    Log.Print(LogType.Error, $"Method: {methodInfo.Name} Has no paramters");
                    continue;
                }

                if (parameters[0].ParameterType.BaseType != typeof(ClientPacket))
                {
                    Log.Print(LogType.Error, $"Method: {methodInfo.Name} has wrong BaseType");
                    continue;
                }

                _clientPacketTable[msgAttr.Opcode] = new PacketHandler(methodInfo, parameters[0].ParameterType);
            }
        }

        // JimsProxy: report handler count for c2s dispatch
        Log.Event("handlers.registered.c2s", new
        {
            count = _clientPacketTable.Count,
        });
    }

    public class PacketHandler
    {
        public PacketHandler(MethodInfo info, Type type)
        {
            methodCaller = (Action<WorldSocket, ClientPacket>)GetType().GetMethod("CreateDelegate", BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(type).Invoke(null, new object[] { info })!;
            packetType = type;
        }

        public void Invoke(WorldSocket session, WorldPacket packet)
        {
            if (packetType == null)
                return;

            using var clientPacket = (ClientPacket)Activator.CreateInstance(packetType, packet)!;
            clientPacket.LogPacket(ref session.GetSession().ModernSniff);
            clientPacket.Read();
            methodCaller(session, clientPacket);
        }

        static Action<WorldSocket, ClientPacket> CreateDelegate<P1>(MethodInfo method) where P1 : ClientPacket
        {
            // create first delegate. It is not fine because its 
            // signature contains unknown types T and P1
            Action<WorldSocket, P1> d = (Action<WorldSocket, P1>)method.CreateDelegate(typeof(Action<WorldSocket, P1>));
            // create another delegate having necessary signature. 
            // It encapsulates first delegate with a closure
            return delegate (WorldSocket target, ClientPacket p) { d(target, (P1)p); };
        }

        Action<WorldSocket, ClientPacket> methodCaller = null!;
        Type packetType;
    }
}

enum ReadDataHandlerResult
{
    Ok = 0,
    Error = 1
}
