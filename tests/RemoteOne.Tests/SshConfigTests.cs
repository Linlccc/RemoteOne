using RemoteOne.Core;
using RemoteOne.Core.Ssh;

namespace RemoteOne.Tests;

public sealed class SshConfigTests : IDisposable
{
    readonly string _directory = Directory.CreateTempSubdirectory("remoteone-config").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    List<SshConfigHost> Read(string config, bool agent = false)
    {
        File.WriteAllText(Path.Combine(_directory, "config"), config);
        return SshConfig.Read(_directory, agent);
    }

    string Key(string name)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllText(path, "");
        return path;
    }

    [Fact]
    public void First_value_wins_and_patterns_only_give_defaults()
    {
        var hosts = Read("""
            # 注释
            User everyone
            Host web db
                HostName %h.example.com
                Port 2222
            Host=nas
                hostname = "10.0.0.2"   # 行尾注释
                User late
            Host *.lan !secret.lan
                Port 2022
            Host box.lan secret.lan
            Host *
                Port 9
            """);
        Assert.Equal(["web", "db", "nas", "box.lan", "secret.lan"], hosts.Select(h => h.Name));
        Assert.Equal(["web.example.com", "db.example.com", "10.0.0.2", "box.lan", "secret.lan"], hosts.Select(h => h.Host));
        Assert.Equal([2222, 2222, 9, 2022, 9], hosts.Select(h => h.Port));
        Assert.All(hosts, h => Assert.Equal("everyone", h.Username));
    }

    [Fact]
    public void Chooses_the_login_the_way_ssh_would()
    {
        string key = Key("work"), pub = Key("token.pub");
        var hosts = Read($"""
            Host file
                IdentityFile {_directory}/missing
                IdentityFile {key}
            Host lost
                IdentityFile {_directory}/missing
                IdentityAgent none
            Host token
                IdentityFile {pub}
                IdentityAgent "~/Library/some agent.sock"
            Host plain
            Host silent
                IdentityAgent none
            """, agent: true).ToDictionary(h => h.Name);
        Assert.Equal(key, hosts["file"].KeyFile);
        Assert.Equal(_directory + "/missing", hosts["lost"].KeyFile);
        Assert.Contains("找不到密钥文件", Assert.Single(hosts["lost"].Notes));
        Assert.Equal("ssh-agent:~/Library/some agent.sock", hosts["token"].KeyFile);
        Assert.Equal("ssh-agent", hosts["plain"].KeyFile);
        Assert.Equal("", hosts["silent"].KeyFile);
        string usual = Key("id_ed25519");
        Assert.Equal(usual, Read("Host plain").Single().KeyFile);
    }

    [Fact]
    public void Jump_hosts_become_a_chain()
    {
        var hosts = Read("""
            Host gate
                HostName gate.example.com
                User keeper
            Host one
                ProxyJump gate
            Host two
                ProxyJump me@first:2200,gate
            Host old
                ProxyCommand ssh -q -W %h:%p gate
            Host odd
                ProxyCommand nc -X 5 %h %p
            Host direct
                ProxyJump none
            Host six
                ProxyJump [fe80::1]:23
            Host *
                ProxyJump gate
            """).ToDictionary(h => h.Name);
        Assert.Null(hosts["gate"].Jump); // 不会经过自己
        Assert.Equal(("gate.example.com", "keeper"), (hosts["one"].Jump!.Host, hosts["one"].Jump!.Username));
        var last = hosts["two"].Jump!;
        Assert.Equal(("gate", "first", "me", 2200), (last.Name, last.Jump!.Host, last.Jump.Username, last.Jump.Port));
        Assert.Equal("gate", hosts["old"].Jump!.Name);
        Assert.Null(hosts["odd"].Jump);
        Assert.Contains("ProxyCommand", Assert.Single(hosts["odd"].Notes));
        Assert.Null(hosts["direct"].Jump);
        Assert.Equal(("fe80::1", 23), (hosts["six"].Jump!.Host, hosts["six"].Jump!.Port));
    }

    [Fact]
    public void A_loop_of_jump_hosts_ends()
    {
        var a = Read("Host a\nProxyJump b\nHost b\nProxyJump a")[0];
        Assert.Equal("b", a.Jump!.Name);
        Assert.Null(a.Jump.Jump);
    }

    [Fact]
    public void Forwards_are_kept_when_they_can_be()
    {
        var host = Read("""
            Host a
                LocalForward 8080 web:80
                LocalForward 0.0.0.0:5433 [::1]:5432
                LocalForward /tmp/a.sock web:80
                RemoteForward 9000 localhost:3000
                DynamicForward 1080
                ForwardAgent yes
            """).Single();
        PortForward[] expected =
        [
            new(PortForwardKind.Local, 8080, "web", 80), new(PortForwardKind.Local, 5433, "::1", 5432),
            new(PortForwardKind.Remote, 9000, "localhost", 3000), new(PortForwardKind.Dynamic, 1080),
        ];
        Assert.Equal(expected, host.Forwards);
        Assert.True(host.ForwardAgent);
        Assert.Equal(2, host.Notes.Count); // 改为只接受本机、不支持的套接字
    }

    [Fact]
    public void Includes_and_matches()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "conf.d"));
        File.WriteAllText(Path.Combine(_directory, "conf.d", "b.conf"), "Host second\n  Port 2");
        File.WriteAllText(Path.Combine(_directory, "conf.d", "a.conf"), "Host first\n  Port 1");
        File.WriteAllText(Path.Combine(_directory, "inner"), "User inside");
        var hosts = Read("""
            Include conf.d/*.conf
            Include missing
            Host outer
                Include inner
            Match originalhost first,second
                User matched
            Match exec "touch never"
                User wrong
            Match all
                User rest
            """).ToDictionary(h => h.Name);
        Assert.Equal(["first", "second", "outer"], hosts.Keys);
        Assert.Equal((1, "matched"), (hosts["first"].Port, hosts["first"].Username));
        Assert.Equal((2, "matched"), (hosts["second"].Port, hosts["second"].Username));
        Assert.Equal("inside", hosts["outer"].Username);
        Assert.All(hosts.Values, h => Assert.Contains("Match", Assert.Single(h.Notes)));
    }

    [Fact]
    public void A_file_that_includes_itself_ends() => Assert.Equal("a", Read("Host a\nInclude config").Single().Name);
}
