using AwAUI;
using AwAUI.Desktop;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.UI;

namespace RemoteOne;

public static class Program
{
    public static int Main(string[] args)
    {
        if (OperatingSystem.IsMacOS()) MacGraphics.AvoidPipelineCacheCrash();
        return AwAppBuilder.Create()
            .UseSynchronizationContext() // await 之后回到界面线程
            .Run<App>(args);
    }
}

public sealed class App : Application
{
    protected override Node CreateMainView() => new MainPage
    {
        DataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RemoteOne"),
        PickSavePath = OperatingSystem.IsMacOS() ? MacSavePanel.PickAsync : null,
        StartFileDrag = OperatingSystem.IsMacOS() ? MacFileDrag.Start : null,
    };

    protected override void ConfigureMainWindow(WindowOptions options)
    {
        options.Title = "RemoteOne";
        options.Size = new Size(1180, 760);
        options.AppId = "remoteone"; // Wayland 靠它找到 remoteone.desktop 里的图标
        if (!OperatingSystem.IsMacOS()) options.Icon = LoadIcon(); // macOS 用程序包里的图标
    }

    static Bitmap LoadIcon()
    {
        using var stream = typeof(App).Assembly.GetManifestResourceStream("icon.png")!;
        var png = new byte[stream.Length];
        stream.ReadExactly(png);
        return ImageDecoder.Decode(png);
    }
}
