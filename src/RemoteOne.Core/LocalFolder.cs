namespace RemoteOne.Core;

/// <summary>设置里填写的本机文件夹，可以用 ~ 开头。</summary>
public static class LocalFolder
{
    public static string Expand(string path) => path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal)
        ? Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[1..])
        : path;
}
