using System.Text;

namespace OmlCli.Tests.Code;

// oml code relays the Python host's output (src/Cli/CodeMode.cs, Pump). When oml's own stdout could not be written (its
// reader went away), the pump stopped reading the child; the child then blocked on a full pipe and oml waited for its
// exit forever. The pump must read the child's stream to its end whatever happens to oml's.
public class CodeModePumpTests
{
    sealed class ClosedPipe : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("The pipe has been ended.");
    }

    [Fact]
    public async Task A_closed_output_still_drains_the_child()
    {
        var child = new MemoryStream(Encoding.UTF8.GetBytes(new string('x', 256 * 1024)));
        var kept = new StringBuilder();
        await Cli.CodeMode.Pump(child, new ClosedPipe(), kept).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal(child.Length, child.Position);
        Assert.True(kept.Length > 0);
    }

    [Fact]
    public async Task An_open_output_gets_every_byte()
    {
        var text = string.Concat(Enumerable.Repeat("oml code relays this line\n", 5000));
        var (child, ours) = (new MemoryStream(Encoding.UTF8.GetBytes(text)), new MemoryStream());
        await Cli.CodeMode.Pump(child, ours, new StringBuilder()).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal(text, Encoding.UTF8.GetString(ours.ToArray()));
    }
}
