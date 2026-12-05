using BTD_Mod_Helper;
using BTD_Mod_Helper.Api.ModOptions;
using MelonLoader;
using PixelPerfectPlacement;
using UnityEngine;

[assembly: MelonInfo(typeof(PixelPerfectPlacementMod), ModHelperData.Name, ModHelperData.Version, ModHelperData.Author)]
[assembly: MelonGame("Ninja Kiwi", "BloonsTD6")]
[assembly: MelonGame("Ninja Kiwi", "BloonsTD6-Epic")]

namespace PixelPerfectPlacement;

public class PixelPerfectPlacementMod : BloonsTD6Mod
{
    public static readonly ModSettingHotkey SnapKey = new(KeyCode.LeftShift)
    {
        displayName = "Snap Key",
        description = "Hold this while placing a tower to snap it to the tightest legal spot near your cursor."
    };

    public static readonly ModSettingBool AlwaysSnap = new(false)
    {
        displayName = "Always Snap",
        description = "Snap all the time while placing a tower. Holding the Snap Key then turns snapping off instead."
    };

    public static readonly ModSettingFloat SnapRange = new(25f)
    {
        displayName = "Snap Range",
        description = "How far (in game units) the tower may jump from your cursor to reach a snap spot.",
        min = 3, max = 100, slider = true
    };

    public static readonly ModSettingFloat CornerMagnet = new(1.25f)
    {
        displayName = "Corner Magnet",
        description = "How strongly spots where the tower touches two things at once (corners, pockets) pull the tower, " +
                      "measured in tower radii: a corner wins over a single-contact spot that is up to this much closer. " +
                      "0 = no preference.",
        min = 0, max = 4, slider = true
    };

    public static readonly ModSettingBool ShowGhosts = new(true)
    {
        displayName = "Show Ghost Previews",
        description = "Show see-through copies of the tower at the other nearby snap spots (scroll to switch to them)."
    };

    public static readonly ModSettingInt GhostCount = new(4)
    {
        displayName = "Ghost Preview Count",
        description = "How many other snap spots to preview at once.",
        min = 0, max = 10, slider = true
    };

    public static readonly ModSettingFloat GhostOpacity = new(0.35f)
    {
        displayName = "Ghost Preview Opacity",
        description = "How visible the preview ghosts are.",
        min = 0.05f, max = 0.9f, slider = true
    };

    public static readonly ModSettingBool DebugLogging = new(false)
    {
        displayName = "Debug Logging",
        description = "Write details about each snap to the MelonLoader log. Only useful when tracking down a problem."
    };

    public static MelonLogger.Instance Log => Melon<PixelPerfectPlacementMod>.Logger;

    public override void OnApplicationStart()
    {
        Log.Msg("Pixel Perfect Placement loaded. Hold the Snap Key while placing a tower.");
    }

    public override void OnMatchStart() => Snapper.Reset();

    public override void OnMatchEnd() => Snapper.Reset();

    public override void OnRestart() => Snapper.Reset();
}
