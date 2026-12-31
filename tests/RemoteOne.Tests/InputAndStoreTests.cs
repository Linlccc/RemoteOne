using RemoteOne.Core;

namespace RemoteOne.Tests;

public sealed class InputAndStoreTests : IDisposable
{
    readonly string _directory = Directory.CreateTempSubdirectory("remoteone").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void Releasing_meta_releases_keys_macos_never_reports()
    {
        List<KeyInput> sent = [];
        var keys = new PressedKeys(sent.Add);
        keys.Handle(new("MetaLeft", "Meta", true));
        keys.Handle(new("ShiftLeft", "Shift", true));
        keys.Handle(new("KeyC", "c", true));
        sent.Clear();
        keys.Handle(new("MetaLeft", "Meta", false));
        Assert.Equal([new("KeyC", "c", false), new("MetaLeft", "Meta", false)], sent);
        keys.ReleaseAll();
        Assert.Equal(new("ShiftLeft", "Shift", false), sent[^1]);
    }

    [Fact]
    public void Release_uses_the_key_that_was_pressed()
    {
        List<KeyInput> sent = [];
        var keys = new PressedKeys(sent.Add);
        keys.Handle(new("Digit1", "!", true));
        keys.Handle(new("Digit1", "1", false)); // Shift 先抬起
        Assert.Equal(new("Digit1", "!", false), sent[^1]);
    }

    [Fact]
    public void Profiles_round_trip()
    {
        var store = new ProfileStore(Path.Combine(_directory, "sub", "profiles.json"));
        Assert.Empty(store.Load());
        var profile = new ConnectionProfile { Name = "办公室", Protocol = RemoteProtocol.Vnc, Host = "h", Port = 5901, Username = "u" };
        store.Save([profile]);
        Assert.Equivalent(new[] { profile }, store.Load(), strict: true);
    }

    [Fact]
    public void Options_missing_from_an_older_file_are_on()
    {
        string path = Path.Combine(_directory, "profiles.json");
        var store = new ProfileStore(path);
        store.Save([new() { Host = "h", SyncClipboard = false, PlayAudio = false }]);
        var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        var entry = saved.AsArray()[0]!.AsObject();
        string key = entry.Single(p => p.Key.Equals("PlayAudio", StringComparison.OrdinalIgnoreCase)).Key;
        Assert.False(store.Load()[0].PlayAudio);
        entry.Remove(key);
        File.WriteAllText(path, saved.ToJsonString());
        Assert.True(store.Load()[0].PlayAudio);
        Assert.False(store.Load()[0].SyncClipboard);
    }

    [Fact]
    public void Stores_sharing_a_file_do_not_break_each_other()
    {
        string path = Path.Combine(_directory, "shared.json");
        Parallel.For(0, 64, i => new CertificateTrustStore(path).Trust($"host{i}:3389", $"fingerprint{i}"));

        var store = new CertificateTrustStore(path);
        Assert.All(Enumerable.Range(0, 64), i => Assert.Equal($"fingerprint{i}", store.Find($"host{i}:3389")));
        Assert.Equal([path], Directory.GetFiles(_directory)); // 没有留下临时文件
    }

    [Fact]
    public void Passwords_are_encrypted_on_disk()
    {
        string path = Path.Combine(_directory, "passwords.json"), keyPath = Path.Combine(_directory, "passwords.key");
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        var store = new PasswordStore(path, keyPath);
        Assert.Null(store.Get(first));
        store.Set(first, "密码 hunter2");
        store.Set(second, "");

        var reopened = new PasswordStore(path, keyPath);
        Assert.Equal("密码 hunter2", reopened.Get(first));
        Assert.Equal("", reopened.Get(second));
        Assert.DoesNotContain("hunter2", File.ReadAllText(path));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyPath));
        }

        // 密文挪给另一份凭证用不了
        string text = File.ReadAllText(path);
        File.WriteAllText(path, text.Replace(first.ToString(), Guid.Empty.ToString()));
        Assert.Null(store.Get(Guid.Empty));
        File.WriteAllText(path, text);

        store.Remove(second);
        Assert.Null(store.Get(second));

        // 密钥丢了就当没有保存过，重新填写后恢复正常
        File.Delete(keyPath);
        Assert.Null(store.Get(first));
        store.Set(first, "new");
        Assert.Equal("new", store.Get(first));
        File.WriteAllText(path, "{");
        Assert.Null(store.Get(first));
    }
}
