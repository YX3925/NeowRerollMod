using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace NeowRerollDraft;

internal sealed class MultiplayerRerollBridge : IRerollBridge
{
    private sealed record ModelBinding(MultiplayerRunScope Scope, ulong OwnerNetId);

    private sealed class FreshMultiplayerIntent
    {
        public readonly RunState RunState;
        public readonly INetGameService NetService;
        public readonly ulong HostNetId;
        public readonly bool IsHost;
        public readonly IReadOnlyList<RosterMember> FrozenRoster;
        public MultiplayerRunScope? CreatedScope;
        public Exception? RegistrationFailure;

        public FreshMultiplayerIntent(
            RunState runState,
            INetGameService netService,
            ulong hostNetId,
            bool isHost,
            IReadOnlyList<RosterMember> frozenRoster)
        {
            RunState = runState;
            NetService = netService;
            HostNetId = hostNetId;
            IsHost = isHost;
            FrozenRoster = frozenRoster;
        }
    }

    private sealed class VisitStaging
    {
        public readonly Dictionary<ulong, RerollSession> SessionsByOwner = new();
        public readonly Queue<(NeowRerollProtocolMessageV1 Message, ulong SenderId)> EarlyQueue = new();
        public readonly int MaxEarlyPackets;
        public readonly long DeadlineTimestamp;
        public bool BeginEventEnumerated;
        public RunLocation? FrozenLocation;

        public VisitStaging(int rosterCount, long deadlineTimestamp)
        {
            MaxEarlyPackets = rosterCount;
            DeadlineTimestamp = deadlineTimestamp;
        }

        public bool HasFrozenLocation => FrozenLocation.HasValue;
    }

    private sealed class MultiplayerRunScope : INeowProtocolEffects
    {
        public readonly MultiplayerRerollBridge OwnerBridge;
        public readonly EventSynchronizer EventSynchronizer;
        public readonly RunLocationTargetedMessageBuffer Buffer;
        public readonly INetGameService NetService;
        public readonly IPlayerCollection PlayerCollection;
        public readonly IRunState RunState;
        public readonly ulong LocalPlayerId;
        public readonly ulong HostNetId;
        public readonly bool IsHost;
        public readonly IReadOnlyList<RosterMember> FrozenRoster;
        public readonly Dictionary<ulong, int> SlotByNetId;
        // Value-type-only tombstones keyed by closed Neow RunLocation (zero model/session/coordinator references).
        public readonly Dictionary<RunLocation, Dictionary<ulong, (int? ChosenOptionIndex, ulong? ChosenGeneration)>> TombstonesByLocation = new();
        public readonly HashSet<Neow> BoundModels = new();
        public readonly ConcurrentQueue<string> DeferredThreadFaults = new();

        public MessageHandlerDelegate<NeowRerollProtocolMessageV1>? MessageHandler;
        public Action<NetErrorInfo>? DisconnectedHandler;
        public Action<ulong, NetErrorInfo>? ClientDisconnectedHandler;

        public bool HasConsumedOpeningNeowOpportunity;
        // Persists across FaultScopeInternal (even when Staging is cleared) until room exit or scope teardown.
        public bool IsOpeningNeowControlledActive;
        public Neow? TrackedLocalNeow;
        public VisitStaging? Staging;
        public Dictionary<ulong, RerollSession> SessionsByOwner = new();
        public NeowVisitCoordinator? Coordinator;
        public LocalChoiceTicket? ActiveLocalClickTicket;

        public bool IsRunFaulted;
        public bool PendingTeardown;
        public bool IsDisposed;
        public NetError? PendingDisconnectError;
        public bool DisconnectExecuted;

        public MultiplayerRunScope(
            MultiplayerRerollBridge ownerBridge,
            EventSynchronizer eventSynchronizer,
            RunLocationTargetedMessageBuffer buffer,
            INetGameService netService,
            IPlayerCollection playerCollection,
            IRunState runState,
            ulong localPlayerId,
            ulong hostNetId,
            bool isHost,
            IReadOnlyList<RosterMember> frozenRoster)
        {
            OwnerBridge = ownerBridge;
            EventSynchronizer = eventSynchronizer;
            Buffer = buffer;
            NetService = netService;
            PlayerCollection = playerCollection;
            RunState = runState;
            LocalPlayerId = localPlayerId;
            HostNetId = hostNetId;
            IsHost = isHost;
            FrozenRoster = frozenRoster;
            SlotByNetId = frozenRoster.ToDictionary(m => m.NetId, m => m.SlotIndex);
        }

        public void SendToPeer(ulong peerId, NeowRerollProtocolMessageV1 message)
        {
            if (IsDisposed || !NetService.IsConnected) return;
            NetService.SendMessage(message, peerId);
        }

        public void SendToHost(NeowRerollProtocolMessageV1 message)
        {
            if (IsDisposed || !NetService.IsConnected) return;
            NetService.SendMessage(message, HostNetId);
        }

        public void ReserveOwner(ulong ownerNetId, ulong expectedGeneration)
        {
            if (!SessionsByOwner.TryGetValue(ownerNetId, out var session))
                throw new InvalidOperationException($"Missing RerollSession for owner {ownerNetId}.");
            session.Reserve(expectedGeneration);
        }

        public byte[] PrepareOwner(ulong ownerNetId, ulong nextGeneration, ulong seed)
        {
            if (!SessionsByOwner.TryGetValue(ownerNetId, out var session))
                throw new InvalidOperationException($"Missing RerollSession for owner {ownerNetId}.");
            string hexDigest = session.Prepare(nextGeneration, seed);
            return Convert.FromHexString(hexDigest);
        }

        public void CommitOwner(ulong ownerNetId, ulong nextGeneration, byte[] agreedDigest)
        {
            if (!SessionsByOwner.TryGetValue(ownerNetId, out var session))
                throw new InvalidOperationException($"Missing RerollSession for owner {ownerNetId}.");
            string hexDigest = Convert.ToHexString(agreedDigest);
            session.Commit(nextGeneration, hexDigest);
            if (session.Generation != nextGeneration || !session.VerifyLivePageIntegrity(agreedDigest))
                throw new InvalidOperationException($"Post-commit invariant failed for owner {ownerNetId} at gen={nextGeneration}.");
        }

        public void AbortOwnerBeforeCommit(ulong ownerNetId)
        {
            if (SessionsByOwner.TryGetValue(ownerNetId, out var session) &&
                session.Phase is RerollPhase.Reserved or RerollPhase.Prepared &&
                session.MatchesCurrentBaseline())
            {
                session.AbortBeforeCommit();
            }
        }

        public void FaultOwner(ulong ownerNetId, string reason)
        {
            IsRunFaulted = true;
            if (SessionsByOwner.TryGetValue(ownerNetId, out var session))
            {
                session.ForceFault();
            }
        }

        public bool TryBeginOwnerChoice(ulong ownerNetId, ulong expectedGeneration)
        {
            return SessionsByOwner.TryGetValue(ownerNetId, out var session) &&
                session.TryBeginChoice(expectedGeneration);
        }

        public bool MatchesOwnerCurrentPage(ulong ownerNetId, byte[] expectedDigest)
        {
            return SessionsByOwner.TryGetValue(ownerNetId, out var session) &&
                session.VerifyLivePageIntegrity(expectedDigest);
        }

        public ulong DeriveOwnerSeed(ulong ownerNetId, ulong nextGeneration)
        {
            if (!SessionsByOwner.TryGetValue(ownerNetId, out var session))
                throw new InvalidOperationException($"Missing RerollSession for owner {ownerNetId}.");
            if (!SlotByNetId.TryGetValue(ownerNetId, out int frozenSlot))
                throw new InvalidOperationException($"Missing frozen slot for owner {ownerNetId}.");
            if (Coordinator is null)
                throw new InvalidOperationException("Cannot derive seed without active visit coordinator.");

            Player? owner = session.Model.Owner;
            if (owner is null || owner.RunState.GetPlayerSlotIndex(owner) != frozenSlot)
                throw new InvalidOperationException($"Player slot mismatch for owner {ownerNetId} (expected slot {frozenSlot}).");

            FrozenMultiplayerConfig cfg = NeowMultiplayerCompatibility.Config;
            return RerollDeterminism.DeriveSeedForSlot(
                owner.RunState.Rng.Seed,
                frozenSlot,
                session.Model.Id.Entry,
                Coordinator.EventVisitKey,
                nextGeneration,
                cfg.SeedDomain,
                cfg.AlgorithmVersion);
        }

        public void NotifyAvailabilityChanged(ulong ownerNetId)
        {
            if (ownerNetId != LocalPlayerId) return;
            if (SessionsByOwner.TryGetValue(ownerNetId, out var session))
            {
                OwnerBridge.SafeRaiseAvailabilityChanged(session.Model);
            }
        }

        public void ScheduleDisconnect(NetError error, string reason)
        {
            IsRunFaulted = true;
            PendingDisconnectError ??= error;
            Log.Error($"[NeowRerollMod] schedule-disconnect: role={(IsHost ? "Host" : "Client")}, error={error}, reason={reason}");
        }
    }

    private readonly int _mainThreadId = Environment.CurrentManagedThreadId;
    private readonly Dictionary<EventSynchronizer, MultiplayerRunScope> _scopesBySync = new();
    private readonly Dictionary<RunLocationTargetedMessageBuffer, MultiplayerRunScope> _scopesByBuffer = new();
    private readonly Dictionary<INetGameService, MultiplayerRunScope> _scopesByNet = new();
    private readonly Dictionary<IRunState, MultiplayerRunScope> _scopesByRunState = new();
    private readonly ConditionalWeakTable<Neow, ModelBinding> _modelBindings = new();

    private FreshMultiplayerIntent? _pendingIntent;
    private int _registeredScopeCount;
    private int _unregisteredScopeCount;

    public event Action<Neow>? AvailabilityChanged;

    internal int RegisteredScopeCount => _registeredScopeCount;
    internal int UnregisteredScopeCount => _unregisteredScopeCount;
    internal int ActiveScopeBalance => _registeredScopeCount - _unregisteredScopeCount;

    // Broad run-scope lookup (RunState fallback) reserved for initial Observe* lifecycle routing
    // and preventing multiplayer models from falling through to LocalRerollBridge.
    // Choice gates MUST use IsControlledModel / TryResolveControlledModel instead.
    internal bool HasScopeForModel(Neow? model)
    {
        if (model is null) return false;
        if (_modelBindings.TryGetValue(model, out var binding))
        {
            if (!binding.Scope.IsDisposed)
                return true;
            _modelBindings.Remove(model);
        }
        return model.Owner?.RunState is { } rs &&
               _scopesByRunState.TryGetValue(rs, out var scope) &&
               !scope.IsDisposed;
    }

    internal bool IsControlledModel(Neow? model) =>
        TryResolveControlledModel(model, out _, out _);

    internal bool HasActiveControlledVisit(INetGameService netService)
    {
        if (netService is null || !_scopesByNet.TryGetValue(netService, out var scope) || scope.IsDisposed)
            return false;
        return scope.IsOpeningNeowControlledActive ||
               scope.Staging is not null ||
               (scope.Coordinator is { } coord && coord.VisitState != NeowVisitState.Closed) ||
               scope.TombstonesByLocation.Count > 0 ||
               scope.IsRunFaulted;
    }

    // Read-only Host pre-relay pre-check invoked BEFORE NetHostGameService.BroadcastMessage forwards OptionIndexChosenMessage.
    // Returns true to allow native relay + dispatch, false to block relay (either idempotent duplicate or fault).
    internal bool PreCheckHostInboundOptionChoice(
        INetGameService netService,
        ulong senderId,
        int optionIndex,
        RunLocation location)
    {
        if (!IsOnMainThread() || netService is null || !_scopesByNet.TryGetValue(netService, out var scope) || scope.IsDisposed || !scope.IsHost)
            return true;

        if (scope.TombstonesByLocation.TryGetValue(location, out var tombstoneChoices))
        {
            if (tombstoneChoices.TryGetValue(senderId, out var rec))
            {
                if (rec.ChosenOptionIndex == optionIndex)
                {
                    Log.Info($"[NeowRerollMod] host-pre-relay: discarded duplicate OptionIndexChosenMessage for closed Neow location {location} from {senderId} (index={optionIndex}).");
                    return false;
                }
                if (rec.ChosenOptionIndex.HasValue)
                {
                    FaultScopeInternal(scope, NeowWireReason.InvalidPhase,
                        $"Host pre-relay detected conflicting OptionIndexChosenMessage index={optionIndex} on closed Neow location {location} from {senderId} (recorded={rec.ChosenOptionIndex}).",
                        NetError.StateDivergence);
                    return false;
                }
            }

            Log.Warn($"[NeowRerollMod] host-pre-relay: blocked late OptionIndexChosenMessage for closed Neow location {location} from {senderId}.");
            return false;
        }

        if (scope.IsRunFaulted)
        {
            Log.Warn($"[NeowRerollMod] host-pre-relay: blocked OptionIndexChosenMessage on faulted run from {senderId}.");
            return false;
        }

        if (scope.Staging is { } staging && (!staging.HasFrozenLocation || staging.FrozenLocation == location))
        {
            FaultScopeInternal(scope, NeowWireReason.InvalidPhase,
                $"Host pre-relay rejected OptionIndexChosenMessage from {senderId} before opening Neow handshake converged.",
                NetError.StateDivergence);
            return false;
        }

        if (scope.Coordinator is not { } coord || coord.FrozenLocation != location)
            return true; // Non-Neow or unrelated room -> native passthrough

        InboundChoiceDisposition disposition = coord.PreCheckHostInboundOptionChoice(senderId, optionIndex);
        if (disposition != InboundChoiceDisposition.AllowNative)
            return false;

        // Also validate Host's local model bounds & live page integrity before allowing relay to other peers.
        if (!scope.SessionsByOwner.TryGetValue(senderId, out var session) ||
            session.Model.IsFinished ||
            optionIndex < 0 || optionIndex >= session.Model.CurrentOptions.Count)
        {
            coord.TriggerExternalFault(NeowWireReason.InvalidPhase,
                $"Host pre-relay rejected out-of-range/finished OptionIndexChosenMessage index={optionIndex} for owner {senderId}.");
            return false;
        }

        EventOption opt = session.Model.CurrentOptions[optionIndex];
        if (opt is null || opt.IsLocked || opt.IsProceed || !session.VerifyLivePageIntegrity())
        {
            coord.TriggerExternalFault(NeowWireReason.InvalidPhase,
                $"Host pre-relay rejected invalid/locked/proceed/mutated OptionIndexChosenMessage index={optionIndex} for owner {senderId}.");
            return false;
        }

        return true;
    }

    internal void FaultActiveScopeForService(INetGameService netService, NeowWireReason reason, string detail)
    {
        if (netService is null || !_scopesByNet.TryGetValue(netService, out var scope) || scope.IsDisposed)
            return;

        if (!IsOnMainThread())
        {
            scope.DeferredThreadFaults.Enqueue($"cross-thread-ingress-fault({reason}): {detail}");
            return;
        }

        FaultScopeInternal(scope, reason, detail, MapReasonToNetError(reason));
    }

    // ---- Run & EventSynchronizer lifecycle hooks ----

    internal void OnSetUpNewMultiplayerPrefix(RunState? state, StartRunLobby? lobby)
    {
        _pendingIntent = null;
        if (!IsOnMainThread() || state is null || lobby is null)
            return;

        if (!NeowMultiplayerCompatibility.IsRealMultiplayerService(lobby.NetService))
            return;

        NetGameType netType = lobby.NetService.Type;

        // Only fresh, standard, non-custom, modifier-free multiplayer runs are candidates.
        if (!NeowMultiplayerCompatibility.IsStandardLobbyCandidate(lobby) ||
            !NeowMultiplayerCompatibility.IsStandardRunStateCandidate(state))
        {
            Log.Info($"[NeowRerollMod] lobby-preflight: non-candidate run (lobbyMode={lobby.GameMode}, " +
                     $"lobbyCustom={lobby.IsCustom}, stateMode={state.GameMode}, stateCustom={state.IsCustomGame}, " +
                     $"lobbyMods={lobby.Modifiers.Count}, stateMods={state.Modifiers.Count}, players={state.Players.Count}); native passthrough.");
            return;
        }

        if (!NeowMultiplayerCompatibility.ValidateRunSetupRoster(lobby, state, out string reason))
        {
            Log.Error($"[NeowRerollMod] lobby-incompatible: SetUpNewMultiplayer rejected standard candidate ({reason}); aborting run startup.");
            try
            {
                if (lobby.NetService.IsConnected)
                    lobby.NetService.Disconnect(NetError.ModMismatch);
            }
            catch (Exception ex)
            {
                Log.Error($"[NeowRerollMod] Disconnect on setup-incompatible failed: {ex.Message}");
            }
            throw new InvalidOperationException($"[NeowRerollMod] Aborting incompatible multiplayer run setup: {reason}");
        }

        FrozenMultiplayerConfig cfg = NeowMultiplayerCompatibility.Config;
        if (cfg.MaxRerolls == 0UL)
        {
            Log.Info("[NeowRerollMod] lobby-preflight: maxRerolls=0; multiplayer reroll disabled (native passthrough).");
            return;
        }

        var roster = new List<RosterMember>(state.Players.Count);
        var seenSlots = new HashSet<int>();
        var seenIds = new HashSet<ulong>();
        foreach (Player player in state.Players)
        {
            int slot = state.GetPlayerSlotIndex(player);
            if (slot < 0 || !seenSlots.Add(slot) || !seenIds.Add(player.NetId))
            {
                Log.Error($"[NeowRerollMod] lobby-incompatible: invalid slot/netId in RunState (slot={slot}, netId={player.NetId}); aborting run startup.");
                if (lobby.NetService.IsConnected)
                    lobby.NetService.Disconnect(NetError.InternalError);
                throw new InvalidOperationException($"[NeowRerollMod] Aborting multiplayer run setup due to invalid slot/netId (slot={slot}, netId={player.NetId}).");
            }
            roster.Add(new RosterMember(slot, player.NetId));
        }
        roster.Sort((a, b) => a.SlotIndex.CompareTo(b.SlotIndex));

        bool isHost = netType == NetGameType.Host;
        ulong hostNetId;
        try
        {
            hostNetId = isHost
                ? lobby.NetService.NetId
                : (lobby.NetService is INetClientGameService clientSvc && clientSvc.NetClient is { } clientTransport
                    ? clientTransport.HostNetId
                    : ((NetClientGameService)lobby.NetService).HostNetId);
        }
        catch (Exception ex)
        {
            Log.Error($"[NeowRerollMod] lobby-incompatible: failed to resolve HostNetId ({ex.Message}); aborting run startup.");
            if (lobby.NetService.IsConnected)
                lobby.NetService.Disconnect(NetError.InternalError);
            throw new InvalidOperationException($"[NeowRerollMod] Aborting multiplayer run setup: failed to resolve HostNetId ({ex.Message}).", ex);
        }

        _pendingIntent = new FreshMultiplayerIntent(state, lobby.NetService, hostNetId, isHost, roster);
        Log.Info($"[NeowRerollMod] lobby-preflight: armed fresh-standard MP intent role={(isHost ? "Host" : "Client")}, " +
                 $"players={roster.Count}, hostNetId={hostNetId}");
    }

    internal Exception? OnSetUpNewMultiplayerFinalizer(RunManager? runManager, Exception? exception)
    {
        FreshMultiplayerIntent? intent = _pendingIntent;
        _pendingIntent = null;

        if (exception is not null)
        {
            if (intent?.CreatedScope is not null)
            {
                Log.Error($"[NeowRerollMod] SetUpNewMultiplayer failed ({exception.Message}); tearing down scope.");
                TeardownScope(intent.CreatedScope, "setup-exception");
            }
            return exception;
        }

        if (intent is not null && (intent.RegistrationFailure is not null || intent.CreatedScope is null))
        {
            string failMsg = intent.RegistrationFailure?.Message ?? "EventSynchronizer scope was not created during SetUpNewMultiplayer";
            Log.Error($"[NeowRerollMod] SetUpNewMultiplayer aborting because MP scope registration failed: {failMsg}");

            if (intent.CreatedScope is not null)
                TeardownScope(intent.CreatedScope, "setup-scope-registration-failed");

            try
            {
                if (intent.NetService.IsConnected)
                    intent.NetService.Disconnect(NetError.InternalError);
            }
            catch (Exception discEx)
            {
                Log.Warn($"[NeowRerollMod] Disconnect during scope-registration abort failed: {discEx.Message}");
            }

            if (runManager is not null)
            {
                try
                {
                    runManager.CleanUp(graceful: false);
                }
                catch (Exception cleanEx)
                {
                    Log.Warn($"[NeowRerollMod] RunManager.CleanUp during scope-registration abort threw: {cleanEx.Message}");
                }
            }

            return new InvalidOperationException(
                $"[NeowRerollMod] Aborting multiplayer run startup because scope registration failed: {failMsg}",
                intent.RegistrationFailure);
        }

        return null;
    }

    internal void OnEventSynchronizerCreated(
        EventSynchronizer sync,
        RunLocationTargetedMessageBuffer buffer,
        INetGameService netService,
        IPlayerCollection playerCollection,
        IRunState runState,
        ulong localPlayerId)
    {
        if (!IsOnMainThread()) return;
        FreshMultiplayerIntent? intent = _pendingIntent;
        if (intent is null || !ReferenceEquals(intent.RunState, runState) || !ReferenceEquals(intent.NetService, netService))
            return;

        if (netService.Type is not (NetGameType.Host or NetGameType.Client) || playerCollection.Players.Count <= 1)
            return;

        // Replace any stale scope still indexed on the same netService or buffer.
        if (_scopesByNet.TryGetValue(netService, out var priorNetScope))
            TeardownScope(priorNetScope, "service-replaced");
        if (_scopesByBuffer.TryGetValue(buffer, out var priorBufScope))
            TeardownScope(priorBufScope, "buffer-replaced");
        if (_scopesByRunState.TryGetValue(runState, out var priorRunScope))
            TeardownScope(priorRunScope, "runstate-replaced");

        var scope = new MultiplayerRunScope(
            this,
            sync,
            buffer,
            netService,
            playerCollection,
            runState,
            localPlayerId,
            intent.HostNetId,
            intent.IsHost,
            intent.FrozenRoster);

        bool handlerRegistered = false;
        bool disconnectedSubscribed = false;
        bool clientDisconnectedSubscribed = false;

        try
        {
            MessageHandlerDelegate<NeowRerollProtocolMessageV1> msgHandler =
                (message, senderId) => OnProtocolMessage(scope, message, senderId);
            Action<NetErrorInfo> onDisconnected = info => OnServiceDisconnected(scope, info);
            Action<ulong, NetErrorInfo>? onClientDisconnected = null;

            buffer.RegisterMessageHandler(msgHandler);
            scope.MessageHandler = msgHandler;
            handlerRegistered = true;

            netService.Disconnected += onDisconnected;
            scope.DisconnectedHandler = onDisconnected;
            disconnectedSubscribed = true;

            if (scope.IsHost && netService is INetHostGameService hostService)
            {
                onClientDisconnected = (peerId, info) => OnClientDisconnectedOnHost(scope, peerId, info);
                hostService.ClientDisconnected += onClientDisconnected;
                scope.ClientDisconnectedHandler = onClientDisconnected;
                clientDisconnectedSubscribed = true;
            }

            _scopesBySync[sync] = scope;
            _scopesByBuffer[buffer] = scope;
            _scopesByNet[netService] = scope;
            _scopesByRunState[runState] = scope;
            intent.CreatedScope = scope;
            _registeredScopeCount++;

            Log.Info($"[NeowRerollMod] scope-register: role={(scope.IsHost ? "Host" : "Client")}, local={localPlayerId}, " +
                     $"host={scope.HostNetId}, players={scope.FrozenRoster.Count}, " +
                     $"registered={_registeredScopeCount}, unregistered={_unregisteredScopeCount}, " +
                     $"balance={_registeredScopeCount - _unregisteredScopeCount}");
        }
        catch (Exception ex)
        {
            // Reverse rollback of partially mounted registrations
            if (clientDisconnectedSubscribed && netService is INetHostGameService hostSvc && scope.ClientDisconnectedHandler is not null)
            {
                try { hostSvc.ClientDisconnected -= scope.ClientDisconnectedHandler; } catch { }
            }
            if (disconnectedSubscribed && scope.DisconnectedHandler is not null)
            {
                try { netService.Disconnected -= scope.DisconnectedHandler; } catch { }
            }
            if (handlerRegistered && scope.MessageHandler is not null)
            {
                try { buffer.UnregisterMessageHandler(scope.MessageHandler); } catch { }
            }
            Log.Error($"[NeowRerollMod] scope-register failed; rolled back partial handlers and marked setup for abort: {ex}");
            intent.RegistrationFailure = ex;
            if (netService.IsConnected)
            {
                try { netService.Disconnect(NetError.InternalError); } catch { }
            }
        }
    }

    internal void OnBeginEventPrefix(EventSynchronizer sync, EventModel canonicalEvent, bool isPrefinished, Action<EventModel>? debugOnStart)
    {
        if (!IsOnMainThread() || !_scopesBySync.TryGetValue(sync, out var scope) || scope.IsDisposed || scope.IsRunFaulted)
            return;

        if (scope.HasConsumedOpeningNeowOpportunity)
            return;

        // Consume the single opening opportunity on the very first BeginEvent in this run.
        scope.HasConsumedOpeningNeowOpportunity = true;

        bool isEligibleOpeningNeow =
            canonicalEvent is Neow &&
            !canonicalEvent.IsShared &&
            !isPrefinished &&
            debugOnStart is null &&
            scope.RunState.CurrentActIndex == 0 &&
            NeowMultiplayerCompatibility.IsStandardRunStateCandidate(scope.RunState);

        if (!isEligibleOpeningNeow)
        {
            scope.IsOpeningNeowControlledActive = false;
            scope.TrackedLocalNeow = null;
            Log.Info($"[NeowRerollMod] opening-event-ineligible: event={canonicalEvent?.Id.Entry}, " +
                     $"shared={canonicalEvent?.IsShared}, prefinished={isPrefinished}, debug={debugOnStart is not null}, " +
                     $"act={scope.RunState.CurrentActIndex}, mode={scope.RunState.GameMode}, " +
                     $"custom={scope.RunState.IsCustomGame}, mods={scope.RunState.Modifiers.Count}");
            return;
        }

        long deadline = Stopwatch.GetTimestamp() +
            (long)Math.Ceiling(NeowMultiplayerCompatibility.Config.HandshakeTimeoutMs * (Stopwatch.Frequency / 1000.0));
        scope.IsOpeningNeowControlledActive = true;
        scope.TrackedLocalNeow = null;
        scope.Staging = new VisitStaging(scope.FrozenRoster.Count, deadline);
        Log.Info($"[NeowRerollMod] visit-staging: role={(scope.IsHost ? "Host" : "Client")}, players={scope.FrozenRoster.Count}");
    }

    internal void OnBeginEventFinalizer(EventSynchronizer sync, Exception? exception)
    {
        if (!IsOnMainThread() || !_scopesBySync.TryGetValue(sync, out var scope) || scope.IsDisposed || scope.Staging is null)
            return;

        if (exception is not null)
        {
            FaultScopeInternal(scope, NeowWireReason.NativeFailure, $"BeginEvent threw {exception.GetType().Name}: {exception.Message}", NetError.InternalError);
            return;
        }

        scope.Staging.BeginEventEnumerated = true;
        TryCaptureFrozenLocation(scope, scope.Buffer.CurrentLocation);
        TryConvergeVisitReady(scope);
    }

    internal void OnLocationChanged(RunLocationTargetedMessageBuffer buffer, RunLocation location)
    {
        if (!IsOnMainThread() || !_scopesByBuffer.TryGetValue(buffer, out var scope) || scope.IsDisposed)
            return;

        if (scope.Coordinator is { } active && active.FrozenLocation != location)
        {
            RecordLocationTombstone(scope, active.FrozenLocation, active.SnapshotChoicesForTombstone());
            if (active.VisitState != NeowVisitState.Closed)
            {
                if (active.HasInFlightTransaction())
                {
                    active.TriggerExternalFault(NeowWireReason.InvalidPhase,
                        $"Location transitioned from {active.FrozenLocation} to {location} with active transaction.");
                }
                else
                {
                    active.CloseCleanly();
                }
            }
            ReleaseVisitModelsAndResources(scope);
            scope.Coordinator = null;
            return;
        }

        if (scope.Staging is { } staging)
        {
            if (staging.HasFrozenLocation && staging.FrozenLocation!.Value != location)
            {
                RecordLocationTombstone(scope, staging.FrozenLocation.Value, null);
                if (!scope.IsRunFaulted)
                {
                    FaultScopeInternal(scope, NeowWireReason.InvalidPhase,
                        $"Location transitioned from {staging.FrozenLocation.Value} to {location} while opening Neow staging had not converged.",
                        NetError.StateDivergence);
                }
                ReleaseVisitModelsAndResources(scope);
                return;
            }

            if (!scope.IsRunFaulted)
            {
                TryCaptureFrozenLocation(scope, location);
                TryConvergeVisitReady(scope);
            }
        }
    }

    internal void OnBeforeExitingRoom(EventSynchronizer sync)
    {
        if (!IsOnMainThread() || !_scopesBySync.TryGetValue(sync, out var scope) || scope.IsDisposed)
            return;

        scope.HasConsumedOpeningNeowOpportunity = true;

        if (scope.Staging is { } staging)
        {
            if (staging.HasFrozenLocation)
            {
                RecordLocationTombstone(scope, staging.FrozenLocation!.Value, null);
                if (!scope.IsRunFaulted)
                {
                    // P1-04: Frozen location exited before staging converged -> fail closed per Phase 1 fault rules.
                    FaultScopeInternal(scope, NeowWireReason.InvalidPhase,
                        $"Room exited at frozen location {staging.FrozenLocation.Value} while opening Neow staging was still incomplete.",
                        NetError.StateDivergence);
                }
            }
        }

        if (scope.Coordinator is { } coord)
        {
            RecordLocationTombstone(scope, coord.FrozenLocation, coord.SnapshotChoicesForTombstone());
            if (coord.VisitState != NeowVisitState.Closed)
            {
                coord.CloseCleanly();
            }
            scope.Coordinator = null;
        }

        ReleaseVisitModelsAndResources(scope);
    }

    internal void OnEventSynchronizerDisposing(EventSynchronizer sync)
    {
        if (!IsOnMainThread() || !_scopesBySync.TryGetValue(sync, out var scope))
            return;
        TeardownScope(scope, "EventSynchronizer.Dispose");
    }

    internal void OnRunManagerCleanUp(RunManager runManager)
    {
        if (!IsOnMainThread()) return;
        _pendingIntent = null;

        if (runManager.EventSynchronizer is { } sync && _scopesBySync.TryGetValue(sync, out var bySync))
        {
            TeardownScope(bySync, "RunManager.CleanUp");
        }
        else if (runManager.NetService is { } net && _scopesByNet.TryGetValue(net, out var byNet))
        {
            TeardownScope(byNet, "RunManager.CleanUp");
        }
        else if (_scopesBySync.Count > 0)
        {
            // Clean up any remaining scopes when RunManager shuts down the run.
            foreach (MultiplayerRunScope remaining in _scopesBySync.Values.ToArray())
            {
                TeardownScope(remaining, "RunManager.CleanUp-sweep");
            }
        }
    }

    internal void OnNetUpdate(INetGameService netService)
    {
        if (!_scopesByNet.TryGetValue(netService, out var scope))
            return;

        if (!IsOnMainThread())
        {
            scope.DeferredThreadFaults.Enqueue("NetService.Update invoked on non-main thread.");
            return;
        }

        while (scope.DeferredThreadFaults.TryDequeue(out string? deferredErr))
        {
            FaultScopeInternal(scope, NeowWireReason.NativeFailure, deferredErr, NetError.InternalError);
        }

        if (scope.PendingTeardown)
        {
            TeardownScope(scope, "deferred-safe-point");
            return;
        }

        long now = Stopwatch.GetTimestamp();

        if (!scope.IsRunFaulted && scope.Staging is { } staging && now >= staging.DeadlineTimestamp)
        {
            FaultScopeInternal(scope, NeowWireReason.Timeout,
                $"Opening Neow staging timed out (models={staging.SessionsByOwner.Count}/{scope.FrozenRoster.Count}, hasLoc={staging.HasFrozenLocation}).",
                NetError.InternalError);
        }

        scope.Coordinator?.Tick(now);

        if (scope.PendingDisconnectError is { } disconnectErr && !scope.DisconnectExecuted)
        {
            scope.DisconnectExecuted = true;
            try
            {
                if (scope.NetService.IsConnected)
                {
                    scope.NetService.Disconnect(disconnectErr);
                }
            }
            catch (Exception ex)
            {
                Log.Error($"[NeowRerollMod] Deferred disconnect failed: {ex.Message}");
            }
        }
    }

    // ---- IRerollBridge implementation ----

    public void ObserveInitial(Neow model, bool isPreFinished)
    {
        if (model is null || !IsOnMainThread()) return;
        if (model.Owner?.RunState is not { } runState || !_scopesByRunState.TryGetValue(runState, out var scope))
            return;
        if (scope.IsDisposed || scope.IsRunFaulted)
            return;

        // Already converged into active coordinator -> ignore duplicate observations of the same model instance.
        if (scope.Coordinator is not null)
        {
            if (scope.SessionsByOwner.TryGetValue(model.Owner.NetId, out var activeSess) &&
                ReferenceEquals(activeSess.Model, model))
            {
                return;
            }
            return;
        }

        if (scope.Staging is not { } staging)
            return;

        if (isPreFinished || model.IsShared || model.DebugOption is not null)
        {
            FaultScopeInternal(scope, NeowWireReason.BaselineMismatch,
                $"Ineligible Neow copy observed during opening staging (owner={model.Owner.NetId}, preFinished={isPreFinished}, shared={model.IsShared}, debug={model.DebugOption is not null}).",
                NetError.StateDivergence);
            return;
        }

        ulong ownerNetId = model.Owner.NetId;
        if (staging.SessionsByOwner.TryGetValue(ownerNetId, out var existing))
        {
            if (ReferenceEquals(existing.Model, model))
                return; // Idempotent duplicate observation
            FaultScopeInternal(scope, NeowWireReason.BaselineMismatch,
                $"Duplicate distinct Neow model instance for owner {ownerNetId}.",
                NetError.StateDivergence);
            return;
        }

        if (!scope.SlotByNetId.TryGetValue(ownerNetId, out int expectedSlot))
        {
            FaultScopeInternal(scope, NeowWireReason.BaselineMismatch,
                $"Observed Neow model for non-roster owner {ownerNetId}.",
                NetError.StateDivergence);
            return;
        }

        int actualSlot = scope.PlayerCollection.GetPlayerSlotIndex(model.Owner);
        if (actualSlot != expectedSlot)
        {
            FaultScopeInternal(scope, NeowWireReason.BaselineMismatch,
                $"Slot mismatch for owner {ownerNetId}: expected={expectedSlot}, actual={actualSlot}.",
                NetError.StateDivergence);
            return;
        }

        EventModel? syncEvent = null;
        try { syncEvent = scope.EventSynchronizer.GetEventForPlayer(model.Owner); }
        catch { /* Handled below */ }

        if (!ReferenceEquals(syncEvent, model))
        {
            FaultScopeInternal(scope, NeowWireReason.BaselineMismatch,
                $"Observed Neow instance for owner {ownerNetId} does not match EventSynchronizer.GetEventForPlayer.",
                NetError.StateDivergence);
            return;
        }

        try
        {
            var session = new RerollSession(
                model,
                isPreFinished,
                NeowMultiplayerCompatibility.Config.MaxRerolls,
                strictMultiplayer: true);
            staging.SessionsByOwner[ownerNetId] = session;
            _modelBindings.AddOrUpdate(model, new ModelBinding(scope, ownerNetId));
            scope.BoundModels.Add(model);
            if (ownerNetId == scope.LocalPlayerId)
                scope.TrackedLocalNeow = model;

            Log.Info($"[NeowRerollMod] mp-model-bound: role={(scope.IsHost ? "Host" : "Client")}, owner={ownerNetId}, " +
                     $"slot={expectedSlot}, count={staging.SessionsByOwner.Count}/{scope.FrozenRoster.Count}, " +
                     $"gen0Digest={session.CurrentPageDigest}");

            TryCaptureFrozenLocation(scope, scope.Buffer.CurrentLocation);
            TryConvergeVisitReady(scope);
        }
        catch (Exception ex)
        {
            FaultScopeInternal(scope, NeowWireReason.BaselineMismatch,
                $"Failed to construct strict MP RerollSession for owner {ownerNetId}: {ex.Message}",
                NetError.StateDivergence);
        }
    }

    public void ObserveState(Neow model)
    {
        if (model is null || !IsOnMainThread()) return;
        if (!_modelBindings.TryGetValue(model, out var binding)) return;
        MultiplayerRunScope scope = binding.Scope;
        if (scope.IsDisposed) return;

        if (scope.SessionsByOwner.TryGetValue(binding.OwnerNetId, out var session) &&
            ReferenceEquals(session.Model, model))
        {
            try
            {
                session.ObserveNativeState();
                if (model.IsFinished)
                {
                    scope.Coordinator?.MarkOwnerFinished(binding.OwnerNetId);
                }
                else if (session.Phase == RerollPhase.Faulted && !scope.IsRunFaulted)
                {
                    FaultScopeInternal(scope, NeowWireReason.BaselineMismatch,
                        $"Unexpected native state mutation on owner {binding.OwnerNetId}.",
                        NetError.StateDivergence);
                }
                if (binding.OwnerNetId == scope.LocalPlayerId)
                    SafeRaiseAvailabilityChanged(model);
            }
            catch (Exception ex)
            {
                NotifyFault(model, ex);
            }
        }
    }

    public void ObserveCleanup(Neow model)
    {
        if (model is null || !IsOnMainThread()) return;
        if (!_modelBindings.TryGetValue(model, out var binding)) return;
        MultiplayerRunScope scope = binding.Scope;
        if (scope.IsDisposed) return;

        if (scope.SessionsByOwner.TryGetValue(binding.OwnerNetId, out var session) &&
            ReferenceEquals(session.Model, model))
        {
            try
            {
                session.Finish();
                scope.Coordinator?.MarkOwnerFinished(binding.OwnerNetId);
                if (binding.OwnerNetId == scope.LocalPlayerId)
                    SafeRaiseAvailabilityChanged(model);
            }
            catch (Exception ex)
            {
                NotifyFault(model, ex);
            }
        }
    }

    public bool CanRequest(Neow model) => GetRequestBlockReason(model) == RerollBlockReason.None;

    public bool IsAwaitingProtocolResume(Neow model)
    {
        if (model is null || !_modelBindings.TryGetValue(model, out var binding))
            return false;
        return binding.Scope.Coordinator?.IsAwaitingLocalResume(binding.OwnerNetId) ?? false;
    }

    public bool IsAsyncMultiplayerModel(Neow model) => IsControlledModel(model);

    public RerollBlockReason GetRequestBlockReason(Neow? model)
    {
        if (model is null) return RerollBlockReason.NoModel;
        if (model.IsFinished) return RerollBlockReason.Finished;
        if (model.Owner is null) return RerollBlockReason.OwnerMissing;
        if (!LocalContext.IsMe(model.Owner)) return RerollBlockReason.NotLocalOwner;

        if (!TryResolveControlledModel(model, out var scope, out ulong ownerNetId))
            return RerollBlockReason.UnsupportedContext;

        if (scope.IsDisposed) return RerollBlockReason.Finished;
        if (scope.IsRunFaulted) return RerollBlockReason.FeatureFaulted;
        if (scope.Staging is not null || scope.Coordinator is null)
            return RerollBlockReason.AwaitingVisitReady;

        return scope.Coordinator.GetLocalRequestBlockReason(ownerNetId);
    }

    public bool TryRequest(Neow model)
    {
        if (!IsOnMainThread())
        {
            Log.Error("[NeowRerollMod] TryRequest invoked off main thread.");
            return false;
        }

        RerollBlockReason reason = GetRequestBlockReason(model);
        if (reason != RerollBlockReason.None)
        {
            Log.Info($"[NeowRerollMod] bridge-rejected: {reason}");
            return false;
        }

        if (!_modelBindings.TryGetValue(model, out var binding) ||
            binding.Scope.Coordinator is null)
            return false;

        return binding.Scope.Coordinator.TryRequestLocalReroll(binding.OwnerNetId, Stopwatch.GetTimestamp());
    }

    public bool TryPrepareUiChoice(
        Neow model,
        EventOption option,
        int index,
        NAncientEventLayout layout,
        out LocalChoiceTicket? ticket)
    {
        ticket = null;
        if (!IsOnMainThread()) return false;
        if (!TryResolveControlledModel(model, out var scope, out ulong ownerNetId))
            return true; // Uncontrolled Neow page -> native passthrough

        if (scope.IsRunFaulted || scope.Coordinator is { VisitState: NeowVisitState.Faulted })
        {
            Log.Info($"[NeowRerollMod] choice-gate: blocked UI click on faulted MP run (index={index}, runFaulted={scope.IsRunFaulted}, visit={scope.Coordinator?.VisitState}).");
            return false;
        }

        if (option is { IsProceed: true })
        {
            // Preserve native Proceed ONLY on a healthy, active, normally finished controlled Neow page.
            if (!scope.IsRunFaulted &&
                scope.Coordinator is { VisitState: NeowVisitState.Active } &&
                model.IsFinished)
            {
                return true;
            }

            Log.Info($"[NeowRerollMod] choice-gate: blocked Proceed UI click on controlled MP Neow (index={index}, finished={model.IsFinished}, hasCoord={scope.Coordinator is not null}, visit={scope.Coordinator?.VisitState}).");
            return false;
        }

        if (NeowMeasuredReflow.IsPending(layout))
        {
            Log.Info($"[NeowRerollMod] choice-gate: blocked UI click while measured reflow pending (index={index}).");
            return false;
        }

        if (scope.Coordinator is null)
        {
            Log.Info($"[NeowRerollMod] choice-gate: blocked UI click while visit staging/not ready (index={index}).");
            return false;
        }

        if (model.IsFinished || option is null || option.IsLocked || option.IsProceed || option.Relic is null)
        {
            Log.Info($"[NeowRerollMod] choice-gate: blocked non-selectable UI click on controlled MP Neow (index={index}, finished={model.IsFinished}, null={option is null}, locked={option?.IsLocked}, proceed={option?.IsProceed}, relicNull={option?.Relic is null}).");
            return false;
        }

        if (!scope.SessionsByOwner.TryGetValue(ownerNetId, out var session) ||
            !ReferenceEquals(session.Model, model))
        {
            FaultScopeInternal(scope, NeowWireReason.BaselineMismatch,
                $"Controlled MP Neow UI choice missing matching session for owner {ownerNetId}.",
                NetError.StateDivergence);
            return false;
        }

        if (!session.HasExactOptionReference(index, option) || !session.VerifyLivePageIntegrity())
        {
            Log.Info($"[NeowRerollMod] stale-choice-rejected: mp index={index}");
            return false;
        }

        if (!scope.Coordinator.TryBeginLocalChoice(ownerNetId, index, out ulong lockedGen))
            return false;

        ticket = new LocalChoiceTicket(scope.EventSynchronizer, model, lockedGen, option, index, isMultiplayer: true);
        scope.ActiveLocalClickTicket = ticket;
        return true;
    }

    public void FinalizeUiChoice(LocalChoiceTicket? ticket, Exception? nativeException)
    {
        if (ticket is null || !ticket.IsMultiplayer) return;
        if (ticket.Synchronizer is null || !_scopesBySync.TryGetValue(ticket.Synchronizer, out var scope))
            return;

        if (ReferenceEquals(scope.ActiveLocalClickTicket, ticket))
            scope.ActiveLocalClickTicket = null;

        if (nativeException is not null || !ticket.Consumed)
        {
            string reason = nativeException is not null
                ? $"Native OptionButtonClicked threw {nativeException.GetType().Name}: {nativeException.Message}"
                : "MP local click ticket was not consumed by ChooseLocalOption.";
            FaultScopeInternal(scope, NeowWireReason.NativeFailure, reason, NetError.InternalError);
        }
    }

    public void NotifyFault(Neow model, Exception exception)
    {
        Log.Error($"[NeowRerollMod] MP reroll fault on Neow (Owner: {model?.Owner?.NetId}): {exception}");
        if (model is not null && TryResolveControlledModel(model, out var scope, out _))
        {
            FaultScopeInternal(scope, NeowWireReason.NativeFailure, exception.Message, NetError.InternalError);
        }
    }

    // ---- Native EventSynchronizer choice arbitration hooks ----

    internal bool OnChooseLocalOptionPrefix(EventSynchronizer sync, int index, out bool isControlledChoice)
    {
        isControlledChoice = false;
        if (!IsOnMainThread() || !_scopesBySync.TryGetValue(sync, out var scope) || scope.IsDisposed)
            return true;

        if (sync.Events.Count == 0)
            return true;

        EventModel localEvt;
        try { localEvt = sync.GetLocalEvent(); }
        catch { return true; }

        if (localEvt is not Neow localNeow)
            return true;

        if (!IsModelControlledByScope(scope, localNeow, out ulong ownerNetId))
            return true;

        isControlledChoice = true;

        // P1-03: Block faulted controlled Neow first (even if Staging was cleared on staging-only Fault).
        if (scope.IsRunFaulted)
        {
            Log.Info($"[NeowRerollMod] choice-gate: ChooseLocalOption({index}) blocked on faulted controlled Neow.");
            return false;
        }

        if (scope.Coordinator is null)
        {
            Log.Info($"[NeowRerollMod] choice-gate: ChooseLocalOption({index}) blocked while visit not ready.");
            return false;
        }

        // Consume matching synchronous ticket issued by OptionButtonClicked Prefix.
        if (scope.ActiveLocalClickTicket is { } ticket)
        {
            ulong currentGen = scope.Coordinator.GetOwnerGeneration(ownerNetId);
            bool optionRefMatches =
                index >= 0 &&
                index < localNeow.CurrentOptions.Count &&
                ReferenceEquals(ticket.Option, localNeow.CurrentOptions[index]);

            if (ReferenceEquals(ticket.Synchronizer, sync) &&
                ReferenceEquals(ticket.Model, localNeow) &&
                optionRefMatches &&
                !ticket.Option.IsLocked &&
                !ticket.Option.IsProceed &&
                ticket.Index == index &&
                ticket.Generation == currentGen &&
                !ticket.Consumed)
            {
                ticket.Consumed = true;
                return true;
            }

            FaultScopeInternal(scope, NeowWireReason.InvalidPhase,
                $"Click ticket mismatch in ChooseLocalOption({index}): ticketIndex={ticket.Index}, ticketGen={ticket.Generation}, curGen={currentGen}, optionRefMatches={optionRefMatches}.",
                NetError.StateDivergence);
            return false;
        }

        // Direct native ChooseLocalOption call without UI ticket: still enforce reflow, finished/phase,
        // live page integrity, bounds, option validity, and protocol gate. Never pass through locked/proceed/invalid entries.
        if (NEventRoom.Instance?.Layout is NAncientEventLayout layout &&
            ReferenceEquals(NeowNative.GetNeow(layout), localNeow) &&
            NeowMeasuredReflow.IsPending(layout))
        {
            Log.Info($"[NeowRerollMod] choice-gate: direct ChooseLocalOption({index}) blocked while measured reflow pending.");
            return false;
        }

        // Finished controlled page: native Proceed runs via NEventRoom.OptionButtonClicked, never ChooseLocalOption.
        if (localNeow.IsFinished)
        {
            Log.Info($"[NeowRerollMod] choice-gate: direct ChooseLocalOption({index}) rejected on finished controlled Neow (native Proceed uses OptionButtonClicked).");
            return false;
        }

        NeowOwnerTxPhase ownerPhase = scope.Coordinator.GetOwnerPhase(ownerNetId);
        if (ownerPhase is NeowOwnerTxPhase.ChoiceSubmitted or NeowOwnerTxPhase.Finished)
        {
            Log.Info($"[NeowRerollMod] choice-gate: direct ChooseLocalOption({index}) rejected because owner phase is {ownerPhase}.");
            return false;
        }

        if (scope.Coordinator.VisitState != NeowVisitState.Active || ownerPhase != NeowOwnerTxPhase.Idle)
        {
            Log.Info($"[NeowRerollMod] choice-gate: direct ChooseLocalOption({index}) rejected in visit={scope.Coordinator.VisitState}, ownerPhase={ownerPhase}.");
            return false;
        }

        if (!scope.SessionsByOwner.TryGetValue(ownerNetId, out var localSession) ||
            !ReferenceEquals(localSession.Model, localNeow) ||
            !localSession.VerifyLivePageIntegrity())
        {
            FaultScopeInternal(scope, NeowWireReason.BaselineMismatch,
                $"Direct ChooseLocalOption({index}) detected missing session or live page digest / _generatedOptions mismatch.",
                NetError.StateDivergence);
            return false;
        }

        if (index < 0 || index >= localNeow.CurrentOptions.Count)
        {
            Log.Warn($"[NeowRerollMod] choice-gate: direct ChooseLocalOption({index}) rejected: out-of-range (count={localNeow.CurrentOptions.Count}).");
            return false;
        }

        EventOption? opt = localNeow.CurrentOptions[index];
        if (opt is null || opt.IsLocked || opt.IsProceed)
        {
            FaultScopeInternal(scope, NeowWireReason.InvalidPhase,
                $"Direct ChooseLocalOption({index}) rejected invalid/locked/proceed option on active controlled Neow (null={opt is null}, locked={opt?.IsLocked}, proceed={opt?.IsProceed}).",
                NetError.StateDivergence);
            return false;
        }

        if (!scope.Coordinator.TryBeginLocalChoice(ownerNetId, index, out _))
            return false;

        if (NEventRoom.Instance?.Layout is NAncientEventLayout activeLayout &&
            ReferenceEquals(NeowNative.GetNeow(activeLayout), localNeow))
        {
            NeowInputRouter.MarkChoiceSubmitted(activeLayout);
        }

        return true;
    }

    // Diagnostic boundary (P1-03): Captures synchronous exceptions thrown by ChooseLocalOption / ChooseOptionForEvent.
    // Asynchronous reward tasks inside EventOption.Chosen() remain owned by native TaskHelper.RunSafely and
    // EventSynchronizer.AwaitPendingOptionTasks, and post-choice state parity is verified by native EventRoom.Exit checksums.
    internal void OnChooseLocalOptionFinalizer(EventSynchronizer sync, bool isControlledChoice, Exception? nativeException)
    {
        if (!isControlledChoice || nativeException is null) return;
        if (_scopesBySync.TryGetValue(sync, out var scope) && !scope.IsDisposed)
        {
            FaultScopeInternal(scope, NeowWireReason.NativeFailure,
                $"Native ChooseLocalOption threw {nativeException.GetType().Name}: {nativeException.Message}",
                NetError.InternalError);
        }
    }

    internal bool OnHandleEventOptionChosenPrefix(
        EventSynchronizer sync,
        OptionIndexChosenMessage message,
        ulong senderId,
        out bool isControlledChoice)
    {
        isControlledChoice = false;
        if (message.type != OptionIndexType.Event)
            return true;

        if (!IsOnMainThread() || !_scopesBySync.TryGetValue(sync, out var scope) || scope.IsDisposed)
            return true;

        int optionIndex = (int)message.optionIndex;

        // Classify late packets targeting a closed controlled Neow location using pure value-type tombstones:
        // identical index redelivery is discarded idempotently; conflicting index faults the run.
        if (scope.TombstonesByLocation.TryGetValue(message.location, out var tombstoneChoices))
        {
            if (tombstoneChoices.TryGetValue(senderId, out var rec))
            {
                if (rec.ChosenOptionIndex == optionIndex)
                {
                    Log.Info($"[NeowRerollMod] native-choice: discarded duplicate OptionIndexChosenMessage on tombstoned location {message.location} from {senderId} (index={optionIndex}).");
                    return false;
                }
                if (rec.ChosenOptionIndex.HasValue)
                {
                    FaultScopeInternal(scope, NeowWireReason.InvalidPhase,
                        $"Conflicting OptionIndexChosenMessage index={optionIndex} on closed Neow location {message.location} from {senderId} (recorded={rec.ChosenOptionIndex}).",
                        NetError.StateDivergence);
                    return false;
                }
            }

            Log.Warn($"[NeowRerollMod] native-choice: blocked late OptionIndexChosenMessage for closed Neow location {message.location} from {senderId}.");
            return false;
        }

        if (scope.IsRunFaulted)
        {
            Log.Warn($"[NeowRerollMod] native-choice: blocked OptionIndexChosenMessage on faulted run from {senderId}.");
            return false;
        }

        if (scope.Staging is { } staging && (!staging.HasFrozenLocation || staging.FrozenLocation == message.location))
        {
            FaultScopeInternal(scope, NeowWireReason.InvalidPhase,
                $"Inbound OptionIndexChosenMessage from {senderId} arrived before opening Neow handshake converged.",
                NetError.StateDivergence);
            return false;
        }

        if (scope.Coordinator is not { } coord || coord.FrozenLocation != message.location)
            return true; // Non-Neow or unrelated room -> native passthrough

        isControlledChoice = true;

        if (senderId == scope.LocalPlayerId)
        {
            coord.TriggerExternalFault(NeowWireReason.InvalidPhase, $"Self-echo OptionIndexChosenMessage from local player {senderId}.");
            return false;
        }

        Player? player = scope.PlayerCollection.GetPlayer(senderId);
        if (player is null)
        {
            coord.TriggerExternalFault(NeowWireReason.InvalidPhase, $"OptionIndexChosenMessage from unknown player {senderId}.");
            return false;
        }

        EventModel? targetEvt = null;
        try { targetEvt = sync.GetEventForPlayer(player); }
        catch { /* Handled below */ }

        if (targetEvt is not Neow targetNeow ||
            !scope.SessionsByOwner.TryGetValue(senderId, out var session) ||
            !ReferenceEquals(session.Model, targetNeow))
        {
            coord.TriggerExternalFault(NeowWireReason.BaselineMismatch, $"OptionIndexChosenMessage target model mismatch for player {senderId}.");
            return false;
        }

        // P1-01: Classify already-submitted / finished choices BEFORE checking CurrentOptions.Count,
        // because native AncientEventModel.Done -> SetEventFinished clears CurrentOptions to empty.
        if (coord.TryClassifyCompletedRemoteChoice(senderId, optionIndex, out InboundChoiceDisposition completedDisp))
        {
            isControlledChoice = false;
            return false;
        }

        if (targetNeow.IsFinished || optionIndex < 0 || optionIndex >= targetNeow.CurrentOptions.Count)
        {
            coord.TriggerExternalFault(NeowWireReason.InvalidPhase,
                $"Out-of-range/finished OptionIndexChosenMessage index={optionIndex} (finished={targetNeow.IsFinished}, count={targetNeow.CurrentOptions.Count}) for player {senderId}.");
            return false;
        }

        EventOption chosenOpt = targetNeow.CurrentOptions[optionIndex];
        if (chosenOpt is null || chosenOpt.IsLocked || chosenOpt.IsProceed)
        {
            coord.TriggerExternalFault(NeowWireReason.InvalidPhase,
                $"Invalid/locked/proceed OptionIndexChosenMessage index={optionIndex} for player {senderId}.");
            return false;
        }

        // P2-02: Re-verify live TextKey/Relic.Id.Entry digest and _generatedOptions reference match at choice boundary.
        if (!session.VerifyLivePageIntegrity())
        {
            coord.TriggerExternalFault(NeowWireReason.BaselineMismatch,
                $"Inbound OptionIndexChosenMessage for player {senderId} failed live page integrity / _generatedOptions check.");
            return false;
        }

        InboundChoiceDisposition disposition = coord.HandleInboundRemoteOptionChoice(senderId, optionIndex);
        if (disposition == InboundChoiceDisposition.AllowNative)
            return true;

        isControlledChoice = false;
        return false;
    }

    // Diagnostic boundary (P1-03): Captures synchronous dispatch exceptions in HandleEventOptionChosenMessage.
    // Asynchronous EventOption.Chosen() tasks remain owned by native EventSynchronizer.AwaitPendingOptionTasks.
    internal void OnHandleEventOptionChosenFinalizer(EventSynchronizer sync, bool isControlledChoice, Exception? nativeException)
    {
        if (!isControlledChoice || nativeException is null) return;
        if (_scopesBySync.TryGetValue(sync, out var scope) && !scope.IsDisposed)
        {
            FaultScopeInternal(scope, NeowWireReason.NativeFailure,
                $"Native HandleEventOptionChosenMessage threw {nativeException.GetType().Name}: {nativeException.Message}",
                NetError.InternalError);
        }
    }

    // ---- Private helpers ----

    private void OnProtocolMessage(MultiplayerRunScope scope, NeowRerollProtocolMessageV1 message, ulong senderId)
    {
        if (scope.IsDisposed) return;

        if (!IsOnMainThread())
        {
            scope.DeferredThreadFaults.Enqueue($"Protocol message {message.Kind} delivered off main thread.");
            return;
        }

        if (scope.TombstonesByLocation.ContainsKey(message.TargetLocation))
        {
            Log.Info($"[NeowRerollMod] tombstone-packet-discarded: kind={message.Kind}, sender={senderId}, loc={message.TargetLocation}");
            return;
        }

        if (scope.IsRunFaulted)
            return;

        if (scope.Coordinator is { } coord)
        {
            coord.OnMessageReceived(message, senderId, Stopwatch.GetTimestamp());
            return;
        }

        if (scope.Staging is { } staging)
        {
            if (staging.HasFrozenLocation && staging.FrozenLocation!.Value != message.TargetLocation)
            {
                Log.Info($"[NeowRerollMod] staging-location-mismatch-discarded: kind={message.Kind}, msgLoc={message.TargetLocation}, stagedLoc={staging.FrozenLocation}");
                return;
            }

            if (staging.EarlyQueue.Count >= staging.MaxEarlyPackets)
            {
                FaultScopeInternal(scope, NeowWireReason.InvalidPhase,
                    $"Bounded early-packet staging queue overflow (max={staging.MaxEarlyPackets}).",
                    NetError.StateDivergence);
                return;
            }

            staging.EarlyQueue.Enqueue((message, senderId));
            return;
        }

        Log.Info($"[NeowRerollMod] orphan-packet-discarded: kind={message.Kind}, sender={senderId}, loc={message.TargetLocation}");
    }

    private void OnServiceDisconnected(MultiplayerRunScope scope, NetErrorInfo info)
    {
        if (scope.IsDisposed) return;
        Log.Info($"[NeowRerollMod] net-disconnected: role={(scope.IsHost ? "Host" : "Client")}, reason={info.GetReason()}");
        scope.IsRunFaulted = true;
        scope.Staging = null;
        if (scope.Coordinator is { } coord && coord.VisitState != NeowVisitState.Closed)
        {
            coord.TriggerExternalFault(NeowWireReason.PeerLost, $"Local network service disconnected: {info.GetReason()}");
        }
        // Physical handler unregistration is deferred to safe point (Update / CleanUp) so we never mutate
        // NetMessageBus or event listener lists mid-dispatch.
        scope.PendingTeardown = true;
    }

    private void OnClientDisconnectedOnHost(MultiplayerRunScope scope, ulong peerId, NetErrorInfo info)
    {
        if (scope.IsDisposed) return;
        Log.Info($"[NeowRerollMod] client-disconnected: peer={peerId}, reason={info.GetReason()}");
        if (scope.Staging is not null)
        {
            FaultScopeInternal(scope, NeowWireReason.PeerLost,
                $"Peer {peerId} disconnected during opening staging ({info.GetReason()}).",
                NetError.InternalError);
            return;
        }
        scope.Coordinator?.OnPeerDisconnected(peerId);
    }

    private void TryCaptureFrozenLocation(MultiplayerRunScope scope, RunLocation candidate)
    {
        if (scope.Staging is not { } staging || staging.HasFrozenLocation)
            return;

        if (!candidate.roomId.HasValue ||
            scope.RunState.CurrentRoom is not EventRoom ||
            scope.RunState.RunLocation != candidate ||
            scope.Buffer.CurrentLocation != candidate)
        {
            return;
        }

        if (!NeowRerollProtocolMessageV1.ValidateLocationRoundTrip(candidate, out string? error))
        {
            FaultScopeInternal(scope, NeowWireReason.NativeFailure,
                $"Frozen RunLocation failed native round-trip validation: {error}",
                NetError.InternalError);
            return;
        }

        staging.FrozenLocation = candidate;
        Log.Info($"[NeowRerollMod] location-frozen: role={(scope.IsHost ? "Host" : "Client")}, loc={candidate}");
    }

    private void TryConvergeVisitReady(MultiplayerRunScope scope)
    {
        if (scope.IsDisposed || scope.IsRunFaulted || scope.Coordinator is not null)
            return;
        if (scope.Staging is not { } staging)
            return;
        if (!staging.HasFrozenLocation || staging.SessionsByOwner.Count != scope.FrozenRoster.Count)
            return;

        RunLocation frozenLocation = staging.FrozenLocation!.Value;
        var sortedBaselines = new List<(int SlotIndex, ulong NetId, byte[] Gen0Digest)>(scope.FrozenRoster.Count);
        string? eventIdEntry = null;
        ulong runSeed = 0UL;

        foreach (RosterMember member in scope.FrozenRoster)
        {
            if (!staging.SessionsByOwner.TryGetValue(member.NetId, out var session) ||
                session.Model.Owner is null ||
                !session.MatchesCurrentBaseline())
            {
                FaultScopeInternal(scope, NeowWireReason.BaselineMismatch,
                    $"Owner {member.NetId} baseline invalidated before visit convergence.",
                    NetError.StateDivergence);
                return;
            }

            eventIdEntry ??= session.Model.Id.Entry;
            runSeed = session.Model.Owner.RunState.Rng.Seed;
            sortedBaselines.Add((member.SlotIndex, member.NetId, session.GetCurrentPageDigestBytesCopy()));
        }

        string eventVisitKey = RerollDeterminism.FormatMultiplayerEventVisitKey(frozenLocation, eventIdEntry ?? "NEOW");
        FrozenMultiplayerConfig cfg = NeowMultiplayerCompatibility.Config;
        long now = Stopwatch.GetTimestamp();

        scope.SessionsByOwner = staging.SessionsByOwner;
        var earlyQueue = staging.EarlyQueue;
        scope.Staging = null;

        scope.Coordinator = new NeowVisitCoordinator(
            scope.IsHost,
            scope.LocalPlayerId,
            scope.HostNetId,
            frozenLocation,
            eventVisitKey,
            runSeed,
            cfg.ConfigDigest,
            cfg.MaxRerolls,
            cfg.HandshakeTimeoutMs,
            cfg.TransactionTimeoutMs,
            sortedBaselines,
            scope,
            now);

        if (scope.IsHost)
        {
            scope.Coordinator.StartHostVisitOpen(now);
        }

        // Drain bounded early packets in FIFO order now that local copies and frozen location are ready.
        while (earlyQueue.Count > 0 && !scope.IsRunFaulted && !scope.IsDisposed)
        {
            var (earlyMsg, earlySender) = earlyQueue.Dequeue();
            scope.Coordinator.OnMessageReceived(earlyMsg, earlySender, Stopwatch.GetTimestamp());
        }
    }

    private void FaultScopeInternal(MultiplayerRunScope scope, NeowWireReason reason, string detail, NetError netError)
    {
        scope.IsRunFaulted = true;
        if (scope.Staging is { } staging)
        {
            foreach (RerollSession stSession in staging.SessionsByOwner.Values)
            {
                stSession.ForceFault();
            }
            staging.EarlyQueue.Clear();
            scope.Staging = null;
        }
        if (scope.Coordinator is { } coord)
        {
            coord.TriggerExternalFault(reason, detail);
        }
        else
        {
            Log.Error($"[NeowRerollMod] fault: role={(scope.IsHost ? "Host" : "Client")}, reason={reason}, detail={detail}");
            foreach (RerollSession session in scope.SessionsByOwner.Values)
            {
                session.ForceFault();
            }
            scope.ScheduleDisconnect(netError, detail);
            scope.NotifyAvailabilityChanged(scope.LocalPlayerId);
        }
    }

    private void RecordLocationTombstone(
        MultiplayerRunScope scope,
        RunLocation location,
        Dictionary<ulong, (int? ChosenOptionIndex, ulong? ChosenGeneration)>? choices)
    {
        if (scope.TombstonesByLocation.ContainsKey(location) && choices is null)
            return;
        scope.TombstonesByLocation[location] = choices ?? new Dictionary<ulong, (int?, ulong?)>();
    }

    // Idempotent model/visit resource cleanup: explicitly removes every bound Neow model from _modelBindings,
    // clears active/staging sessions, early queues, and click tickets, leaving only value-type tombstones.
    private void ReleaseVisitModelsAndResources(MultiplayerRunScope scope)
    {
        scope.IsOpeningNeowControlledActive = false;
        scope.TrackedLocalNeow = null;
        scope.ActiveLocalClickTicket = null;

        if (scope.Staging is { } staging)
        {
            foreach (RerollSession stSession in staging.SessionsByOwner.Values)
            {
                _modelBindings.Remove(stSession.Model);
            }
            staging.SessionsByOwner.Clear();
            staging.EarlyQueue.Clear();
            scope.Staging = null;
        }

        foreach (RerollSession session in scope.SessionsByOwner.Values)
        {
            _modelBindings.Remove(session.Model);
        }
        scope.SessionsByOwner.Clear();

        foreach (Neow boundModel in scope.BoundModels)
        {
            _modelBindings.Remove(boundModel);
        }
        scope.BoundModels.Clear();
    }

    private void TeardownScope(MultiplayerRunScope scope, string reason)
    {
        if (scope.IsDisposed) return;
        // Invalidate first so concurrent/re-entrant callbacks see disposed state immediately.
        scope.IsDisposed = true;
        scope.PendingTeardown = false;

        if (_scopesBySync.TryGetValue(scope.EventSynchronizer, out var curSync) && ReferenceEquals(curSync, scope))
            _scopesBySync.Remove(scope.EventSynchronizer);
        if (_scopesByBuffer.TryGetValue(scope.Buffer, out var curBuf) && ReferenceEquals(curBuf, scope))
            _scopesByBuffer.Remove(scope.Buffer);
        if (_scopesByNet.TryGetValue(scope.NetService, out var curNet) && ReferenceEquals(curNet, scope))
            _scopesByNet.Remove(scope.NetService);
        if (_scopesByRunState.TryGetValue(scope.RunState, out var curRun) && ReferenceEquals(curRun, scope))
            _scopesByRunState.Remove(scope.RunState);

        ReleaseVisitModelsAndResources(scope);
        while (scope.DeferredThreadFaults.TryDequeue(out _)) { }

        if (scope.MessageHandler is not null)
        {
            try { scope.Buffer.UnregisterMessageHandler(scope.MessageHandler); }
            catch (Exception ex) { Log.Warn($"[NeowRerollMod] UnregisterMessageHandler failed during teardown: {ex.Message}"); }
            scope.MessageHandler = null;
        }

        if (scope.DisconnectedHandler is not null)
        {
            try { scope.NetService.Disconnected -= scope.DisconnectedHandler; }
            catch (Exception ex) { Log.Warn($"[NeowRerollMod] Disconnected unsubscribe failed: {ex.Message}"); }
            scope.DisconnectedHandler = null;
        }

        if (scope.ClientDisconnectedHandler is not null && scope.NetService is INetHostGameService hostService)
        {
            try { hostService.ClientDisconnected -= scope.ClientDisconnectedHandler; }
            catch (Exception ex) { Log.Warn($"[NeowRerollMod] ClientDisconnected unsubscribe failed: {ex.Message}"); }
            scope.ClientDisconnectedHandler = null;
        }

        scope.Coordinator = null;
        scope.TombstonesByLocation.Clear();

        _unregisteredScopeCount++;
        Log.Info($"[NeowRerollMod] scope-dispose: role={(scope.IsHost ? "Host" : "Client")}, reason={reason}, " +
                 $"registered={_registeredScopeCount}, unregistered={_unregisteredScopeCount}, " +
                 $"balance={_registeredScopeCount - _unregisteredScopeCount}");
    }

    // Unified controlled-visit classifier shared by TryPrepareUiChoice, OnChooseLocalOptionPrefix,
    // GetRequestBlockReason, IsAsyncMultiplayerModel, and NotifyFault.
    // Distinguishes "an MP run scope exists for this RunState" from "this specific Neow model belongs
    // to the opening visit that the mod actually took control of".
    private bool IsModelControlledByScope(MultiplayerRunScope scope, Neow model, out ulong ownerNetId)
    {
        ownerNetId = 0UL;
        if (scope.IsDisposed || model is null)
            return false;

        if (_modelBindings.TryGetValue(model, out var binding))
        {
            if (binding.Scope.IsDisposed)
            {
                _modelBindings.Remove(model);
            }
            else if (ReferenceEquals(binding.Scope, scope))
            {
                ownerNetId = binding.OwnerNetId;
                return true;
            }
            else
            {
                return false;
            }
        }

        if (model.Owner is { } owner)
        {
            ulong id = owner.NetId;
            if (scope.SessionsByOwner.TryGetValue(id, out var activeSess) && ReferenceEquals(activeSess.Model, model))
            {
                ownerNetId = id;
                return true;
            }

            if (scope.Staging is { } staging &&
                staging.SessionsByOwner.TryGetValue(id, out var stagedSess) &&
                ReferenceEquals(stagedSess.Model, model))
            {
                ownerNetId = id;
                return true;
            }
        }

        if (scope.IsOpeningNeowControlledActive)
        {
            if (scope.TrackedLocalNeow is not null)
            {
                if (ReferenceEquals(scope.TrackedLocalNeow, model))
                {
                    ownerNetId = scope.LocalPlayerId;
                    return true;
                }
                return false;
            }

            if (scope.EventSynchronizer.Events.Count > 0)
            {
                try
                {
                    if (ReferenceEquals(scope.EventSynchronizer.GetLocalEvent(), model))
                    {
                        ownerNetId = scope.LocalPlayerId;
                        return true;
                    }
                }
                catch
                {
                    return false;
                }
                return false;
            }

            if (model.Owner is { } localOwner &&
                localOwner.NetId == scope.LocalPlayerId &&
                ReferenceEquals(localOwner.RunState, scope.RunState))
            {
                ownerNetId = scope.LocalPlayerId;
                return true;
            }
        }

        return false;
    }

    private bool TryResolveControlledModel(Neow? model, out MultiplayerRunScope scope, out ulong ownerNetId)
    {
        scope = null!;
        ownerNetId = 0UL;
        if (model is null) return false;

        if (_modelBindings.TryGetValue(model, out var binding))
        {
            if (binding.Scope.IsDisposed)
            {
                _modelBindings.Remove(model);
            }
            else
            {
                scope = binding.Scope;
                ownerNetId = binding.OwnerNetId;
                return true;
            }
        }

        if (model.Owner is { RunState: { } rs } &&
            _scopesByRunState.TryGetValue(rs, out var byRun) &&
            !byRun.IsDisposed &&
            IsModelControlledByScope(byRun, model, out ulong resolvedOwnerId))
        {
            scope = byRun;
            ownerNetId = resolvedOwnerId;
            return true;
        }

        return false;
    }

    private bool IsOnMainThread() => Environment.CurrentManagedThreadId == _mainThreadId;

    private static NetError MapReasonToNetError(NeowWireReason reason) => reason switch
    {
        NeowWireReason.Incompatible => NetError.ModMismatch,
        NeowWireReason.BaselineMismatch or NeowWireReason.CandidateMismatch or NeowWireReason.InvalidPhase => NetError.StateDivergence,
        _ => NetError.InternalError
    };

    private void SafeRaiseAvailabilityChanged(Neow model)
    {
        try
        {
            AvailabilityChanged?.Invoke(model);
        }
        catch (Exception ex)
        {
            Log.Error($"[NeowRerollMod] AvailabilityChanged subscriber threw on MP bridge: {ex}");
        }
    }
}
