using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>连接的其他选项、特殊按键、网络唤醒和导入导出。</summary>
public sealed partial class MainPage
{
    static readonly (int Width, int Height)[] CommonSizes = [(0, 0), (1280, 720), (1600, 900), (1920, 1080), (2560, 1440), (3840, 2160)];

    static readonly (string Id, string Label, (string Code, string Key)[] Keys)[] SpecialKeys =
    [
        ("ctrl-alt-del", "Ctrl+Alt+Del", [("ControlLeft", "Control"), ("AltLeft", "Alt"), ("Delete", "Delete")]),
        ("win", "Win", [("MetaLeft", "Meta")]),
        ("win-r", "Win+R", [("MetaLeft", "Meta"), ("KeyR", "r")]),
        ("win-l", "Win+L", [("MetaLeft", "Meta"), ("KeyL", "l")]),
        ("alt-tab", "Alt+Tab", [("AltLeft", "Alt"), ("Tab", "Tab")]),
        ("alt-f4", "Alt+F4", [("AltLeft", "Alt"), ("F4", "F4")]),
        ("ctrl-shift-esc", "Ctrl+Shift+Esc", [("ControlLeft", "Control"), ("ShiftLeft", "Shift"), ("Escape", "Escape")]),
        ("print-screen", "Print Screen", [("PrintScreen", "PrintScreen")]),
    ];

    readonly State<bool> _transferFiles = new(false), _useMicrophone = new(false), _lowBandwidth = new(false), _resizeRemote = new(false),
        _requireEncryption = new(false), _viewOnly = new(false), _commandAsControl = new(false), _autoReconnect = new(true);
    readonly State<string> _kerberosKdc = new(""), _macAddress = new(""), _message = new("");
    readonly State<(int Width, int Height)> _desktopSize = new((0, 0));
    RemoteScreen? _screen;
    readonly State<bool> _moreOptions = new(false), _showKeys = new(false);

    void EditOptions(ConnectionProfile profile)
    {
        _transferFiles.Value = profile.TransferFiles;
        _useMicrophone.Value = profile.UseMicrophone;
        _lowBandwidth.Value = profile.LowBandwidth;
        _resizeRemote.Value = profile.ResizeRemote;
        _requireEncryption.Value = profile.RequireEncryption;
        _viewOnly.Value = profile.ViewOnly;
        _commandAsControl.Value = profile.CommandAsControl;
        _autoReconnect.Value = profile.AutoReconnect;
        _kerberosKdc.Value = profile.KerberosKdc;
        _macAddress.Value = profile.MacAddress;
        _desktopSize.Value = (profile.DesktopWidth, profile.DesktopHeight);
        _message.Value = "";
    }

    ConnectionProfile ReadOptions(ConnectionProfile profile)
    {
        bool rdp = profile.Protocol == RemoteProtocol.Rdp;
        return profile with
        {
            TransferFiles = rdp && _transferFiles.Value,
            UseMicrophone = rdp && _useMicrophone.Value,
            LowBandwidth = rdp && _lowBandwidth.Value,
            KerberosKdc = rdp ? _kerberosKdc.Value.Trim() : "",
            DesktopWidth = rdp ? _desktopSize.Value.Width : 0,
            DesktopHeight = rdp ? _desktopSize.Value.Height : 0,
            ResizeRemote = !rdp && _resizeRemote.Value,
            RequireEncryption = !rdp && _requireEncryption.Value,
            ViewOnly = _viewOnly.Value,
            CommandAsControl = _commandAsControl.Value,
            AutoReconnect = _autoReconnect.Value,
            MacAddress = _macAddress.Value.Trim(),
        };
    }

    /// <summary>常用尺寸；当前连接用了别的（例如从 .rdp 导入）时也列出来。</summary>
    List<(int Width, int Height)> DesktopSizes =>
        CommonSizes.Contains(_desktopSize.Value) ? [.. CommonSizes] : [.. CommonSizes, _desktopSize.Value];

    List<string> DesktopSizeNames => [.. DesktopSizes.Select(s => s.Width == 0 ? "跟随窗口" : $"{s.Width} × {s.Height}")];

    /// <summary>发送后把焦点还给画面，用户可以接着打字（例如 Win+R 之后）。</summary>
    void SendKeys(RemoteSession session, (string Code, string Key)[] keys)
    {
        foreach (var (code, key) in keys) session.SendKey(new(code, key, true));
        foreach (var (code, key) in keys.Reverse()) session.SendKey(new(code, key, false));
        _screen?.Focus();
    }

    async void Wake()
    {
        try
        {
            await WakeOnLan.SendAsync(_macAddress.Value);
            (_error.Value, _message.Value) = ("", "已发送唤醒消息，对方开机通常要等一会儿");
        }
        catch (Exception e) { (_error.Value, _message.Value) = (e.Message, ""); }
    }

    // ---------------------------------------------------------------- 已信任的证书

    bool HasTrustedCertificate
    {
        get
        {
            if (!int.TryParse(_port.Value, out int port)) return false;
            try { return _trust.Find(CertificateTrustStore.Endpoint(_host.Value.Trim(), port)) is not null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return false; }
        }
    }

    void ForgetCertificate()
    {
        try
        {
            _trust.Remove(CertificateTrustStore.Endpoint(_host.Value.Trim(), int.Parse(_port.Value)));
            (_error.Value, _message.Value) = ("", "已清除，下次连接会重新确认证书");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _error.Value = "清除失败：" + e.Message; }
    }

    // ---------------------------------------------------------------- 导入导出

    async void ImportFiles()
    {
        var options = new FilePickerOptions { Title = "导入连接", AllowMultiple = true };
        options.FileTypes.Add(new FilePickerFileType("连接文件") { Patterns = { "*.rdp", "*.json" } });
        try
        {
            List<(string Name, byte[] Content)> files = [];
            foreach (var file in await Root!.Host!.Platform.Files.OpenFilesAsync(options))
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
        catch (Exception e) { (_error.Value, _message.Value) = ("导入失败：" + e.Message, ""); }
    }

    /// <summary>全部读懂才写入；已有的电脑（协议、地址、端口和账户都相同）跳过。</summary>
    internal void Import(IEnumerable<(string Name, byte[] Content)> files)
    {
        List<ConnectionProfile> next = [.. _profiles.Value];
        int added = 0, skipped = 0;
        foreach (var profile in files.SelectMany(f => ConnectionFiles.Read(f.Name, f.Content)))
        {
            if (next.Exists(p => IsSameTarget(p, profile))) { skipped++; continue; }
            next.Add(next.Exists(p => p.Id == profile.Id) ? profile with { Id = Guid.NewGuid() } : profile);
            added++;
        }
        if (added > 0 && !Store(next)) return;
        (_error.Value, _message.Value) = ("", $"导入了 {added} 个连接" + (skipped > 0 ? $"，跳过 {skipped} 个已有的" : ""));
    }

    void ExportAll() => Export("RemoteOne 连接.json", "json", () => ConnectionFiles.ToJson(_profiles.Value));

    void ExportRdp()
    {
        if (ReadForm() is not { } profile) return;
        string name = string.Concat(profile.DisplayName.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c is '/' or ':' ? '_' : c));
        Export(name + ".rdp", "rdp", () => ConnectionFiles.ToRdp(profile));
    }

    async void Export(string fileName, string extension, Func<byte[]> content)
    {
        try
        {
            if (PickSavePath is not null)
            {
                if (await PickSavePath(fileName, extension) is not { } path) return;
                await File.WriteAllBytesAsync(path, content());
                (_error.Value, _message.Value) = ("", $"已导出到 {Path.GetFileName(path)}，不含密码");
                return;
            }
            var file = await Root!.Host!.Platform.Files.SaveFileAsync(new FilePickerOptions { Title = "导出", SuggestedFileName = fileName, DefaultExtension = extension });
            if (file is null) return;
            await using (var stream = await file.OpenWriteAsync()) await stream.WriteAsync(content());
            (_error.Value, _message.Value) = ("", $"已导出到 {file.Name}，不含密码");
        }
        catch (Exception e) { (_error.Value, _message.Value) = ("导出失败：" + e.Message, ""); }
    }
}
