using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace RemoteOne.Core.Vnc;

/// <summary>VNC 的两种密码认证。算法由协议规定，强度都很弱，只能用在可信网络或隧道里。</summary>
internal static class VncAuthentication
{
    /// <summary>标准 VNC 认证（类型 2）：密码截断到 8 字节、逐字节位反转后作 DES 密钥，加密 16 字节挑战。</summary>
    public static byte[] EncryptChallenge(byte[] challenge, string password)
    {
        var key = new byte[8];
        var bytes = Encoding.Latin1.GetBytes(password);
        for (int i = 0; i < Math.Min(8, bytes.Length); i++) key[i] = ReverseBits(bytes[i]);
        using var des = DES.Create();
        des.Key = key;
        return des.EncryptEcb(challenge, PaddingMode.None);
    }

    /// <summary>Apple 屏幕共享认证（类型 30）：DH 协商密钥，MD5 后作 AES-128 密钥，加密定长的用户名与密码。</summary>
    public static byte[] AppleResponse(int generator, byte[] prime, byte[] serverPublic, string username, string password)
    {
        int length = prime.Length;
        var p = new BigInteger(prime, isUnsigned: true, isBigEndian: true);
        var peer = new BigInteger(serverPublic, isUnsigned: true, isBigEndian: true);
        if (p <= 3 || peer <= 1 || peer >= p - 1) throw new RemoteSessionException("服务器给出的 DH 参数无效");

        var secret = new BigInteger(RandomNumberGenerator.GetBytes(length), isUnsigned: true, isBigEndian: true);
        byte[] clientPublic = ToFixed(BigInteger.ModPow(generator, secret, p), length);
        byte[] shared = ToFixed(BigInteger.ModPow(peer, secret, p), length);

        byte[] credentials = RandomNumberGenerator.GetBytes(128);
        WriteField(credentials.AsSpan(0, 64), username);
        WriteField(credentials.AsSpan(64, 64), password);

        using var aes = Aes.Create();
        aes.Key = MD5.HashData(shared);
        return [.. aes.EncryptEcb(credentials, PaddingMode.None), .. clientPublic];
    }

    static void WriteField(Span<byte> field, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length > field.Length - 1) throw new RemoteSessionException("用户名或密码超过 63 字节，macOS 屏幕共享不支持");
        bytes.CopyTo(field);
        field[bytes.Length] = 0;
    }

    static byte[] ToFixed(BigInteger value, int length)
    {
        byte[] bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        var result = new byte[length];
        bytes.CopyTo(result, length - bytes.Length);
        return result;
    }

    static byte ReverseBits(byte b)
    {
        int r = 0;
        for (int i = 0; i < 8; i++) r |= ((b >> i) & 1) << (7 - i);
        return (byte)r;
    }
}
