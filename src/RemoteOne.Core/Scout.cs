using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;

namespace RemoteOne.Core;

/// <summary>某个地址上开着的一种服务。</summary>
public sealed record Finding(Way Way, int Port, SystemKind System, TimeSpan Latency);

/// <summary>附近找到的一台设备。</summary>
public sealed record Neighbor(string Address, string Name, List<Finding> Findings);

/// <summary>看看一台设备开着哪些服务、在不在线。只连上就走，不登录。</summary>
public static class Scout
{
    static readonly TimeSpan LookTimeout = TimeSpan.FromSeconds(3), GreetingTimeout = TimeSpan.FromSeconds(1.5), NearbyTimeout = TimeSpan.FromMilliseconds(600);

    static readonly Way[] s_ways = [Way.Rdp, Way.Vnc, Way.Shell];

    /// <summary>这台设备开着哪几种服务。</summary>
    /// <param name="port">只看这一个端口；0 表示看各种服务默认的端口。</param>
    public static async Task<List<Finding>> LookAsync(string host, int port, CancellationToken ct)
    {
        var found = await Task.WhenAll(s_ways.Select(w => TryAsync(host, w, port > 0 ? port : Device.DefaultPort(w), LookTimeout, ct)));
        List<Finding> result = [.. found.OfType<Finding>()];
        // 同一个端口只会是一种服务：先打招呼的是 SSH 或 VNC，什么都不说的当作 RDP
        return port == 0 || result.Count < 2 ? result : [.. result.Where(f => f.Way != Way.Rdp).DefaultIfEmpty(result[0]).Take(1)];
    }

    public static SystemKind SystemOf(List<Finding> findings) =>
        findings.Select(f => f.System).FirstOrDefault(s => s != SystemKind.Unknown) is var known && known != SystemKind.Unknown ? known
        : findings.Exists(f => f.Way == Way.Rdp) ? SystemKind.Windows : SystemKind.Unknown;

    /// <summary>按找到的服务配好一台设备。</summary>
    public static Device Describe(QuickTarget target, List<Finding> findings, int tint)
    {
        var device = new Device { Address = target.Address, System = SystemOf(findings), Tint = tint };
        foreach (var f in findings) device = device.With(f.Way, Device.NewOptions(f.Way) with { Port = f.Port, Username = target.Username });
        return device;
    }

    static async Task<Finding?> TryAsync(string host, Way way, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        using var client = new TcpClient();
        long start = Stopwatch.GetTimestamp();
        try { await client.ConnectAsync(host, port, limit.Token); }
        catch (Exception e) when (e is SocketException or OperationCanceledException or ArgumentException) { return null; }
        var latency = Stopwatch.GetElapsedTime(start);
        if (way == Way.Rdp) return new(way, port, SystemKind.Unknown, latency);
        string greeting = await ReadGreetingAsync(client.GetStream(), ct);
        return way == Way.Vnc
            ? greeting.StartsWith("RFB ", StringComparison.Ordinal) ? new(way, port, greeting.StartsWith("RFB 003.889", StringComparison.Ordinal) ? SystemKind.Mac : SystemKind.Unknown, latency) : null
            : greeting.StartsWith("SSH-", StringComparison.Ordinal) ? new(way, port, SystemOf(greeting), latency) : null;
    }

    /// <summary>SSH 和 VNC 的服务器会先说一句自己是什么。</summary>
    static async Task<string> ReadGreetingAsync(NetworkStream stream, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(GreetingTimeout);
        var buffer = new byte[128];
        try { return Encoding.ASCII.GetString(buffer, 0, await stream.ReadAsync(buffer, limit.Token)); }
        catch (Exception e) when (e is IOException or OperationCanceledException or SocketException) { return ""; }
    }

    internal static SystemKind SystemOf(string sshGreeting) =>
        sshGreeting.Contains("Windows", StringComparison.OrdinalIgnoreCase) ? SystemKind.Windows
        : new[] { "Ubuntu", "Debian", "Raspbian", "dropbear", "deb" }.Any(w => sshGreeting.Contains(w, StringComparison.OrdinalIgnoreCase)) ? SystemKind.Linux
        : SystemKind.Unknown;

    /// <summary>
    /// 连一下要多久；不在线时为 null。有的 VNC 服务器会把反复连上又不登录的当作攻击，封掉这个地址，
    /// 所以只有 VNC 的设备改用 ping，它不回答也不能说明不在线，这时返回 <see cref="Timeout.InfiniteTimeSpan"/> 表示不知道。
    /// </summary>
    public static async Task<TimeSpan?> PulseAsync(Device device, CancellationToken ct)
    {
        int port = device.Ssh?.Port ?? device.Rdp?.Port ?? 0;
        if (port > 0)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(LookTimeout);
            using var client = new TcpClient();
            long start = Stopwatch.GetTimestamp();
            try { await client.ConnectAsync(device.Address, port, limit.Token); }
            catch (Exception e) when (e is SocketException or OperationCanceledException or ArgumentException) { return null; }
            return Stopwatch.GetElapsedTime(start);
        }
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(device.Address, LookTimeout, cancellationToken: ct);
            return reply.Status == IPStatus.Success ? TimeSpan.FromMilliseconds(Math.Max(1, reply.RoundtripTime)) : Timeout.InfiniteTimeSpan;
        }
        catch (Exception e) when (e is PingException or OperationCanceledException or ArgumentException or PlatformNotSupportedException or InvalidOperationException) { return Timeout.InfiniteTimeSpan; }
    }

    // ---------------------------------------------------------------- 附近

    /// <summary>本机所在的各个内网网段里的其他地址，每个网段最多 254 个。</summary>
    public static List<IPAddress> NearbyAddresses()
    {
        HashSet<IPAddress> own = [], result = [];
        foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (network.OperationalStatus != OperationalStatus.Up || network.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp) continue;
            foreach (var unicast in network.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || !IsPrivate(unicast.Address)) continue;
                own.Add(unicast.Address);
                byte[] bytes = unicast.Address.GetAddressBytes();
                for (int last = 1; last < 255; last++) result.Add(new([bytes[0], bytes[1], bytes[2], (byte)last]));
            }
        }
        result.ExceptWith(own);
        return [.. result.OrderBy(a => BitConverter.ToUInt32([.. a.GetAddressBytes().Reverse()]))];
    }

    internal static bool IsPrivate(IPAddress address) => address.GetAddressBytes() is var b
        && (b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] is >= 16 and < 32);

    /// <summary>依次看看这些地址，找到一台给出一台。</summary>
    public static async IAsyncEnumerable<Neighbor> NearbyAsync(List<IPAddress> addresses, [EnumeratorCancellation] CancellationToken ct)
    {
        const int AtOnce = 48;
        var found = System.Threading.Channels.Channel.CreateUnbounded<Neighbor>();
        var work = Parallel.ForEachAsync(addresses, new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = ct }, async (address, stop) =>
        {
            string host = address.ToString();
            var findings = await Task.WhenAll(s_ways.Select(w => TryAsync(host, w, Device.DefaultPort(w), NearbyTimeout, stop)));
            if (findings.All(f => f is null)) return;
            found.Writer.TryWrite(new(host, await NameOfAsync(address, stop), [.. findings.OfType<Finding>()]));
        }).ContinueWith(t => found.Writer.TryComplete(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        await foreach (var neighbor in found.Reader.ReadAllAsync(ct)) yield return neighbor;
        await work;
    }

    static async Task<string> NameOfAsync(IPAddress address, CancellationToken ct)
    {
        try
        {
            string name = (await Dns.GetHostEntryAsync(address.ToString(), ct).WaitAsync(TimeSpan.FromSeconds(1.5), ct)).HostName;
            return IPAddress.TryParse(name, out _) ? "" : name.Split('.')[0];
        }
        catch (Exception e) when (e is SocketException or TimeoutException or OperationCanceledException or ArgumentException) { return ""; }
    }
}
