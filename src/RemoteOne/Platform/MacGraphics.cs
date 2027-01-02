using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RemoteOne;

/// <summary>
/// AwAUI 0.3.32 会把编译好的显卡管线存成缓存。在 Intel Mac 的虚拟机上，Metal 保存时触发断言
/// （Target device architecture is nil）并终止进程；没有公开的办法事先判断，框架也没有开关。
/// 所以在 Intel Mac 上让保存直接返回失败：框架会照常运行，只是每次启动都重新编译。
/// </summary>
[SupportedOSPlatform("macos")]
internal static class MacGraphics
{
    delegate byte SaveArchive(nint self, nint selector, nint url, nint error);

    static readonly SaveArchive s_fail = (_, _, _, _) => 0; // 系统会一直调用它，不能被回收

    /// <summary>要在创建窗口之前调用。</summary>
    public static void AvoidPipelineCacheCrash()
    {
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64) DisablePipelineCache();
    }

    internal static bool DisablePipelineCache()
    {
        NativeLibrary.Load("/System/Library/Frameworks/Metal.framework/Metal");
        nint type = ObjC.Class("_MTLBinaryArchive");
        nint method = type == 0 ? 0 : class_getInstanceMethod(type, sel_registerName("serializeToURL:error:"));
        if (method == 0) return false;
        method_setImplementation(method, Marshal.GetFunctionPointerForDelegate(s_fail));
        return true;
    }

    const string Library = "/usr/lib/libobjc.A.dylib";

    [DllImport(Library)]
    private static extern nint sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Library)]
    private static extern nint class_getInstanceMethod(nint type, nint selector);

    [DllImport(Library)]
    private static extern nint method_setImplementation(nint method, nint implementation);
}
