using System.Diagnostics;

namespace OpenVJ.Platform.Win.Encode;

/// <summary>
/// One copied PCM chunk waiting for the muxer, carrying the caller's timestamp and the duration its byte count implies.
/// </summary>
internal readonly record struct AudioJob(byte[] Pcm, long TimestampHns, long DurationHns);

/// <summary>
/// Owns the hardware encoder's MTA submit thread and timestamp-ordered video/audio queues. Native encoder and
/// shared-slot resources must never be disposed until <see cref="TryStop"/> confirms the worker thread has exited.
/// </summary>
internal sealed class EncoderSubmitWorker
{
    private readonly int[] _jobSlots;
    private readonly long[] _jobTimes;
    private readonly Queue<AudioJob> _audioQueue = new();
    private readonly int _audioCapacity;
    private readonly object _gate = new();
    private readonly Func<bool> _isMuxerReady;
    private readonly Action<int, long> _submitVideo;
    private readonly Action<AudioJob> _submitAudio;
    private readonly Action _onVideoDropped;
    private readonly Action _onAudioDropped;

    private Thread? _worker;
    private int _jobHead;
    private int _jobTail;
    private int _jobCount;
    private bool _stopRequested;

    public EncoderSubmitWorker(
        int slotCapacity,
        int audioCapacity,
        Func<bool> isMuxerReady,
        Action<int, long> submitVideo,
        Action<AudioJob> submitAudio,
        Action onVideoDropped,
        Action onAudioDropped)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(slotCapacity, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(audioCapacity, 0);
        _jobSlots = new int[slotCapacity];
        _jobTimes = new long[slotCapacity];
        _audioCapacity = audioCapacity;
        _isMuxerReady = isMuxerReady ?? throw new ArgumentNullException(nameof(isMuxerReady));
        _submitVideo = submitVideo ?? throw new ArgumentNullException(nameof(submitVideo));
        _submitAudio = submitAudio ?? throw new ArgumentNullException(nameof(submitAudio));
        _onVideoDropped = onVideoDropped ?? throw new ArgumentNullException(nameof(onVideoDropped));
        _onAudioDropped = onAudioDropped ?? throw new ArgumentNullException(nameof(onAudioDropped));
    }

    /// <summary>[Query] True while the submit worker thread has not yet been joined after exiting.</summary>
    public bool IsAlive => Volatile.Read(ref _worker) is { IsAlive: true };

    /// <summary>[Command] Starts the background submit worker thread (MTA for Media Foundation COM calls).</summary>
    public void Start(string threadName = "OpenVJ hardware encoder submit", ApartmentState apartment = ApartmentState.MTA)
    {
        lock (_gate)
        {
            if (_worker is not null)
                throw new InvalidOperationException("Submit worker is already started.");
            _stopRequested = false;
            Thread worker = new(RunLoop)
            {
                IsBackground = true,
                Name = threadName,
            };
            worker.SetApartmentState(apartment);
            Volatile.Write(ref _worker, worker);
            worker.Start();
        }
    }

    /// <summary>[Command] Queues a filled shared-texture slot; returns false if stopping or full.</summary>
    public bool TryEnqueueVideo(int slot, long timestampHns)
    {
        lock (_gate)
        {
            if (_stopRequested)
                return false;

            if (_jobCount == _jobSlots.Length)
            {
                _onVideoDropped();
                return false;
            }

            _jobSlots[_jobTail] = slot;
            _jobTimes[_jobTail] = timestampHns;
            _jobTail = (_jobTail + 1) % _jobSlots.Length;
            _jobCount++;
            Monitor.Pulse(_gate);
            return true;
        }
    }

    /// <summary>[Command] Queues a copied PCM chunk; returns false if stopping or at capacity.</summary>
    public bool TryEnqueueAudio(AudioJob job)
    {
        lock (_gate)
        {
            if (_stopRequested)
                return false;

            if (_audioQueue.Count >= _audioCapacity)
            {
                _onAudioDropped();
                return false;
            }

            _audioQueue.Enqueue(job);
            Monitor.Pulse(_gate);
            return true;
        }
    }

    /// <summary>[Command] Wakes the worker so newly ready muxer state can drain queued audio chunks.</summary>
    public void NotifyMuxerReady()
    {
        lock (_gate)
            Monitor.PulseAll(_gate);
    }

    /// <summary>
    /// [Command] Signals the worker to drain queued work and exit, waiting up to <paramref name="timeoutMs"/>.
    /// Keeps the thread reference when the wait times out so native resources stay guarded until it actually exits.
    /// </summary>
    public bool TryStop(int timeoutMs)
    {
        Thread? worker;
        lock (_gate)
        {
            _stopRequested = true;
            Monitor.PulseAll(_gate);
            worker = Volatile.Read(ref _worker);
        }

        if (worker is null)
            return true;

        if (!worker.Join(timeoutMs))
            return false;

        lock (_gate)
        {
            if (ReferenceEquals(_worker, worker))
                Volatile.Write(ref _worker, null);
        }
        return true;
    }

    /// <summary>[Command] Drains remaining audio chunks after the worker has stopped.</summary>
    public void FlushRemainingAudio(Action<AudioJob> writeAudio)
    {
        while (true)
        {
            AudioJob job;
            lock (_gate)
            {
                if (_audioQueue.Count == 0)
                    return;
                job = _audioQueue.Dequeue();
            }

            writeAudio(job);
        }
    }

    /// <summary>[Command] Drops all queued audio chunks and returns how many were discarded.</summary>
    public int DropPendingAudio()
    {
        lock (_gate)
        {
            int count = _audioQueue.Count;
            _audioQueue.Clear();
            return count;
        }
    }

    private void RunLoop()
    {
        while (true)
        {
            int slot;
            long timestampHns;
            AudioJob? audio;
            lock (_gate)
            {
                while (!_stopRequested && _jobCount == 0 && (_audioQueue.Count == 0 || !_isMuxerReady()))
                    Monitor.Wait(_gate);

                if (_isMuxerReady() && _audioQueue.Count > 0
                    && (_jobCount == 0 || _audioQueue.Peek().TimestampHns <= _jobTimes[_jobHead]))
                {
                    // Interleave audio in timestamp order so 144 fps video never starves AAC and stalls MPEG4MediaSink.
                    slot = -1;
                    timestampHns = 0;
                    audio = _audioQueue.Dequeue();
                }
                else if (_jobCount > 0)
                {
                    slot = _jobSlots[_jobHead];
                    timestampHns = _jobTimes[_jobHead];
                    _jobHead = (_jobHead + 1) % _jobSlots.Length;
                    _jobCount--;
                    audio = null;
                }
                else
                {
                    return; // stopped after the last job; caller drains MFT and remaining audio
                }
            }

            if (audio is { } job)
                _submitAudio(job);
            else
                _submitVideo(slot, timestampHns);
        }
    }
}
