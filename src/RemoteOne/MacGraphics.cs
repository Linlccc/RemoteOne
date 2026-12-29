using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RemoteOne;

/// <summary>
/// 没有真实显卡的 Intel Mac（例如虚拟机）上，Metal 设备没有目标架构。AwAUI 0.3.32 保存显卡管线缓存时
/// 会触发系统断言（Target device architecture is nil），直接终止进程，也没有开关可以关掉，只能改用软件渲染。
/// </summary>
[SupportedOSPlatform("macos")]
internal static class MacGraphics
{
    public static bool NeedsSoftwareRenderer() => RuntimeInformation.ProcessArchitecture == Architecture.X64 && !HasTargetArchitecture();

    internal static bool HasTargetArchitecture()
    {
        NativeLibrary.Load("/System/Library/Frameworks/QuartzCore.framework/QuartzCore"); // 没有加载时可能拿不到设备
        nint device = MTLCreateSystemDefaultDevice();
        if (device == 0) return true; // 框架自己会改用软件渲染
        nint architecture = ObjC.Send(device, "architecture"); // macOS 14 起都有
        ObjC.Send(device, "release");
        return architecture != 0;
    }

    [DllImport("/System/Library/Frameworks/Metal.framework/Metal")]
    private static extern nint MTLCreateSystemDefaultDevice();
}
