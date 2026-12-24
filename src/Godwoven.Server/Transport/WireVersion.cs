namespace Godwoven.Server.Transport;

/// <summary>
/// The envelope version this server speaks. Version 2 adds the blind patron pick before every match
/// (match.v3.pick and match.v3.patrons), which a version 1 app cannot answer. A command with any other
/// version gets UNSUPPORTED_VERSION and session.bye with reason "unsupported-version", so an old app
/// is told to update instead of waiting on a pick it cannot show.
/// </summary>
public static class WireVersion
{
    public const int Current = 2;
}
