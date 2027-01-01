using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>命令面板：打开电脑、切换会话、执行命令，都不用离开键盘。</summary>
public sealed partial class CommandPalette
{
    sealed record Entry(string Section, object Key, SvgDocument Icon, string Name, string Detail, Action Run);

    const int MaxComputers = 8;

    public Shell Shell { get; set; } = null!;
    Workspace Workspace => Shell.Workspace;

    readonly State<string> _text = new("");
    readonly State<int> _index = new(0);
    readonly Ref<Element> _list = new();

    int Index(List<Entry> entries) => Math.Clamp(_index.Value, 0, Math.Max(0, entries.Count - 1));

    /// <summary>没有输入时列出会话、最近用过的电脑和命令，输入后按每个词筛选。</summary>
    List<Entry> Entries
    {
        get
        {
            string text = _text.Value.Trim();
            string[] words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            bool Matches(params string[] texts) => words.All(w => texts.Any(t => t.Contains(w, StringComparison.CurrentCultureIgnoreCase)));

            List<Entry> entries = [];
            foreach (var shell in Workspace.Windows.Value)
                foreach (var tab in shell.Tabs)
                    if (!(shell == Shell && tab == Shell.ActiveTab) && Matches(tab.Profile.DisplayName, tab.Profile.Host))
                        entries.Add(new("会话", tab, Icons.Of(tab.Profile.Protocol), tab.Profile.DisplayName, tab.Status.Length > 0 ? tab.Status : "已连接", () =>
                        {
                            shell.Activate(tab);
                            if (shell != Shell) shell.BringToFront();
                        }));

            var used = Workspace.Settings.LastUsed;
            var open = Workspace.Tabs.Select(t => t.Profile.Id).ToHashSet();
            entries.AddRange(Workspace.Search(text).Where(p => !open.Contains(p.Id)).OrderByDescending(p => used.GetValueOrDefault(p.Id)).ThenByDescending(p => p.IsFavorite).Take(MaxComputers)
                .Select(p => new Entry("电脑", p.Id, Icons.Of(p.Protocol), p.DisplayName, Workspace.AddressOf(p), () => Shell.Open(p))));
            if (text.Length > 0)
                entries.AddRange(Workspace.Quick(text).Select(p => new Entry("直接连接", "quick-" + p.Protocol, Icons.Of(p.Protocol), $"用 {Home.NameOf(p.Protocol)} 连接 {Workspace.AddressOf(p)}", p.Username, () => Shell.Open(p))));
            entries.AddRange(Commands.Where(c => Matches(c.Name, c.Section)));
            return entries;
        }
    }

    List<Entry> Commands
    {
        get
        {
            List<Entry> commands = [];
            void Add(string section, SvgDocument icon, string name, Action run, string detail = "") => commands.Add(new(section, (section, commands.Count), icon, name, detail, run));

            if (Shell.ActiveTab is { Session: { } session } tab)
            {
                if (tab.Terminal is not null)
                {
                    Add("当前会话", Icons.Search, "查找", Shell.OpenSearch, Shortcuts.Find);
                    foreach (var snippet in Workspace.Settings.Snippets) Add("当前会话", Icons.Snippets, snippet.Name, () => Shell.RunSnippet(tab, snippet), "常用命令");
                }
                if (session is DesktopSession desktop && !tab.Profile.ViewOnly)
                    Add("当前会话", Icons.Keyboard, "发送 Ctrl+Alt+Del", () => Shell.SendKeys(desktop, Shell.SpecialKeys[0].Keys));
                if (tab.HasFiles && tab.Status.Length == 0) Add("当前会话", Icons.Folder, tab.Files is null ? "打开文件面板" : "关闭文件面板", tab.ToggleFiles);
                if (tab.Profile.Protocol != RemoteProtocol.Rdp) Add("当前会话", Icons.Duplicate, "再开一个", () => Shell.Duplicate(tab));
                Add("当前会话", Shell.IsFullScreen ? Icons.ExitFullScreen : Icons.FullScreen, Shell.IsFullScreen ? "退出全屏" : "全屏", Shell.ToggleFullScreen, Shortcuts.Anywhere + (OperatingSystem.IsMacOS() ? "↵" : "Enter"));
                Add("当前会话", Icons.Disconnect, "断开", () => Shell.Close(tab));
            }

            void AtHome(Action<Shell> act)
            {
                act(Workspace.Main);
                if (Workspace.Main != Shell) Workspace.Main.BringToFront();
            }
            Add("命令", Icons.Add, "添加电脑", () => AtHome(s => s.AddComputer()), Shortcuts.New);
            Add("命令", Icons.Home, "主页", () => AtHome(s => s.OpenSection(new(SectionKind.All))));
            Add("命令", Icons.Key, "凭证", () => AtHome(s => s.OpenSection(new(SectionKind.Credentials))));
            Add("命令", Icons.Settings, "设置", () => AtHome(s => s.OpenSection(new(SectionKind.Settings))));
            Add("命令", Icons.Import, "导入文件", () => AtHome(s => s.ImportFiles()));
            Add("命令", Icons.Export, "导出", () => AtHome(s => s.Show(new ExportRequest(OnlyCredentials: false))));
            return commands;
        }
    }

    void Run(Entry entry)
    {
        Shell.ClosePalette();
        entry.Run();
    }

    void OnKey(KeyEvent e)
    {
        var entries = Entries;
        switch (e.Key)
        {
            case "Escape": Shell.ClosePalette(); break;
            case "Enter" when entries.Count > 0: Run(entries[Index(entries)]); break;
            case "ArrowDown": Move(1); break;
            case "ArrowUp": Move(-1); break;
            default: return;
        }
        e.PreventDefault();
        e.StopPropagation();

        void Move(int by)
        {
            if (entries.Count == 0) return;
            _index.Value = (Index(entries) + by + entries.Count) % entries.Count;
            string id = $"palette-{_index.Value}";
            if (_list.Current is { ScrollController: { } scroll } list && Ui.Modal.Find(list, id) is { } item) _ = scroll.ScrollIntoView(item);
        }
    }

    void ClickOutside(PointerEvent e)
    {
        if (ReferenceEquals(e.Target, e.CurrentTarget)) Shell.ClosePalette();
    }
}
