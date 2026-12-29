using AwAUI;
using AwAUI.Desktop;
using AwAUI.Platform;
using AwAUI.UI;

namespace RemoteOne;

public static class Program
{
    public static int Main(string[] args) =>
        AwAppBuilder.Create()
            .UseSynchronizationContext() // await 之后回到界面线程
            .Run<App>(args);
}

public sealed class App : Application
{
    protected override Node CreateMainView() => new MainPage
    {
        DataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RemoteOne"),
        PickSavePath = OperatingSystem.IsMacOS() ? MacSavePanel.PickAsync : null,
    };

    protected override void ConfigureMainWindow(WindowOptions options)
    {
        options.Title = "RemoteOne";
        options.Size = new Size(1180, 760);
    }
}
