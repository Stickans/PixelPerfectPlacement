namespace PixelPerfectPlacement;

/// <summary>What the Mod Helper mod browser shows, and how it finds updates (GitHub releases of RepoOwner/RepoName).</summary>
public static class ModHelperData
{
    public const string WorksOnVersion = "58.0";
    public const string Version = "1.0.0";
    public const string Name = "Pixel Perfect Placement";
    public const string Author = "Stickans";
    public const string RepoOwner = "Stickans";
    public const string RepoName = "PixelPerfectPlacement";
    public const string DllName = "PixelPerfectPlacement.dll";
    public const string Icon = "Icon.png";

    public const string Description =
        "Hold the snap key (default Left Shift) while placing a tower and the ghost jumps to the tightest legal spot near your cursor: " +
        "flush against the track, another monkey, water or a blocked area. Spots where the tower touches two things at once (corners, pockets) are preferred. " +
        "Scroll while holding the key to switch between nearby snap spots; see-through ghosts show where the other spots are. " +
        "Works with water monkeys and with zones that let monkeys stand on water, like Silas and Arctic Wind, and in co-op.\n\n" +
        "For best results, turn off Nudge Mode in the game's settings.";
}
