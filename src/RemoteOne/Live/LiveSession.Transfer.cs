using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;
using RemoteOne.Core.Ssh;

namespace RemoteOne;

/// <summary>往会话里拖东西和粘贴。</summary>
public sealed partial class LiveSession
{
    /// <summary>这台设备能传文件：它开着 SSH。</summary>
    public bool HasFiles => Device.Ssh is not null && !IsViewOnly;

    /// <summary>找到或新开一个这台设备的文件会话，不切过去；由窗口设置。</summary>
    internal Func<LiveSession, LiveSession?>? OpenFilesBeside { get; set; }

    FileBrowser? OwnBrowser => Files ?? workspace.Live.FirstOrDefault(s => s.Device.Id == Device.Id && s.Files is { IsReady: true })?.Files;

    /// <summary>拖到这个会话里的文件会传到哪个文件夹。</summary>
    public string UploadTarget => _directory.Value ?? OwnBrowser?.Path ?? (Device.FilesPath.Length > 0 ? Device.FilesPath : "登录后所在的文件夹");

    /// <summary>把拖进来的文件交给这台设备的文件会话，没有时先开一个。</summary>
    async void ToFiles(Action<FileBrowser, string?> place, string? directory)
    {
        if (Files is null) Notify("正在传文件，进度在左边的“文件”里");
        var target = Files is not null ? this : OpenFilesBeside?.Invoke(this);
        for (int i = 0; target is { Files: null, Phase: LivePhase.Connecting or LivePhase.Asking } && i < 100; i++) await Task.Delay(50);
        if (target?.Files is { } files) place(files, directory);
    }

    // ---------------------------------------------------------------- 拖到命令行

    Task<string?>? _asking;

    /// <summary>开始拖到命令行上时问一次它当前在哪个文件夹；同一次拖动不重复问。</summary>
    Task<string?> AskDirectory()
    {
        return _asking ??= Ask();

        async Task<string?> Ask() => Session is SshSession ssh ? _directory.Value = await ssh.GetDirectoryAsync() : null;
    }

    public void ForgetDirectory() => (_asking, _directory.Value) = (null, null);

    /// <summary>拖着的就是这台设备上的文件。</summary>
    bool DragsOwnFiles => RemoteDrag.Current is { } drag && workspace.Live.Any(s => s.Files == drag.Browser && s.Device.Id == Device.Id);

    /// <summary>拖到命令行上时的说明；不能放下时为 null。</summary>
    public string? CommandHint(DragEvent e)
    {
        if (Phase != LivePhase.Live || Terminal is null) return null;
        if (DragsOwnFiles) return "松开后填入路径";
        if (Dragged.Text(e.Data) is not null) return "松开后粘贴到命令行";
        if (!HasFiles || !Dragged.HasFiles(e.Data)) return null;
        _ = AskDirectory();
        return $"把{Dragged.Describe(e.Data)}{(RemoteDrag.Current is null ? "上传到" : "复制到")} {UploadTarget}";
    }

    public async void DropOnCommand(DragEvent e)
    {
        if (CommandHint(e) is null) return;
        if (DragsOwnFiles) CommandLine?.Paste(string.Join(' ', RemoteDrag.Current!.Files.Select(f => SshFiles.Quote(f.Path))) + " ");
        else if (Dragged.Text(e.Data) is { } text) PasteText(text);
        else
        {
            var place = FileBrowser.Capture(e);
            string? directory = await AskDirectory(); // 不抛异常
            ForgetDirectory();
            if (Session is not null) ToFiles(place, directory);
        }
        CommandLine?.Focus();
    }

    /// <summary>文件能不能直接放到左边的小画面上。</summary>
    public bool AcceptsOnThumb(DragEvent e) => Phase == LivePhase.Live && HasFiles && Dragged.HasFiles(e.Data) && !DragsOwnFiles;

    public void DropOnThumb(DragEvent e)
    {
        if (Terminal is not null) DropOnCommand(e);
        else if (Files is { } files) files.Drop(e);
        else ToFiles(FileBrowser.Capture(e), null);
    }

    /// <summary>等用户确认的多行文字；没有时为 null。</summary>
    public string? PendingText => _pendingText.Value;

    /// <summary>多行的粘贴进去可能立刻逐行执行，先让用户看一眼。</summary>
    internal void PasteText(string text)
    {
        // 控制字符会被当成按键，例如 Esc
        text = string.Concat(text.ReplaceLineEndings("\n").Where(c => c is '\n' or '\t' || !char.IsControl(c))).TrimEnd('\n');
        if (text.Contains('\n')) _pendingText.Value = text;
        else if (text.Length > 0) CommandLine?.Paste(text);
    }

    public void AnswerPaste(bool accept)
    {
        string? text = _pendingText.Value;
        _pendingText.Value = null;
        if (accept && text is not null) CommandLine?.Paste(text);
        CommandLine?.Focus();
    }

    // ---------------------------------------------------------------- 拖到远程画面

    /// <summary>文件拖到画面上时的说明，没有文件时为 null；<paramref name="accepts"/> 为 false 时是不能放下的原因。</summary>
    public string? ScreenHint(DragEvent e, out bool accepts)
    {
        accepts = false;
        if (Phase != LivePhase.Live || !Dragged.HasFiles(e.Data)) return null;
        if (IsViewOnly) return "现在是只看，不能传文件";
        if (HasFiles)
        {
            accepts = !DragsOwnFiles;
            return accepts ? $"把{Dragged.Describe(e.Data)}{(RemoteDrag.Current is null ? "上传到" : "复制到")} {UploadTarget}" : null;
        }
        if (Way == Way.Vnc) return "屏幕共享本身不能传文件。这台设备开着 SSH 的话，在它的详情里加上“命令行和文件”就可以了";
        if (OperatingSystem.IsLinux()) return "Linux 上不能粘贴文件到 RDP。这台设备开着 SSH 的话，在它的详情里加上“命令行和文件”就可以了";
        if (Device.Rdp is not { SyncClipboard: true, TransferFiles: true }) return "请先在设备详情里打开“同步剪贴板”和“复制粘贴文件”，再重新连接";
        if (_rdpClipboard is null) return "系统剪贴板打不开，不能传文件";
        accepts = true;
        return $"松开后点一下鼠标所在的位置，再粘贴{Dragged.Describe(e.Data)}";
    }

    public async void DropOnScreen(DragEvent e)
    {
        ScreenHint(e, out bool accepts);
        if (!accepts) return;
        if (HasFiles) { ToFiles(FileBrowser.Capture(e), null); return; }
        var position = e.Position;
        void Paste() => Screen?.PasteAt(position);
        if (RemoteDrag.Current is { } drag)
        {
            Notify($"正在从服务器取回{Dragged.Describe(e.Data)}…", NoticeTime * 100);
            if (await drag.Browser.DownloadTemporary(drag.Files) is { } fetched) PasteFiles(fetched, Paste);
            else Notify("取回文件失败，原因见那台设备的传输列表");
        }
        else if (FileBrowser.LocalPaths(e.Data) is { Count: > 0 } paths) PasteFiles(paths, Paste);
        else
        {
            try { PasteFiles(await PromisedFiles.ReceiveAsync(), Paste); }
            catch (Exception error) { Notify("收不到拖进来的文件：" + error.Message); }
        }
    }

    /// <summary>传文件的进展，过几秒消失。</summary>
    public string Notice => _notice.Value;

    internal async void Notify(string text, TimeSpan? time = null)
    {
        _notice.Value = text;
        await Task.Delay(time ?? NoticeTime);
        if (_notice.Value == text) _notice.Value = "";
    }

    const int MaxTyped = 10_000, TypedAtOnce = 20;
    static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(15);

    /// <summary>把本机剪贴板里的文字一个个敲给远端，用在登录界面等不能粘贴的地方。分批发，远端的程序才跟得上。</summary>
    internal async void TypeClipboard()
    {
        if (Session is not DesktopSession session || IsViewOnly || Host.Window.Clipboard is not { } clipboard) return;
        try
        {
            string text = (await clipboard.GetTextAsync() ?? "").ReplaceLineEndings("\n");
            Screen?.Focus();
            if (text.Length == 0) { Notify("剪贴板里没有文字"); return; }
            if (text.Length > MaxTyped) { Notify($"文字太长，最多能输入 {MaxTyped} 个字"); return; }
            int count = 0;
            foreach (var character in text.EnumerateRunes())
            {
                if (Session != session) return;
                if (character.Value is not ('\n' or '\t') && System.Text.Rune.IsControl(character)) continue;
                session.SendCharacter(character);
                if (++count % TypedAtOnce == 0) await Task.Delay(TypingPause);
            }
        }
        catch (Exception e) { Notify("读不到剪贴板：" + e.Message); }
    }

    int _pasting;

    /// <summary>
    /// 经剪贴板把文件交给 RDP 远端，它收到后调用 <paramref name="paste"/>。
    /// 远端取完之后，本机剪贴板恢复成原来的内容。
    /// </summary>
    public async void PasteFiles(List<string> paths, Action paste)
    {
        if (_rdpClipboard is not { } remote || paths.Count == 0) return;
        var session = Session;
        int number = ++_pasting;
        try
        {
            var before = await ClipboardSnapshot.TakeAsync(Host.Window.Clipboard);
            var (total, count) = await Task.Run(() => Measure(paths));
            var offered = remote.WaitForFilesOffered();
            if (Host.Window.Clipboard is not { } system || !await system.SetFilesAsync([.. paths.Select(p => new LocalItem(p))]))
                throw new RemoteSessionException("写不进系统剪贴板");
            var ours = await ClipboardSnapshot.TakeAsync(system);
            await offered.WaitAsync(OfferTimeout);
            await Task.Delay(PasteDelay);
            if (Session != session || !_isActive) return; // 这几百毫秒里切走了
            long start = remote.BytesServed, last = 0, needed = total - 8L * count; // 恰好 8 字节的内容不会计入，见 BytesServed
            paste();
            Notify("已经粘贴。没有出现的话，在远端的文件夹里再按一次 Ctrl+V");
            for (long changed = Environment.TickCount64; ;)
            {
                await Task.Delay(200);
                if (Session != session || number != _pasting) return;
                long served = remote.BytesServed - start, idle = Environment.TickCount64 - changed;
                if (served != last)
                {
                    (last, changed) = (served, Environment.TickCount64);
                    if (served < needed) Notify($"正在传给远端：{FileBrowser.SizeText(served)} / {FileBrowser.SizeText(total)}");
                    else Notify(count == 1 ? "远端已经取走文件" : $"远端已经取走 {count} 个文件");
                }
                else if (idle > PasteIdle.TotalMilliseconds) return; // 没有粘贴，或在远端跳过了一些；剪贴板留着，还能再粘贴
                else if (last > 0 && served >= needed && idle > RestoreDelay.TotalMilliseconds) break;
            }
            if (before is not null && ours is not null) await before.RestoreAsync(system, ours);
        }
        catch (TimeoutException) { Notify("远端没有接受文件，可能禁用了剪贴板里的文件"); }
        catch (Exception e) { Notify("传不了文件：" + e.Message); } // async void：任何异常都要变成提示
    }

    static (long Bytes, int Files) Measure(List<string> paths)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true };
        return (paths.Sum(SshFiles.LocalSize), paths.Sum(p => Directory.Exists(p) ? Directory.EnumerateFiles(p, "*", options).Count() : 1));
    }
}
