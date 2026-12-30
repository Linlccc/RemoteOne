using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RemoteOne.Core;

/// <summary>
/// 保存凭证的密码，三个系统上都一样，不依赖系统的密码库。密码用 AES-256-GCM 加密，密钥是随机生成的，放在旁边的文件里。
/// 这能避免密码以明文出现在文件里；但同时拿到两个文件的人可以解密，所以两个文件都只允许当前用户读取。
/// </summary>
public sealed class PasswordStore(string path, string keyPath)
{
    const int KeySize = 32, NonceSize = 12, TagSize = 16;

    static readonly Lock _gate = new(); // 多个实例可能指向同一个文件

    /// <summary>没有保存过，或密钥、内容已损坏时返回 null，重新填写即可。</summary>
    public string? Get(Guid id)
    {
        lock (_gate)
        {
            if (!Load().TryGetValue(id, out byte[]? sealedPassword) || sealedPassword is not { Length: >= NonceSize + TagSize } || ReadKey() is not { } key) return null;
            var content = new byte[sealedPassword.Length - NonceSize - TagSize];
            using var aes = new AesGcm(key, TagSize);
            try { aes.Decrypt(sealedPassword.AsSpan(0, NonceSize), sealedPassword.AsSpan(NonceSize + TagSize), sealedPassword.AsSpan(NonceSize, TagSize), content, id.ToByteArray()); }
            catch (AuthenticationTagMismatchException) { return null; }
            return Encoding.UTF8.GetString(content);
        }
    }

    public void Set(Guid id, string password)
    {
        lock (_gate)
        {
            byte[] content = Encoding.UTF8.GetBytes(password), sealedPassword = new byte[NonceSize + TagSize + content.Length];
            RandomNumberGenerator.Fill(sealedPassword.AsSpan(0, NonceSize));
            using var aes = new AesGcm(ReadKey() ?? CreateKey(), TagSize);
            // 把 Id 一起校验，密文不能挪给另一份凭证用
            aes.Encrypt(sealedPassword.AsSpan(0, NonceSize), content, sealedPassword.AsSpan(NonceSize + TagSize), sealedPassword.AsSpan(NonceSize, TagSize), id.ToByteArray());
            var all = Load();
            all[id] = sealedPassword;
            Save(all);
        }
    }

    public void Remove(Guid id)
    {
        lock (_gate)
        {
            var all = Load();
            if (all.Remove(id)) Save(all);
        }
    }

    Dictionary<Guid, byte[]> Load()
    {
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize(File.ReadAllBytes(path), StoreJson.Default.DictionaryGuidByteArray) ?? []; }
        catch (JsonException) { return []; }
    }

    void Save(Dictionary<Guid, byte[]> all) =>
        StoreFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(all, StoreJson.Default.DictionaryGuidByteArray), ownerOnly: true);

    byte[]? ReadKey() => File.Exists(keyPath) && File.ReadAllBytes(keyPath) is { Length: KeySize } key ? key : null;

    byte[] CreateKey()
    {
        byte[] key = RandomNumberGenerator.GetBytes(KeySize);
        StoreFile.Write(keyPath, key, ownerOnly: true);
        return key;
    }
}
