using System.Security.Cryptography;
using System.Text.Json;

namespace RemoteOne.Core;

/// <summary>导出文件的内容。连接用凭证的 Id 关联，两者在同一个文件里时导入后自动对上。</summary>
public sealed record ExportPackage
{
    public int Version { get; init; } = 1;
    public List<ConnectionProfile> Connections { get; init; } = [];
    public List<SavedCredential> Credentials { get; init; } = [];

    /// <summary>凭证 Id 对应的密码；null 表示用户没有选择导出密码。</summary>
    public Dictionary<Guid, string>? Passwords { get; init; }
}

/// <summary>加密后的导出文件：整个 <see cref="ExportPackage"/> 都在密文里，看不到也改不了地址和用户名。</summary>
internal sealed record EncryptedPackage
{
    const int Iterations = 600_000, SaltSize = 16, NonceSize = 12, TagSize = 16;

    public int EncryptedVersion { get; init; }
    public byte[] Salt { get; init; } = [];
    public byte[] Nonce { get; init; } = [];
    public byte[] Tag { get; init; } = [];
    public byte[] Data { get; init; } = [];

    public static EncryptedPackage Seal(byte[] content, string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(SaltSize), nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] tag = new byte[TagSize], data = new byte[content.Length];
        using var aes = Cipher(password, salt);
        aes.Encrypt(nonce, content, data, tag);
        return new() { EncryptedVersion = 1, Salt = salt, Nonce = nonce, Tag = tag, Data = data };
    }

    /// <summary>密码不对或内容被改过时返回 null，两种情况无法区分。</summary>
    public byte[]? Open(string password)
    {
        if (EncryptedVersion != 1 || Salt is not { Length: SaltSize } || Nonce is not { Length: NonceSize } || Tag is not { Length: TagSize } || Data is null)
            throw new JsonException();
        var content = new byte[Data.Length];
        using var aes = Cipher(password, Salt);
        try { aes.Decrypt(Nonce, Data, Tag, content); }
        catch (AuthenticationTagMismatchException) { return null; }
        return content;
    }

    static AesGcm Cipher(string password, byte[] salt) =>
        new(Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32), TagSize);
}

/// <summary>文件是加密的：还没有给密码，或密码不对。</summary>
public sealed class FilePasswordException(string fileName, bool isWrong)
    : Exception(isWrong ? $"密码不对，或 {fileName} 已损坏" : $"{fileName} 需要密码");
