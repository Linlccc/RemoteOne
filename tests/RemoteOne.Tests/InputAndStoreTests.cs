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
        Assert.Equal([profile], store.Load());
    }
}
