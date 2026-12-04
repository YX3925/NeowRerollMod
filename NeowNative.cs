// Runtime reflection bindings for native AncientEventModel / EventModel / NAncientEventLayout
// and multiplayer networking / lobby / synchronizer members.
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;

namespace NeowRerollDraft;

internal static class NeowNative
{
    internal sealed record CapabilityGateBindings(
        MethodInfo? PeerVersionInfoLocalDefault,
        MethodInfo? StartRunLobbyHandleJoinRequest,
        MethodInfo? StartRunLobbyBeginRunForAllPlayers,
        MethodInfo? NGameStartNewMultiplayerRun,
        MethodInfo? RunManagerSetUpNewMultiplayer);

    internal sealed record MultiplayerBindings(
        MethodInfo MessageTypesInitialize,
        MethodInfo PeerVersionInfoLocalDefault,
        MethodInfo StartRunLobbyHandleJoinRequest,
        MethodInfo StartRunLobbyBeginRunForAllPlayers,
        MethodInfo NGameStartNewMultiplayerRun,
        MethodInfo RunManagerSetUpNewMultiplayer,
        MethodInfo RunManagerCleanUp,
        ConstructorInfo EventSynchronizerCtor,
        MethodInfo EventSynchronizerBeginEvent,
        MethodInfo EventSynchronizerBeforeExitingRoom,
        MethodInfo EventSynchronizerDispose,
        MethodInfo EventSynchronizerChooseLocalOption,
        MethodInfo EventSynchronizerHandleEventOptionChosen,
        MethodInfo BufferOnLocationChanged,
        MethodInfo NetHostOnPacketReceived,
        MethodInfo NetHostUpdate,
        MethodInfo NetClientOnPacketReceived,
        MethodInfo NetClientUpdate);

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

    internal static CapabilityGateBindings TryResolveCapabilityGate()
    {
        return new CapabilityGateBindings(
            PeerVersionInfoLocalDefault: AccessTools.DeclaredMethod(
                typeof(PeerVersionInfo), nameof(PeerVersionInfo.LocalDefault), Type.EmptyTypes),
            StartRunLobbyHandleJoinRequest: AccessTools.DeclaredMethod(
                typeof(StartRunLobby), "HandleClientLobbyJoinRequestMessage",
                new[] { typeof(ClientLobbyJoinRequestMessage), typeof(ulong) }),
            StartRunLobbyBeginRunForAllPlayers: AccessTools.DeclaredMethod(
                typeof(StartRunLobby), "BeginRunForAllPlayers",
                new[] { typeof(string), typeof(List<ModifierModel>) }),
            NGameStartNewMultiplayerRun: AccessTools.DeclaredMethod(
                typeof(NGame), nameof(NGame.StartNewMultiplayerRun),
                new[]
                {
                    typeof(StartRunLobby), typeof(bool), typeof(IReadOnlyList<ActModel>),
                    typeof(IReadOnlyList<ModifierModel>), typeof(string), typeof(int), typeof(DateTimeOffset?)
                }),
            RunManagerSetUpNewMultiplayer: AccessTools.DeclaredMethod(
                typeof(RunManager), nameof(RunManager.SetUpNewMultiplayer),
                new[] { typeof(RunState), typeof(StartRunLobby), typeof(bool), typeof(DateTimeOffset?) }));
    }

    internal static MultiplayerBindings ValidateMultiplayer()
    {
        return new MultiplayerBindings(
            MessageTypesInitialize: RequireMethod(
                typeof(MessageTypes), nameof(MessageTypes.Initialize), Type.EmptyTypes),
            PeerVersionInfoLocalDefault: RequireMethod(
                typeof(PeerVersionInfo), nameof(PeerVersionInfo.LocalDefault), Type.EmptyTypes),
            StartRunLobbyHandleJoinRequest: RequireMethod(
                typeof(StartRunLobby), "HandleClientLobbyJoinRequestMessage",
                typeof(ClientLobbyJoinRequestMessage), typeof(ulong)),
            StartRunLobbyBeginRunForAllPlayers: RequireMethod(
                typeof(StartRunLobby), "BeginRunForAllPlayers",
                typeof(string), typeof(List<ModifierModel>)),
            NGameStartNewMultiplayerRun: RequireMethod(
                typeof(NGame), nameof(NGame.StartNewMultiplayerRun),
                typeof(StartRunLobby), typeof(bool), typeof(IReadOnlyList<ActModel>),
                typeof(IReadOnlyList<ModifierModel>), typeof(string), typeof(int), typeof(DateTimeOffset?)),
            RunManagerSetUpNewMultiplayer: RequireMethod(
                typeof(RunManager), nameof(RunManager.SetUpNewMultiplayer),
                typeof(RunState), typeof(StartRunLobby), typeof(bool), typeof(DateTimeOffset?)),
            RunManagerCleanUp: RequireMethod(
                typeof(RunManager), nameof(RunManager.CleanUp), typeof(bool)),
            EventSynchronizerCtor: RequireConstructor(
                typeof(EventSynchronizer),
                typeof(RunLocationTargetedMessageBuffer), typeof(INetGameService),
                typeof(IPlayerCollection), typeof(IRunState), typeof(ulong), typeof(ulong)),
            EventSynchronizerBeginEvent: RequireMethod(
                typeof(EventSynchronizer), nameof(EventSynchronizer.BeginEvent),
                typeof(EventModel), typeof(bool), typeof(Action<EventModel>)),
            EventSynchronizerBeforeExitingRoom: RequireMethod(
                typeof(EventSynchronizer), nameof(EventSynchronizer.BeforeExitingRoom), Type.EmptyTypes),
            EventSynchronizerDispose: RequireMethod(
                typeof(EventSynchronizer), nameof(EventSynchronizer.Dispose), Type.EmptyTypes),
            EventSynchronizerChooseLocalOption: RequireMethod(
                typeof(EventSynchronizer), nameof(EventSynchronizer.ChooseLocalOption), typeof(int)),
            EventSynchronizerHandleEventOptionChosen: RequireMethod(
                typeof(EventSynchronizer), "HandleEventOptionChosenMessage",
                typeof(OptionIndexChosenMessage), typeof(ulong)),
            BufferOnLocationChanged: RequireMethod(
                typeof(RunLocationTargetedMessageBuffer),
                nameof(RunLocationTargetedMessageBuffer.OnLocationChanged), typeof(RunLocation)),
            NetHostOnPacketReceived: RequireMethod(
                typeof(NetHostGameService), nameof(NetHostGameService.OnPacketReceived),
                typeof(ulong), typeof(byte[]), typeof(NetTransferMode), typeof(int)),
            NetHostUpdate: RequireMethod(
                typeof(NetHostGameService), nameof(NetHostGameService.Update), Type.EmptyTypes),
            NetClientOnPacketReceived: RequireMethod(
                typeof(NetClientGameService), nameof(NetClientGameService.OnPacketReceived),
                typeof(ulong), typeof(byte[]), typeof(NetTransferMode), typeof(int)),
            NetClientUpdate: RequireMethod(
                typeof(NetClientGameService), nameof(NetClientGameService.Update), Type.EmptyTypes));
    }

    private static MethodInfo RequireMethod(Type type, string name, params Type[] args) =>
        AccessTools.DeclaredMethod(type, name, args)
        ?? throw new MissingMethodException(type.FullName, name);

    private static ConstructorInfo RequireConstructor(Type type, params Type[] args) =>
        AccessTools.DeclaredConstructor(type, args)
        ?? throw new MissingMethodException(type.FullName, ".ctor");

    private static FieldInfo RequireField(Type type, string name) =>
        AccessTools.DeclaredField(type, name)
        ?? throw new MissingFieldException(type.FullName, name);
}
