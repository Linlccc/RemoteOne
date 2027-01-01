namespace RemoteOne.Core;

/// <summary>
/// 把命令行的输出记成纯文字：去掉颜色和光标移动，同一行被改写时只留最后的样子。
/// 写不进去时停止记录，不影响会话。
/// </summary>
public sealed class TerminalLog(string folder, string name) : IDisposable
{
    const int MaxLine = 64 * 1024;
    const byte Escape = 0x1b, Bell = 7, Backspace = 8;

    enum Mode { Text, Escape, Control, String, StringEscape, Skip }

    readonly Lock _gate = new();
    readonly List<byte> _line = [];
    FileStream? _file;
    Mode _mode;
    bool _returned, _stopped;

    /// <summary>不能记录的原因；正常时为 null。</summary>
    public string? Error { get; private set; }

    public void Write(ReadOnlySpan<byte> output)
    {
        lock (_gate)
        {
            if (_stopped) return;
            foreach (byte b in output) Add(b);
            Flush();
        }
    }

    void Add(byte b)
    {
        switch (_mode)
        {
            case Mode.Escape:
                _mode = b switch
                {
                    (byte)'[' => Mode.Control,
                    (byte)']' or (byte)'P' or (byte)'_' or (byte)'^' or (byte)'X' => Mode.String,
                    >= 0x20 and <= 0x2f => Mode.Skip, // 选字符集，后面还有一个字节
                    _ => Mode.Text,
                };
                return;
            case Mode.Skip:
                _mode = Mode.Text;
                return;
            case Mode.Control:
                if (b is >= 0x40 and <= 0x7e) _mode = Mode.Text;
                return;
            case Mode.String:
                _mode = b switch { Bell => Mode.Text, Escape => Mode.StringEscape, _ => Mode.String };
                return;
            case Mode.StringEscape:
                _mode = b == '\\' ? Mode.Text : Mode.String;
                return;
        }
        switch (b)
        {
            case Escape:
                _mode = Mode.Escape;
                return;
            case (byte)'\r':
                _returned = true;
                return;
            case (byte)'\n':
                _returned = false;
                EndLine();
                return;
            case Backspace:
                while (_line.Count > 0 && (_line[^1] & 0xc0) == 0x80) _line.RemoveAt(_line.Count - 1); // UTF-8 的后续字节
                if (_line.Count > 0) _line.RemoveAt(_line.Count - 1);
                return;
            case < 0x20 and not (byte)'\t' or 0x7f:
                return;
        }
        if (_returned) _line.Clear(); // 回到行首重写，例如进度条
        _returned = false;
        _line.Add(b);
        if (_line.Count >= MaxLine) EndLine();
    }

    void EndLine()
    {
        _line.Add((byte)'\n');
        Save();
    }

    void Save()
    {
        try
        {
            _file ??= Open();
            _file.Write([.. _line]);
            _line.Clear();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { Stop(e.Message); }
    }

    void Flush()
    {
        try { _file?.Flush(); }
        catch (IOException e) { Stop(e.Message); }
    }

    void Stop(string error)
    {
        (_stopped, Error) = (true, error);
        _line.Clear();
        try { _file?.Dispose(); }
        catch (IOException) { }
        _file = null;
    }

    FileStream Open()
    {
        string directory = LocalFolder.Expand(folder);
        Directory.CreateDirectory(directory);
        string safe = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c is '/' or '\\' or ':' ? '_' : c));
        string start = $"{safe} {DateTime.Now:yyyy-MM-dd HH.mm.ss}";
        // 里面可能有敏感内容，只给自己看
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Read };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        for (int i = 1; ; i++)
        {
            string path = Path.Join(directory, start + (i == 1 ? "" : $" ({i})") + ".log");
            try { return new FileStream(path, options); }
            catch (IOException) when (File.Exists(path) && i < 100) { }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (!_stopped && _line.Count > 0) EndLine();
            if (!_stopped) Stop("");
            Error = Error is "" ? null : Error;
        }
    }
}
