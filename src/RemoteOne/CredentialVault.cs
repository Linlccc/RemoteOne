using RemoteOne.Core;

namespace RemoteOne;

/// <summary>保存的凭证：账户信息和密码分别写在数据目录的不同文件里。</summary>
internal sealed class CredentialVault(string directory)
{
    readonly CredentialStore _store = new(Path.Combine(directory, "credentials.json"));
    readonly PasswordStore _passwords = new(Path.Combine(directory, "passwords.json"), Path.Combine(directory, "passwords.key"));

    public List<SavedCredential> Items { get; private set; } = [];

    public void Load() => Items = _store.Load();

    public string? GetPassword(Guid id) => _passwords.Get(id);

    /// <param name="password">null 表示不改动已保存的密码。</param>
    public void Save(SavedCredential credential, string? password)
    {
        if (password is not null) _passwords.Set(credential.Id, password);
        List<SavedCredential> next = [.. Items];
        int index = next.FindIndex(c => c.Id == credential.Id);
        if (index >= 0) next[index] = credential;
        else next.Add(credential);
        _store.Save(next);
        Items = next;
    }

    public void Delete(Guid id)
    {
        _passwords.Remove(id);
        List<SavedCredential> next = [.. Items.Where(c => c.Id != id)];
        _store.Save(next);
        Items = next;
    }
}
