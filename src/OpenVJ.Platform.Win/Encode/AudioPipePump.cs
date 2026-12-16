using System.IO.Pipes;
using OpenVJ.Platform.Contract;

namespace OpenVJ.Platform.Win.Encode;

/// <summary>
/// Feeds live PCM from the render thread into an ffmpeg input over a Windows named pipe. Enqueue copies into a
/// bounded block-aligned ring (oldest audio drops on overflow, never blocks the render thread); a dedicated writer
/// thread drains the ring into the pipe, then closes it at <see cref="Complete"/> so ffmpeg sees audio EOF.
/// </summary>
internal sealed class AudioPipePump : IDisposable
{
    private const int PipeBufferBytes = 64 * 1024;
    private const int WriterChunkBytes = 32 * 1024;
    private readonly NamedPipeServerStream _pipe;
    private readonly CancellationTokenSource _lifecycle = new();
    private readonly object _gate = new();
    private readonly byte[] _ring;
    private readonly int _blockAlign;
    private int _read;
    private int _write;
    private int _count;
    private bool _completed;
    private bool _disposed;
    private Thread? _writer;
    private long _droppedBytes;

    public AudioPipePump(AudioTrackOptions format)
    {
        _blockAlign = Math.Max(1, format.BlockAlign);
        int bytesPerSecond = Math.Max(format.AverageBytesPerSecond, _blockAlign);
        _ring = new byte[(bytesPerSecond * 2 / _blockAlign) * _blockAlign]; // 2 s bounded, block-aligned
        string name = "OpenVJ-audio-" + Guid.NewGuid().ToString("N");
        PipePath = @"\\.\pipe\" + name;
        _pipe = new NamedPipeServerStream(
            name, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
            PipeBufferBytes, PipeBufferBytes);
    }

    /// <summary>[Query] The named pipe path passed to ffmpeg's audio input.</summary>
    public string PipePath { get; }

    /// <summary>[Query] Bytes dropped because ffmpeg fell behind the ring buffer.</summary>
    public long DroppedBytes => Interlocked.Read(ref _droppedBytes);

    /// <summary>[Command] Starts the writer thread; it waits for ffmpeg to open the pipe, then drains the ring.</summary>
    public void Start()
    {
        ThrowIfDisposed();
        if (_writer is not null)
            return;

        _writer = new Thread(WriterLoop) { IsBackground = true, Name = "OpenVJ ffmpeg audio pipe" };
        _writer.Start();
    }

    /// <summary>[Command] Render thread: copies PCM into the ring without blocking on the pipe.</summary>
    public void Enqueue(ReadOnlySpan<byte> pcm)
    {
        if (pcm.IsEmpty)
            return;

        int alignedLength = pcm.Length - (pcm.Length % _blockAlign);
        if (alignedLength <= 0)
            return;
        pcm = pcm[..alignedLength];

        lock (_gate)
        {
            if (_disposed || _completed)
                return;

            if (pcm.Length >= _ring.Length)
            {
                pcm = pcm[^(_ring.Length - (_ring.Length % _blockAlign))..];
                _read = 0;
                _write = 0;
                _count = 0;
            }

            int overflow = _count + pcm.Length - _ring.Length;
            if (overflow > 0)
            {
                int remainder = overflow % _blockAlign;
                int drop = overflow + (remainder == 0 ? 0 : _blockAlign - remainder);
                drop = Math.Min(drop, _count);
                _read = (_read + drop) % _ring.Length;
                _count -= drop;
                Interlocked.Add(ref _droppedBytes, drop);
            }

            int first = Math.Min(pcm.Length, _ring.Length - _write);
            pcm[..first].CopyTo(_ring.AsSpan(_write, first));
            int remaining = pcm.Length - first;
            if (remaining > 0)
                pcm[first..].CopyTo(_ring);
            _write = (_write + pcm.Length) % _ring.Length;
            _count += pcm.Length;
            Monitor.Pulse(_gate);
        }
    }

    /// <summary>
    /// [Command] Marks audio complete, waits for the writer to drain the ring and close the pipe so ffmpeg sees
    /// EOF, and aborts if the writer stalls.
    /// </summary>
    public void Complete()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _completed = true;
            Monitor.PulseAll(_gate);
        }

        if (_writer is null)
        {
            try
            {
                _pipe.Dispose();
            }
            catch
            {
                // Best-effort teardown.
            }
        }

        JoinWriter(5_000);
        if (_writer is { IsAlive: true })
            Abort();
        else
            ReleaseLifecycle();
    }

    public void Dispose() => Abort();

    private void WriterLoop()
    {
        byte[] scratch = new byte[Math.Min(WriterChunkBytes, Math.Max(_blockAlign, _ring.Length))];
        try
        {
            _pipe.WaitForConnectionAsync(_lifecycle.Token).GetAwaiter().GetResult();
            while (true)
            {
                int read = ReadChunk(scratch);
                if (read <= 0)
                    break;
                _pipe.Write(scratch, 0, read);
            }
        }
        catch (OperationCanceledException)
        {
            // Startup failure or stall teardown.
        }
        catch (IOException)
        {
            // ffmpeg closed the pipe (early exit or teardown).
        }
        catch (ObjectDisposedException)
        {
            // Aborted concurrently.
        }
        finally
        {
            try
            {
                _pipe.Dispose();
            }
            catch
            {
                // Best-effort teardown.
            }
        }
    }

    private int ReadChunk(byte[] scratch)
    {
        lock (_gate)
        {
            while (_count == 0 && !_completed && !_disposed)
                Monitor.Wait(_gate);
            if (_disposed || (_count == 0 && _completed))
                return 0;

            int read = Math.Min(_count, scratch.Length);
            read -= read % _blockAlign;
            if (read <= 0)
                read = Math.Min(_count, scratch.Length);
            int first = Math.Min(read, _ring.Length - _read);
            _ring.AsSpan(_read, first).CopyTo(scratch.AsSpan(0, first));
            int remaining = read - first;
            if (remaining > 0)
                _ring.AsSpan(0, remaining).CopyTo(scratch.AsSpan(first, remaining));
            _read = (_read + read) % _ring.Length;
            _count -= read;
            return read;
        }
    }

    private void Abort()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _completed = true;
            Monitor.PulseAll(_gate);
        }

        try
        {
            _lifecycle.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            _pipe.Dispose();
        }
        catch
        {
            // Best-effort teardown.
        }

        JoinWriter(2_000);
        ReleaseLifecycle();
    }

    private void JoinWriter(int timeoutMilliseconds)
    {
        Thread? writer = _writer;
        if (writer is not null && writer != Thread.CurrentThread)
            writer.Join(timeoutMilliseconds);
    }

    private void ReleaseLifecycle()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        try
        {
            _lifecycle.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void ThrowIfDisposed()
    {
        lock (_gate)
            ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
