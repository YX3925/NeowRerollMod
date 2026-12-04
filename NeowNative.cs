// Runtime reflection bindings for native AncientEventModel / EventModel / NAncientEventLayout members.
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Random;

namespace NeowRerollDraft;

internal static class NeowNative
{
    internal static readonly Func<AncientEventModel, IReadOnlyList<EventOption>> Generate =
        RequireMethod(typeof(AncientEventModel), "GenerateInitialOptionsWrapper", Type.EmptyTypes)
            .CreateDelegate<Func<AncientEventModel, IReadOnlyList<EventOption>>>();

    internal static readonly Action<EventModel, LocString, IEnumerable<EventOption>> Publish =
        RequireMethod(typeof(EventModel), "SetEventState", typeof(LocString), typeof(IEnumerable<EventOption>))
            .CreateDelegate<Action<EventModel, LocString, IEnumerable<EventOption>>>();

    internal static readonly Action<EventModel, Rng> SetRng =
        (AccessTools.PropertySetter(typeof(EventModel), nameof(EventModel.Rng))
         ?? throw new MissingMethodException(typeof(EventModel).FullName, "set_Rng"))
            .CreateDelegate<Action<EventModel, Rng>>();

    internal static readonly FieldInfo Generated = RequireField(typeof(AncientEventModel), "_generatedOptions");
    private static readonly FieldInfo LayoutEvent = RequireField(typeof(NAncientEventLayout), "_ancientEvent");

    internal static Neow? GetNeow(NAncientEventLayout layout) => LayoutEvent.GetValue(layout) as Neow;

    internal static void Validate()
    {
        // Force binding before installing patches; a mismatch disables this feature at startup.
        _ = Generate;
        _ = Publish;
        _ = SetRng;
        if (Generated.FieldType != typeof(List<EventOption>))
            throw new InvalidOperationException("AncientEventModel._generatedOptions type mismatch.");
    }

    private static MethodInfo RequireMethod(Type type, string name, params Type[] args) =>
        AccessTools.DeclaredMethod(type, name, args)
        ?? throw new MissingMethodException(type.FullName, name);

    private static FieldInfo RequireField(Type type, string name) =>
        AccessTools.DeclaredField(type, name)
        ?? throw new MissingFieldException(type.FullName, name);
}
