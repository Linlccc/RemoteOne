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
        TemporaryFiles.Clean(); // 上次没来得及删的
        try
        {
            return AwAppBuilder.Create()
                .UseSynchronizationContext() // await 之后回到界面线程
                .UseShutdownMode(ShutdownMode.OnMainWindowClose) // 独立窗口靠主窗口里的连接列表和凭证
                .Run<App>(args);
        }
        finally { TemporaryFiles.Clean(); }
    }
}

public sealed class App : Application
{
    protected override Node CreateMainView() => new MainPage
    {
        DataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RemoteOne"),
        PickSavePath = OperatingSystem.IsMacOS() ? MacSavePanel.PickAsync : null,
        StartFileDrag = OperatingSystem.IsMacOS() ? MacFileDrag.StartAsync : OperatingSystem.IsWindows() ? WindowsFileDrag.StartAsync : null,
        OpenWindow = OpenWindow,
    };

    static void OpenWindow(MainPage page, Point? at)
    {
        var options = CreateOptions(new Size(1000, 680));
        if (at is not null) (options.Position, options.StartupLocation) = (at, WindowStartupLocation.Manual);
        new Window(options) { Content = page }.Show();
    }

    protected override void ConfigureMainWindow(WindowOptions options)
    {
        options.Size = new Size(1180, 760);
        Configure(options);
    }

    static WindowOptions CreateOptions(Size size)
    {
        var options = new WindowOptions { Size = size };
        Configure(options);
        return options;
    }

    static void Configure(WindowOptions options)
    {
        options.Title = "RemoteOne";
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
