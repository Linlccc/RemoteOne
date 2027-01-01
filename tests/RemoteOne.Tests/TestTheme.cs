using System.Reflection;
using AwA.Arc;
using AwAUI.UI;

namespace RemoteOne.Tests;

/// <summary>和程序一样的外观。</summary>
static class TestTheme
{
    public static void Use(UIHost host)
    {
        Detach();
        AppTheme.Register();
        ArcTheme.Attach(host.Root);
    }

    /// <summary>
    /// 组件库把主题存在静态的状态里，它只认第一次读它的界面线程。程序里只有一个，每个测试却各有一个，
    /// 前一个测试的画面还没有回收时就会报错，所以每次都让它重新认。
    /// </summary>
    static void Detach()
    {
        foreach (var field in typeof(ArcThemeManager).GetFields(BindingFlags.Static | BindingFlags.NonPublic))
            if (field.FieldType.IsGenericType && field.FieldType.GetGenericTypeDefinition() == typeof(State<>))
                field.FieldType.GetField("_dispatcher", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(field.GetValue(null), null);
    }
}
