using System;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Framework;

namespace HermesProxy.Auth;

/// <summary>
/// The client's half of the 1.12 login (SRP6) that the proxy performs against the login server.
/// </summary>
/// <remarks>
/// JimsProxy: the redraw is ported from Xian55/HermesProxy (b8b1aae0, 2026-10-31).
///
/// Login servers do not agree on the bytes of these numbers. One kind hashes them at full width,
/// as the 1.12 client does, and skips zero bytes at the low end of S: vmangos since 2026-11-03
/// (its commit ceda147ab). The other kind trims zero bytes off the top and keeps all of S: vmangos
/// before that date. A value with a zero byte at the wrong end is therefore right for one kind
/// only. The proxy also padded a short S at the wrong end, and sent a public key A with a zero top
/// byte trimmed, which leaves the proof packet one byte short and the server waiting. About one
/// draw in fifty has such a value. Depending on the value and the kind of server, the login then
/// failed with the right password: refused, left waiting until the handshake timed out, or
/// accepted by the server and then called failed by the proxy.
///
/// All but one of these values follow from a secret the client picks. <see cref="Compute"/> picks
/// again until A, S, the session key and the proof read the same to both kinds, so the proxy does
/// not need to know which kind it is talking to. For every other draw the result is what the
/// proxy computed before.
///
/// The server's public key B is not ours to pick. A B with a zero top byte is hashed trimmed, as
/// the proxy always has: right for the trimming kind, refused by the full-width kind (one login
/// in 256 there). <see cref="IsUnambiguous"/> tells such a B apart. What to do about it is left to
/// a change of its own.
/// </remarks>
internal static class LegacySrp6
{
    private const int PublicKeySize = 32;
    internal const int SecretSize = 19;

    // One draw in about fifty is thrown away. Running out means the server sent a public key that
    // leaves S zero whatever the client picks.
    internal const int MaxDraws = 64;

    private static readonly BigInteger Multiplier = new(3);

    /// <param name="PublicKey">A, 32 bytes, for the proof packet.</param>
    /// <param name="ClientEvidence">M1, 20 bytes, for the proof packet.</param>
    /// <param name="ServerEvidence">M2, what the server has to answer with.</param>
    /// <param name="SessionKey">K, 40 bytes.</param>
    internal sealed record Proof(byte[] PublicKey, byte[] ClientEvidence, byte[] ServerEvidence, byte[] SessionKey);

    /// <summary>Whether both kinds of server hash this B alike: its top byte is not zero.</summary>
    public static bool IsUnambiguous(ReadOnlySpan<byte> serverPublicKey) => serverPublicKey[^1] != 0;

    /// <summary>The proof for this challenge, or null if the server's values allow none.</summary>
    public static Proof? Compute(string username, byte[] passwordHash, byte[] serverPublicKey,
        byte[] generator, byte[] modulus, byte[] salt) =>
        Compute(username, passwordHash, serverPublicKey, generator, modulus, salt,
            static () => RandomNumberGenerator.GetBytes(SecretSize));

    // The same with the source of the client's secret given, so a test can replay chosen draws.
    internal static Proof? Compute(string username, byte[] passwordHash, byte[] serverPublicKey,
        byte[] generator, byte[] modulus, byte[] salt, Func<byte[]> drawSecret)
    {
        BigInteger b = serverPublicKey.ToBigInteger();
        BigInteger g = generator.ToBigInteger();
        BigInteger n = modulus.ToBigInteger();
        BigInteger x = Sha1Of(salt, passwordHash).ToBigInteger();

        // Trimmed, as before. The same bytes as received unless B has a zero top byte.
        byte[] serverKey = b.ToCleanByteArray();

        byte[] groupHash = SHA1.HashData(n.ToCleanByteArray());
        byte[] generatorHash = SHA1.HashData(g.ToCleanByteArray());
        for (int i = 0; i < groupHash.Length; ++i)
            groupHash[i] ^= generatorHash[i];

        byte[] userHash = SHA1.HashData(Encoding.ASCII.GetBytes(username.ToUpper()));

        for (int draw = 0; draw < MaxDraws; ++draw)
        {
            BigInteger a = drawSecret().ToBigInteger();

            // A with a zero top byte: trimmed it leaves the proof packet a byte short.
            byte[] publicKey = g.ModPow(a, n).ToCleanByteArray();
            if (publicKey.Length != PublicKeySize)
                continue;

            BigInteger u = Sha1Of(publicKey, serverKey).ToBigInteger();
            BigInteger s = ((b + Multiplier * (n - g.ModPow(x, n))) % n).ModPow(a + u * x, n);

            // S with a zero byte at either end: one kind of server pads or trims it at the top,
            // the other skips it at the low end.
            byte[] sData = s.ToCleanByteArray();
            if (sData.Length != PublicKeySize || sData[0] == 0)
                continue;

            // The session key and the proof with a zero top byte: a trimming server hashes and
            // compares them a byte short.
            byte[] sessionKey = HashSessionKey(sData);
            if (sessionKey[^1] == 0)
                continue;

            byte[] clientEvidence = Sha1Of(groupHash, userHash, salt, publicKey, serverKey, sessionKey);
            if (clientEvidence[^1] == 0)
                continue;

            return new Proof(publicKey, clientEvidence, Sha1Of(publicKey, clientEvidence, sessionKey), sessionKey);
        }

        return null;
    }

    // The 40-byte session key: SHA1 of the even bytes of S and SHA1 of the odd bytes, interleaved.
    private static byte[] HashSessionKey(byte[] sData)
    {
        byte[] sessionKey = new byte[40];
        byte[] half = new byte[sData.Length / 2];

        for (int start = 0; start < 2; ++start)
        {
            for (int i = 0; i < half.Length; ++i)
                half[i] = sData[i * 2 + start];

            byte[] hash = SHA1.HashData(half);
            for (int i = 0; i < hash.Length; ++i)
                sessionKey[i * 2 + start] = hash[i];
        }

        return sessionKey;
    }

    private static byte[] Sha1Of(params ReadOnlySpan<byte[]> parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        foreach (byte[] part in parts)
            hash.AppendData(part);
        return hash.GetHashAndReset();
    }
}
