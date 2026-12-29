using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using HermesProxy.Auth;
using Xunit;

namespace HermesProxy.Tests.Auth;

/// <summary>
/// <see cref="LegacySrp6"/>, the proxy's half of the 1.12 login, against the server's half as
/// vmangos computes it, written from its source (src/shared/Crypto/Authentication/SRP6.cpp and
/// BigNumber.cpp, read 2026-12-28):
///
/// the full-width server is vmangos since its commit ceda147ab (2026-11-03), which hashes A, B and
/// the salt on 32 bytes and K on 40 as the 1.12 client does, and leaves out zero bytes at the low
/// end of S;
///
/// the trimming server is vmangos before that commit, which hashes each number without the zero
/// bytes at its top and uses all 32 bytes of S.
///
/// Everything here is drawn from seeded generators, so a run never differs from the last one.
/// </summary>
public class LegacySrp6Tests
{
    private const int Logins = 3000;
    private const string User = "TESTER";

    // The modulus every 1.12 login server uses, as little-endian bytes, and the generator 7.
    private static readonly byte[] Modulus = Convert.FromHexString("B79B3E2A87823CAB8F5EBFBF8EB10108535006298B5BADBD5B53E1895E644B89");
    private static readonly byte[] Generator = [7];
    private static readonly byte[] PasswordHash = SHA1.HashData(Encoding.ASCII.GetBytes(User + ":SECRET"));
    private static readonly BigInteger N = Int(Modulus);
    private static readonly BigInteger G = 7;

    private static BigInteger Int(ReadOnlySpan<byte> littleEndian) => new(littleEndian, isUnsigned: true);

    // BigNumber::AsByteArray(length): little-endian, zero bytes added at the top.
    private static byte[] Fixed(BigInteger value, int length)
    {
        byte[] bytes = new byte[length];
        Assert.True(value.TryWriteBytes(bytes, out _, isUnsigned: true));
        return bytes;
    }

    // BigNumber::AsByteArray(): little-endian without the zero bytes at the top.
    private static byte[] Trimmed(BigInteger value) => value.ToByteArray(isUnsigned: true);

    private static byte[] Sha(params byte[][] parts) => SHA1.HashData(parts.SelectMany(part => part).ToArray());

    private static byte[] UserHash() => Sha(Encoding.ASCII.GetBytes(User));

    // SHA1(N) xor SHA1(g), which both versions of the server hash as a number.
    private static byte[] GroupHash() => Sha(Modulus).Zip(Sha(Generator), (n, g) => (byte)(n ^ g)).ToArray();

    // SHA1 of the even bytes and SHA1 of the odd bytes, interleaved into 40 bytes.
    private static byte[] Interleave(ReadOnlySpan<byte> s)
    {
        byte[] even = new byte[s.Length / 2];
        byte[] odd = new byte[s.Length / 2];
        for (int i = 0; i < even.Length; i++)
        {
            even[i] = s[i * 2];
            odd[i] = s[i * 2 + 1];
        }

        byte[] evenHash = SHA1.HashData(even);
        byte[] oddHash = SHA1.HashData(odd);
        byte[] key = new byte[40];
        for (int i = 0; i < 20; i++)
        {
            key[i * 2] = evenHash[i];
            key[i * 2 + 1] = oddHash[i];
        }
        return key;
    }

    private static byte[] Bytes(Random random, int count)
    {
        byte[] bytes = new byte[count];
        random.NextBytes(bytes);
        return bytes;
    }

    private sealed record Server(byte[] Salt, BigInteger Verifier, BigInteger Secret, byte[] PublicKey);

    // An account's salt and verifier and one challenge. A salt with a zero top byte is not drawn: a
    // trimming server hashes such a salt a byte short, so no client could log that account in.
    private static Server NewServer(Random random, bool zeroTopByteInTheKey = false)
    {
        while (true)
        {
            byte[] salt = Bytes(random, 32);
            if (salt[^1] == 0)
                continue;

            BigInteger verifier = BigInteger.ModPow(G, Int(Sha(salt, PasswordHash)), N);
            BigInteger secret = Int(Bytes(random, 19));
            byte[] publicKey = Fixed((3 * verifier + BigInteger.ModPow(G, secret, N)) % N, 32);

            if (LegacySrp6.IsUnambiguous(publicKey) != zeroTopByteInTheKey)
                return new Server(salt, verifier, secret, publicKey);
        }
    }

    private static BigInteger SharedSecret(Server server, BigInteger a, BigInteger u) =>
        BigInteger.ModPow(a * BigInteger.ModPow(server.Verifier, u, N) % N, server.Secret, N);

    /// <param name="Waits">The proof packet was a byte short, so the server waits for the rest.</param>
    /// <param name="Accepts">The proof matched.</param>
    /// <param name="Evidence">M2, what the server answers with.</param>
    /// <param name="SessionKey">K as 40 bytes.</param>
    private sealed record Verdict(bool Waits, bool Accepts, byte[] Evidence, byte[] SessionKey);

    private static readonly Verdict WaitsForTheRest = new(true, false, [], []);

    // vmangos since 2026-11-03.
    private static Verdict FullWidthServer(Server server, byte[] aSent, byte[] m1Sent)
    {
        if (aSent.Length != 32)
            return WaitsForTheRest;

        BigInteger u = Int(Sha(aSent, server.PublicKey));
        byte[] s = Fixed(SharedSecret(server, Int(aSent), u), 32);

        int skip = s.TakeWhile(value => value == 0).Count();
        if ((s.Length - skip) % 2 != 0)
            skip++;
        byte[] key = Interleave(s.AsSpan(skip));

        byte[] m1 = Sha(Trimmed(Int(GroupHash())), UserHash(), server.Salt, aSent, server.PublicKey, key);
        return new Verdict(false, m1.SequenceEqual(m1Sent), Sha(aSent, m1, key), key);
    }

    // vmangos before 2026-11-03.
    private static Verdict TrimmingServer(Server server, byte[] aSent, byte[] m1Sent)
    {
        if (aSent.Length != 32)
            return WaitsForTheRest;

        BigInteger a = Int(aSent);
        BigInteger b = Int(server.PublicKey);
        BigInteger u = Int(Sha(Trimmed(a), Trimmed(b)));
        BigInteger key = Int(Interleave(Fixed(SharedSecret(server, a, u), 32)));

        byte[] m1 = Sha(Trimmed(Int(GroupHash())), UserHash(), Trimmed(Int(server.Salt)), Trimmed(a), Trimmed(b), Trimmed(key));
        return new Verdict(false, m1.SequenceEqual(m1Sent), Sha(Trimmed(a), Trimmed(Int(m1)), Trimmed(key)), Fixed(key, 40));
    }

    /// <summary>
    /// What the proxy computed for one secret before this class existed, kept here to show what
    /// each thrown-away draw used to lead to. A, B and K hashed trimmed, a short S padded at the
    /// low end, A sent trimmed.
    /// </summary>
    private sealed record Before(byte[] ASent, byte[] S, byte[] Key, byte[] ClientEvidence, byte[] ServerEvidence);

    private static Before WhatTheProxyComputedBefore(Server server, byte[] secret)
    {
        BigInteger a = Int(secret);
        BigInteger b = Int(server.PublicKey);
        BigInteger x = Int(Sha(server.Salt, PasswordHash));

        byte[] aSent = Trimmed(BigInteger.ModPow(G, a, N));
        byte[] bHashed = Trimmed(b);
        BigInteger u = Int(Sha(aSent, bHashed));
        BigInteger s = BigInteger.ModPow((b + 3 * (N - BigInteger.ModPow(G, x, N))) % N, a + u * x, N);

        byte[] sTrimmed = Trimmed(s);
        byte[] sData = sTrimmed;
        if (sData.Length < 32)
        {
            sData = new byte[32];
            Buffer.BlockCopy(sTrimmed, 0, sData, 32 - sTrimmed.Length, sTrimmed.Length);
        }

        byte[] key = Interleave(sData);
        byte[] m1 = Sha(GroupHash(), UserHash(), server.Salt, aSent, bHashed, Trimmed(Int(key)));
        return new Before(aSent, sTrimmed, key, m1, Sha(aSent, m1, key));
    }

    private enum Flaw { None, PublicKeyTop, SharedSecretTop, SharedSecretLow, SessionKeyTop, ProofTop }

    // Which zero bytes one secret leads to. Only draws with at most one flaw are used.
    private static Flaw? FlawOf(Server server, byte[] secret)
    {
        Before before = WhatTheProxyComputedBefore(server, secret);
        var flaws = new List<Flaw>();
        if (before.ASent.Length != 32) flaws.Add(Flaw.PublicKeyTop);
        if (before.S.Length != 32) flaws.Add(Flaw.SharedSecretTop);
        if (before.S[0] == 0) flaws.Add(Flaw.SharedSecretLow);
        if (before.Key[^1] == 0) flaws.Add(Flaw.SessionKeyTop);
        if (before.ClientEvidence[^1] == 0) flaws.Add(Flaw.ProofTop);
        return flaws.Count switch { 0 => Flaw.None, 1 => flaws[0], _ => null };
    }

    private static byte[] SecretWith(Server server, Flaw flaw, Random random)
    {
        for (int i = 0; i < 200_000; i++)
        {
            byte[] secret = Bytes(random, LegacySrp6.SecretSize);
            if (FlawOf(server, secret) == flaw)
                return secret;
        }
        throw new InvalidOperationException($"no secret with {flaw} in 200,000 draws");
    }

    private static LegacySrp6.Proof? Prove(Server server, Func<byte[]> drawSecret) =>
        LegacySrp6.Compute(User, PasswordHash, server.PublicKey, Generator, Modulus, server.Salt, drawSecret);

    [Fact]
    public void ManyLogins_BothServersAcceptEveryOne()
    {
        var random = new Random(20261228);
        int draws = 0;

        for (int i = 0; i < Logins; i++)
        {
            Server server = NewServer(random);
            LegacySrp6.Proof proof = Prove(server, () => { draws++; return Bytes(random, LegacySrp6.SecretSize); })!;

            Assert.Equal(32, proof.PublicKey.Length);
            Assert.NotEqual(0, proof.PublicKey[^1]);
            Assert.Equal(20, proof.ClientEvidence.Length);
            Assert.NotEqual(0, proof.ClientEvidence[^1]);
            Assert.Equal(40, proof.SessionKey.Length);
            Assert.NotEqual(0, proof.SessionKey[^1]);

            foreach (Verdict verdict in new[] { FullWidthServer(server, proof.PublicKey, proof.ClientEvidence), TrimmingServer(server, proof.PublicKey, proof.ClientEvidence) })
            {
                Assert.False(verdict.Waits);
                Assert.True(verdict.Accepts);
                Assert.Equal(verdict.Evidence, proof.ServerEvidence);
                Assert.Equal(verdict.SessionKey, proof.SessionKey);
            }
        }

        // About one draw in fifty is thrown away (five places, one chance in 256 each).
        int thrownAway = draws - Logins;
        Assert.InRange(thrownAway, Logins / 100, Logins / 25);
    }

    // The overload the proxy calls, which draws from the system's random numbers.
    [Fact]
    public void ALogin_WithItsOwnRandomSecret_IsAcceptedByBothServers()
    {
        Server server = NewServer(new Random(7));

        LegacySrp6.Proof proof = LegacySrp6.Compute(User, PasswordHash, server.PublicKey, Generator, Modulus, server.Salt)!;

        Assert.True(FullWidthServer(server, proof.PublicKey, proof.ClientEvidence).Accepts);
        Assert.True(TrimmingServer(server, proof.PublicKey, proof.ClientEvidence).Accepts);
    }

    [Fact]
    public void EachFlawedDraw_IsThrownAway_AndTheNextOneGivesWhatTheProxyComputedBefore()
    {
        var random = new Random(604);
        Server server = NewServer(random);
        var secrets = new Queue<byte[]>(new[]
        {
            SecretWith(server, Flaw.PublicKeyTop, random),
            SecretWith(server, Flaw.SharedSecretTop, random),
            SecretWith(server, Flaw.SharedSecretLow, random),
            SecretWith(server, Flaw.SessionKeyTop, random),
            SecretWith(server, Flaw.ProofTop, random),
        });
        byte[] sound = SecretWith(server, Flaw.None, random);
        secrets.Enqueue(sound);

        LegacySrp6.Proof proof = Prove(server, secrets.Dequeue)!;

        Assert.Empty(secrets);
        Before before = WhatTheProxyComputedBefore(server, sound);
        Assert.Equal(before.ASent, proof.PublicKey);
        Assert.Equal(before.ClientEvidence, proof.ClientEvidence);
        Assert.Equal(before.ServerEvidence, proof.ServerEvidence);
        Assert.Equal(before.Key, proof.SessionKey);
    }

    // Why each of the five is thrown away: what the same draw led to before.
    [Fact]
    public void Before_APublicKeyWithAZeroTopByte_LeftTheProofPacketAByteShort()
    {
        var random = new Random(1);
        Server server = NewServer(random);

        Before before = WhatTheProxyComputedBefore(server, SecretWith(server, Flaw.PublicKeyTop, random));

        Assert.Equal(31, before.ASent.Length);
        Assert.True(FullWidthServer(server, before.ASent, before.ClientEvidence).Waits);
        Assert.True(TrimmingServer(server, before.ASent, before.ClientEvidence).Waits);
    }

    [Fact]
    public void Before_ASharedSecretWithAZeroTopByte_WasRefusedByBothServers()
    {
        var random = new Random(2);
        Server server = NewServer(random);

        Before before = WhatTheProxyComputedBefore(server, SecretWith(server, Flaw.SharedSecretTop, random));

        Assert.False(FullWidthServer(server, before.ASent, before.ClientEvidence).Accepts);
        Assert.False(TrimmingServer(server, before.ASent, before.ClientEvidence).Accepts);
    }

    [Fact]
    public void Before_ASharedSecretWithAZeroLowByte_WasRefusedByTheFullWidthServer()
    {
        var random = new Random(3);
        Server server = NewServer(random);

        Before before = WhatTheProxyComputedBefore(server, SecretWith(server, Flaw.SharedSecretLow, random));

        Assert.False(FullWidthServer(server, before.ASent, before.ClientEvidence).Accepts);
        Verdict trimming = TrimmingServer(server, before.ASent, before.ClientEvidence);
        Assert.True(trimming.Accepts);
        Assert.Equal(trimming.Evidence, before.ServerEvidence);
    }

    // The trimming server accepted the proof, but answered with evidence the proxy did not expect,
    // so the proxy called the login failed.
    [Fact]
    public void Before_ASessionKeyWithAZeroTopByte_FailedOnBothServers()
    {
        var random = new Random(4);
        Server server = NewServer(random);

        Before before = WhatTheProxyComputedBefore(server, SecretWith(server, Flaw.SessionKeyTop, random));

        Assert.False(FullWidthServer(server, before.ASent, before.ClientEvidence).Accepts);
        Verdict trimming = TrimmingServer(server, before.ASent, before.ClientEvidence);
        Assert.True(trimming.Accepts);
        Assert.NotEqual(trimming.Evidence, before.ServerEvidence);
    }

    [Fact]
    public void Before_AProofWithAZeroTopByte_FailedOnTheTrimmingServer()
    {
        var random = new Random(5);
        Server server = NewServer(random);

        Before before = WhatTheProxyComputedBefore(server, SecretWith(server, Flaw.ProofTop, random));

        Verdict fullWidth = FullWidthServer(server, before.ASent, before.ClientEvidence);
        Assert.True(fullWidth.Accepts);
        Assert.Equal(fullWidth.Evidence, before.ServerEvidence);
        Verdict trimming = TrimmingServer(server, before.ASent, before.ClientEvidence);
        Assert.True(trimming.Accepts);
        Assert.NotEqual(trimming.Evidence, before.ServerEvidence);
    }

    // Not changed here: the server's own key with a zero top byte is hashed trimmed, as before.
    // The trimming server accepts that, the full-width server refuses it.
    [Fact]
    public void AServerKeyWithAZeroTopByte_IsStillHashedTrimmed()
    {
        var random = new Random(6);
        Server server = NewServer(random, zeroTopByteInTheKey: true);
        Assert.False(LegacySrp6.IsUnambiguous(server.PublicKey));

        LegacySrp6.Proof proof = Prove(server, () => Bytes(random, LegacySrp6.SecretSize))!;

        Verdict trimming = TrimmingServer(server, proof.PublicKey, proof.ClientEvidence);
        Assert.True(trimming.Accepts);
        Assert.Equal(trimming.Evidence, proof.ServerEvidence);
        Assert.False(FullWidthServer(server, proof.PublicKey, proof.ClientEvidence).Accepts);
    }

    // B = 3v makes the base of S zero, so S is zero whatever the client picks.
    [Fact]
    public void AServerKeyThatLeavesTheSharedSecretZero_GivesNoProof()
    {
        byte[] salt = new byte[32];
        salt[^1] = 1;
        BigInteger verifier = BigInteger.ModPow(G, Int(Sha(salt, PasswordHash)), N);
        byte[] publicKey = Fixed(3 * verifier % N, 32);
        int draws = 0;
        var random = new Random(8);

        LegacySrp6.Proof? proof = LegacySrp6.Compute(User, PasswordHash, publicKey, Generator, Modulus, salt,
            () => { draws++; return Bytes(random, LegacySrp6.SecretSize); });

        Assert.Null(proof);
        Assert.Equal(LegacySrp6.MaxDraws, draws);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0x80, true)]
    [InlineData(0, false)]
    public void IsUnambiguous_GoesByTheTopByte(byte topByte, bool expected)
    {
        byte[] publicKey = new byte[32];
        publicKey[0] = 1;
        publicKey[^1] = topByte;

        Assert.Equal(expected, LegacySrp6.IsUnambiguous(publicKey));
    }
}
