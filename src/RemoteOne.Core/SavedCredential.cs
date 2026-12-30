namespace RemoteOne.Core;

/// <summary>一份可以给多条连接共用的登录账户。密码不在这里，由系统的安全存储保管。</summary>
public sealed record SavedCredential
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public string Username { get; init; } = "";
    public string Domain { get; init; } = "";

    /// <summary>SSH 私钥文件的位置，可以用 ~ 开头。只记位置，不保存私钥的内容；填写时密码是私钥的口令。</summary>
    public string KeyFile { get; init; } = "";

    public string Account => Domain.Length > 0 ? $"{Domain}\\{Username}" : Username;
    public string DisplayName => Name.Length > 0 ? Name : Account.Length > 0 ? Account : "未命名凭证";
}
