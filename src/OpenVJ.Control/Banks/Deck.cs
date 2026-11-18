namespace OpenVJ.Control.Banks;

/// <summary>
/// The two independent output decks (spec §12.3). The crossfader picks who runs, which is what makes a bank switch
/// a load on the sleeping deck plus a fader move instead of a rebuild on air.
/// </summary>
public enum Deck
{
    A,
    B,
}
