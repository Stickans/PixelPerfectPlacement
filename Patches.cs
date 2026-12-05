using System;
using HarmonyLib;
using Il2CppAssets.Scripts;
using Il2CppAssets.Scripts.Models.Towers;
using Il2CppAssets.Scripts.Unity.Bridge;
using UIInputManager = Il2CppAssets.Scripts.Unity.UI_New.InGame.InputManager;
using Vector2 = UnityEngine.Vector2;

namespace PixelPerfectPlacement;

[HarmonyPatch(typeof(UIInputManager), nameof(UIInputManager.Update))]
internal static class InputManager_Update
{
    [HarmonyPrefix]
    internal static void Prefix(UIInputManager __instance)
    {
        try
        {
            Snapper.BeforeUpdate(__instance);
        }
        catch (Exception e)
        {
            Snapper.ReportError(e);
        }
    }

    [HarmonyPostfix]
    internal static void Postfix(UIInputManager __instance)
    {
        try
        {
            Snapper.AfterUpdate(__instance);
        }
        catch (Exception e)
        {
            Snapper.ReportError(e);
        }
    }
}

[HarmonyPatch(typeof(UnityToSimulation), nameof(UnityToSimulation.QueryPlacementPosition),
    typeof(Vector2), typeof(TowerModel), typeof(int), typeof(ObjectId))]
internal static class UnityToSimulation_QueryPlacementPosition
{
    [HarmonyPrefix]
    internal static void Prefix(ref Vector2 pos, TowerModel tm)
    {
        if (!Snapper.InUpdate) return;
        Snapper.BeforeQuery(ref pos, tm);
    }
}

[HarmonyPatch(typeof(UIInputManager), nameof(UIInputManager.TryPlace))]
internal static class InputManager_TryPlace
{
    [HarmonyPrefix]
    internal static void Prefix(UIInputManager __instance)
    {
        Snapper.BeforeTryPlace(__instance);
    }
}

[HarmonyPatch(typeof(UIInputManager), nameof(UIInputManager.ExitPlacementMode))]
internal static class InputManager_ExitPlacementMode
{
    [HarmonyPostfix]
    internal static void Postfix()
    {
        try
        {
            Snapper.OnExitPlacement();
        }
        catch (Exception e)
        {
            Snapper.ReportError(e);
        }
    }
}
