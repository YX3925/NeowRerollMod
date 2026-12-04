using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Runs;

namespace NeowRerollDraft;

// Explicitly bound multiplayer Harmony patch group.
// Intentionally does NOT carry [HarmonyPatch] attributes so PatchAll() only installs the
// local/singleplayer patch group and MP failure can never break singleplayer startup.
internal static class NeowMultiplayerPatches
{
    internal const string MultiplayerHarmonyId = "NeowRerollMod.Multiplayer";

    internal static void Install(Harmony mpHarmony)
    {
        ArgumentNullException.ThrowIfNull(mpHarmony);

        // Validate all required native MP signatures upfront before modifying any method.
        NeowNative.MultiplayerBindings b = NeowNative.ValidateMultiplayer();

        try
        {
            // 1. MessageTypes.Initialize() Postfix (passive post-init snapshot/log)
            mpHarmony.Patch(
                b.MessageTypesInitialize,
                postfix: Method(nameof(MessageTypesInitializePostfix)));

            // 2. PeerVersionInfo.LocalDefault() Postfix (protocol compatibility marker)
            mpHarmony.Patch(
                b.PeerVersionInfoLocalDefault,
                postfix: Method(nameof(PeerVersionInfoLocalDefaultPostfix)));

            // 3. Lobby admission & run-start preflight checks
            mpHarmony.Patch(
                b.StartRunLobbyHandleJoinRequest,
                prefix: Method(nameof(StartRunLobbyHandleJoinRequestPrefix)));
            mpHarmony.Patch(
                b.StartRunLobbyBeginRunForAllPlayers,
                prefix: Method(nameof(StartRunLobbyBeginRunForAllPlayersPrefix)));

            // 4. Fresh standard multiplayer run intent & RunManager cleanup
            mpHarmony.Patch(
                b.RunManagerSetUpNewMultiplayer,
                prefix: Method(nameof(RunManagerSetUpNewMultiplayerPrefix)),
                finalizer: Method(nameof(RunManagerSetUpNewMultiplayerFinalizer)));
            mpHarmony.Patch(
                b.RunManagerCleanUp,
                prefix: Method(nameof(RunManagerCleanUpPrefix)));

            // 5. EventSynchronizer lifecycle & choice arbitration
            mpHarmony.Patch(
                b.EventSynchronizerCtor,
                postfix: Method(nameof(EventSynchronizerCtorPostfix)));
            mpHarmony.Patch(
                b.EventSynchronizerBeginEvent,
                prefix: Method(nameof(EventSynchronizerBeginEventPrefix)),
                finalizer: Method(nameof(EventSynchronizerBeginEventFinalizer)));
            mpHarmony.Patch(
                b.EventSynchronizerBeforeExitingRoom,
                prefix: Method(nameof(EventSynchronizerBeforeExitingRoomPrefix)));
            mpHarmony.Patch(
                b.EventSynchronizerDispose,
                prefix: Method(nameof(EventSynchronizerDisposePrefix)));
            mpHarmony.Patch(
                b.EventSynchronizerChooseLocalOption,
                prefix: Method(nameof(EventSynchronizerChooseLocalOptionPrefix)),
                finalizer: Method(nameof(EventSynchronizerChooseLocalOptionFinalizer)));
            mpHarmony.Patch(
                b.EventSynchronizerHandleEventOptionChosen,
                prefix: Method(nameof(EventSynchronizerHandleEventOptionChosenPrefix)),
                finalizer: Method(nameof(EventSynchronizerHandleEventOptionChosenFinalizer)));

            // 6. RunLocationTargetedMessageBuffer location freeze & tombstoning
            mpHarmony.Patch(
                b.BufferOnLocationChanged,
                postfix: Method(nameof(BufferOnLocationChangedPostfix)));

            // 7. Host / Client packet ingress guard & simulation-thread Update driver
            mpHarmony.Patch(
                b.NetHostOnPacketReceived,
                prefix: Method(nameof(NetHostOnPacketReceivedPrefix)));
            mpHarmony.Patch(
                b.NetHostUpdate,
                postfix: Method(nameof(NetHostUpdatePostfix)));
            mpHarmony.Patch(
                b.NetClientOnPacketReceived,
                prefix: Method(nameof(NetClientOnPacketReceivedPrefix)));
            mpHarmony.Patch(
                b.NetClientUpdate,
                postfix: Method(nameof(NetClientUpdatePostfix)));

            NeowMultiplayerCompatibility.SetMultiplayerPatchesState(installed: true);
            Log.Info($"[NeowRerollMod] Multiplayer Harmony patch group installed ({MultiplayerHarmonyId}).");

            // If MessageTypes.Initialize() already ran prior to ModEntry.Init(), inspect table now passively.
            if (NeowMultiplayerCompatibility.TryGetSnapshot(out var snap, out _))
            {
                Log.Info($"[NeowRerollMod] message-table: already initialized at mod startup (count={snap!.MessageCount}, protocolId={snap.ProtocolMessageId}).");
            }
        }
        catch (Exception ex)
        {
            try { mpHarmony.UnpatchAll(MultiplayerHarmonyId); } catch { }
            NeowMultiplayerCompatibility.SetMultiplayerPatchesState(installed: false, error: ex.Message);
            throw;
        }
    }

    private static HarmonyMethod Method(string name)
    {
        MethodInfo method = typeof(NeowMultiplayerPatches).GetMethod(
            name, BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(typeof(NeowMultiplayerPatches).FullName, name);
        return new HarmonyMethod(method);
    }

    // ---- Patch callbacks ----

    private static void MessageTypesInitializePostfix()
    {
        NeowMultiplayerCompatibility.OnMessageTypesInitialized();
    }

    private static void PeerVersionInfoLocalDefaultPostfix(ref PeerVersionInfo __result)
    {
        try
        {
            NeowMultiplayerCompatibility.AugmentLocalPeerVersionInfo(ref __result);
        }
        catch (Exception ex)
        {
            Log.Error($"[NeowRerollMod] PeerVersionInfo.LocalDefault postfix failed: {ex}");
        }
    }

    private static bool StartRunLobbyHandleJoinRequestPrefix(
        StartRunLobby __instance,
        ClientLobbyJoinRequestMessage __0,
        ulong __1)
    {
        if (__instance.NetService.Type != NetGameType.Host)
            return true;

        // Enforce compatibility strictly on Host standard lobbies.
        if (__instance.GameMode != GameMode.Standard)
            return true;

        PeerVersionInfo local = PeerVersionInfo.LocalDefault();
        if (NeowMultiplayerCompatibility.ValidateRemotePeerVersionInfo(local, __0.versionInfo, out string reason))
        {
            Log.Info($"[NeowRerollMod] lobby-preflight: join-request-compatible peer={__1}");
            return true;
        }

        Log.Warn($"[NeowRerollMod] lobby-incompatible: rejecting join request from peer={__1} ({reason}); disconnecting with ModMismatch.");
        if (__instance.NetService is INetHostGameService hostService)
        {
            try { hostService.DisconnectClient(__1, NetError.ModMismatch); }
            catch (Exception ex) { Log.Error($"[NeowRerollMod] DisconnectClient failed for peer={__1}: {ex.Message}"); }
        }
        return false;
    }

    private static bool StartRunLobbyBeginRunForAllPlayersPrefix(
        StartRunLobby __instance,
        string __0,
        List<ModifierModel> __1)
    {
        if (__instance.NetService.Type != NetGameType.Host)
            return true;

        // Only enforce compatibility gate on standard, modifier-free multiplayer launches.
        if (__instance.GameMode != GameMode.Standard || (__1 is not null && __1.Count != 0))
            return true;

        if (NeowMultiplayerCompatibility.ValidateLobbyRoster(__instance, out string reason))
        {
            Log.Info($"[NeowRerollMod] lobby-preflight: begin-run-compatible players={__instance.Players.Count}");
            return true;
        }

        Log.Error($"[NeowRerollMod] lobby-incompatible: blocking BeginRunForAllPlayers ({reason}).");
        return false;
    }

    private static void RunManagerSetUpNewMultiplayerPrefix(
        RunState __0,
        StartRunLobby __1,
        bool __2,
        DateTimeOffset? __3)
    {
        NeowRerollRuntime.MultiplayerBridge?.OnSetUpNewMultiplayerPrefix(__0, __1);
    }

    private static void RunManagerSetUpNewMultiplayerFinalizer(Exception? __exception)
    {
        NeowRerollRuntime.MultiplayerBridge?.OnSetUpNewMultiplayerFinalizer(__exception);
    }

    private static void RunManagerCleanUpPrefix(RunManager __instance, bool __0)
    {
        NeowRerollRuntime.MultiplayerBridge?.OnRunManagerCleanUp(__instance);
    }

    private static void EventSynchronizerCtorPostfix(
        EventSynchronizer __instance,
        RunLocationTargetedMessageBuffer __0,
        INetGameService __1,
        IPlayerCollection __2,
        IRunState __3,
        ulong __4,
        ulong __5)
    {
        NeowRerollRuntime.MultiplayerBridge?.OnEventSynchronizerCreated(__instance, __0, __1, __2, __3, __4);
    }

    private static void EventSynchronizerBeginEventPrefix(
        EventSynchronizer __instance,
        EventModel __0,
        bool __1,
        Action<EventModel>? __2)
    {
        NeowRerollRuntime.MultiplayerBridge?.OnBeginEventPrefix(__instance, __0, __1, __2);
    }

    private static void EventSynchronizerBeginEventFinalizer(
        EventSynchronizer __instance,
        Exception? __exception)
    {
        NeowRerollRuntime.MultiplayerBridge?.OnBeginEventFinalizer(__instance, __exception);
    }

    private static void EventSynchronizerBeforeExitingRoomPrefix(EventSynchronizer __instance)
    {
        NeowRerollRuntime.MultiplayerBridge?.OnBeforeExitingRoom(__instance);
    }

    private static void EventSynchronizerDisposePrefix(EventSynchronizer __instance)
    {
        NeowRerollRuntime.MultiplayerBridge?.OnEventSynchronizerDisposing(__instance);
    }

    private static bool EventSynchronizerChooseLocalOptionPrefix(
        EventSynchronizer __instance,
        int __0,
        out bool __state)
    {
        __state = false;
        var mp = NeowRerollRuntime.MultiplayerBridge;
        if (mp is null) return true;
        return mp.OnChooseLocalOptionPrefix(__instance, __0, out __state);
    }

    private static void EventSynchronizerChooseLocalOptionFinalizer(
        EventSynchronizer __instance,
        bool __state,
        Exception? __exception)
    {
        NeowRerollRuntime.MultiplayerBridge?.OnChooseLocalOptionFinalizer(__instance, __state, __exception);
    }

    private static bool EventSynchronizerHandleEventOptionChosenPrefix(
        EventSynchronizer __instance,
        OptionIndexChosenMessage __0,
        ulong __1,
        out bool __state)
    {
        __state = false;
        var mp = NeowRerollRuntime.MultiplayerBridge;
        if (mp is null) return true;
        return mp.OnHandleEventOptionChosenPrefix(__instance, __0, __1, out __state);
    }

    private static void EventSynchronizerHandleEventOptionChosenFinalizer(
        EventSynchronizer __instance,
        bool __state,
        Exception? __exception)
    {
        NeowRerollRuntime.MultiplayerBridge?.OnHandleEventOptionChosenFinalizer(__instance, __state, __exception);
    }

    private static void BufferOnLocationChangedPostfix(
        RunLocationTargetedMessageBuffer __instance,
        RunLocation __0)
    {
        NeowRerollRuntime.MultiplayerBridge?.OnLocationChanged(__instance, __0);
    }

    private static bool NetHostOnPacketReceivedPrefix(
        NetHostGameService __instance,
        ulong __0,
        byte[] __1,
        NetTransferMode __2,
        int __3)
    {
        if (!NeowRerollProtocolMessageV1.TryReadBusHeader(__1, out byte msgId, out ulong headerSender))
            return true;

        if (!NeowMultiplayerCompatibility.TryGetSnapshot(out var snap, out _))
            return true;

        // 1. Custom Neow protocol packet: verify framing, exact length, transport-sender alignment, and client role.
        if (msgId == snap!.ProtocolMessageId)
        {
            if (!NeowRerollProtocolMessageV1.TryInspectIngressPacket(
                    __1, out ulong embeddedSender, out NeowWireKind kind, out _, out string? err))
            {
                Log.Error($"[NeowRerollMod] host-ingress-rejected: malformed protocol packet from peer={__0}: {err}");
                NeowRerollRuntime.MultiplayerBridge?.FaultActiveScopeForService(__instance, NeowWireReason.InvalidPhase, $"Malformed protocol packet: {err}");
                return false;
            }

            if (embeddedSender != __0)
            {
                Log.Error($"[NeowRerollMod] host-ingress-rejected: protocol sender spoof transport={__0}, header={embeddedSender}");
                NeowRerollRuntime.MultiplayerBridge?.FaultActiveScopeForService(__instance, NeowWireReason.InvalidPhase, $"Protocol sender mismatch transport={__0}, header={embeddedSender}");
                return false;
            }

            if (!NeowRerollProtocolMessageV1.IsAllowedFromClientToHost(kind))
            {
                Log.Error($"[NeowRerollMod] host-ingress-rejected: disallowed client kind={kind} from peer={__0}");
                NeowRerollRuntime.MultiplayerBridge?.FaultActiveScopeForService(__instance, NeowWireReason.InvalidPhase, $"Disallowed client wire kind {kind}");
                return false;
            }

            return true;
        }

        // 2. Native ClientLobbyJoinRequestMessage: prevent sender header override spoof before StartRunLobby handles it.
        if (msgId == snap.JoinRequestMessageId)
        {
            if (headerSender != __0)
            {
                Log.Error($"[NeowRerollMod] lobby-incompatible: join-request sender spoof transport={__0}, header={headerSender}");
                try { __instance.DisconnectClient(__0, NetError.ModMismatch); } catch { }
                return false;
            }
            return true;
        }

        // 3. Native OptionIndexChosenMessage during active controlled Neow run: prevent header sender spoof before BroadcastMessage.
        if (msgId == snap.OptionIndexChosenMessageId &&
            NeowRerollRuntime.MultiplayerBridge is { } mp &&
            mp.HasActiveControlledVisit(__instance))
        {
            if (headerSender != __0)
            {
                Log.Error($"[NeowRerollMod] host-ingress-rejected: OptionIndexChosenMessage sender spoof transport={__0}, header={headerSender}");
                mp.FaultActiveScopeForService(__instance, NeowWireReason.InvalidPhase, $"OptionIndexChosenMessage sender spoof transport={__0}, header={headerSender}");
                return false;
            }
        }

        return true;
    }

    private static void NetHostUpdatePostfix(NetHostGameService __instance)
    {
        NeowRerollRuntime.MultiplayerBridge?.OnNetUpdate(__instance);
    }

    private static bool NetClientOnPacketReceivedPrefix(
        NetClientGameService __instance,
        ulong __0,
        byte[] __1,
        NetTransferMode __2,
        int __3)
    {
        if (!NeowRerollProtocolMessageV1.TryReadBusHeader(__1, out byte msgId, out _))
            return true;

        if (!NeowMultiplayerCompatibility.TryGetSnapshot(out var snap, out _))
            return true;

        // Only inspect our own protocol message on client; native OptionIndexChosenMessage preserves Host relay semantics.
        if (msgId != snap!.ProtocolMessageId)
            return true;

        if (!NeowRerollProtocolMessageV1.TryInspectIngressPacket(
                __1, out ulong embeddedSender, out NeowWireKind kind, out _, out string? err))
        {
            Log.Error($"[NeowRerollMod] client-ingress-rejected: malformed protocol packet from {__0}: {err}");
            NeowRerollRuntime.MultiplayerBridge?.FaultActiveScopeForService(__instance, NeowWireReason.InvalidPhase, $"Malformed protocol packet: {err}");
            return false;
        }

        ulong? hostNetId = __instance.NetClient?.HostNetId;
        if (!hostNetId.HasValue || __0 != hostNetId.Value || embeddedSender != hostNetId.Value)
        {
            Log.Error($"[NeowRerollMod] client-ingress-rejected: non-host protocol sender transport={__0}, header={embeddedSender}, host={hostNetId}");
            NeowRerollRuntime.MultiplayerBridge?.FaultActiveScopeForService(__instance, NeowWireReason.InvalidPhase, $"Non-host protocol sender transport={__0}, header={embeddedSender}");
            return false;
        }

        if (!NeowRerollProtocolMessageV1.IsAllowedFromHostToClient(kind))
        {
            Log.Error($"[NeowRerollMod] client-ingress-rejected: disallowed host kind={kind}");
            NeowRerollRuntime.MultiplayerBridge?.FaultActiveScopeForService(__instance, NeowWireReason.InvalidPhase, $"Disallowed host wire kind {kind}");
            return false;
        }

        return true;
    }

    private static void NetClientUpdatePostfix(NetClientGameService __instance)
    {
        NeowRerollRuntime.MultiplayerBridge?.OnNetUpdate(__instance);
    }
}
