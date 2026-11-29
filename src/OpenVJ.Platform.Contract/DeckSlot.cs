namespace OpenVJ.Platform.Contract;

/// <summary>
/// Platform-neutral history slot. The render backend maps it to <c>OpenVJ.Control.Banks.Deck</c>, so the
/// platform layer keeps its own two value slots without core/control types crossing this seam.
/// </summary>
public enum DeckSlot
{
    A,
    B,
}
