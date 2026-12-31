using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace RemoteOne.Tests;

public sealed class PaneLayoutTests
{
    [Fact]
    public void Splits_resizes_and_collapses()
    {
        string a = "a", b = "b", c = "c";
        var layout = PaneLayout<string>.Of(a).Insert(b, a, PaneSide.Right);
        Assert.Equal([(a, new PaneBox(0, 0, 0.5, 1)), (b, new PaneBox(0.5, 0, 0.5, 1))], layout.Boxes);
        layout = layout.Insert(c, b, PaneSide.Top);
        Assert.Equal([a, c, b], layout.Items);
        Assert.Equal(new PaneBox(0.5, 0, 0.5, 0.5), layout.Boxes[1].Box);

        Assert.Equal(2, layout.Dividers.Count);
        var vertical = layout.Dividers.Single(d => d.IsVertical);
        Assert.Equal(new PaneBox(0.25, 0, 0.75, 0.5), layout.Resize(vertical.Id, 0.25).Boxes[1].Box);
        Assert.Equal(0.15, layout.Resize(vertical.Id, -3).Boxes[0].Box.Width); // 不能拖没

        layout = layout.Remove(a)!;
        Assert.Equal([(c, new PaneBox(0, 0, 1, 0.5)), (b, new PaneBox(0, 0.5, 1, 0.5))], layout.Boxes);
        Assert.Null(layout.Remove(b)!.Remove(c));
    }

    [Theory]
    [InlineData(0.05, 0.5, PaneSide.Left)]
    [InlineData(0.9, 0.5, PaneSide.Right)]
    [InlineData(0.5, 0.1, PaneSide.Top)]
    [InlineData(0.6, 0.95, PaneSide.Bottom)]
    [InlineData(0.5, 0.5, null)]
    public void Picks_the_nearest_side(double x, double y, PaneSide? side) => Assert.Equal(side, PaneLayout<string>.SideAt(x, y));
}

public sealed unsafe class OleFilesTests
{
    [Fact]
    public void File_list_round_trips_and_cleans_foreign_names()
    {
        var modified = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        List<OleFile> files = [new("资料", true, 0, modified), new("资料/大.bin", false, 5_000_000_000, modified)];
        byte[] bytes = OleFileList.Write(files);
        Assert.Equal(4 + 2 * 592, bytes.Length);
        Assert.Equal(files.Select(f => (f.Path, f.IsDirectory, f.Size)), OleFileList.Read(bytes).Select(f => (f.Path, f.IsDirectory, f.Size)));

        var evil = OleFileList.Read(OleFileList.Write([new("../../a:b.txt", false, 1, default), new("..", false, 1, default)]));
        Assert.Equal(["a_b.txt", "文件 2"], evil.Select(f => f.Path));
        Assert.Empty(OleFileList.Read([9, 0, 0, 0, 1, 2])); // 数据不完整
        Assert.Throws<PathTooLongException>(() => OleFileList.Write([new(new string('a', 300), false, 0, default)]));
    }

    [Fact]
    public void Streams_are_readable_through_the_com_interface()
    {
        byte[] content = new byte[300_000];
        new Random(3).NextBytes(content);
        Assert.Equal(content, Copy(new OleReadStream(new Trickle(content), content.Length)));
        Assert.Throws<IOException>(() => Copy(new OleReadStream(new MemoryStream(content), content.Length + 1))); // 断在中途

        static byte[] Copy(OleReadStream stream)
        {
            void* pointer = ComInterfaceMarshaller<IStream>.ConvertToUnmanaged(stream);
            try
            {
                using var to = new MemoryStream();
                OleReadStream.ReadAll((nint)pointer, to);
                return to.ToArray();
            }
            finally { ComInterfaceMarshaller<IStream>.Free(pointer); }
        }
    }

    /// <summary>像网络那样每次只给一点。</summary>
    sealed class Trickle(byte[] content) : MemoryStream(content)
    {
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 1000)]);
    }

    [Fact]
    public void Windows_reads_back_what_is_dragged_out()
    {
        if (!OperatingSystem.IsWindows()) return;
        byte[] content = [1, 2, 3, 4, 5, 6, 7, 8, 9];
        DraggedFile folder = new("资料", true, _ => Task.FromResult(true), () => Task.FromResult<List<DraggedContent>>(
            [new("资料", true, 0, DateTime.Now, null), new("资料/a.bin", false, content.Length, DateTime.Now, () => new MemoryStream(content))]));
        string directory = Directory.CreateTempSubdirectory("remoteone").FullName;
        using var data = new OleFilesObject([folder]);
        void* pointer = ComInterfaceMarshaller<IDataObject>.ConvertToUnmanaged(data);
        try
        {
            var files = WindowsDropTarget.ReadList((nint)pointer);
            Assert.Equal(["资料", "资料/a.bin"], files.Select(f => f.Path));
            Assert.Equal([Path.Combine(directory, "资料")], WindowsDropTarget.Receive((nint)pointer, files, directory));
            Assert.Equal(content, File.ReadAllBytes(Path.Combine(directory, "资料", "a.bin")));
        }
        finally
        {
            ComInterfaceMarshaller<IDataObject>.Free(pointer);
            Directory.Delete(directory, recursive: true);
        }
    }
}
