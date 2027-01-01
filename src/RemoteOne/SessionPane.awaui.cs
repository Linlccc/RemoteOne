using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>一个会话的画面或命令行，连同文件面板和它的提示。分屏时同时显示好几个。</summary>
public sealed partial class SessionPane
{
    public Shell Shell { get; set; } = null!;
    public SessionTab Tab { get; set; } = null!;

    Workspace Workspace => Shell.Workspace;

    /// <summary>键盘和工具栏对着的那一个。</summary>
    public bool IsActive { get; set; }
    public bool IsSplit { get; set; }

    readonly State<bool> _commandDrop = new(false);
    readonly State<string?> _screenDrop = new(null);
    DragEvent? _lastDrag;

    void EndDrag()
    {
        (_commandDrop.Value, _screenDrop.Value) = (false, null);
        Tab.ForgetDirectory();
    }

    void DragOverCommand(DragEvent e)
    {
        _lastDrag = e;
        bool accepts = Tab.CommandHint(e) is not null;
        e.Effect = !accepts ? DragDropEffects.None : (e.AllowedEffects & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy : e.AllowedEffects;
        _commandDrop.Value = accepts;
    }

    void DropOnCommand(DragEvent e)
    {
        DragOverCommand(e);
        _commandDrop.Value = false;
        Tab.DropOnCommand(e); // 要用到刚才问的文件夹，由它来忘掉
    }

    void DragOverScreen(DragEvent e)
    {
        _screenDrop.Value = Tab.ScreenHint(e, out bool accepts); // 不能放下时也说明原因
        e.Effect = accepts ? DragDropEffects.Copy : DragDropEffects.None;
    }

    void DropOnScreen(DragEvent e)
    {
        DragOverScreen(e);
        EndDrag();
        Tab.DropOnScreen(e);
    }

    /// <summary>画面角上的小面板，全屏时要让开顶部的工具栏。</summary>
    string Floating(string name) => Shell.HasFloatingBar ? name + " lowered" : name;

    void CloseToolOnEscape(KeyEvent e)
    {
        if (e.Key == "Escape") Shell.ShowTool(Shell.OpenTool);
    }

    // ---------------------------------------------------------------- 常用命令

    readonly State<string> _snippetName = new(""), _snippetCommand = new("");

    List<Snippet> Snippets => Workspace.Settings.Snippets;

    void SetSnippets(Func<List<Snippet>, List<Snippet>> change) => Workspace.Change(s => s with { Snippets = change(s.Snippets) });

    void AddSnippet()
    {
        if (_snippetCommand.Value.Trim() is not { Length: > 0 } command) return;
        string name = _snippetName.Value.Trim();
        SetSnippets(list => [.. list, new(name.Length > 0 ? name : command, command)]);
        (_snippetName.Value, _snippetCommand.Value) = ("", "");
    }

    void SubmitAnswers() => Tab.AnswerQuestions([.. Tab.Answers.Select(a => a.Value)]);

    static string Preview(string text)
    {
        const int MaxLines = 8;
        string[] lines = text.Split('\n');
        return string.Join('\n', lines.Take(MaxLines)) + (lines.Length > MaxLines ? $"\n…（还有 {lines.Length - MaxLines} 行）" : "");
    }
}
