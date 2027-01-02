using System.Text.Json;

namespace RemoteOne.Core;

/// <summary>用户确认过的服务器证书、SSH 服务器密钥和 Mac 公钥的指纹（首次使用即信任，之后变化要重新确认）。</summary>
public sealed class CertificateTrustStore(string path)
{
    static readonly Lock _gate = new(); // 多个实例可能指向同一个文件

    public string? Find(string endpoint)
    {
        lock (_gate) return Load().GetValueOrDefault(endpoint);
    }

    public void Trust(string endpoint, string fingerprint)
    {
        lock (_gate)
        {
            var all = Load();
            all[endpoint] = fingerprint;
            StoreFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(all, StoreJson.Default.DictionaryStringString));
        }
    }

    public void Remove(string endpoint)
    {
        lock (_gate)
        {
            var all = Load();
            if (all.Remove(endpoint)) StoreFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(all, StoreJson.Default.DictionaryStringString));
        }
    }

    /// <summary>证书记录的键。同一台电脑的不同端口是不同的服务，分开记录。</summary>
    /// <param name="via">经哪台 SSH 服务器去连；直接连时为空。</param>
    public static string Endpoint(string host, int port, string via = "") => $"{host.ToLowerInvariant()}:{port}" + (via.Length > 0 ? " via " + via : "");

    public static string SshEndpoint(string host, int port) => "ssh://" + Endpoint(host, port);

    /// <summary>Mac“屏幕共享”的公钥。</summary>
    public static string MacEndpoint(string host, int port, string via = "") => "mac://" + Endpoint(host, port, via);

    Dictionary<string, string> Load() =>
        File.Exists(path)
            ? JsonSerializer.Deserialize(File.ReadAllBytes(path), StoreJson.Default.DictionaryStringString) ?? []
            : [];
}
