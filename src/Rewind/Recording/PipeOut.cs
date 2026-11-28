using System.IO;
using System.IO.Pipes;
using Rewind.Services;

namespace Rewind.Recording;

/// <summary>
/// Outbound named pipe feeding raw PCM to ffmpeg. ffmpeg opens its inputs one after another, so data
/// written before this pipe is connected is kept in a backlog and flushed on connect.
/// </summary>
internal sealed class PipeOut : IDisposable
{
    private const int MaxBacklogBytes = 48000 * 8 * 30; // 30 s of stereo float

    private readonly NamedPipeServerStream _pipe;
    private readonly object _sync = new();
    private readonly Queue<byte[]> _backlog = new();
    private int _backlogBytes;
    private bool _connected;

    public PipeOut(string name)
    {
        Name = name;
        Path = @"\\.\pipe\" + name;
        _pipe = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 1 << 20);
        _pipe.BeginWaitForConnection(OnConnected, null);
    }

    public string Name { get; }
    public string Path { get; }
    public bool IsBroken { get; private set; }

    private void OnConnected(IAsyncResult ar)
    {
        try
        {
            _pipe.EndWaitForConnection(ar);
            lock (_sync)
            {
                while (_backlog.Count > 0) _pipe.Write(_backlog.Dequeue());
                _backlogBytes = 0;
                _connected = true;
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            IsBroken = true;
            Logger.Warn($"Pipe {Name} connect failed: {ex.Message}");
        }
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        lock (_sync)
        {
            if (IsBroken) return;
            if (!_connected)
            {
                if (_backlogBytes + data.Length > MaxBacklogBytes) return;
                _backlog.Enqueue(data.ToArray());
                _backlogBytes += data.Length;
                return;
            }
            try
            {
                _pipe.Write(data);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                IsBroken = true;
            }
        }
    }

    public void Dispose()
    {
        // No lock: a blocked Write holds it, and disposing the pipe is what unblocks that Write.
        IsBroken = true;
        try { _pipe.Dispose(); }
        catch (IOException ex) { Logger.Warn($"Pipe {Name} dispose: {ex.Message}"); }
    }
}
