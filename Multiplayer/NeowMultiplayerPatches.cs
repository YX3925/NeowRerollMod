using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace NeowRerollDraft;

// Explicitly bound multiplayer Harmony patch groups.
// Intentionally does NOT carry [HarmonyPatch] attributes so PatchAll() only installs the
// local/singleplayer patch group and MP failure can never break singleplayer startup.
internal static class NeowMultiplayerPatches
{
    // Minimal capability gate installed independently of full MP runtime patches so
    // PeerVersionInfo.LocalDefault() still emits NeowRerollProtocol-unavailable, handshakes fail closed,
    // and standard MP launches fail closed even if MP runtime patching fails and rolls back.
    internal const string CapabilityGateHarmonyId = "NeowRerollMod.CapabilityGate";
    internal const string MultiplayerHarmonyId = "NeowRerollMod.Multiplayer";
    internal const int ExpectedCapabilityGatePatchCount = 9;

    internal static bool IsCapabilityGateComplete { get; private set; }
    internal static string? CapabilityGateError { get; private set; }

    internal static void InstallCapabilityGate(Harmony capHarmony)
    {
        ArgumentNullException.ThrowIfNull(capHarmony);
        InstallCapabilityGate(capHarmony, NeowNative.TryResolveCapabilityGate());
    }

    internal static void InstallCapabilityGate(Harmony capHarmony, NeowNative.CapabilityGateBindings gate)
    {
        ArgumentNullException.ThrowIfNull(capHarmony);
        ArgumentNullException.ThrowIfNull(gate);

        IsCapabilityGateComplete = false;
        CapabilityGateError = null;

        int installedCount = 0;
        var failedTargets = new List<string>();

        if (TryPatchGate(capHarmony, gate.PeerVersionInfoLocalDefault,
            "PeerVersionInfo.LocalDefault", postfix: Method(nameof(PeerVersionInfoLocalDefaultPostfix))))
            installedCount++;
        else
            failedTargets.Add("PeerVersionInfo.LocalDefault");

        if (TryPatchGate(capHarmony, gate.StartRunLobbyHandleJoinRequest,
            "StartRunLobby.HandleClientLobbyJoinRequestMessage", prefix: Method(nameof(StartRunLobbyHandleJoinRequestPrefix))))
            installedCount++;
        else
            failedTargets.Add("StartRunLobby.HandleClientLobbyJoinRequestMessage");

        if (TryPatchGate(capHarmony, gate.StartRunLobbyBeginRunForAllPlayers,
            "StartRunLobby.BeginRunForAllPlayers", prefix: Method(nameof(StartRunLobbyBeginRunForAllPlayersPrefix))))
            installedCount++;
        else
            failedTargets.Add("StartRunLobby.BeginRunForAllPlayers");

        if (TryPatchGate(capHarmony, gate.NGameStartNewMultiplayerRun,
            "NGame.StartNewMultiplayerRun", prefix: Method(nameof(NGameStartNewMultiplayerRunPrefix))))
            installedCount++;
        else
            failedTargets.Add("NGame.StartNewMultiplayerRun");

        if (TryPatchGate(capHarmony, gate.RunManagerSetUpNewMultiplayer,
            "RunManager.SetUpNewMultiplayer",
            prefix: Method(nameof(RunManagerSetUpNewMultiplayerPrefix)),
            finalizer: Method(nameof(RunManagerSetUpNewMultiplayerFinalizer))))
            installedCount++;
        else
            failedTargets.Add("RunManager.SetUpNewMultiplayer");

        if (TryPatchGate(capHarmony, gate.HandshakeManagerTryReadHandshakeMessage,
            "HandshakeManager.TryReadHandshakeMessage",
            postfix: Method(nameof(HandshakeManagerTryReadHandshakeMessagePostfix))))
            installedCount++;
        else
            failedTargets.Add("HandshakeManager.TryReadHandshakeMessage");

        if (TryPatchGate(capHarmony, gate.NetClientHandshakeSucceeded,
            "NetClientGameService.HandshakeSucceeded",
            prefix: Method(nameof(NetClientHandshakeSucceededPrefix))))
            installedCount++;
        else
            failedTargets.Add("NetClientGameService.HandshakeSucceeded");

        if (TryPatchGate(capHarmony, gate.NetClientOnConnectedToHost,
            "NetClientGameService.OnConnectedToHost",
            prefix: Method(nameof(NetClientOnConnectedToHostPrefix))))
            installedCount++;
        else
            failedTargets.Add("NetClientGameService.OnConnectedToHost");

        if (TryPatchGate(capHarmony, gate.NetClientOnDisconnectedFromHost,
            "NetClientGameService.OnDisconnectedFromHost",
            prefix: Method(nameof(NetClientOnDisconnectedFromHostPrefix))))
            installedCount++;
        else
            failedTargets.Add("NetClientGameService.OnDisconnectedFromHost");

        if (installedCount == ExpectedCapabilityGatePatchCount && failedTargets.Count == 0)
        {
            IsCapabilityGateComplete = true;
            CapabilityGateError = null;
            Log.Info($"[NeowRerollMod] Capability gate patch group installed ({CapabilityGateHarmonyId}, count={installedCount}/{ExpectedCapabilityGatePatchCount}).");
            return;
        }

        IsCapabilityGateComplete = false;
        CapabilityGateError = $"capability-gate-incomplete ({installedCount}/{ExpectedCapabilityGatePatchCount}; failed=[{string.Join(", ", failedTargets)}])";
        NeowMultiplayerCompatibility.SetMultiplayerPatchesState(installed: false, error: CapabilityGateError);
        Log.Error($"[NeowRerollMod] Capability gate patch group incomplete ({CapabilityGateHarmonyId}, count={installedCount}/{ExpectedCapabilityGatePatchCount}); multiplayer marked unavailable; failed=[{string.Join(", ", failedTargets)}].");
    }

    internal static void Install(Harmony mpHarmony)
    {
        ArgumentNullException.ThrowIfNull(mpHarmony);

        if (!IsCapabilityGateComplete)
        {
            string gateErr = CapabilityGateError ?? "capability-gate-not-installed";
            NeowMultiplayerCompatibility.SetMultiplayerPatchesState(installed: false, error: gateErr);
            throw new InvalidOperationException(
                $"[NeowRerollMod] Refusing to enable multiplayer runtime because capability gate is incomplete: {gateErr}");
        }

        // Validate all required native MP signatures upfront before modifying any method.
        NeowNative.MultiplayerBindings b = NeowNative.ValidateMultiplayer();

        try
        {
            // 1. MessageTypes.Initialize() Postfix (passive post-init snapshot/log)
            mpHarmony.Patch(
                b.MessageTypesInitialize,
                postfix: Method(nameof(MessageTypesInitializePostfix)));

            // 2. RunManager cleanup
            mpHarmony.Patch(
                b.RunManagerCleanUp,
                prefix: Method(nameof(RunManagerCleanUpPrefix)));

            // 3. EventSynchronizer lifecycle & choice arbitration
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

            // 4. RunLocationTargetedMessageBuffer location freeze & tombstoning
            mpHarmony.Patch(
                b.BufferOnLocationChanged,
                postfix: Method(nameof(BufferOnLocationChangedPostfix)));

            // 5. Host / Client packet ingress guard & simulation-thread Update driver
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
                Log.Info($"[NeowRerollMod] message-table: already initialized at mod startup (count={snap!.MessageCount}, " +
                         $"protocolId={snap.ProtocolMessageId}, optionChosenId={snap.OptionIndexChosenMessageId}, " +
                         $"joinRequestId={snap.JoinRequestMessageId}, joinResponseId={snap.JoinResponseMessageId}, " +
                         $"initialGameInfoId={snap.InitialGameInfoMessageId}).");
            }
        }
        catch (Exception ex)
        {
            // Roll back only the MP runtime group; keep CapabilityGateHarmonyId intact so unavailable marker
            // and standard multiplayer launch rejection stay active while singleplayer keeps working.
            try { mpHarmony.UnpatchAll(MultiplayerHarmonyId); } catch { }
            NeowMultiplayerCompatibility.SetMultiplayerPatchesState(installed: false, error: ex.Message);
            throw;
        }
    }

    private static bool TryPatchGate(
        Harmony harmony,
        MethodInfo? target,
        string label,
        HarmonyMethod? prefix = null,
        HarmonyMethod? postfix = null,
        HarmonyMethod? finalizer = null)
    {
        if (target is null)
        {
            Log.Error($"[NeowRerollMod] capability-gate: missing target method {label}.");
            return false;
        }

        try
        {
            harmony.Patch(target, prefix: prefix, postfix: postfix, finalizer: finalizer);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"[NeowRerollMod] capability-gate: failed to patch {label}: {ex.Message}");
            return false;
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

    private static void HandshakeManagerTryReadHandshakeMessagePostfix(ulong __0, ref HandshakeResult __result)
    {
        if (__result.status != HandshakeStatus.Success)
            return;

        try
        {
            if (!__result.remoteVersionInfo.HasValue || __result.extraInfo is null)
            {
                Log.Error($"[NeowRerollMod] handshake-incompatible: missing remoteVersionInfo or extraInfo for peer={__0}; forcing ModMismatch.");
                __result = new HandshakeResult(HandshakeStatus.ModMismatch);
                return;
            }

            PeerVersionInfo localInfo = __result.extraInfo.localInfo;
            PeerVersionInfo remoteInfo = __result.remoteVersionInfo.Value;
            if (NeowMultiplayerCompatibility.ValidateRemotePeerVersionInfo(
                    localInfo, remoteInfo, out PeerCompatibilityFailureKind failureKind, out string reason))
            {
                Log.Info($"[NeowRerollMod] handshake-compatible: peer={__0}");
                return;
            }

            HandshakeStatus mappedStatus = failureKind == PeerCompatibilityFailureKind.VersionMismatch
                ? HandshakeStatus.VersionMismatch
                : HandshakeStatus.ModMismatch;
            Log.Warn($"[NeowRerollMod] handshake-incompatible: rejecting peer={__0} ({reason}); status={mappedStatus}.");
            __result = new HandshakeResult(mappedStatus, remoteInfo, __result.extraInfo);
        }
        catch (Exception ex)
        {
            Log.Error($"[NeowRerollMod] HandshakeManager.TryReadHandshakeMessage postfix failed for peer={__0}: {ex}");
            __result = new HandshakeResult(HandshakeStatus.ModMismatch);
        }
    }

    private static bool NetClientHandshakeSucceededPrefix(
        NetClientGameService __instance,
        ulong __0,
        PeerVersionInfo __1)
    {
        if (__instance.NetClient is not { } transport || __0 == 0UL || transport.HostNetId != __0)
        {
            NeowMultiplayerCompatibility.ClearClientHostHandshake(__instance);
            Log.Warn($"[NeowRerollMod] client-handshake-rejected: invalid transport/host identity peer={__0}, transportHost={__instance.NetClient?.HostNetId}.");
            InvokeClientHandshakeFailed(__instance, __0, __1, ConnectionFailureReason.ModMismatch);
            return false;
        }

        try
        {
            if (NeowMultiplayerCompatibility.ValidateRemotePeerVersionInfo(
                    __instance.LocalVersion, __1, out PeerCompatibilityFailureKind failureKind, out string reason))
            {
                NeowMultiplayerCompatibility.RecordClientHostHandshake(__instance, transport, __0, __1);
                Log.Info($"[NeowRerollMod] client-handshake-compatible: host={__0}");
                return true;
            }

            NeowMultiplayerCompatibility.ClearClientHostHandshake(__instance);
            ConnectionFailureReason failureReason = failureKind == PeerCompatibilityFailureKind.VersionMismatch
                ? ConnectionFailureReason.VersionMismatch
                : ConnectionFailureReason.ModMismatch;
            Log.Warn($"[NeowRerollMod] client-handshake-rejected: host={__0} ({reason}); reason={failureReason}.");
            InvokeClientHandshakeFailed(__instance, __0, __1, failureReason);
            return false;
        }
        catch (Exception ex)
        {
            NeowMultiplayerCompatibility.ClearClientHostHandshake(__instance);
            Log.Error($"[NeowRerollMod] NetClientGameService.HandshakeSucceeded prefix failed for host={__0}: {ex}");
            InvokeClientHandshakeFailed(__instance, __0, __1, ConnectionFailureReason.ModMismatch);
            return false;
        }
    }

    private static void InvokeClientHandshakeFailed(
        NetClientGameService service,
        ulong hostNetId,
        PeerVersionInfo remoteInfo,
        ConnectionFailureReason reason)
    {
        var extraInfo = new ConnectionFailureExtraInfo
        {
            localInfo = service.LocalVersion,
            remoteInfo = remoteInfo,
            localIsHost = false
        };
        try
        {
            service.HandshakeFailed(hostNetId, new NetErrorInfo(reason, extraInfo));
        }
        catch (Exception ex)
        {
            Log.Error($"[NeowRerollMod] NetClientGameService.HandshakeFailed invocation failed for host={hostNetId}: {ex.Message}");
        }
    }

    private static void NetClientOnConnectedToHostPrefix(NetClientGameService __instance)
    {
        NeowMultiplayerCompatibility.ClearClientHostHandshake(__instance);
    }

    private static void NetClientOnDisconnectedFromHostPrefix(NetClientGameService __instance)
    {
        NeowMultiplayerCompatibility.ClearClientHostHandshake(__instance);
    }

    private static bool StartRunLobbyHandleJoinRequestPrefix(
        StartRunLobby __instance,
        ulong __1)
    {
        if (__instance is null || __instance.NetService is null || __instance.NetService.Type != NetGameType.Host)
            return true;

        // Enforce compatibility strictly on Host standard, non-custom, modifier-free lobbies.
        if (!NeowMultiplayerCompatibility.IsStandardLobbyCandidate(__instance))
            return true;

        if (__instance.NetService is not INetHostGameService hostService)
        {
            Log.Error($"[NeowRerollMod] lobby-incompatible: rejecting join request from peer={__1} (INetHostGameService unavailable).");
            return false;
        }

        if (!hostService.IsConnected)
        {
            Log.Warn($"[NeowRerollMod] lobby-incompatible: rejecting join request from peer={__1} (host service not connected).");
            return false;
        }

        PeerVersionInfo? remoteVersion = hostService.GetVersionInfoForPeer(__1);
        string reason = "peer-version-missing";
        if (remoteVersion.HasValue &&
            NeowMultiplayerCompatibility.ValidateRemotePeerVersionInfo(
                hostService.LocalVersion, remoteVersion.Value, out _, out reason))
        {
            Log.Info($"[NeowRerollMod] lobby-preflight: join-request-compatible peer={__1}");
            return true;
        }

        string rejectReason = remoteVersion.HasValue ? reason : "peer-version-missing";
        Log.Warn($"[NeowRerollMod] lobby-incompatible: rejecting join request from peer={__1} ({rejectReason}); disconnecting with ModMismatch.");
        try { hostService.DisconnectClient(__1, NetError.ModMismatch); }
        catch (Exception ex) { Log.Error($"[NeowRerollMod] DisconnectClient failed for peer={__1}: {ex.Message}"); }
        return false;
    }

    private static bool StartRunLobbyBeginRunForAllPlayersPrefix(
        StartRunLobby __instance,
        string __0,
        List<ModifierModel>? __1)
    {
        if (__instance is null || __instance.NetService is null || __instance.NetService.Type != NetGameType.Host)
            return true;

        // Only enforce compatibility gate on standard, non-custom, modifier-free multiplayer launches.
        if (!NeowMultiplayerCompatibility.IsStandardLobbyCandidate(__instance) || (__1 is not null && __1.Count != 0))
            return true;

        if (NeowMultiplayerCompatibility.ValidateLobbyRoster(__instance, out string reason))
        {
            Log.Info($"[NeowRerollMod] lobby-preflight: begin-run-compatible players={__instance.Players.Count}");
            return true;
        }

        Log.Error($"[NeowRerollMod] lobby-incompatible: blocking BeginRunForAllPlayers ({reason}).");
        return false;
    }

    // Upper-level launch abort path (P0-02): prevents RunState creation, SetUpNewMultiplayer, and StartRun
    // when standard modifier-free multiplayer compatibility fails (including MP patches unavailable).
    // NCharacterSelectScreen.StartNewMultiplayerRun catches the faulted task, calls CleanUpLobby, and returns to main menu.
    private static bool NGameStartNewMultiplayerRunPrefix(
        List<Player>? __0,
        StartRunLobby? __1,
        IReadOnlyList<ModifierModel>? __4,
        ref Task<RunState> __result)
    {
        if (__1 is null || __1.NetService is null || !NeowMultiplayerCompatibility.IsRealMultiplayerService(__1.NetService))
            return true;

        // Non-standard, custom, or modifier runs pass through natively.
        if (!NeowMultiplayerCompatibility.IsStandardLobbyCandidate(__1) || (__4 is not null && __4.Count != 0))
            return true;

        if (NeowMultiplayerCompatibility.ValidateLobbyRoster(__1, out string reason) &&
            NeowMultiplayerCompatibility.ValidatePlayersMatchLobby(__1, __0, out reason))
        {
            return true;
        }

        Log.Error($"[NeowRerollMod] lobby-incompatible: aborting NGame.StartNewMultiplayerRun before run setup ({reason}).");
        try
        {
            if (__1.NetService.IsConnected)
                __1.NetService.Disconnect(NetError.ModMismatch);
        }
        catch (Exception ex)
        {
            Log.Error($"[NeowRerollMod] Disconnect during NGame.StartNewMultiplayerRun abort failed: {ex.Message}");
        }

        __result = Task.FromException<RunState>(
            new InvalidOperationException($"[NeowRerollMod] Aborting incompatible multiplayer run: {reason}"));
        return false;
    }

    private static void RunManagerSetUpNewMultiplayerPrefix(
        RunState __0,
        StartRunLobby __1,
        bool __2,
        DateTimeOffset? __3)
    {
        if (NeowRerollRuntime.MultiplayerBridge is { } mp)
        {
            mp.OnSetUpNewMultiplayerPrefix(__0, __1);
            return;
        }

        // Defense in depth if capability gate is installed without MultiplayerBridge configured.
        if (__0 is not null && __1 is not null &&
            NeowMultiplayerCompatibility.IsRealMultiplayerService(__1.NetService) &&
            NeowMultiplayerCompatibility.IsStandardLobbyCandidate(__1) &&
            NeowMultiplayerCompatibility.IsStandardRunStateCandidate(__0) &&
            !NeowMultiplayerCompatibility.ValidateRunSetupRoster(__1, __0, out string reason))
        {
            Log.Error($"[NeowRerollMod] lobby-incompatible: SetUpNewMultiplayer rejected standard candidate without MP bridge ({reason}); aborting run startup.");
            try
            {
                if (__1.NetService.IsConnected)
                    __1.NetService.Disconnect(NetError.ModMismatch);
            }
            catch { }
            throw new InvalidOperationException($"[NeowRerollMod] Aborting incompatible multiplayer run setup: {reason}");
        }
    }

    private static Exception? RunManagerSetUpNewMultiplayerFinalizer(RunManager __instance, Exception? __exception)
    {
        if (NeowRerollRuntime.MultiplayerBridge is { } mp)
            return mp.OnSetUpNewMultiplayerFinalizer(__instance, __exception);
        return __exception;
    }

    private static void RunManagerCleanUpPrefix(RunManager __instance, bool __0)
    {
        NeowRerollRuntime.MultiplayerBridge?.OnRunManagerCleanUp(__instance);

        if (__instance is not null &&
            __instance.IsInProgress &&
            __instance.NetService is INetClientGameService clientService)
        {
            NeowMultiplayerCompatibility.ClearClientHostHandshake(clientService);
        }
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
        HandshakeManager? ____handshakeManager,
        ulong __0,
        byte[] __1,
        NetTransferMode __2,
        int __3)
    {
        if (__1 is null || __1.Length == 0)
            return true;

        if (!NeowMultiplayerCompatibility.TryGetSnapshot(out var snap, out _))
            return true;

        byte msgId = __1[0];
        if (msgId != snap!.ProtocolMessageId &&
            msgId != snap.JoinRequestMessageId &&
            msgId != snap.OptionIndexChosenMessageId)
        {
            return true;
        }

        if (____handshakeManager is not null && ____handshakeManager.IsHandshaking(__0))
            return true;

        try
        {
            // 1. Custom Neow protocol packet: intercept even truncated (< 9B) frames before native decode.
            if (msgId == snap.ProtocolMessageId)
            {
                if (!NeowRerollProtocolMessageV1.TryInspectIngressPacket(
                        __1, out ulong embeddedSender, out NeowWireKind kind, out _, out string? err))
                {
                    Log.Error($"[NeowRerollMod] host-ingress-rejected: malformed protocol packet from peer={__0} (len={__1.Length}): {err}");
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

            // 2. Native ClientLobbyJoinRequestMessage: prevent truncated/spoofed sender header before StartRunLobby handles it.
            if (msgId == snap.JoinRequestMessageId)
            {
                if (!NeowRerollProtocolMessageV1.TryReadBusHeader(__1, out _, out ulong joinHeaderSender))
                {
                    Log.Error($"[NeowRerollMod] lobby-incompatible: truncated join-request from peer={__0} (len={__1.Length}).");
                    try { __instance.DisconnectClient(__0, NetError.ModMismatch); } catch { }
                    return false;
                }

                if (joinHeaderSender != __0)
                {
                    Log.Error($"[NeowRerollMod] lobby-incompatible: join-request sender spoof transport={__0}, header={joinHeaderSender}");
                    try { __instance.DisconnectClient(__0, NetError.ModMismatch); } catch { }
                    return false;
                }
                return true;
            }

            // 3. Native OptionIndexChosenMessage during active controlled Neow visit or with tombstoned Neow location:
            //    perform read-only sender, location, phase, and duplicate/conflict pre-check BEFORE native BroadcastMessage relays it.
            if (msgId == snap.OptionIndexChosenMessageId &&
                NeowRerollRuntime.MultiplayerBridge is { } mp &&
                mp.HasActiveControlledVisit(__instance))
            {
                if (!NeowRerollProtocolMessageV1.TryInspectOptionIndexChosenPacket(
                        __1, out ulong optSender, out OptionIndexType optType, out uint optIndex, out RunLocation optLoc, out string? optErr))
                {
                    Log.Error($"[NeowRerollMod] host-ingress-rejected: malformed OptionIndexChosenMessage from peer={__0} (len={__1.Length}): {optErr}");
                    mp.FaultActiveScopeForService(__instance, NeowWireReason.InvalidPhase, $"Malformed OptionIndexChosenMessage: {optErr}");
                    return false;
                }

                if (optSender != __0)
                {
                    Log.Error($"[NeowRerollMod] host-ingress-rejected: OptionIndexChosenMessage sender spoof transport={__0}, header={optSender}");
                    mp.FaultActiveScopeForService(__instance, NeowWireReason.InvalidPhase, $"OptionIndexChosenMessage sender spoof transport={__0}, header={optSender}");
                    return false;
                }

                if (optType == OptionIndexType.Event)
                {
                    return mp.PreCheckHostInboundOptionChoice(__instance, __0, (int)optIndex, optLoc);
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"[NeowRerollMod] host-ingress-exception (msgId={msgId}, peer={__0}, len={__1.Length}): {ex}");
            NeowRerollRuntime.MultiplayerBridge?.FaultActiveScopeForService(__instance, NeowWireReason.NativeFailure, $"Host ingress guard threw {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static void NetHostUpdatePostfix(NetHostGameService __instance)
    {
        NeowRerollRuntime.MultiplayerBridge?.OnNetUpdate(__instance);
    }

    private static bool NetClientOnPacketReceivedPrefix(
        NetClientGameService __instance,
        HandshakeManager? ____handshakeManager,
        ulong __0,
        byte[] __1,
        NetTransferMode __2,
        int __3)
    {
        if (__1 is null || __1.Length == 0)
            return true;

        if (!NeowMultiplayerCompatibility.TryGetSnapshot(out var snap, out _))
            return true;

        // Only inspect our own protocol message on client; native OptionIndexChosenMessage preserves Host relay semantics.
        if (__1[0] != snap!.ProtocolMessageId)
            return true;

        if (__instance.NetClient is { } netClient &&
            ____handshakeManager is not null &&
            ____handshakeManager.IsHandshaking(netClient.HostNetId))
        {
            return true;
        }

        try
        {
            if (!NeowRerollProtocolMessageV1.TryInspectIngressPacket(
                    __1, out ulong embeddedSender, out NeowWireKind kind, out _, out string? err))
            {
                Log.Error($"[NeowRerollMod] client-ingress-rejected: malformed protocol packet from {__0} (len={__1.Length}): {err}");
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
        catch (Exception ex)
        {
            Log.Error($"[NeowRerollMod] client-ingress-exception (peer={__0}, len={__1.Length}): {ex}");
            NeowRerollRuntime.MultiplayerBridge?.FaultActiveScopeForService(__instance, NeowWireReason.NativeFailure, $"Client ingress guard threw {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static void NetClientUpdatePostfix(NetClientGameService __instance)
    {
        NeowRerollRuntime.MultiplayerBridge?.OnNetUpdate(__instance);
    }
}
