using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>导入和导出连接与凭证。</summary>
public sealed partial class MainPage
{
    enum Transfer { None, Export, Import, SshConfig }

    const int MinFilePassword = 8;

    readonly State<Transfer> _transfer = new(Transfer.None);
    readonly State<bool> _exportConnections = new(true), _exportCredentials = new(true), _exportPasswords = new(false), _encryptFile = new(false);
    readonly State<string> _filePassword = new(""), _filePasswordAgain = new(""), _transferError = new("");

    /// <summary>选中的文件里有加密的，等用户填写密码。</summary>
    List<(string Name, byte[] Content)> _waiting = [];

    bool ExportsPasswords => _exportCredentials.Value && _exportPasswords.Value;

    void OpenTransfer(Transfer transfer)
    {
        _filePassword.Value = _filePasswordAgain.Value = _transferError.Value = "";
        _transfer.Value = transfer;
    }

    void CloseTransfer()
    {
        _waiting = [];
        OpenTransfer(Transfer.None);
    }

    void CloseTransferOnEscape(KeyEvent e)
    {
        if (e.Key == "Escape") CloseTransfer();
    }

    // ---------------------------------------------------------------- 导出

    /// <summary>从凭证页打开时只选凭证。密码每次都要重新勾选。</summary>
    void OpenExport()
    {
        _exportConnections.Value = !_managing.Value;
        _exportCredentials.Value = _credentials.Value.Count > 0;
        _exportPasswords.Value = _encryptFile.Value = false;
        OpenTransfer(Transfer.Export);
    }

    /// <summary>带密码时默认建议加密，用户可以取消。</summary>
    void SetExportPasswords(bool on)
    {
        _exportPasswords.Value = on;
        if (on) _encryptFile.Value = true;
    }

    async void ExportPackageFile()
    {
        try
        {
            bool withPasswords = ExportsPasswords, encrypt = _encryptFile.Value;
            string filePassword = _filePassword.Value;
            _transferError.Value =
                !_exportConnections.Value && !_exportCredentials.Value ? "请至少选择一项"
                : encrypt && filePassword.Length < MinFilePassword ? $"文件密码至少 {MinFilePassword} 个字符"
                : encrypt && filePassword != _filePasswordAgain.Value ? "两次输入的文件密码不一样"
                : "";
            if (_transferError.Value.Length > 0) return;

            var package = new ExportPackage
            {
                Connections = _exportConnections.Value ? _profiles.Value : [],
                Credentials = _exportCredentials.Value ? _credentials.Value : [],
                Passwords = withPasswords ? ReadPasswords() : null,
            };
            int missing = withPasswords ? package.Credentials.Count - package.Passwords!.Count : 0;
            string note = (withPasswords ? "，含密码" : "，不含密码") + (encrypt ? "，已加密" : withPasswords ? "，没有加密，请妥善保管" : "")
                + (missing > 0 ? $"；有 {missing} 份凭证没有读到密码" : "");
            if (await SaveFileAsync("RemoteOne 导出.json", "json", () => ConnectionFiles.ToJson(package, encrypt ? filePassword : null), note)) CloseTransfer();
        }
        catch (Exception e) { _transferError.Value = "导出失败：" + e.Message; }
    }

    Dictionary<Guid, string> ReadPasswords()
    {
        Dictionary<Guid, string> passwords = [];
        foreach (var credential in _credentials.Value)
            if (_vault.GetPassword(credential.Id) is { } password) passwords[credential.Id] = password;
        return passwords;
    }

    /// <summary>.rdp 给其他客户端使用，不含密码。</summary>
    async void ExportRdp()
    {
        if (ReadForm() is not { } profile) return;
        string name = string.Concat(profile.DisplayName.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c is '/' or ':' ? '_' : c));
        try { await SaveFileAsync(name + ".rdp", "rdp", () => ConnectionFiles.ToRdp(profile), "，不含密码"); }
        catch (Exception e) { (_error.Value, _message.Value) = ("导出失败：" + e.Message, ""); }
    }

    /// <summary>用户取消时返回 false。</summary>
    async Task<bool> SaveFileAsync(string fileName, string extension, Func<byte[]> content, string note)
    {
        string saved;
        if (PickSavePath is not null)
        {
            if (await PickSavePath(fileName) is not { } path) return false;
            // 用户删掉扩展名时补上；补完的名字已被占用就不补，因为系统没有问过要不要覆盖它
            string full = path + "." + extension;
            if (!path.EndsWith("." + extension, StringComparison.OrdinalIgnoreCase) && !File.Exists(full)) path = full;
            await File.WriteAllBytesAsync(path, content());
            saved = Path.GetFileName(path);
        }
        else
        {
            var file = await Root!.Host!.Platform.Files.SaveFileAsync(new FilePickerOptions { Title = "导出", SuggestedFileName = fileName, DefaultExtension = extension });
            if (file is null) return false;
            await using (var stream = await file.OpenWriteAsync()) await stream.WriteAsync(content());
            saved = file.Name;
        }
        (_error.Value, _message.Value) = ("", $"已导出到 {saved}{note}");
        return true;
    }

    // ---------------------------------------------------------------- 导入

    async void ImportFiles()
    {
        var options = new FilePickerOptions { Title = "导入", AllowMultiple = true };
        options.FileTypes.Add(new FilePickerFileType("连接文件") { Patterns = { "*.rdp", "*.json" } });
        try { await Import(await Root!.Host!.Platform.Files.OpenFilesAsync(options)); }
        catch (Exception e) { (_error.Value, _message.Value) = ("导入失败：" + e.Message, ""); }
    }

    async Task Import(IReadOnlyList<StorageFile> picked)
    {
        List<(string Name, byte[] Content)> files = [];
        foreach (var file in picked)
        {
            await using var stream = await file.OpenReadAsync();
            using var content = new MemoryStream();
            var chunk = new byte[64 * 1024];
            for (int read; (read = await stream.ReadAsync(chunk)) > 0;)
            {
                content.Write(chunk, 0, read);
                if (content.Length > ConnectionFiles.MaxFileSize) throw new RemoteSessionException($"{file.Name} 太大，不是连接文件");
            }
            files.Add((file.Name, content.ToArray()));
        }
        if (files.Count > 0) Import(files);
    }

    void ImportEncrypted()
    {
        if (_filePassword.Value.Length == 0) { _transferError.Value = "请填写文件密码"; return; }
        try { Import(_waiting, _filePassword.Value); }
        catch (Exception e) { _transferError.Value = "导入失败：" + e.Message; }
    }

    /// <summary>
    /// 全部读懂才写入。本机已有的不覆盖，只补上缺的凭证和密码。
    /// 连接只按 Id 关联凭证：如果按用户名匹配，别人给的文件就能让保存的密码发到他指定的地址。
    /// </summary>
    internal void Import(List<(string Name, byte[] Content)> files, string? filePassword = null)
    {
        List<ExportPackage> packages;
        try { packages = [.. files.Select(f => ConnectionFiles.Read(f.Name, f.Content, filePassword))]; }
        catch (FilePasswordException e)
        {
            if (filePassword is null)
            {
                OpenTransfer(Transfer.Import);
                _waiting = files;
            }
            else _transferError.Value = e.Message;
            return;
        }

        int newCredentials = 0;
        foreach (var package in packages)
            foreach (var credential in package.Credentials)
            {
                string? password = package.Passwords?.GetValueOrDefault(credential.Id);
                if (_vault.Items.Find(c => c.Id == credential.Id) is not { } known)
                {
                    _vault.Save(credential, password);
                    newCredentials++;
                }
                else if (password is not null && _vault.GetPassword(known.Id) is null) _vault.Save(known, password);
            }
        _credentials.Value = _vault.Items;

        List<ConnectionProfile> next = [.. _profiles.Value];
        int added = 0, linked = 0, skipped = 0;
        Dictionary<Guid, Guid> ids = []; // 文件里的连接最后对应到列表里的哪一条
        HashSet<Guid> isNew = [];
        List<ConnectionProfile> items = [.. packages.SelectMany(p => p.Connections)];
        HashSet<ConnectionProfile> visited = new(ReferenceEqualityComparer.Instance);
        foreach (var item in items) Add(item);

        void Add(ConnectionProfile item)
        {
            if (!visited.Add(item)) return;
            // 同一个地址经不同的 SSH 服务器是不同的电脑，所以先确定跳板机对应到哪一条，再看是不是已有的。它只在同一个文件里找，不会因为碰巧相同就用上本机的其他连接
            if (items.Find(p => p.Id == item.JumpId) is { } jump) Add(jump);
            var profile = item with { JumpId = Linked(item.JumpId), CredentialId = _credentials.Value.Exists(c => c.Id == item.CredentialId) ? item.CredentialId : null };
            int same = next.FindIndex(p => IsSameTarget(p, profile));
            if (same < 0)
            {
                next.Add(next.Exists(p => p.Id == profile.Id) ? profile with { Id = Guid.NewGuid() } : profile);
                ids[item.Id] = next[^1].Id;
                isNew.Add(next[^1].Id);
                added++;
                return;
            }
            ids[item.Id] = next[same].Id;
            if (next[same].CredentialId is null && profile.CredentialId is not null)
            {
                next[same] = next[same] with { CredentialId = profile.CredentialId };
                linked++;
            }
            else skipped++;
        }
        // 传文件用的连接也只在同一个文件里找
        next = [.. next.Select(p => isNew.Contains(p.Id) ? p with { FilesId = Linked(p.FilesId) } : p)];
        Guid? Linked(Guid? old) => old is { } known && ids.TryGetValue(known, out var id) ? id : null;
        if (added + linked > 0 && !Store(next)) return;
        CloseTransfer();
        (_error.Value, _message.Value) = ("", $"导入了 {added} 个连接、{newCredentials} 份凭证"
            + (linked > 0 ? $"，给 {linked} 个已有的连接关联了凭证" : "")
            + (skipped > 0 ? $"，跳过 {skipped} 个已有的连接" : ""));
    }
}
