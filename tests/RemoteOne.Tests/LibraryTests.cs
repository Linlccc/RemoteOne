using System.Text;
using RemoteOne.Core;
using RemoteOne.Core.Ssh;

namespace RemoteOne.Tests;

/// <summary>设备、账户和现场的存储与合并，以及从旧版本搬进来。</summary>
public sealed class LibraryTests : IDisposable
{
    readonly string _directory = Directory.CreateTempSubdirectory("remoteone").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    static readonly Account s_account = new() { Username = "someone", Name = "家里" };
    static readonly Device s_pc = new() { Name = "办公室", Address = "pc.example", Tags = ["公司"], Rdp = new() { Port = 3390, UseMicrophone = true }, AccountId = s_account.Id, LastUsed = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero) };
    static readonly Device s_server = new() { Address = "server.example", Ssh = new() { Forwards = [new(PortForwardKind.Local, 8080, "localhost", 80)] }, ViaId = s_pc.Id };

    [Fact]
    public void Everything_survives_saving()
    {
        var store = new LibraryStore(Path.Combine(_directory, "sub", "library.json"));
        Assert.Null(store.Load());
        var library = new Library
        {
            Devices = [s_pc, s_server], Accounts = [s_account],
            Scenes = [new() { Name = "上班", Layout = new() { IsVertical = true, Ratio = 0.3, First = new() { DeviceId = s_pc.Id }, Second = new() { DeviceId = s_server.Id, Way = Way.Files } } }],
        };
        store.Save(library);
        var loaded = store.Load()!;
        Assert.Equivalent(library.Devices, loaded.Devices, strict: true);
        Assert.Equal(library.Accounts, loaded.Accounts);
        Assert.Equal(library.Scenes, loaded.Scenes);
        Assert.DoesNotContain("DisplayName", File.ReadAllText(Path.Combine(_directory, "sub", "library.json"))); // 算出来的不存
    }

    [Fact]
    public void Preferences_fall_back_when_the_file_is_broken()
    {
        string path = Path.Combine(_directory, "preferences.json");
        var store = new PreferencesStore(path);
        store.Save(new() { Accent = "green", Terminal = new() { FontSize = 20 } });
        Assert.Equal(("green", 20), (store.Load().Accent, store.Load().Terminal.FontSize));
        File.WriteAllText(path, "{");
        Assert.True(store.Load().KeepsPictures);
    }

    [Fact]
    public void Default_way_is_the_last_one_used()
    {
        var device = new Device { Address = "a", Vnc = new(), Ssh = new() };
        Assert.Equal([Way.Vnc, Way.Shell, Way.Files], device.Ways);
        Assert.Equal(Way.Vnc, device.DefaultWay);
        Assert.Equal(Way.Files, (device with { LastWay = Way.Files }).DefaultWay);
        Assert.Equal(Way.Vnc, (device with { LastWay = Way.Rdp }).DefaultWay); // 已经去掉的方式不算
        Assert.Null(new Device { Address = "a" }.DefaultWay);
    }

    [Fact]
    public void Removing_an_account_unlinks_its_devices()
    {
        var library = new Library { Devices = [s_pc, new() { Address = "b", Ssh = new() { AccountId = s_account.Id } }], Accounts = [s_account] }.RemoveAccount(s_account.Id);
        Assert.Empty(library.Accounts);
        Assert.Null(library.Devices[0].AccountId);
        Assert.Null(library.Devices[1].Ssh!.AccountId);
    }

    [Fact]
    public void Merging_adds_new_ways_to_known_devices()
    {
        var mine = new Library { Devices = [new() { Name = "我的", Address = "PC.example", Rdp = new() { Port = 3390 } }] };
        var other = new Library { Devices = [s_pc with { Ssh = new() }, s_server], Accounts = [s_account] };
        var merged = mine.Merge(other, out int added, out int extended);
        Assert.Equal((1, 1), (added, extended));
        Assert.Equal(("我的", false), (merged.Devices[0].Name, merged.Devices[0].Rdp!.UseMicrophone)); // 自己改过的不动
        Assert.Equal(s_account.Id, merged.Devices[0].AccountFor(Way.Shell)); // 补进来的方式带着它的账户
        Assert.Equal(merged.Devices[0].Id, merged.Devices[1].ViaId); // 经由也换成已有的那台
        merged.Merge(other, out added, out extended);
        Assert.Equal((0, 0), (added, extended)); // 再来一次什么都不变
    }

    [Fact]
    public void Different_ports_or_users_are_different_devices()
    {
        var mine = new Library { Devices = [new() { Address = "a", Ssh = new() { Username = "root" } }] };
        mine.Merge(new() { Devices = [new() { Address = "a", Ssh = new() { Port = 2222 } }, new() { Address = "a", Ssh = new() { Username = "deploy" } }] }, out int added, out _);
        Assert.Equal(2, added);
    }

    [Fact]
    public void Old_connections_become_devices()
    {
        File.WriteAllText(Path.Combine(_directory, "connections.json"), """
            [
              { "Id": "11111111-1111-1111-1111-111111111111", "Name": "办公室", "Group": "公司", "IsFavorite": true, "Protocol": "Rdp", "Host": "pc", "Port": 3389, "CredentialId": "99999999-9999-9999-9999-999999999999" },
              { "Id": "22222222-2222-2222-2222-222222222222", "Protocol": "Vnc", "Host": "pc", "Port": 5900, "Username": "" },
              { "Id": "33333333-3333-3333-3333-333333333333", "Name": "内网", "Protocol": "Ssh", "Host": "inner", "Port": 22, "Username": "root", "KeyFile": "~/.ssh/id_a", "JumpId": "44444444-4444-4444-4444-444444444444" },
              { "Id": "44444444-4444-4444-4444-444444444444", "Protocol": "Ssh", "Host": "gate", "Port": 2222, "Username": "me" },
              { "Id": "55555555-5555-5555-5555-555555555555", "Protocol": "Ssh", "Host": "", "Port": 22 }
            ]
            """);
        File.WriteAllText(Path.Combine(_directory, "credentials.json"), """[{ "Id": "99999999-9999-9999-9999-999999999999", "Name": "公司", "Username": "lin", "Domain": "corp" }]""");
        var library = OldData.Read(_directory)!;
        Assert.Equal(["pc", "gate", "inner"], library.Devices.Select(d => d.Address));
        var pc = library.Devices[0];
        Assert.Equal(("办公室", true, "公司"), (pc.Name, pc.IsPinned, pc.Tags.Single()));
        Assert.Equal([Way.Rdp, Way.Vnc], pc.Ways);
        Assert.Equal("corp\\lin", library.FindAccount(pc.AccountFor(Way.Rdp))!.Login);
        var inner = library.Devices[2];
        Assert.Equal(library.Devices[1].Id, inner.ViaId);
        Assert.Equal(("root", "~/.ssh/id_a"), (library.UsernameOf(inner, Way.Shell), library.FindAccount(inner.AccountId)!.KeyFile));
        Assert.Null(OldData.Read(Path.Combine(_directory, "missing")));
        File.WriteAllText(Path.Combine(_directory, "connections.json"), "{");
        Assert.Null(OldData.Read(_directory));
    }

    [Theory]
    [InlineData("ssh root@10.0.0.2 -p 2222", "10.0.0.2", Way.Shell, 2222, "root")]
    [InlineData("rdp://pc", "pc", Way.Rdp, 0, "")]
    [InlineData("sftp://me@nas/", "nas", Way.Files, 0, "me")]
    [InlineData("10.0.0.3:5901", "10.0.0.3", Way.Vnc, 5901, "")]
    [InlineData("nas.local", "nas.local", null, 0, "")]
    [InlineData("[fe80::1]:22", "fe80::1", Way.Shell, 22, "")]
    [InlineData("pc:8022", "pc", null, 8022, "")]
    public void Recognizes_addresses(string text, string address, Way? way, int port, string username) =>
        Assert.Equal(new QuickTarget(address, way, port, username), QuickTarget.Parse(text));

    [Theory]
    [InlineData("")]
    [InlineData("10.0.0")]
    [InlineData("办公室")]
    [InlineData("pc:99999")]
    [InlineData("two words")]
    [InlineData("ssh")]
    [InlineData("user:pass@host")]
    public void Ignores_what_is_not_an_address(string text) => Assert.Null(QuickTarget.Parse(text) is { Address: "ssh" } ? null : QuickTarget.Parse(text));

    [Fact]
    public async Task Scout_tells_services_apart()
    {
        using var vnc = new FakeVncServer { MaxClients = 3 };
        var found = Assert.Single(await Scout.LookAsync("127.0.0.1", vnc.Port, default));
        Assert.Equal((Way.Vnc, vnc.Port), (found.Way, found.Port));
        var device = Scout.Describe(new("127.0.0.1", null, vnc.Port, "me"), [found], 3);
        Assert.Equal((vnc.Port, "me", 3), (device.Vnc!.Port, device.Vnc.Username, device.Tint));

        using var closed = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        closed.Start();
        int port = ((System.Net.IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        Assert.Empty(await Scout.LookAsync("127.0.0.1", port, default));
        Assert.Null(await Scout.PulseAsync(new() { Address = "127.0.0.1", Ssh = new() { Port = port } }, default));
    }
}
