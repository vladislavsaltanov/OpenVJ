namespace OpenVJ.Control.Banks;

/// <summary>
/// How a bank switch presents (spec §12.3). Only <see cref="Cut"/> is applied inside one deck; a real
/// <see cref="Fade"/> or <see cref="StrobeCut"/> is the A/B path — load the next bank on the sleeping deck and move
/// the crossfader. The values are declared so a preset round-trips, and are never faked on one deck.
/// </summary>
public enum BankTransition
{
    Cut,
    Fade,
    StrobeCut,
}
