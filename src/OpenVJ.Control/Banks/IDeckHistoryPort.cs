using OpenVJ.Plugin.Contract;

namespace OpenVJ.Control.Banks;

/// <summary>
/// Shell-side seam for deck-scoped feedback history (spec §6.2.4, §12.3): each A/B deck owns its sixteen-frame
/// ring, and a deck that sleeps releases it. Implemented by the render context; a context without it (headless
/// test fakes) simply has no history, so the deck pair stays testable without a GPU.
/// </summary>
public interface IDeckHistoryPort
{
    /// <summary>[Command] Points <see cref="IRenderContext.GetHistoryFrame"/> at this deck's ring for the next execute.</summary>
    void BeginDeckHistory(Deck deck);

    /// <summary>[Command] Copies the deck's own output into its ring, sized to <paramref name="requiredFrames"/>.</summary>
    void CommitDeckHistory(Deck deck, GpuTextureRef frame, int requiredFrames);

    /// <summary>[Command] Frees the ring of a deck that just went to sleep.</summary>
    void ReleaseDeckHistory(Deck deck);
}
