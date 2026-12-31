using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace RemoteOne.Core.Ssh;

/// <param name="IsDirectory">是目录，或指向目录的链接。</param>
/// <param name="IsLink">是符号链接；删除和下载目录时不跟着它走。</param>
public sealed record RemoteFile(string Name, string Path, bool IsDirectory, bool IsLink, long Size, DateTime Modified)
{
    /// <summary>删除和改名要用它：SftpClient 的同类方法会先解析链接，删掉的是链接指向的文件。</summary>
    internal ISftpFile Source { get; init; } = null!;

    /// <summary>能读出内容的普通文件；管道、设备和指向的东西已经不在的链接不是。</summary>
    internal bool IsRegular { get; init; }
}

/// <summary>服务器上的文件（SFTP）。方法可以同时调用；出错时抛 <see cref="RemoteSessionException"/>。</summary>
public sealed class SshFiles : IDisposable
{
    readonly SftpClient _client;
    readonly SshRoute? _ownRoute;

    /// <param name="ownRoute">只为传输文件而连的路，用完一起断开。</param>
    SshFiles(SftpClient client, SshRoute? ownRoute)
    {
        (_client, _ownRoute) = (client, ownRoute);
        client.KeepAliveInterval = SshSession.KeepAlive;
        Home = client.WorkingDirectory;
    }

    /// <summary>登录后所在的目录。</summary>
    public string Home { get; }

    public void Dispose()
    {
        _client.Dispose();
        _ownRoute?.Dispose();
    }

    /// <summary>只登录文件传输，不打开命令行。</summary>
    public static async Task<SshFiles> ConnectAsync(SshTarget target, ServerIdentity identity, CancellationToken ct)
    {
        var route = new SshRoute(target, identity);
        try { return await OpenAsync(route, route, ct); }
        catch
        {
            route.Dispose();
            throw;
        }
    }

    internal static async Task<SshFiles> OpenAsync(SshRoute route, SshRoute? ownRoute, CancellationToken ct)
    {
        try { return new SshFiles(await route.ConnectAsync(info => new SftpClient(info), null, ct), ownRoute); }
        catch (RemoteSessionException e) when (e.InnerException is SshException and not (SshConnectionException or SshAuthenticationException or SshOperationTimeoutException))
        {
            throw new RemoteSessionException("服务器没有打开文件传输（SFTP）", e);
        }
    }

    public static string Combine(string directory, string name) => directory.TrimEnd('/') + "/" + name;

    public static string Parent(string path) => path.TrimEnd('/').LastIndexOf('/') is > 0 and var end ? path[..end] : "/";

    /// <summary>目录在前，各自按名称排序。</summary>
    public Task<List<RemoteFile>> ListAsync(string path, CancellationToken ct = default) => Run(async () =>
    {
        List<Task<RemoteFile>> reading = []; // 每个链接都要再问一次服务器，一起问才不会慢
        await foreach (var file in _client.ListDirectoryAsync(path, ct))
            if (file.Name is not ("." or "..")) reading.Add(ReadAsync(path, file, ct));
        return (await Task.WhenAll(reading)).OrderByDescending(f => f.IsDirectory).ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }, ct);

    async Task<RemoteFile> ReadAsync(string directory, ISftpFile file, CancellationToken ct)
    {
        var (isDirectory, isRegular, size) = (file.IsDirectory, file.IsRegularFile, file.Length);
        if (file.IsSymbolicLink)
        {
            try
            {
                var target = await _client.GetAttributesAsync(file.FullName, ct);
                (isDirectory, isRegular, size) = (target.IsDirectory, target.IsRegularFile, target.Size);
            }
            catch (SshException) when (_client.IsConnected) { } // 指向的东西不在了
        }
        return new(file.Name, Combine(directory, file.Name), isDirectory, file.IsSymbolicLink, size, file.LastWriteTime) { Source = file, IsRegular = isRegular };
    }

    public Task<bool> ExistsAsync(string path, CancellationToken ct = default) => Run(() => _client.ExistsAsync(path, ct), ct);

    public Task CreateDirectoryAsync(string path) => Run(async () => { await _client.CreateDirectoryAsync(path); return true; }, default);

    public Task RenameAsync(RemoteFile file, string newPath) => Run(async () =>
    {
        if (await _client.ExistsAsync(newPath)) throw new RemoteSessionException("已经有同名的文件或文件夹");
        file.Source.MoveTo(newPath);
        return true;
    }, default);

    /// <summary>目录连同里面的内容一起删除。</summary>
    public Task DeleteAsync(RemoteFile file, CancellationToken ct = default) => Run(async () => { await DeleteCoreAsync(file, ct); return true; }, ct);

    async Task DeleteCoreAsync(RemoteFile file, CancellationToken ct)
    {
        if (file.IsDirectory && !file.IsLink)
            foreach (var child in await ListAsync(file.Path, ct)) await DeleteCoreAsync(child, ct);
        await file.Source.DeleteAsync(ct);
    }

    /// <summary>下载到本机目录，目录连同里面的内容一起下载。重名时另取名字，不覆盖已有的文件。</summary>
    /// <param name="progress">新收到的字节数，在网络线程上调用。</param>
    /// <returns>实际保存的位置。</returns>
    public async Task<string> DownloadAsync(RemoteFile file, string directory, Action<long> progress, CancellationToken ct)
    {
        string path = UniquePath(directory, LocalName(file.Name));
        await DownloadToAsync(file, path, progress, ct);
        return path;
    }

    /// <summary>下载成 <paramref name="path"/>，它还不能存在。</summary>
    public Task DownloadToAsync(RemoteFile file, string path, Action<long> progress, CancellationToken ct) => Run(async () =>
    {
        if (!file.IsDirectory && !file.IsRegular) throw new RemoteSessionException(file.IsLink ? "链接指向的文件不存在" : "这不是普通文件，不能下载");
        await DownloadCoreAsync(file, path, progress, ct);
        return true;
    }, ct);

    async Task DownloadCoreAsync(RemoteFile file, string path, Action<long> progress, CancellationToken ct)
    {
        if (file.IsDirectory)
        {
            Directory.CreateDirectory(path);
            foreach (var child in await ListAsync(file.Path, ct))
                if (child.IsDirectory ? !child.IsLink : child.IsRegular) // 指向目录的链接可能绕回来；管道会一直读不完
                    await DownloadCoreAsync(child, UniquePath(path, LocalName(child.Name)), progress, ct); // 只有大小写不同的名字在 Windows 和 macOS 上会相撞
            return;
        }
        // 先写到旁边，完整了再改名，中途断开不会留下看起来正常的半个文件
        string temp = $"{path}.{Guid.NewGuid():N}.part";
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                await _client.DownloadFileAsync(file.Path, output, new Delta(progress).Download, ct);
            File.Move(temp, path);
        }
        finally { File.Delete(temp); }
    }

    /// <summary>上传到服务器的目录，目录连同里面的内容一起上传，同名的文件会被覆盖。</summary>
    /// <param name="progress">新发出的字节数，在网络线程上调用。</param>
    public Task UploadAsync(string path, string directory, Action<long> progress, CancellationToken ct) => Run(async () =>
    {
        await UploadCoreAsync(path, Combine(directory, System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(path))), progress, ct);
        return true;
    }, ct);

    async Task UploadCoreAsync(string path, string target, Action<long> progress, CancellationToken ct)
    {
        if (Directory.Exists(path))
        {
            if (!await _client.ExistsAsync(target, ct)) await _client.CreateDirectoryAsync(target, ct);
            foreach (string child in Directory.EnumerateFileSystemEntries(path))
                if (File.GetAttributes(child) is var a && (a & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != (FileAttributes.Directory | FileAttributes.ReparsePoint))
                    await UploadCoreAsync(child, Combine(target, System.IO.Path.GetFileName(child)), progress, ct);
            return;
        }
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, useAsync: true);
        bool existed = await _client.ExistsAsync(target, ct);
        try { await _client.UploadFileAsync(input, target, canOverride: true, new Delta(progress).Upload, ct); }
        catch when (!existed && _client.IsConnected)
        {
            try { await _client.DeleteFileAsync(target, default); } catch (SshException) { } // 不留下传了一半的文件
            throw;
        }
    }

    /// <summary>本机文件或目录的总字节数，用来显示进度；读不到的部分不算。</summary>
    public static long LocalSize(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length
                : new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }).Sum(f => f.Length);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>服务器给的名字不能带路径，否则能写到选定目录的外面；本机不允许的字符换掉。</summary>
    public static string LocalName(string name)
    {
        char[] invalid = System.IO.Path.GetInvalidFileNameChars();
        string safe = string.Concat(name.Select(c => c is '/' or '\\' || invalid.Contains(c) ? '_' : c));
        if (OperatingSystem.IsWindows()) safe = safe.TrimEnd('.', ' ');
        return safe is "" or "." or ".." ? "_" : safe;
    }

    internal static string UniquePath(string directory, string name)
    {
        string path = System.IO.Path.Combine(directory, name), stem = System.IO.Path.GetFileNameWithoutExtension(name), extension = System.IO.Path.GetExtension(name);
        if (stem.Length == 0) (stem, extension) = (name, ""); // .bashrc 这样的名字
        for (int i = 2; File.Exists(path) || Directory.Exists(path); i++) path = System.IO.Path.Combine(directory, $"{stem} ({i}){extension}");
        return path;
    }

    async Task<T> Run<T>(Func<Task<T>> action, CancellationToken ct)
    {
        try { return await Task.Run(action, ct); }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (SftpPermissionDeniedException e) { throw new RemoteSessionException("没有权限", e); }
        catch (SftpPathNotFoundException e) { throw new RemoteSessionException("文件或文件夹不存在", e); }
        catch (Exception e) when (e is SshConnectionException or SocketException or ObjectDisposedException || !_client.IsConnected)
        {
            throw new RemoteSessionException("连接已断开", e) { IsNetworkFailure = true };
        }
        catch (Exception e) when (e is SshException or IOException or UnauthorizedAccessException) { throw new RemoteSessionException(e.Message, e); }
    }

    /// <summary>SSH.NET 报告的是单个文件的累计数，换成每次增加了多少。</summary>
    sealed class Delta(Action<long> progress) : IProgress<DownloadFileProgressReport>, IProgress<UploadFileProgressReport>
    {
        long _last;
        public IProgress<DownloadFileProgressReport> Download => this;
        public IProgress<UploadFileProgressReport> Upload => this;
        void IProgress<DownloadFileProgressReport>.Report(DownloadFileProgressReport value) => Report((long)value.TotalBytesDownloaded);
        void IProgress<UploadFileProgressReport>.Report(UploadFileProgressReport value) => Report((long)value.TotalBytesUploaded);

        void Report(long total)
        {
            long last = Volatile.Read(ref _last);
            while (total > last)
            {
                long seen = Interlocked.CompareExchange(ref _last, total, last);
                if (seen == last) { progress(total - last); return; }
                last = seen;
            }
        }
    }
}
