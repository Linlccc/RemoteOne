using AwAUI.Platform;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>保存的凭证：账户信息写在 JSON 文件里，密码交给 macOS 钥匙串或 Windows 凭据管理器。</summary>
internal sealed class CredentialVault(string path, SecureStorage secrets)
{
    readonly CredentialStore _store = new(path);

    /// <summary>框架在 Linux 上退回到明文文件，这种情况不保存密码，每次连接时询问。</summary>
    public bool CanSavePasswords { get; } = secrets.IsSupported && secrets is not UserIsolatedFileSecureStorage;

    public List<SavedCredential> Items { get; private set; } = [];

    static string Key(Guid id) => $"credential/{id:N}";

    public void Load() => Items = _store.Load();

    /// <summary>读不到时返回 null：没有保存过，或用户拒绝了钥匙串访问。</summary>
    public async Task<string?> GetPasswordAsync(Guid id) => CanSavePasswords ? await secrets.GetAsync(Key(id)) : null;

    /// <param name="password">null 表示不改动已保存的密码。</param>
    public async Task SaveAsync(SavedCredential credential, string? password)
    {
        if (password is not null && CanSavePasswords) await secrets.SetAsync(Key(credential.Id), password);
        List<SavedCredential> next = [.. Items];
        int index = next.FindIndex(c => c.Id == credential.Id);
        if (index >= 0) next[index] = credential;
        else next.Add(credential);
        _store.Save(next);
        Items = next;
    }

    public async Task DeleteAsync(Guid id)
    {
        if (CanSavePasswords) await secrets.RemoveAsync(Key(id));
        List<SavedCredential> next = [.. Items.Where(c => c.Id != id)];
        _store.Save(next);
        Items = next;
    }
}
