using Renci.SshNet;
using Renci.SshNet.Common;

namespace RemoteOne.Core.Ssh;

/// <summary>SSH 私钥文件。支持 OpenSSH、PEM 和 PuTTY（.ppk）格式。</summary>
public static class SshKeyFile
{
    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>系统的 SSH 程序存放密钥的目录。</summary>
    public static string DefaultDirectory => Path.Combine(Home, ".ssh");

    /// <summary>把开头的 ~ 换成用户目录。</summary>
    public static string Expand(string path) =>
        path.Trim() is ['~', '/' or '\\', .. var rest] ? Path.Combine(Home, rest) : path.Trim();

    /// <summary>目录里的私钥：旁边有同名 .pub 的文件。读不到目录时返回空。</summary>
    public static List<string> Find(string directory)
    {
        try
        {
            return [.. Directory.EnumerateFiles(directory, "*.pub").Select(p => p[..^".pub".Length]).Where(File.Exists)
                .Order(StringComparer.Ordinal)
                .Select(p => Path.GetRelativePath(Home, p) is var relative && !relative.StartsWith("..") && !Path.IsPathRooted(relative) ? "~/" + relative.Replace('\\', '/') : p)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>读取密钥。没有给出需要的口令时返回 null，其他问题抛 <see cref="RemoteSessionException"/>。</summary>
    public static PrivateKeyFile? Open(string path, string passphrase)
    {
        byte[] content;
        try { content = File.ReadAllBytes(Expand(path)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new RemoteSessionException($"读不到密钥文件 {path}：" + (e is FileNotFoundException or DirectoryNotFoundException ? "文件不存在" : e.Message), e);
        }
        if (content.AsSpan().StartsWith("ssh-"u8) || content.AsSpan().StartsWith("ecdsa-"u8))
            throw new RemoteSessionException($"{path} 是公钥，请选择没有 .pub 的那个文件");
        try { return new PrivateKeyFile(new MemoryStream(content), passphrase.Length > 0 ? passphrase : null); }
        catch (SshPassPhraseNullOrEmptyException) { return null; }
        catch (Exception e) // 口令不对时，不同格式抛出的类型不一样
        {
            throw new RemoteSessionException(passphrase.Length > 0 ? "密钥的口令不对，或文件已损坏" : $"{path} 不是能用的私钥：{e.Message}", e);
        }
    }
}
