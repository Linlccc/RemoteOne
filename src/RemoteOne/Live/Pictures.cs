using AwAUI;
using AwAUI.Graphics;
using AwAUI.Imaging;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>缩小的远程画面。</summary>
internal static class Picture
{
    /// <summary>缩小到正好够显示；每个点取四处的平均，细线不会时有时无。还没有画面时返回 null。</summary>
    /// <param name="reused">大小一样时写进这一张。</param>
    public static Bitmap? Shrink(RemoteFramebuffer source, int maxWidth, int maxHeight, Bitmap? reused = null)
    {
        lock (source.Gate)
        {
            if (source.Width == 0) return null;
            double scale = Math.Max(1, Math.Max((double)source.Width / maxWidth, (double)source.Height / maxHeight));
            int width = Math.Max(1, (int)(source.Width / scale)), height = Math.Max(1, (int)(source.Height / scale));
            var result = reused is not null && reused.Width == width && reused.Height == height ? reused
                : new(new PixelSize(width, height), source.Order == PixelOrder.Bgra ? PixelFormat.Bgra8888 : PixelFormat.Rgba8888);
            int half = (int)(scale / 2);
            for (int y = 0; y < height; y++)
            {
                var row = result.GetRow(y);
                int top = (int)(y * scale) * source.Width, bottom = Math.Min((int)(y * scale) + half, source.Height - 1) * source.Width;
                for (int x = 0; x < width; x++)
                {
                    int left = (int)(x * scale), right = Math.Min(left + half, source.Width - 1);
                    for (int c = 0; c < 3; c++)
                        row[x * 4 + c] = (byte)((source.Pixels[(top + left) * 4 + c] + source.Pixels[(top + right) * 4 + c] + source.Pixels[(bottom + left) * 4 + c] + source.Pixels[(bottom + right) * 4 + c]) / 4);
                    row[x * 4 + 3] = 255;
                }
            }
            result.Invalidate();
            return result;
        }
    }

    /// <summary>整张几乎全黑，例如对方熄了屏。</summary>
    public static bool IsDark(Bitmap picture)
    {
        const int Dark = 12, Step = 6;
        for (int y = 0; y < picture.Height; y += Step)
        {
            var row = picture.GetRow(y);
            for (int x = 0; x < picture.Width; x += Step)
                if (row[x * 4] > Dark || row[x * 4 + 1] > Dark || row[x * 4 + 2] > Dark) return false;
        }
        return true;
    }

    /// <summary>铺满整个框，多出来的裁掉，偏向上方。</summary>
    public static Rect Cover(Rect box, Bitmap picture)
    {
        float scale = Math.Max(box.Width / picture.Width, box.Height / picture.Height), w = picture.Width * scale, h = picture.Height * scale;
        return new Rect(box.X + (box.Width - w) / 2, box.Y, w, h);
    }
}

/// <summary>每台设备最后看到的画面。远端屏幕上可能有私密的内容，所以和密码用同一把密钥加密后才写进文件。</summary>
internal sealed class PictureStore(string directory, PasswordStore cipher)
{
    const int MaxWidth = 960, MaxHeight = 600;

    readonly Dictionary<Guid, Bitmap?> _loaded = [];

    string PathOf(Guid id) => Path.Combine(directory, id.ToString("N"));

    /// <summary>没有保存过或读不出来时为 null。在界面线程上调用。</summary>
    public Bitmap? Get(Guid id)
    {
        if (_loaded.TryGetValue(id, out var known)) return known;
        Bitmap? picture = null;
        try
        {
            if (File.Exists(PathOf(id)) && cipher.Open(id, File.ReadAllBytes(PathOf(id))) is { } png) picture = ImageDecoder.Decode(png);
        }
        catch (Exception) { } // 只影响好不好看
        return _loaded[id] = picture;
    }

    public void Save(Guid id, RemoteFramebuffer source)
    {
        if (Picture.Shrink(source, MaxWidth, MaxHeight) is not { } picture || Picture.IsDark(picture)) return; // 黑屏还不如留着上次的
        _loaded[id] = picture; // 旧的可能还显示着，由垃圾回收处理
        byte[] png = PngCodec.Encode(picture);
        try { PrivateFile.Write(PathOf(id), cipher.Seal(id, png)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Forget(Guid id)
    {
        _loaded.Remove(id);
        try { File.Delete(PathOf(id)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void ForgetAll()
    {
        _loaded.Clear();
        try { Directory.Delete(directory, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
