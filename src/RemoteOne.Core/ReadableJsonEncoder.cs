using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;

namespace RemoteOne.Core;

/// <summary>
/// 让导出的 JSON 直接写出中文、表情等文字，只转义 JSON 规定必须转义的引号、反斜杠和控制字符。
/// 自带的 <see cref="JavaScriptEncoder.UnsafeRelaxedJsonEscaping"/> 仍会把表情和全角空格写成 \uXXXX。
/// </summary>
internal sealed class ReadableJsonEncoder : JavaScriptEncoder
{
    public static readonly ReadableJsonEncoder Instance = new();

    public override int MaxOutputCharactersPerInputCharacter => 6; // \uXXXX

    public override bool WillEncode(int unicodeScalar) => unicodeScalar is < ' ' or '"' or '\\';

    public override unsafe int FindFirstCharacterToEncode(char* text, int textLength)
    {
        var all = new ReadOnlySpan<char>(text, textLength);
        for (int i = 0; i < all.Length;)
        {
            // 不成对的代理项不是有效文字，交给基类换成替代字符
            if (Rune.DecodeFromUtf16(all[i..], out var rune, out int length) != OperationStatus.Done || WillEncode(rune.Value)) return i;
            i += length;
        }
        return -1;
    }

    public override unsafe bool TryEncodeUnicodeScalar(int unicodeScalar, char* buffer, int bufferLength, out int numberOfCharactersWritten) =>
        UnsafeRelaxedJsonEscaping.TryEncodeUnicodeScalar(unicodeScalar, buffer, bufferLength, out numberOfCharactersWritten);
}
