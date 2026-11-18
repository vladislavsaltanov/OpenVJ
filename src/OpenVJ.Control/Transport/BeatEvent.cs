namespace OpenVJ.Control.Transport;

/// <summary>
/// One whole beat crossed between two polls. <paramref name="TimestampSeconds"/> is the grid position of that
/// beat on the clock timeline, not the moment it was noticed, so a slow frame reports beats where they belong.
/// </summary>
public readonly record struct BeatEvent(long Bar, int BeatInBar, double TimestampSeconds);
