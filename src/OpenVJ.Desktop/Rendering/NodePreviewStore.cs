namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Hand-off between the render thread and the UI thread for the node mini-previews (Track 4). The render thread
/// writes ready-to-blit RGBA bytes into a slot; the UI thread copies them into its own bitmap. No
/// <c>GpuTextureRef</c> ever crosses this seam (invariant 4) and no frame pixel feeds the frame path
/// (invariant 2): the thumbnail is a second sanctioned readback, budgeted by the pump.
/// <para>
/// Each slot is a seqlock: the writer bumps the sequence before and after the copy, the reader copies and retries
/// while it observes an odd sequence or a changed one. Nothing is locked and nothing is allocated in steady state
/// (spec §15.3).
/// </para>
/// </summary>
internal sealed class NodePreviewStore
{
    /// <summary>Thumbnail geometry the cards are laid out for.</summary>
    public const int Width = 128;

    public const int Height = 72;

    public const int ByteCount = Width * Height * 4;

    private Layout _layout = Layout.Empty;

    /// <summary>[Query] Number of slots the last <see cref="SetRequests"/> allocated.</summary>
    public int SlotCount => Volatile.Read(ref _layout).Slots.Length;

    /// <summary>[Query] True when <paramref name="instanceId"/> is currently requested.</summary>
    public bool IsRequested(string instanceId) => Volatile.Read(ref _layout).IndexOf(instanceId) >= 0;

    /// <summary>[Query] The currently requested ids, in request order. The layout is immutable after publication,
    /// so the render thread may read this array without allocating.</summary>
    public IReadOnlyList<string> RequestedIds => Volatile.Read(ref _layout).Ids;

    /// <summary>
    /// [Command] UI thread: replaces the requested id set. Allocates only when the set actually changed, and
    /// publishes the whole immutable layout through one reference swap, so the render thread never sees a
    /// half-built slot table and never allocates.
    /// </summary>
    public void SetRequests(IReadOnlyList<string> instanceIds)
    {
        ArgumentNullException.ThrowIfNull(instanceIds);

        Layout current = Volatile.Read(ref _layout);
        if (current.Matches(instanceIds))
            return;

        Volatile.Write(ref _layout, Layout.Build(instanceIds));
    }

    /// <summary>
    /// [Command] Render thread: writes one thumbnail into its slot. False for an id that is not requested, so a
    /// node that left the canvas cannot resurrect a stale slot.
    /// </summary>
    public bool Publish(string instanceId, ReadOnlySpan<byte> rgba)
    {
        Layout layout = Volatile.Read(ref _layout);
        int index = layout.IndexOf(instanceId);
        if (index < 0 || rgba.Length < ByteCount)
            return false;

        Slot slot = layout.Slots[index];
        slot.Write(rgba);
        return true;
    }

    /// <summary>
    /// [Query] UI thread: copies the slot for <paramref name="instanceId"/> into <paramref name="destination"/>
    /// when it carries a version the caller has not seen yet. False means "nothing new", "not requested", or
    /// "the writer kept overlapping the copy" — the card then keeps the bitmap it already has.
    /// </summary>
    public bool TryRead(string instanceId, long knownVersion, Span<byte> destination, out long version)
    {
        version = knownVersion;

        Layout layout = Volatile.Read(ref _layout);
        int index = layout.IndexOf(instanceId);
        if (index < 0 || destination.Length < ByteCount)
            return false;

        return layout.Slots[index].TryRead(knownVersion, destination, out version);
    }

    private sealed class Layout
    {
        public static readonly Layout Empty = new([], [], []);

        private readonly string[] _ids;
        private readonly Dictionary<string, int> _index;

        private Layout(string[] ids, Dictionary<string, int> index, Slot[] slots)
        {
            _ids = ids;
            _index = index;
            Slots = slots;
        }

        public Slot[] Slots { get; }

        /// <summary>[Query] Requested ids in order; never mutated after the layout is published.</summary>
        public string[] Ids => _ids;

        public int IndexOf(string instanceId)
            => instanceId is not null && _index.TryGetValue(instanceId, out int index) ? index : -1;

        /// <summary>[Query] True when the requested set equals <paramref name="instanceIds"/> in the same order.</summary>
        public bool Matches(IReadOnlyList<string> instanceIds)
        {
            if (_ids.Length != instanceIds.Count)
                return false;

            for (int i = 0; i < _ids.Length; i++)
            {
                if (!string.Equals(_ids[i], instanceIds[i], StringComparison.Ordinal))
                    return false;
            }

            return true;
        }

        public static Layout Build(IReadOnlyList<string> instanceIds)
        {
            List<string> ids = new(instanceIds.Count);
            Dictionary<string, int> index = new(instanceIds.Count, StringComparer.Ordinal);
            for (int i = 0; i < instanceIds.Count; i++)
            {
                string id = instanceIds[i];
                if (string.IsNullOrEmpty(id) || index.ContainsKey(id))
                    continue; // an empty or repeated id shares nothing; the first occurrence keeps the slot

                index[id] = ids.Count;
                ids.Add(id);
            }

            Slot[] slots = new Slot[ids.Count];
            for (int i = 0; i < slots.Length; i++)
                slots[i] = new Slot();

            return new Layout([.. ids], index, slots);
        }
    }

    private sealed class Slot
    {
        private readonly byte[] _buffer = new byte[ByteCount];
        private long _sequence; // odd while a write is in flight
        private long _version;

        public void Write(ReadOnlySpan<byte> rgba)
        {
            long sequence = Volatile.Read(ref _sequence);
            Volatile.Write(ref _sequence, sequence + 1); // odd: a reader must not trust the buffer now
            rgba[..ByteCount].CopyTo(_buffer);
            Volatile.Write(ref _version, Volatile.Read(ref _version) + 1);
            Volatile.Write(ref _sequence, sequence + 2); // even: the buffer is consistent again
        }

        public bool TryRead(long knownVersion, Span<byte> destination, out long version)
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                long before = Volatile.Read(ref _sequence);
                if ((before & 1) != 0)
                    continue; // a write is in flight; retry

                version = Volatile.Read(ref _version);
                if (version == 0)
                {
                    version = knownVersion;
                    return false; // never published into this (rebuilt) slot yet: buffer is zeroes,
                                  // copying it would flash the card black
                }

                if (version == knownVersion)
                    return false; // nothing new for this card

                _buffer.AsSpan().CopyTo(destination);

                long after = Volatile.Read(ref _sequence);
                if (before == after)
                    return true; // no write overlapped the copy: the bytes are one consistent frame
            }

            version = knownVersion;
            return false;
        }
    }
}
