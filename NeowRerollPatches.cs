using System;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Rooms;

namespace NeowRerollDraft;

[HarmonyPatch(typeof(AncientEventModel), "SetInitialEventState", new[] { typeof(bool) })]
internal static class InitialPagePatch
{
    private static void Postfix(AncientEventModel __instance, bool isPreFinished)
    {
        if (__instance is Neow model)
            NeowRerollRuntime.Bridge?.ObserveInitial(model, isPreFinished);
    }
}

[HarmonyPatch(typeof(EventModel), "SetEventState")]
internal static class EventStatePatch
{
    private static void Postfix(EventModel __instance)
    {
        if (__instance is Neow model) NeowRerollRuntime.Bridge?.ObserveState(model);
    }
}

[HarmonyPatch(typeof(EventModel), nameof(EventModel.EnsureCleanup))]
internal static class EventCleanupPatch
{
    private static void Prefix(EventModel __instance)
    {
        if (__instance is Neow model) NeowRerollRuntime.Bridge?.ObserveCleanup(model);
    }
}

[HarmonyPatch(typeof(NAncientEventLayout), nameof(NAncientEventLayout.OnSetupComplete))]
internal static class LayoutSetupPatch
{
    private static void Postfix(NAncientEventLayout __instance) => NeowInputRouter.Attach(__instance);
}

[HarmonyPatch(typeof(NEventLayout), nameof(NEventLayout._Input), new[] { typeof(InputEvent) })]
internal static class NativeEventInputPatch
{
    // Positional __0 avoids depending on the original parameter's spelling.
    private static void Postfix(NEventLayout __instance, InputEvent __0)
        => NeowInputRouter.Handle(__instance, __0);
}

[HarmonyPatch(typeof(NEventRoom), "RefreshEventState", new[] { typeof(EventModel) })]
internal static class NativeEventRefreshPatch
{
    private static void Postfix(NEventRoom __instance, EventModel __0)
        => NeowInputRouter.AfterNativeRefresh(__instance, __0);
}

[HarmonyPatch(typeof(NAncientEventLayout), "SetDialogueLineAndAnimate", new[] { typeof(int) })]
internal static class DialogueProgressPatch
{
    private static void Postfix(NAncientEventLayout __instance) => NeowInputRouter.ObserveDialogue(__instance);
}

[HarmonyPatch(typeof(NAncientEventLayout), nameof(NAncientEventLayout._ExitTree))]
internal static class LayoutExitPatch
{
    private static void Prefix(NAncientEventLayout __instance) => NeowInputRouter.Detach(__instance);
}

[HarmonyPatch(typeof(NEventRoom), nameof(NEventRoom.OptionButtonClicked), new[] { typeof(EventOption), typeof(int) })]
internal static class EventOptionClickPatch
{
    private static bool Prefix(NEventRoom __instance, EventOption option, int index)
    {
        // The original returns early for locked options; do NOT take the selection lock first.
        if (option is null || option.IsLocked || option.IsProceed || option.Relic is null) return true;
        if (__instance.Layout is not NAncientEventLayout layout ||
            NeowNative.GetNeow(layout) is not Neow model ||
            NeowRerollRuntime.Bridge is not LocalRerollBridge bridge) return true;
        if (!LocalRerollBridge.IsSingleplayerContext(model)) return true;

        if (NeowMeasuredReflow.IsPending(layout)) return false;

        // Prevent old buttons from applying their old index to a newly generated page.
        if (index < 0 || index >= model.CurrentOptions.Count ||
            !ReferenceEquals(model.CurrentOptions[index], option))
        {
            Log.Info($"[NeowRerollMod] stale-choice-rejected: index={index}");
            return false;
        }
        if (!bridge.TryBeginChoice(model))
        {
            Log.Info("[NeowRerollMod] choice-rejected: session not ready");
            return false;
        }
        NeowInputRouter.MarkChoiceSubmitted(layout);
        return true;
    }
}
