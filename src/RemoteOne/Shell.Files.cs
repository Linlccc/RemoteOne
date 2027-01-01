using AwAUI.Platform;
using RemoteOne.Core;
using RemoteOne.Core.Ssh;

namespace RemoteOne;

/// <summary>让用户选择文件：导入、导出和保存。</summary>
public sealed partial class Shell
{
    internal async void ImportFiles()
    {
        var options = new FilePickerOptions { Title = "导入", AllowMultiple = true };
        options.FileTypes.Add(new FilePickerFileType("连接文件") { Patterns = { "*.rdp", "*.json" } });
        try { await Import(await Root!.Host!.Platform.Files.OpenFilesAsync(options)); }
        catch (Exception e) { Workspace.Warn("导入失败：" + e.Message); }
    }

    internal async Task Import(IReadOnlyList<StorageFile> picked)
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

    internal void Import(List<(string Name, byte[] Content)> files)
    {
        if (!Workspace.Import(files)) Show(new UnlockRequest(files));
    }

    internal async void OpenSshConfig()
    {
        try
        {
            string directory = Workspace.SshDirectory;
            var hosts = await Task.Run(() => SshConfig.Read(directory, SshAgent.HasKeys())); // 问 ssh-agent 可能要等
            if (hosts.Count == 0) Workspace.Tell("SSH 配置里没有写明名字的电脑");
            else Show(new SshConfigRequest(hosts));
        }
        catch (Exception e) { Workspace.Warn(e is RemoteSessionException ? e.Message : "读取 SSH 配置失败：" + e.Message); } // async void：不能让程序退出
    }

    /// <summary>.rdp 给其他客户端使用，不含密码。</summary>
    internal async void ExportRdp(ConnectionProfile profile)
    {
        try
        {
            if (await SaveFileAsync(FileName(profile.DisplayName) + ".rdp", "rdp", () => ConnectionFiles.ToRdp(profile)) is { } saved) Workspace.Tell($"已导出到 {saved}，不含密码");
        }
        catch (Exception e) { Workspace.Warn("导出失败：" + e.Message); }
    }

    /// <summary>保存后返回文件名，用户取消时返回 null。</summary>
    internal async Task<string?> SaveFileAsync(string fileName, string extension, Func<byte[]> content)
    {
        if (PickSavePath is not null)
        {
            if (await PickSavePath(fileName) is not { } path) return null;
            // 用户删掉扩展名时补上；补完的名字已被占用就不补，因为系统没有问过要不要覆盖它
            string full = path + "." + extension;
            if (!path.EndsWith("." + extension, StringComparison.OrdinalIgnoreCase) && !File.Exists(full)) path = full;
            await File.WriteAllBytesAsync(path, content());
            return Path.GetFileName(path);
        }
        else
        {
            var file = await Root!.Host!.Platform.Files.SaveFileAsync(new FilePickerOptions { Title = "保存", SuggestedFileName = fileName, DefaultExtension = extension });
            if (file is null) return null;
            await using (var stream = await file.OpenWriteAsync()) await stream.WriteAsync(content());
            return file.Name;
        }
    }

    static string FileName(string name) => string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c is '/' or ':' ? '_' : c));
}
