// Runtime reflection bindings for native AncientEventModel / EventModel / NAncientEventLayout
// and multiplayer networking / lobby / synchronizer members.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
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
    private static readonly Type[] StartNewMultiplayerRunParams =
    {
        typeof(List<Player>),
        typeof(StartRunLobby),
        typeof(bool),
        typeof(IReadOnlyList<ActModel>),
        typeof(IReadOnlyList<ModifierModel>),
        typeof(string),
        typeof(int),
        typeof(DateTimeOffset?)
    };

    internal sealed record CapabilityGateBindings(
        MethodInfo? PeerVersionInfoLocalDefault,
        MethodInfo? StartRunLobbyHandleJoinRequest,
        MethodInfo? StartRunLobbyBeginRunForAllPlayers,
        MethodInfo? NGameStartNewMultiplayerRun,
        MethodInfo? RunManagerSetUpNewMultiplayer,
        MethodInfo? HandshakeManagerTryReadHandshakeMessage,
        MethodInfo? NetClientHandshakeSucceeded,
        MethodInfo? NetClientOnConnectedToHost,
        MethodInfo? NetClientOnDisconnectedFromHost);

    internal sealed record MultiplayerBindings(
        MethodInfo MessageTypesInitialize,
        MethodInfo PeerVersionInfoLocalDefault,
        MethodInfo StartRunLobbyHandleJoinRequest,
        MethodInfo StartRunLobbyBeginRunForAllPlayers,
        MethodInfo NGameStartNewMultiplayerRun,
        MethodInfo RunManagerSetUpNewMultiplayer,
        MethodInfo HandshakeManagerTryReadHandshakeMessage,
        MethodInfo NetClientHandshakeSucceeded,
        MethodInfo NetClientOnConnectedToHost,
        MethodInfo NetClientOnDisconnectedFromHost,
        FieldInfo NetHostHandshakeManagerField,
        FieldInfo NetClientHandshakeManagerField,
        MethodInfo HandshakeManagerIsHandshaking,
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
            PeerVersionInfoLocalDefault: TryResolveMethod(
                typeof(PeerVersionInfo), nameof(PeerVersionInfo.LocalDefault),
                typeof(PeerVersionInfo), expectStatic: true, Type.EmptyTypes),
            StartRunLobbyHandleJoinRequest: TryResolveMethod(
                typeof(StartRunLobby), "HandleClientLobbyJoinRequestMessage",
                typeof(void), expectStatic: false,
                typeof(ClientLobbyJoinRequestMessage), typeof(ulong)),
            StartRunLobbyBeginRunForAllPlayers: TryResolveMethod(
                typeof(StartRunLobby), "BeginRunForAllPlayers",
                typeof(void), expectStatic: false,
                typeof(string), typeof(List<ModifierModel>)),
            NGameStartNewMultiplayerRun: TryResolveMethod(
                typeof(NGame), nameof(NGame.StartNewMultiplayerRun),
                typeof(Task<RunState>), expectStatic: false,
                StartNewMultiplayerRunParams),
            RunManagerSetUpNewMultiplayer: TryResolveMethod(
                typeof(RunManager), nameof(RunManager.SetUpNewMultiplayer),
                typeof(void), expectStatic: false,
                typeof(RunState), typeof(StartRunLobby), typeof(bool), typeof(DateTimeOffset?)),
            HandshakeManagerTryReadHandshakeMessage: TryResolveMethod(
                typeof(HandshakeManager), "TryReadHandshakeMessage",
                typeof(HandshakeResult), expectStatic: false,
                typeof(ulong), typeof(PacketReader)),
            NetClientHandshakeSucceeded: TryResolveMethod(
                typeof(NetClientGameService), nameof(NetClientGameService.HandshakeSucceeded),
                typeof(void), expectStatic: false,
                typeof(ulong), typeof(PeerVersionInfo)),
            NetClientOnConnectedToHost: TryResolveMethod(
                typeof(NetClientGameService), nameof(NetClientGameService.OnConnectedToHost),
                typeof(void), expectStatic: false,
                Type.EmptyTypes),
            NetClientOnDisconnectedFromHost: TryResolveMethod(
                typeof(NetClientGameService), nameof(NetClientGameService.OnDisconnectedFromHost),
                typeof(void), expectStatic: false,
                typeof(ulong), typeof(NetErrorInfo)));
    }

    internal static MultiplayerBindings ValidateMultiplayer()
    {
        return new MultiplayerBindings(
            MessageTypesInitialize: RequireMethod(
                typeof(MessageTypes), nameof(MessageTypes.Initialize), Type.EmptyTypes),
            PeerVersionInfoLocalDefault: RequireExactMethod(
                typeof(PeerVersionInfo), nameof(PeerVersionInfo.LocalDefault),
                typeof(PeerVersionInfo), expectStatic: true, Type.EmptyTypes),
            StartRunLobbyHandleJoinRequest: RequireExactMethod(
                typeof(StartRunLobby), "HandleClientLobbyJoinRequestMessage",
                typeof(void), expectStatic: false,
                typeof(ClientLobbyJoinRequestMessage), typeof(ulong)),
            StartRunLobbyBeginRunForAllPlayers: RequireExactMethod(
                typeof(StartRunLobby), "BeginRunForAllPlayers",
                typeof(void), expectStatic: false,
                typeof(string), typeof(List<ModifierModel>)),
            NGameStartNewMultiplayerRun: RequireExactMethod(
                typeof(NGame), nameof(NGame.StartNewMultiplayerRun),
                typeof(Task<RunState>), expectStatic: false,
                StartNewMultiplayerRunParams),
            RunManagerSetUpNewMultiplayer: RequireExactMethod(
                typeof(RunManager), nameof(RunManager.SetUpNewMultiplayer),
                typeof(void), expectStatic: false,
                typeof(RunState), typeof(StartRunLobby), typeof(bool), typeof(DateTimeOffset?)),
            HandshakeManagerTryReadHandshakeMessage: RequireExactMethod(
                typeof(HandshakeManager), "TryReadHandshakeMessage",
                typeof(HandshakeResult), expectStatic: false,
                typeof(ulong), typeof(PacketReader)),
            NetClientHandshakeSucceeded: RequireExactMethod(
                typeof(NetClientGameService), nameof(NetClientGameService.HandshakeSucceeded),
                typeof(void), expectStatic: false,
                typeof(ulong), typeof(PeerVersionInfo)),
            NetClientOnConnectedToHost: RequireExactMethod(
                typeof(NetClientGameService), nameof(NetClientGameService.OnConnectedToHost),
                typeof(void), expectStatic: false,
                Type.EmptyTypes),
            NetClientOnDisconnectedFromHost: RequireExactMethod(
                typeof(NetClientGameService), nameof(NetClientGameService.OnDisconnectedFromHost),
                typeof(void), expectStatic: false,
                typeof(ulong), typeof(NetErrorInfo)),
            NetHostHandshakeManagerField: RequireInstanceField(
                typeof(NetHostGameService), "_handshakeManager", typeof(HandshakeManager)),
            NetClientHandshakeManagerField: RequireInstanceField(
                typeof(NetClientGameService), "_handshakeManager", typeof(HandshakeManager)),
            HandshakeManagerIsHandshaking: RequireExactMethod(
                typeof(HandshakeManager), nameof(HandshakeManager.IsHandshaking),
                typeof(bool), expectStatic: false,
                typeof(ulong)),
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
            NetHostOnPacketReceived: RequireExactMethod(
                typeof(NetHostGameService), nameof(NetHostGameService.OnPacketReceived),
                typeof(void), expectStatic: false,
                typeof(ulong), typeof(byte[]), typeof(NetTransferMode), typeof(int)),
            NetHostUpdate: RequireMethod(
                typeof(NetHostGameService), nameof(NetHostGameService.Update), Type.EmptyTypes),
            NetClientOnPacketReceived: RequireExactMethod(
                typeof(NetClientGameService), nameof(NetClientGameService.OnPacketReceived),
                typeof(void), expectStatic: false,
                typeof(ulong), typeof(byte[]), typeof(NetTransferMode), typeof(int)),
            NetClientUpdate: RequireMethod(
                typeof(NetClientGameService), nameof(NetClientGameService.Update), Type.EmptyTypes));
    }

    private static MethodInfo? TryResolveMethod(
        Type type,
        string name,
        Type expectedReturnType,
        bool expectStatic,
        params Type[] args)
    {
        MethodInfo? method = AccessTools.DeclaredMethod(type, name, args);
        if (method is null || method.ReturnType != expectedReturnType || method.IsStatic != expectStatic)
            return null;
        return method;
    }

    private static MethodInfo RequireExactMethod(
        Type type,
        string name,
        Type expectedReturnType,
        bool expectStatic,
        params Type[] args)
    {
        MethodInfo method = RequireMethod(type, name, args);
        if (method.ReturnType != expectedReturnType || method.IsStatic != expectStatic)
        {
            throw new MissingMethodException(
                type.FullName,
                $"{name} (expected static={expectStatic}, return={expectedReturnType.FullName}; got static={method.IsStatic}, return={method.ReturnType.FullName})");
        }
        return method;
    }

    private static FieldInfo RequireInstanceField(Type type, string name, Type expectedFieldType)
    {
        FieldInfo field = RequireField(type, name);
        if (field.IsStatic || field.FieldType != expectedFieldType)
        {
            throw new MissingFieldException(
                type.FullName,
                $"{name} (expected instance {expectedFieldType.FullName}; got static={field.IsStatic}, type={field.FieldType.FullName})");
        }
        return field;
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
