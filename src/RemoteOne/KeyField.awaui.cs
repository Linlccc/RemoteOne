using AwAUI.Platform;
using AwAUI.UI;

namespace RemoteOne;

/// <summary>填写密钥文件的位置：直接输入、选择、拖进来，或点下面找到的。只记位置，不读内容。</summary>
public sealed partial class KeyField
{
    public string Id { get; set; } = "";
    public string PickId { get; set; } = "";

    /// <summary>找到的密钥按钮的编号前缀。</summary>
    public string UseId { get; set; } = "";
    public string Value { get; set; } = "";
    public List<string> Keys { get; set; } = [];
    public Action<string>? Changed { get; set; }
    public Action<string>? Failed { get; set; }
    public Action? Submit { get; set; }

    readonly State<bool> _target = new(false);

    void Drag(DragEvent e)
    {
        bool accepts = FileBrowser.LocalPaths(e.Data) is [var path] && !Directory.Exists(path);
        e.Effect = accepts ? DragDropEffects.Link : DragDropEffects.None;
        if (accepts && (e.AllowedEffects & DragDropEffects.Link) == 0) e.Effect = DragDropEffects.Copy;
        _target.Value = accepts;
        e.StopPropagation();
    }

    void Drop(DragEvent e)
    {
        _target.Value = false;
        e.StopPropagation();
        if (FileBrowser.LocalPaths(e.Data) is [var path] && !Directory.Exists(path)) Changed?.Invoke(path);
    }

    /// <summary>选用找到的密钥，再点一次取消。</summary>
    void Use(string path) => Changed?.Invoke(Value.Trim() == path ? "" : path);

    async void Pick()
    {
        try
        {
            if (await Root!.Host!.Platform.Files.OpenFilesAsync(new FilePickerOptions { Title = "选择 SSH 私钥" }) is [{ Path: { Length: > 0 } path }, ..]) Changed?.Invoke(path);
        }
        catch (Exception e) { Failed?.Invoke("选择文件失败：" + e.Message); } // async void：不能让程序退出
    }
}
