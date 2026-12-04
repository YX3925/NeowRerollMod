using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Runs;

namespace NeowRerollDraft;

public enum NeowVisitState
{
    Opening,
    VerifiedAwaitReady,
    Active,
    Faulted,
    Closed
}

public enum NeowOwnerTxPhase
{
    Idle,
    RequestPending,
    Preparing,
    Prepared,
    CommitIssued,
    AppliedAwaitResume,
    ChoiceSubmitted,
    Finished,
    Faulted
}

public enum InboundChoiceDisposition
{
    AllowNative,
    DiscardDuplicate,
    FaultBlocked
}

internal sealed record RosterMember(int SlotIndex, ulong NetId);

internal interface INeowProtocolEffects
{
    void SendToPeer(ulong peerId, NeowRerollProtocolMessageV1 message);
    void SendToHost(NeowRerollProtocolMessageV1 message);
    void ReserveOwner(ulong ownerNetId, ulong expectedGeneration);
    byte[] PrepareOwner(ulong ownerNetId, ulong nextGeneration, ulong seed);
    void CommitOwner(ulong ownerNetId, ulong nextGeneration, byte[] agreedDigest);
    void AbortOwnerBeforeCommit(ulong ownerNetId);
    void FaultOwner(ulong ownerNetId, string reason);
    bool TryBeginOwnerChoice(ulong ownerNetId, ulong expectedGeneration);
    bool MatchesOwnerCurrentPage(ulong ownerNetId, byte[] expectedDigest);
    ulong DeriveOwnerSeed(ulong ownerNetId, ulong nextGeneration);
    void NotifyAvailabilityChanged(ulong ownerNetId);
    void ScheduleDisconnect(NetError error, string reason);
}

// Pure simulation-thread coordinator for one opening Neow multiplayer visit.
// Decoupled from Godot/Harmony so it can be driven directly in simulated transport tests.
internal sealed class NeowVisitCoordinator
{
    private sealed class ActiveTx
    {
        public ulong RequestId;
        public ulong HostTxnId;
        public ulong BaseGeneration;
        public ulong NextGeneration;
        public ulong RngSeed;
        public byte[]? CandidateDigest;
        public long DeadlineTimestamp;
        public bool HasLocalPrepared;
        public bool HasLocalCommitted;
        public bool AllApplied;
        public readonly HashSet<ulong> DigestAcks = new();
        public readonly HashSet<ulong> AppliedAcks = new();
    }

    private sealed record CompletedTx(
        ulong RequestId,
        ulong HostTxnId,
        ulong BaseGeneration,
        ulong NextGeneration,
        ulong RngSeed,
        byte[] CommittedDigest)
    {
        public bool ResumeObserved { get; set; }
    }

    private sealed class OwnerState
    {
        public readonly ulong OwnerNetId;
        public readonly int SlotIndex;
        public ulong CurrentGeneration;
        public byte[] CurrentPageDigest;
        public NeowOwnerTxPhase Phase = NeowOwnerTxPhase.Idle;
        public ulong NextRequestId = 1UL;
        public ActiveTx? ActiveTx;
        public CompletedTx? LastCompletedTx;
        public int? ChosenOptionIndex;
        public ulong? ChosenGeneration;

        public OwnerState(ulong ownerNetId, int slotIndex, byte[] initialDigest)
        {
            OwnerNetId = ownerNetId;
            SlotIndex = slotIndex;
            CurrentPageDigest = NeowRerollProtocolMessageV1.CloneDigest(initialDigest);
        }
    }

    private readonly bool _isHost;
    private readonly ulong _localNetId;
    private readonly ulong _hostNetId;
    private readonly RunLocation _frozenLocation;
    private readonly string _eventVisitKey;
    private readonly ulong? _maxRerolls;
    private readonly long _handshakeTimeoutTicks;
    private readonly long _transactionTimeoutTicks;
    private readonly IReadOnlyList<RosterMember> _roster;
    private readonly Dictionary<ulong, OwnerState> _owners = new();
    private readonly HashSet<ulong> _visitAcks = new();
    private readonly List<(NeowRerollProtocolMessageV1 Message, long ReceivedTimestamp)> _pendingPreparesWhileAwaitReady = new();
    private readonly byte[] _visitBaselineDigest;
    private readonly INeowProtocolEffects _effects;

    private ulong _epoch;
    private ulong _nextHostTxnId = 1UL;
    private long _handshakeDeadlineTimestamp;
    private bool _faultDispatched;

    public NeowVisitState VisitState { get; private set; } = NeowVisitState.Opening;
    public ulong Epoch => _epoch;
    public RunLocation FrozenLocation => _frozenLocation;
    public string EventVisitKey => _eventVisitKey;
    public NeowWireReason? FaultReason { get; private set; }
    public string? FaultDetail { get; private set; }

    public NeowVisitCoordinator(
        bool isHost,
        ulong localNetId,
        ulong hostNetId,
        RunLocation frozenLocation,
        string eventVisitKey,
        ulong runSeed,
        byte[] configDigest,
        ulong? maxRerolls,
        int handshakeTimeoutMs,
        int transactionTimeoutMs,
        IReadOnlyList<(int SlotIndex, ulong NetId, byte[] Gen0Digest)> sortedRosterBaselines,
        INeowProtocolEffects effects,
        long nowTimestamp)
    {
        _isHost = isHost;
        _localNetId = localNetId;
        _hostNetId = hostNetId;
        _frozenLocation = frozenLocation;
        _eventVisitKey = eventVisitKey;
        _maxRerolls = maxRerolls;
        _effects = effects;
        _handshakeTimeoutTicks = MillisecondsToTicks(handshakeTimeoutMs);
        _transactionTimeoutTicks = MillisecondsToTicks(transactionTimeoutMs);
        _handshakeDeadlineTimestamp = nowTimestamp + _handshakeTimeoutTicks;

        var rosterList = new List<RosterMember>(sortedRosterBaselines.Count);
        foreach (var entry in sortedRosterBaselines)
        {
            rosterList.Add(new RosterMember(entry.SlotIndex, entry.NetId));
            _owners[entry.NetId] = new OwnerState(entry.NetId, entry.SlotIndex, entry.Gen0Digest);
        }
        _roster = rosterList;
        _visitBaselineDigest = RerollDeterminism.ComputeVisitBaselineDigest(
            configDigest, eventVisitKey, runSeed, sortedRosterBaselines);
    }

    private string RoleLabel => _isHost ? "Host" : "Client";

    public void StartHostVisitOpen(long nowTimestamp)
    {
        if (!_isHost || VisitState != NeowVisitState.Opening)
            return;

        _epoch = GenerateNonZeroEpoch();
        _handshakeDeadlineTimestamp = nowTimestamp + _handshakeTimeoutTicks;
        _visitAcks.Clear();
        _visitAcks.Add(_localNetId);

        var openMsg = BuildControlMessage(NeowWireKind.VisitOpen, NeowWireReason.None, _visitBaselineDigest);
        Log.Info($"[NeowRerollMod] visit-open: role={RoleLabel}, epoch={_epoch:X16}, loc={_frozenLocation}, " +
                 $"key='{_eventVisitKey}', digest={Convert.ToHexString(_visitBaselineDigest)}, waiting=[{FormatWaitingPeers(_visitAcks)}]");

        BroadcastToRemotePeers(openMsg);
    }

    public bool HasInFlightTransaction()
    {
        foreach (OwnerState owner in _owners.Values)
        {
            if (owner.ActiveTx is not null ||
                owner.Phase is NeowOwnerTxPhase.RequestPending
                    or NeowOwnerTxPhase.Preparing
                    or NeowOwnerTxPhase.Prepared
                    or NeowOwnerTxPhase.CommitIssued
                    or NeowOwnerTxPhase.AppliedAwaitResume)
            {
                return true;
            }
        }
        return false;
    }

    public bool IsAwaitingLocalResume(ulong ownerNetId)
    {
        if (!_owners.TryGetValue(ownerNetId, out var owner))
            return false;
        return owner.Phase is NeowOwnerTxPhase.RequestPending
            or NeowOwnerTxPhase.Preparing
            or NeowOwnerTxPhase.Prepared
            or NeowOwnerTxPhase.CommitIssued
            or NeowOwnerTxPhase.AppliedAwaitResume;
    }

    public ulong GetOwnerGeneration(ulong ownerNetId) =>
        _owners.TryGetValue(ownerNetId, out var owner) ? owner.CurrentGeneration : 0UL;

    public NeowOwnerTxPhase GetOwnerPhase(ulong ownerNetId) =>
        _owners.TryGetValue(ownerNetId, out var owner) ? owner.Phase : NeowOwnerTxPhase.Faulted;

    public int PendingAwaitReadyPrepareCount => _pendingPreparesWhileAwaitReady.Count;

    // Pure value-type choice snapshot retained in tombstones after room exit (no model/coordinator references).
    public Dictionary<ulong, (int? ChosenOptionIndex, ulong? ChosenGeneration)> SnapshotChoicesForTombstone()
    {
        var snapshot = new Dictionary<ulong, (int?, ulong?)>(_owners.Count);
        foreach (var kvp in _owners)
        {
            snapshot[kvp.Key] = (kvp.Value.ChosenOptionIndex, kvp.Value.ChosenGeneration);
        }
        return snapshot;
    }

    // Classify already-submitted or finished choices BEFORE checking CurrentOptions.Count (which becomes 0 on Finish).
    public bool TryClassifyCompletedRemoteChoice(ulong senderId, int index, out InboundChoiceDisposition disposition)
    {
        disposition = default;
        if (VisitState == NeowVisitState.Closed)
        {
            disposition = InboundChoiceDisposition.DiscardDuplicate;
            return true;
        }
        if (VisitState == NeowVisitState.Faulted)
        {
            disposition = InboundChoiceDisposition.FaultBlocked;
            return true;
        }
        if (!_owners.TryGetValue(senderId, out var owner))
            return false;

        if (owner.Phase is NeowOwnerTxPhase.ChoiceSubmitted or NeowOwnerTxPhase.Finished)
        {
            if (owner.ChosenOptionIndex == index && owner.ChosenGeneration == owner.CurrentGeneration)
            {
                Log.Info($"[NeowRerollMod] native-choice: role={RoleLabel}, owner={senderId}, slot={owner.SlotIndex}, " +
                         $"gen={owner.CurrentGeneration}, phase={owner.Phase}, index={index}, action=discard-duplicate");
                disposition = InboundChoiceDisposition.DiscardDuplicate;
                return true;
            }

            TriggerFault(NeowWireReason.InvalidPhase,
                $"Conflicting remote option index {index} for owner {senderId} in phase={owner.Phase} (already chose {owner.ChosenOptionIndex} at gen {owner.ChosenGeneration}).",
                owner, null);
            disposition = InboundChoiceDisposition.FaultBlocked;
            return true;
        }

        return false;
    }

    // Role-aware inbound remote choice gate shared by Host pre-relay (PreCheckHostInboundOptionChoice)
    // and EventSynchronizer dispatch (HandleInboundRemoteOptionChoice):
    // - Host ONLY allows a remote choice when VisitState == Active and the owner is Idle with no
    //   in-flight transaction (i.e. all roster AppliedAcks collected and Resume issued). Host must
    //   never relay or execute a choice while waiting in AppliedAwaitResume.
    // - Passive Client copies rely on Host having already gated the choice, so they retain the
    //   local-commit-awaiting-Resume and gen-0 VerifiedAwaitReady relaxations.
    private bool IsInboundRemoteChoiceAllowed(OwnerState owner)
    {
        if (_isHost)
        {
            return VisitState == NeowVisitState.Active &&
                   owner.Phase == NeowOwnerTxPhase.Idle &&
                   owner.ActiveTx is null;
        }

        return (VisitState == NeowVisitState.Active &&
                owner.Phase == NeowOwnerTxPhase.Idle &&
                owner.ActiveTx is null) ||
               (VisitState == NeowVisitState.Active &&
                owner.Phase == NeowOwnerTxPhase.AppliedAwaitResume &&
                owner.ActiveTx is { HasLocalCommitted: true }) ||
               (VisitState == NeowVisitState.VerifiedAwaitReady &&
                owner.Phase == NeowOwnerTxPhase.Idle &&
                owner.ActiveTx is null &&
                owner.CurrentGeneration == 0UL);
    }

    // Read-only Host pre-relay check invoked BEFORE NetHostGameService.BroadcastMessage forwards OptionIndexChosenMessage.
    // Does not lock the owner choice (EventSynchronizer.HandleEventOptionChosenMessage Prefix locks it after relay),
    // but immediately blocks/faults duplicate, conflicting, or illegal-phase choices so other peers never receive them.
    public InboundChoiceDisposition PreCheckHostInboundOptionChoice(ulong senderId, int index)
    {
        if (VisitState == NeowVisitState.Closed)
            return InboundChoiceDisposition.DiscardDuplicate;

        if (VisitState == NeowVisitState.Faulted)
            return InboundChoiceDisposition.FaultBlocked;

        if (!_isHost)
        {
            TriggerFault(NeowWireReason.InvalidPhase,
                $"PreCheckHostInboundOptionChoice invoked on non-Host coordinator (role={RoleLabel}, sender={senderId}, index={index}).",
                null, null);
            return InboundChoiceDisposition.FaultBlocked;
        }

        if (senderId == _localNetId)
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"Host pre-relay rejected self-echo OptionIndexChosenMessage from {senderId}.", null, null);
            return InboundChoiceDisposition.FaultBlocked;
        }

        if (!_owners.TryGetValue(senderId, out var owner))
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"Host pre-relay rejected OptionIndexChosenMessage from non-roster sender {senderId}.", null, null);
            return InboundChoiceDisposition.FaultBlocked;
        }

        if (TryClassifyCompletedRemoteChoice(senderId, index, out var completedDisp))
            return completedDisp;

        if (!IsInboundRemoteChoiceAllowed(owner))
        {
            string appliedAcks = owner.ActiveTx is { } atx
                ? $"{atx.AppliedAcks.Count}/{_roster.Count}"
                : "none";
            TriggerFault(NeowWireReason.InvalidPhase,
                $"Host pre-relay rejected OptionIndexChosenMessage from owner {senderId} (index={index}) in visit={VisitState}, ownerPhase={owner.Phase}, gen={owner.CurrentGeneration}, hasActiveTx={owner.ActiveTx is not null}, appliedAcks={appliedAcks}.",
                owner, owner.ActiveTx);
            return InboundChoiceDisposition.FaultBlocked;
        }

        return InboundChoiceDisposition.AllowNative;
    }

    public RerollBlockReason GetLocalRequestBlockReason(ulong ownerNetId)
    {
        if (ownerNetId != _localNetId)
            return RerollBlockReason.NotLocalOwner;
        if (VisitState == NeowVisitState.Faulted)
            return RerollBlockReason.FeatureFaulted;
        if (VisitState == NeowVisitState.Closed)
            return RerollBlockReason.Finished;
        if (VisitState != NeowVisitState.Active)
            return RerollBlockReason.AwaitingVisitReady;
        if (!_owners.TryGetValue(ownerNetId, out var owner))
            return RerollBlockReason.SessionMissing;

        switch (owner.Phase)
        {
            case NeowOwnerTxPhase.ChoiceSubmitted:
                return RerollBlockReason.ChoiceAlreadySubmitted;
            case NeowOwnerTxPhase.Finished:
                return RerollBlockReason.Finished;
            case NeowOwnerTxPhase.Faulted:
                return RerollBlockReason.FeatureFaulted;
            case NeowOwnerTxPhase.AppliedAwaitResume:
                return RerollBlockReason.AwaitingResume;
            case NeowOwnerTxPhase.RequestPending:
            case NeowOwnerTxPhase.Preparing:
            case NeowOwnerTxPhase.Prepared:
            case NeowOwnerTxPhase.CommitIssued:
                return RerollBlockReason.Busy;
            case NeowOwnerTxPhase.Idle:
                break;
        }

        if (owner.CurrentGeneration == ulong.MaxValue ||
            (_maxRerolls.HasValue && owner.CurrentGeneration >= _maxRerolls.Value))
            return RerollBlockReason.LimitReached;

        if (!_effects.MatchesOwnerCurrentPage(ownerNetId, owner.CurrentPageDigest))
            return RerollBlockReason.InitialPageChanged;

        return RerollBlockReason.None;
    }

    public bool TryRequestLocalReroll(ulong ownerNetId, long nowTimestamp)
    {
        RerollBlockReason block = GetLocalRequestBlockReason(ownerNetId);
        if (block != RerollBlockReason.None)
        {
            Log.Info($"[NeowRerollMod] owner-reserve-rejected: role={RoleLabel}, owner={ownerNetId}, reason={block}");
            return false;
        }

        OwnerState owner = _owners[ownerNetId];
        ulong reqId;
        ulong nextGen;
        try
        {
            reqId = checked(owner.NextRequestId++);
            nextGen = checked(owner.CurrentGeneration + 1UL);
        }
        catch (OverflowException)
        {
            Log.Info($"[NeowRerollMod] owner-reserve-rejected: role={RoleLabel}, owner={ownerNetId}, reason=LimitReached(overflow)");
            return false;
        }

        try
        {
            _effects.ReserveOwner(ownerNetId, owner.CurrentGeneration);
        }
        catch (Exception ex)
        {
            TriggerFault(NeowWireReason.NativeFailure, $"Local ReserveOwner failed: {ex.Message}", owner, null);
            return false;
        }

        var tx = new ActiveTx
        {
            RequestId = reqId,
            HostTxnId = 0UL,
            BaseGeneration = owner.CurrentGeneration,
            NextGeneration = nextGen,
            RngSeed = 0UL,
            DeadlineTimestamp = nowTimestamp + _transactionTimeoutTicks
        };
        owner.ActiveTx = tx;
        owner.Phase = NeowOwnerTxPhase.RequestPending;

        LogTxEvent("owner-reserve", owner, tx, _localNetId, null);

        if (_isHost)
        {
            // Host-as-Owner enters the same Host arbitration reducer directly without loopback wire send.
            HandleHostRequestInternal(owner, reqId, tx.BaseGeneration, owner.CurrentPageDigest, alreadyReservedLocally: true, nowTimestamp);
            _effects.NotifyAvailabilityChanged(ownerNetId);
            return VisitState != NeowVisitState.Faulted;
        }
        else
        {
            var reqMsg = new NeowRerollProtocolMessageV1
            {
                Kind = NeowWireKind.Request,
                Reason = NeowWireReason.None,
                Epoch = _epoch,
                OwnerNetId = ownerNetId,
                RequestId = reqId,
                HostTxnId = 0UL,
                BaseGeneration = tx.BaseGeneration,
                RngSeed = 0UL,
                Digest = NeowRerollProtocolMessageV1.CloneDigest(owner.CurrentPageDigest),
                TargetLocation = _frozenLocation
            };
            _effects.SendToHost(reqMsg);
            _effects.NotifyAvailabilityChanged(ownerNetId);
            return true;
        }
    }

    public bool TryBeginLocalChoice(ulong ownerNetId, int index, out ulong lockedGeneration)
    {
        lockedGeneration = 0UL;
        if (ownerNetId != _localNetId || VisitState != NeowVisitState.Active)
        {
            Log.Info($"[NeowRerollMod] choice-gate: role={RoleLabel}, owner={ownerNetId}, index={index}, rejected=visit-{VisitState}");
            return false;
        }

        if (!_owners.TryGetValue(ownerNetId, out var owner))
            return false;

        if (owner.Phase != NeowOwnerTxPhase.Idle || owner.ActiveTx is not null)
        {
            Log.Info($"[NeowRerollMod] choice-gate: role={RoleLabel}, owner={ownerNetId}, slot={owner.SlotIndex}, " +
                     $"gen={owner.CurrentGeneration}, phase={owner.Phase}, hasActiveTx={owner.ActiveTx is not null}, index={index}, rejected=phase-not-idle");
            return false;
        }

        if (!_effects.TryBeginOwnerChoice(ownerNetId, owner.CurrentGeneration))
        {
            Log.Info($"[NeowRerollMod] choice-gate: role={RoleLabel}, owner={ownerNetId}, gen={owner.CurrentGeneration}, index={index}, rejected=session-lock-failed");
            return false;
        }

        owner.Phase = NeowOwnerTxPhase.ChoiceSubmitted;
        owner.ChosenOptionIndex = index;
        owner.ChosenGeneration = owner.CurrentGeneration;
        lockedGeneration = owner.CurrentGeneration;

        Log.Info($"[NeowRerollMod] choice-gate: role={RoleLabel}, owner={ownerNetId}, slot={owner.SlotIndex}, " +
                 $"epoch={_epoch:X16}, loc={_frozenLocation}, gen={lockedGeneration}, index={index}, accepted=true");
        _effects.NotifyAvailabilityChanged(ownerNetId);
        return true;
    }

    public InboundChoiceDisposition HandleInboundRemoteOptionChoice(ulong senderId, int index)
    {
        if (VisitState == NeowVisitState.Closed)
            return InboundChoiceDisposition.DiscardDuplicate;

        if (VisitState == NeowVisitState.Faulted)
            return InboundChoiceDisposition.FaultBlocked;

        if (senderId == _localNetId)
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"Received self-echo native OptionIndexChosenMessage from {senderId}.", null, null);
            return InboundChoiceDisposition.FaultBlocked;
        }

        if (!_owners.TryGetValue(senderId, out var owner))
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"Received OptionIndexChosenMessage from non-roster sender {senderId}.", null, null);
            return InboundChoiceDisposition.FaultBlocked;
        }

        if (TryClassifyCompletedRemoteChoice(senderId, index, out var completedDisp))
            return completedDisp;

        if (!IsInboundRemoteChoiceAllowed(owner))
        {
            string appliedAcks = owner.ActiveTx is { } atx
                ? $"{atx.AppliedAcks.Count}/{_roster.Count}"
                : "none";
            TriggerFault(NeowWireReason.InvalidPhase,
                $"Inbound native choice ({RoleLabel}) from owner {senderId} (index={index}) rejected in visit={VisitState}, ownerPhase={owner.Phase}, gen={owner.CurrentGeneration}, hasActiveTx={owner.ActiveTx is not null}, appliedAcks={appliedAcks}.",
                owner, owner.ActiveTx);
            return InboundChoiceDisposition.FaultBlocked;
        }

        if (!_effects.TryBeginOwnerChoice(senderId, owner.CurrentGeneration))
        {
            TriggerFault(NeowWireReason.BaselineMismatch,
                $"Inbound native choice from owner {senderId} (index={index}) failed session baseline lock at gen={owner.CurrentGeneration}.",
                owner, owner.ActiveTx);
            return InboundChoiceDisposition.FaultBlocked;
        }

        owner.Phase = NeowOwnerTxPhase.ChoiceSubmitted;
        owner.ChosenOptionIndex = index;
        owner.ChosenGeneration = owner.CurrentGeneration;

        Log.Info($"[NeowRerollMod] native-choice: role={RoleLabel}, owner={senderId}, slot={owner.SlotIndex}, " +
                 $"epoch={_epoch:X16}, loc={_frozenLocation}, gen={owner.CurrentGeneration}, index={index}, visit={VisitState}, accepted=true");
        return InboundChoiceDisposition.AllowNative;
    }

    public void MarkOwnerFinished(ulong ownerNetId)
    {
        if (!_owners.TryGetValue(ownerNetId, out var owner))
            return;
        if (owner.Phase == NeowOwnerTxPhase.Faulted)
            return;

        if (owner.ActiveTx is not null && !owner.ActiveTx.HasLocalCommitted)
        {
            TriggerFault(NeowWireReason.InvalidPhase,
                $"Owner {ownerNetId} finished while uncommitted transaction req={owner.ActiveTx.RequestId} txn={owner.ActiveTx.HostTxnId} was active.",
                owner, owner.ActiveTx);
            return;
        }

        owner.Phase = NeowOwnerTxPhase.Finished;
        if (ownerNetId == _localNetId)
            _effects.NotifyAvailabilityChanged(ownerNetId);
    }

    public void OnMessageReceived(NeowRerollProtocolMessageV1 msg, ulong senderId, long nowTimestamp)
    {
        if (VisitState == NeowVisitState.Closed)
            return;

        if (!msg.WireValid || msg.Digest is null || msg.Digest.Length != NeowRerollProtocolMessageV1.DigestLength)
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"Received invalid wire message {msg} from {senderId}.", null, null);
            return;
        }

        if (msg.TargetLocation != _frozenLocation)
        {
            Log.Warn($"[NeowRerollMod] stale-location-ignored: role={RoleLabel}, kind={msg.Kind}, sender={senderId}, msgLoc={msg.TargetLocation}, activeLoc={_frozenLocation}");
            return;
        }

        if (VisitState == NeowVisitState.Faulted)
            return;

        // Role enforcement (defense in depth in addition to ingress guard)
        if (_isHost)
        {
            if (senderId == _localNetId || !_owners.ContainsKey(senderId) ||
                !NeowRerollProtocolMessageV1.IsAllowedFromClientToHost(msg.Kind))
            {
                TriggerFault(NeowWireReason.InvalidPhase, $"Host rejected disallowed message kind={msg.Kind} from sender={senderId}.", null, null);
                return;
            }
        }
        else
        {
            if (senderId != _hostNetId || !NeowRerollProtocolMessageV1.IsAllowedFromHostToClient(msg.Kind))
            {
                TriggerFault(NeowWireReason.InvalidPhase, $"Client rejected disallowed message kind={msg.Kind} from sender={senderId} (host={_hostNetId}).", null, null);
                return;
            }
        }

        if (msg.Kind == NeowWireKind.Fault)
        {
            HandleFaultMessage(msg, senderId);
            return;
        }

        if (msg.Reason != NeowWireReason.None)
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"Non-Fault message {msg.Kind} carried non-zero reason {msg.Reason}.", null, null);
            return;
        }

        if (msg.Epoch == 0UL)
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"Message {msg.Kind} from {senderId} carried Epoch == 0.", null, null);
            return;
        }

        switch (msg.Kind)
        {
            case NeowWireKind.VisitOpen:
                HandleClientVisitOpen(msg);
                break;
            case NeowWireKind.VisitAck:
                HandleHostVisitAck(msg, senderId);
                break;
            case NeowWireKind.VisitReady:
                HandleClientVisitReady(msg);
                break;
            case NeowWireKind.Request:
                HandleHostRequestMessage(msg, senderId, nowTimestamp);
                break;
            case NeowWireKind.Prepare:
                HandleClientPrepare(msg, nowTimestamp);
                break;
            case NeowWireKind.DigestAck:
                HandleHostDigestAck(msg, senderId);
                break;
            case NeowWireKind.Commit:
                HandleClientCommit(msg);
                break;
            case NeowWireKind.AppliedAck:
                HandleHostAppliedAck(msg, senderId);
                break;
            case NeowWireKind.Resume:
                HandleClientResume(msg);
                break;
            default:
                TriggerFault(NeowWireReason.InvalidPhase, $"Unhandled wire kind {msg.Kind}.", null, null);
                break;
        }
    }

    public void Tick(long nowTimestamp)
    {
        if (VisitState is NeowVisitState.Faulted or NeowVisitState.Closed)
            return;

        if (VisitState is NeowVisitState.Opening or NeowVisitState.VerifiedAwaitReady)
        {
            if (nowTimestamp >= _handshakeDeadlineTimestamp)
            {
                string waiting = _isHost ? FormatWaitingPeers(_visitAcks) : $"host={_hostNetId}";
                TriggerFault(NeowWireReason.Timeout,
                    $"Visit handshake timed out in state={VisitState} waiting=[{waiting}].", null, null);
            }
            return;
        }

        foreach (OwnerState owner in _owners.Values)
        {
            ActiveTx? tx = owner.ActiveTx;
            if (tx is null) continue;
            if (nowTimestamp >= tx.DeadlineTimestamp)
            {
                string waiting = _isHost
                    ? (owner.Phase == NeowOwnerTxPhase.Prepared
                        ? $"digestAcks:{FormatWaitingPeers(tx.DigestAcks)}"
                        : $"appliedAcks:{FormatWaitingPeers(tx.AppliedAcks)}")
                    : $"host={_hostNetId}";
                TriggerFault(NeowWireReason.Timeout,
                    $"Transaction timed out for owner={owner.OwnerNetId} phase={owner.Phase} req={tx.RequestId} txn={tx.HostTxnId} waiting=[{waiting}].",
                    owner, tx);
                return;
            }
        }
    }

    public void OnPeerDisconnected(ulong peerId)
    {
        if (VisitState is NeowVisitState.Faulted or NeowVisitState.Closed)
            return;

        if (_owners.ContainsKey(peerId))
        {
            TriggerFault(NeowWireReason.PeerLost, $"Roster peer {peerId} disconnected during active Neow visit.", null, null);
        }
    }

    public void CloseCleanly()
    {
        if (VisitState == NeowVisitState.Closed)
            return;

        if (VisitState != NeowVisitState.Faulted && HasInFlightTransaction())
        {
            TriggerFault(NeowWireReason.InvalidPhase, "Room exited while a multiplayer reroll transaction was still in flight.", null, null);
            return;
        }

        VisitState = NeowVisitState.Closed;
        _pendingPreparesWhileAwaitReady.Clear();
        foreach (OwnerState owner in _owners.Values)
        {
            owner.ActiveTx = null;
            owner.LastCompletedTx = null;
            if (owner.Phase != NeowOwnerTxPhase.Faulted)
                owner.Phase = NeowOwnerTxPhase.Finished;
        }
    }

    public void TriggerExternalFault(NeowWireReason reason, string detail)
    {
        TriggerFault(reason, detail, null, null);
    }

    private void HandleClientVisitOpen(NeowRerollProtocolMessageV1 msg)
    {
        if (!ValidateZeroControlFields(msg, out string? fieldErr))
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"VisitOpen non-zero control field: {fieldErr}", null, null);
            return;
        }

        if (_epoch != 0UL)
        {
            if (msg.Epoch == _epoch && RerollDeterminism.DigestsEqual(msg.Digest, _visitBaselineDigest))
            {
                if (VisitState == NeowVisitState.VerifiedAwaitReady)
                {
                    _effects.SendToHost(BuildControlMessage(NeowWireKind.VisitAck, NeowWireReason.None, _visitBaselineDigest));
                }
                return;
            }

            TriggerFault(NeowWireReason.BaselineMismatch,
                $"Conflicting VisitOpen epoch={msg.Epoch:X16} (existing={_epoch:X16}).", null, null);
            return;
        }

        // Adopt Host's non-zero epoch so even a baseline mismatch fault references this exact visit.
        _epoch = msg.Epoch;

        // Verify all roster owners are at generation 0 with intact baseline and matching aggregate digest.
        foreach (OwnerState owner in _owners.Values)
        {
            if (owner.CurrentGeneration != 0UL || owner.Phase != NeowOwnerTxPhase.Idle ||
                !_effects.MatchesOwnerCurrentPage(owner.OwnerNetId, owner.CurrentPageDigest))
            {
                TriggerFault(NeowWireReason.BaselineMismatch,
                    $"Local owner {owner.OwnerNetId} baseline invalid on VisitOpen.", owner, null, _visitBaselineDigest);
                return;
            }
        }

        if (!RerollDeterminism.DigestsEqual(msg.Digest, _visitBaselineDigest))
        {
            TriggerFault(NeowWireReason.BaselineMismatch,
                $"Visit baseline digest mismatch: host={Convert.ToHexString(msg.Digest)}, local={Convert.ToHexString(_visitBaselineDigest)}.",
                null, null, _visitBaselineDigest);
            return;
        }

        VisitState = NeowVisitState.VerifiedAwaitReady;
        Log.Info($"[NeowRerollMod] visit-open: role={RoleLabel}, epoch={_epoch:X16}, loc={_frozenLocation}, " +
                 $"digest={Convert.ToHexString(_visitBaselineDigest)}, state=VerifiedAwaitReady");

        _effects.SendToHost(BuildControlMessage(NeowWireKind.VisitAck, NeowWireReason.None, _visitBaselineDigest));
    }

    private void HandleHostVisitAck(NeowRerollProtocolMessageV1 msg, ulong senderId)
    {
        if (!ValidateZeroControlFields(msg, out string? fieldErr))
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"VisitAck non-zero control field: {fieldErr}", null, null);
            return;
        }

        if (msg.Epoch != _epoch)
        {
            Log.Warn($"[NeowRerollMod] stale-epoch-ignored: kind=VisitAck, sender={senderId}, msgEpoch={msg.Epoch:X16}, activeEpoch={_epoch:X16}");
            return;
        }

        if (!RerollDeterminism.DigestsEqual(msg.Digest, _visitBaselineDigest))
        {
            TriggerFault(NeowWireReason.BaselineMismatch,
                $"VisitAck digest mismatch from peer {senderId}: peer={Convert.ToHexString(msg.Digest)}, host={Convert.ToHexString(_visitBaselineDigest)}.",
                null, null, _visitBaselineDigest);
            return;
        }

        if (VisitState == NeowVisitState.Active)
        {
            // Idempotent duplicate VisitAck -> re-send VisitReady to this peer.
            _effects.SendToPeer(senderId, BuildControlMessage(NeowWireKind.VisitReady, NeowWireReason.None, _visitBaselineDigest));
            return;
        }

        if (VisitState != NeowVisitState.Opening)
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"Unexpected VisitAck in state {VisitState}.", null, null);
            return;
        }

        _visitAcks.Add(senderId);
        Log.Info($"[NeowRerollMod] visit-ack: role={RoleLabel}, peer={senderId}, epoch={_epoch:X16}, " +
                 $"received=[{FormatPeerSet(_visitAcks)}], waiting=[{FormatWaitingPeers(_visitAcks)}]");

        if (_visitAcks.Count == _roster.Count)
        {
            VisitState = NeowVisitState.Active;
            var readyMsg = BuildControlMessage(NeowWireKind.VisitReady, NeowWireReason.None, _visitBaselineDigest);
            Log.Info($"[NeowRerollMod] visit-ready: role={RoleLabel}, epoch={_epoch:X16}, loc={_frozenLocation}, " +
                     $"digest={Convert.ToHexString(_visitBaselineDigest)}");
            BroadcastToRemotePeers(readyMsg);
            _effects.NotifyAvailabilityChanged(_localNetId);
        }
    }

    private void HandleClientVisitReady(NeowRerollProtocolMessageV1 msg)
    {
        if (!ValidateZeroControlFields(msg, out string? fieldErr))
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"VisitReady non-zero control field: {fieldErr}", null, null);
            return;
        }

        if (_epoch == 0UL || msg.Epoch != _epoch)
        {
            TriggerFault(NeowWireReason.InvalidPhase,
                $"VisitReady epoch mismatch: msg={msg.Epoch:X16}, local={_epoch:X16}.", null, null);
            return;
        }

        if (!RerollDeterminism.DigestsEqual(msg.Digest, _visitBaselineDigest))
        {
            TriggerFault(NeowWireReason.BaselineMismatch,
                $"VisitReady digest mismatch: host={Convert.ToHexString(msg.Digest)}, local={Convert.ToHexString(_visitBaselineDigest)}.",
                null, null, _visitBaselineDigest);
            return;
        }

        if (VisitState == NeowVisitState.Active)
            return; // Idempotent duplicate

        if (VisitState != NeowVisitState.VerifiedAwaitReady)
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"VisitReady arrived in unexpected state {VisitState}.", null, null);
            return;
        }

        VisitState = NeowVisitState.Active;
        Log.Info($"[NeowRerollMod] visit-ready: role={RoleLabel}, epoch={_epoch:X16}, loc={_frozenLocation}, " +
                 $"digest={Convert.ToHexString(_visitBaselineDigest)}, bufferedPrepares={_pendingPreparesWhileAwaitReady.Count}");
        _effects.NotifyAvailabilityChanged(_localNetId);

        if (_pendingPreparesWhileAwaitReady.Count > 0)
        {
            var buffered = _pendingPreparesWhileAwaitReady.ToArray();
            _pendingPreparesWhileAwaitReady.Clear();
            foreach (var (earlyPrepare, receivedTs) in buffered)
            {
                if (VisitState != NeowVisitState.Active)
                    break;
                HandleClientPrepare(earlyPrepare, receivedTs);
            }
        }
    }

    private void HandleHostRequestMessage(NeowRerollProtocolMessageV1 msg, ulong senderId, long nowTimestamp)
    {
        if (msg.Epoch != _epoch)
        {
            Log.Warn($"[NeowRerollMod] stale-epoch-ignored: kind=Request, sender={senderId}, msgEpoch={msg.Epoch:X16}, activeEpoch={_epoch:X16}");
            return;
        }

        if (VisitState != NeowVisitState.Active)
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"Request from {senderId} before VisitReady (state={VisitState}).", null, null);
            return;
        }

        if (msg.OwnerNetId != senderId || msg.RequestId == 0UL || msg.HostTxnId != 0UL || msg.RngSeed != 0UL)
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"Malformed Request fields from {senderId}: {msg}.", null, null);
            return;
        }

        OwnerState owner = _owners[senderId];

        if (msg.BaseGeneration < owner.CurrentGeneration)
        {
            Log.Info($"[NeowRerollMod] stale-request-discarded: owner={senderId}, msgBaseGen={msg.BaseGeneration}, curGen={owner.CurrentGeneration}");
            return;
        }

        if (msg.BaseGeneration > owner.CurrentGeneration)
        {
            TriggerFault(NeowWireReason.InvalidPhase,
                $"Future BaseGeneration in Request from {senderId}: msg={msg.BaseGeneration}, cur={owner.CurrentGeneration}.", owner, null);
            return;
        }

        if (owner.ActiveTx is { } curTx && curTx.RequestId == msg.RequestId)
        {
            if (curTx.BaseGeneration == msg.BaseGeneration &&
                RerollDeterminism.DigestsEqual(msg.Digest, owner.CurrentPageDigest))
            {
                return; // Idempotent duplicate Request while already in flight
            }

            TriggerFault(NeowWireReason.InvalidPhase, $"Conflicting duplicate RequestId {msg.RequestId} from {senderId}.", owner, curTx);
            return;
        }

        HandleHostRequestInternal(owner, msg.RequestId, msg.BaseGeneration, msg.Digest, alreadyReservedLocally: false, nowTimestamp);
    }

    private void HandleHostRequestInternal(
        OwnerState owner,
        ulong requestId,
        ulong baseGeneration,
        byte[] requestedPageDigest,
        bool alreadyReservedLocally,
        long nowTimestamp)
    {
        if (!alreadyReservedLocally && owner.Phase != NeowOwnerTxPhase.Idle)
        {
            TriggerFault(NeowWireReason.InvalidPhase,
                $"Host received Request for owner {owner.OwnerNetId} in non-idle phase {owner.Phase}.", owner, owner.ActiveTx);
            return;
        }

        if (baseGeneration != owner.CurrentGeneration)
        {
            TriggerFault(NeowWireReason.InvalidPhase,
                $"Host Request generation mismatch for owner {owner.OwnerNetId}: req={baseGeneration}, cur={owner.CurrentGeneration}.", owner, owner.ActiveTx);
            return;
        }

        if (baseGeneration == ulong.MaxValue ||
            (_maxRerolls.HasValue && baseGeneration >= _maxRerolls.Value))
        {
            TriggerFault(NeowWireReason.InvalidPhase,
                $"Host Request exceeded maxRerolls for owner {owner.OwnerNetId} at gen={baseGeneration}.", owner, owner.ActiveTx);
            return;
        }

        if (!RerollDeterminism.DigestsEqual(requestedPageDigest, owner.CurrentPageDigest) ||
            !_effects.MatchesOwnerCurrentPage(owner.OwnerNetId, owner.CurrentPageDigest))
        {
            TriggerFault(NeowWireReason.BaselineMismatch,
                $"Host Request page digest mismatch for owner {owner.OwnerNetId}.", owner, owner.ActiveTx, owner.CurrentPageDigest);
            return;
        }

        ulong hostTxnId;
        ulong nextGen;
        try
        {
            hostTxnId = checked(_nextHostTxnId++);
            nextGen = checked(baseGeneration + 1UL);
        }
        catch (OverflowException ex)
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"Transaction counter overflow: {ex.Message}", owner, owner.ActiveTx);
            return;
        }

        if (!alreadyReservedLocally)
        {
            try
            {
                _effects.ReserveOwner(owner.OwnerNetId, owner.CurrentGeneration);
            }
            catch (Exception ex)
            {
                TriggerFault(NeowWireReason.NativeFailure, $"Host ReserveOwner failed for {owner.OwnerNetId}: {ex.Message}", owner, null);
                return;
            }
        }

        ulong seed;
        try
        {
            seed = _effects.DeriveOwnerSeed(owner.OwnerNetId, nextGen);
        }
        catch (Exception ex)
        {
            TriggerFault(NeowWireReason.NativeFailure, $"Host DeriveOwnerSeed failed for {owner.OwnerNetId}: {ex.Message}", owner, owner.ActiveTx);
            return;
        }

        ActiveTx tx = owner.ActiveTx ?? new ActiveTx();
        tx.RequestId = requestId;
        tx.HostTxnId = hostTxnId;
        tx.BaseGeneration = baseGeneration;
        tx.NextGeneration = nextGen;
        tx.RngSeed = seed;
        tx.DeadlineTimestamp = nowTimestamp + _transactionTimeoutTicks;
        tx.DigestAcks.Clear();
        tx.AppliedAcks.Clear();
        owner.ActiveTx = tx;
        owner.Phase = NeowOwnerTxPhase.Preparing;

        byte[] candidateDigest;
        try
        {
            candidateDigest = _effects.PrepareOwner(owner.OwnerNetId, nextGen, seed);
        }
        catch (Exception ex)
        {
            TriggerFault(NeowWireReason.NativeFailure, $"Host PrepareOwner failed for {owner.OwnerNetId}: {ex.Message}", owner, tx);
            return;
        }

        tx.CandidateDigest = NeowRerollProtocolMessageV1.CloneDigest(candidateDigest);
        tx.HasLocalPrepared = true;
        tx.DigestAcks.Add(_localNetId);
        owner.Phase = NeowOwnerTxPhase.Prepared;

        LogTxEvent("prepare", owner, tx, _localNetId, FormatWaitingPeers(tx.DigestAcks));

        var prepareMsg = BuildTxMessage(NeowWireKind.Prepare, owner.OwnerNetId, tx, tx.CandidateDigest);
        BroadcastToRemotePeers(prepareMsg);
    }

    private void HandleClientPrepare(NeowRerollProtocolMessageV1 msg, long nowTimestamp)
    {
        if (msg.Epoch != _epoch)
        {
            Log.Warn($"[NeowRerollMod] stale-epoch-ignored: kind=Prepare, msgEpoch={msg.Epoch:X16}, activeEpoch={_epoch:X16}");
            return;
        }

        if (VisitState == NeowVisitState.VerifiedAwaitReady)
        {
            // P1-02: Host may have transitioned to Active and dispatched a gen-0 Prepare slightly before
            // VisitReady was processed on this client. Buffer bounded legitimate Prepares (at most 1 per owner)
            // and drain them immediately once VisitReady arrives.
            if (!_owners.ContainsKey(msg.OwnerNetId) || msg.RequestId == 0UL || msg.HostTxnId == 0UL || msg.BaseGeneration != 0UL)
            {
                TriggerFault(NeowWireReason.InvalidPhase,
                    $"Invalid early Prepare in VerifiedAwaitReady: {msg}.", null, null);
                return;
            }

            foreach (var (existing, _) in _pendingPreparesWhileAwaitReady)
            {
                if (existing.OwnerNetId == msg.OwnerNetId)
                {
                    if (existing.RequestId == msg.RequestId &&
                        existing.HostTxnId == msg.HostTxnId &&
                        existing.BaseGeneration == msg.BaseGeneration &&
                        existing.RngSeed == msg.RngSeed &&
                        RerollDeterminism.DigestsEqual(existing.Digest, msg.Digest))
                    {
                        return; // Idempotent duplicate early Prepare
                    }

                    TriggerFault(NeowWireReason.InvalidPhase,
                        $"Conflicting early Prepare for owner {msg.OwnerNetId} while VerifiedAwaitReady (existingTxn={existing.HostTxnId}, newTxn={msg.HostTxnId}).",
                        null, null);
                    return;
                }
            }

            if (_pendingPreparesWhileAwaitReady.Count >= _roster.Count)
            {
                TriggerFault(NeowWireReason.InvalidPhase,
                    $"Early Prepare buffer overflow while VerifiedAwaitReady (max={_roster.Count}).", null, null);
                return;
            }

            _pendingPreparesWhileAwaitReady.Add((msg, nowTimestamp));
            Log.Info($"[NeowRerollMod] prepare-buffered-await-ready: role={RoleLabel}, owner={msg.OwnerNetId}, " +
                     $"req={msg.RequestId}, txn={msg.HostTxnId}, baseGen={msg.BaseGeneration}, buffered={_pendingPreparesWhileAwaitReady.Count}/{_roster.Count}");
            return;
        }

        if (VisitState != NeowVisitState.Active)
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"Prepare arrived while visit state is {VisitState}.", null, null);
            return;
        }

        if (!_owners.TryGetValue(msg.OwnerNetId, out var owner) || msg.RequestId == 0UL || msg.HostTxnId == 0UL)
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"Malformed Prepare message: {msg}.", null, null);
            return;
        }

        // Duplicate / stale handling
        if (owner.LastCompletedTx is { } done && done.HostTxnId == msg.HostTxnId)
        {
            if (MatchesCompletedTuple(done, msg))
            {
                _effects.SendToHost(BuildTxMessageFromCompleted(NeowWireKind.DigestAck, owner.OwnerNetId, done));
                return;
            }

            TriggerFault(NeowWireReason.InvalidPhase, $"Conflicting Prepare for completed txn {msg.HostTxnId}.", owner, null);
            return;
        }

        if (msg.BaseGeneration < owner.CurrentGeneration)
        {
            Log.Info($"[NeowRerollMod] stale-prepare-discarded: owner={owner.OwnerNetId}, msgBaseGen={msg.BaseGeneration}, curGen={owner.CurrentGeneration}");
            return;
        }

        if (msg.BaseGeneration > owner.CurrentGeneration)
        {
            TriggerFault(NeowWireReason.InvalidPhase,
                $"Future BaseGeneration in Prepare for owner={owner.OwnerNetId}: msg={msg.BaseGeneration}, cur={owner.CurrentGeneration}.", owner, null);
            return;
        }

        if (owner.ActiveTx is { } curTx && curTx.HostTxnId == msg.HostTxnId)
        {
            if (curTx.RequestId == msg.RequestId &&
                curTx.BaseGeneration == msg.BaseGeneration &&
                curTx.RngSeed == msg.RngSeed &&
                curTx.HasLocalPrepared &&
                curTx.CandidateDigest is not null &&
                RerollDeterminism.DigestsEqual(curTx.CandidateDigest, msg.Digest))
            {
                _effects.SendToHost(BuildTxMessage(NeowWireKind.DigestAck, owner.OwnerNetId, curTx, curTx.CandidateDigest));
                return;
            }

            TriggerFault(NeowWireReason.InvalidPhase, $"Conflicting duplicate Prepare for active txn {msg.HostTxnId}.", owner, curTx);
            return;
        }

        // Late Resume overlap rule (Section 2.3): a valid next-generation Prepare from Host
        // implicitly closes a prior AppliedAwaitResume when already published and no choice submitted.
        if (owner.Phase == NeowOwnerTxPhase.AppliedAwaitResume &&
            owner.ActiveTx is { HasLocalCommitted: true } priorTx &&
            owner.ChosenOptionIndex is null &&
            msg.BaseGeneration == owner.CurrentGeneration)
        {
            owner.LastCompletedTx = new CompletedTx(
                priorTx.RequestId, priorTx.HostTxnId, priorTx.BaseGeneration,
                priorTx.NextGeneration, priorTx.RngSeed,
                NeowRerollProtocolMessageV1.CloneDigest(priorTx.CandidateDigest!));
            owner.ActiveTx = null;
            owner.Phase = NeowOwnerTxPhase.Idle;
            Log.Info($"[NeowRerollMod] implicit-resume-by-next-prepare: role={RoleLabel}, owner={owner.OwnerNetId}, " +
                     $"closedTxn={priorTx.HostTxnId}, nextTxn={msg.HostTxnId}, baseGen={msg.BaseGeneration}");
        }

        if (owner.CurrentGeneration == ulong.MaxValue ||
            (_maxRerolls.HasValue && owner.CurrentGeneration >= _maxRerolls.Value))
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"Prepare exceeds maxRerolls for owner {owner.OwnerNetId}.", owner, null);
            return;
        }

        bool reuseLocalReservation = false;
        if (owner.OwnerNetId == _localNetId)
        {
            if (owner.Phase != NeowOwnerTxPhase.RequestPending ||
                owner.ActiveTx is null ||
                owner.ActiveTx.RequestId != msg.RequestId ||
                owner.ActiveTx.BaseGeneration != msg.BaseGeneration)
            {
                TriggerFault(NeowWireReason.InvalidPhase,
                    $"Client received Prepare for local owner {owner.OwnerNetId} without matching RequestPending (phase={owner.Phase}).",
                    owner, owner.ActiveTx);
                return;
            }
            reuseLocalReservation = true;
        }
        else
        {
            if (owner.Phase != NeowOwnerTxPhase.Idle)
            {
                TriggerFault(NeowWireReason.InvalidPhase,
                    $"Client received Prepare for remote owner {owner.OwnerNetId} in non-idle phase {owner.Phase}.",
                    owner, owner.ActiveTx);
                return;
            }
        }

        ulong nextGen;
        try
        {
            nextGen = checked(msg.BaseGeneration + 1UL);
        }
        catch (OverflowException ex)
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"NextGeneration overflow: {ex.Message}", owner, owner.ActiveTx);
            return;
        }

        ulong expectedSeed;
        try
        {
            expectedSeed = _effects.DeriveOwnerSeed(owner.OwnerNetId, nextGen);
        }
        catch (Exception ex)
        {
            TriggerFault(NeowWireReason.NativeFailure, $"Client DeriveOwnerSeed failed: {ex.Message}", owner, owner.ActiveTx);
            return;
        }

        if (expectedSeed != msg.RngSeed)
        {
            TriggerFault(NeowWireReason.CandidateMismatch,
                $"Prepare seed mismatch for owner {owner.OwnerNetId}: host={msg.RngSeed}, local={expectedSeed}.",
                owner, owner.ActiveTx);
            return;
        }

        if (!reuseLocalReservation)
        {
            try
            {
                _effects.ReserveOwner(owner.OwnerNetId, owner.CurrentGeneration);
            }
            catch (Exception ex)
            {
                TriggerFault(NeowWireReason.NativeFailure, $"Client ReserveOwner failed for {owner.OwnerNetId}: {ex.Message}", owner, null);
                return;
            }
        }

        ActiveTx tx = owner.ActiveTx ?? new ActiveTx();
        tx.RequestId = msg.RequestId;
        tx.HostTxnId = msg.HostTxnId;
        tx.BaseGeneration = msg.BaseGeneration;
        tx.NextGeneration = nextGen;
        tx.RngSeed = msg.RngSeed;
        tx.DeadlineTimestamp = nowTimestamp + _transactionTimeoutTicks;
        owner.ActiveTx = tx;
        owner.Phase = NeowOwnerTxPhase.Preparing;

        byte[] localDigest;
        try
        {
            localDigest = _effects.PrepareOwner(owner.OwnerNetId, nextGen, msg.RngSeed);
        }
        catch (Exception ex)
        {
            TriggerFault(NeowWireReason.NativeFailure, $"Client PrepareOwner failed for {owner.OwnerNetId}: {ex.Message}", owner, tx);
            return;
        }

        if (!RerollDeterminism.DigestsEqual(localDigest, msg.Digest))
        {
            TriggerFault(NeowWireReason.CandidateMismatch,
                $"Candidate digest mismatch on Prepare for owner {owner.OwnerNetId}: host={Convert.ToHexString(msg.Digest)}, local={Convert.ToHexString(localDigest)}.",
                owner, tx, localDigest);
            return;
        }

        tx.CandidateDigest = NeowRerollProtocolMessageV1.CloneDigest(localDigest);
        tx.HasLocalPrepared = true;
        owner.Phase = NeowOwnerTxPhase.Prepared;

        LogTxEvent("digest-ack", owner, tx, _localNetId, null);
        _effects.SendToHost(BuildTxMessage(NeowWireKind.DigestAck, owner.OwnerNetId, tx, tx.CandidateDigest));
    }

    private void HandleHostDigestAck(NeowRerollProtocolMessageV1 msg, ulong senderId)
    {
        if (msg.Epoch != _epoch)
        {
            Log.Warn($"[NeowRerollMod] stale-epoch-ignored: kind=DigestAck, sender={senderId}, msgEpoch={msg.Epoch:X16}");
            return;
        }

        if (VisitState != NeowVisitState.Active || !_owners.TryGetValue(msg.OwnerNetId, out var owner) ||
            msg.RequestId == 0UL || msg.HostTxnId == 0UL)
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"Unexpected DigestAck from {senderId}: {msg}.", null, null);
            return;
        }

        // 1. Match active transaction first by HostTxnId or BaseGeneration (so post-commit late DigestAck
        //    with corrupted digest is never misclassified as stale).
        if (owner.ActiveTx is { } activeTx &&
            (activeTx.HostTxnId == msg.HostTxnId || activeTx.BaseGeneration == msg.BaseGeneration))
        {
            if (activeTx.HostTxnId != msg.HostTxnId ||
                activeTx.RequestId != msg.RequestId ||
                activeTx.BaseGeneration != msg.BaseGeneration)
            {
                TriggerFault(NeowWireReason.InvalidPhase, $"DigestAck tuple mismatch from {senderId}: {msg}.", owner, activeTx);
                return;
            }

            if (msg.RngSeed != activeTx.RngSeed || activeTx.CandidateDigest is null ||
                !RerollDeterminism.DigestsEqual(msg.Digest, activeTx.CandidateDigest))
            {
                TriggerFault(NeowWireReason.CandidateMismatch,
                    $"DigestAck candidate mismatch from peer {senderId} for owner {owner.OwnerNetId}: peer={Convert.ToHexString(msg.Digest)}, host={Convert.ToHexString(activeTx.CandidateDigest ?? Array.Empty<byte>())}.",
                    owner, activeTx, activeTx.CandidateDigest);
                return;
            }

            if (owner.Phase is NeowOwnerTxPhase.CommitIssued or NeowOwnerTxPhase.AppliedAwaitResume)
                return; // Idempotent duplicate DigestAck after commit already issued

            if (owner.Phase != NeowOwnerTxPhase.Prepared)
            {
                TriggerFault(NeowWireReason.InvalidPhase, $"DigestAck arrived in owner phase {owner.Phase}.", owner, activeTx);
                return;
            }

            activeTx.DigestAcks.Add(senderId);
            LogTxEvent("digest-ack", owner, activeTx, senderId, FormatWaitingPeers(activeTx.DigestAcks));

            if (activeTx.DigestAcks.Count == _roster.Count)
            {
                // Irreversible commit barrier: Host sets CommitIssued, publishes locally, then distributes Commit.
                owner.Phase = NeowOwnerTxPhase.CommitIssued;
                LogTxEvent("commit-issued", owner, activeTx, _localNetId, FormatWaitingPeers(activeTx.AppliedAcks));

                try
                {
                    _effects.CommitOwner(owner.OwnerNetId, activeTx.NextGeneration, activeTx.CandidateDigest);
                }
                catch (Exception ex)
                {
                    TriggerFault(NeowWireReason.NativeFailure, $"Host CommitOwner failed for {owner.OwnerNetId}: {ex.Message}", owner, activeTx);
                    return;
                }

                activeTx.HasLocalCommitted = true;
                owner.CurrentGeneration = activeTx.NextGeneration;
                owner.CurrentPageDigest = NeowRerollProtocolMessageV1.CloneDigest(activeTx.CandidateDigest);
                activeTx.AppliedAcks.Add(_localNetId);
                owner.Phase = NeowOwnerTxPhase.AppliedAwaitResume;

                LogTxEvent("publish-ok", owner, activeTx, _localNetId, FormatWaitingPeers(activeTx.AppliedAcks));

                var commitMsg = BuildTxMessage(NeowWireKind.Commit, owner.OwnerNetId, activeTx, activeTx.CandidateDigest);
                BroadcastToRemotePeers(commitMsg);
            }
            return;
        }

        // 2. Match most recently completed transaction (conflicting tuple still faults).
        if (owner.LastCompletedTx is { } done &&
            (done.HostTxnId == msg.HostTxnId || done.BaseGeneration == msg.BaseGeneration))
        {
            if (MatchesCompletedTuple(done, msg))
                return; // Idempotent late duplicate
            TriggerFault(NeowWireReason.CandidateMismatch, $"Conflicting late DigestAck from {senderId} for completed txn {msg.HostTxnId}.", owner, null);
            return;
        }

        // 3. Strictly older generation with strictly older HostTxnId -> safe stale discard.
        ulong baseGenFloor = owner.ActiveTx?.BaseGeneration ?? owner.CurrentGeneration;
        ulong txnUpperBound = owner.LastCompletedTx?.HostTxnId ?? owner.ActiveTx?.HostTxnId ?? _nextHostTxnId;
        if (msg.BaseGeneration < baseGenFloor && msg.HostTxnId < txnUpperBound)
        {
            Log.Info($"[NeowRerollMod] stale-digest-ack-discarded: owner={owner.OwnerNetId}, sender={senderId}, " +
                     $"msgTxn={msg.HostTxnId}, msgBaseGen={msg.BaseGeneration}, floorGen={baseGenFloor}");
            return;
        }

        // 4. Future or mismatched generation/txn -> hard fault.
        TriggerFault(NeowWireReason.InvalidPhase,
            $"Unexpected or future DigestAck from {senderId} for owner {owner.OwnerNetId}: {msg}.", owner, owner.ActiveTx);
    }

    private void HandleClientCommit(NeowRerollProtocolMessageV1 msg)
    {
        if (msg.Epoch != _epoch)
        {
            Log.Warn($"[NeowRerollMod] stale-epoch-ignored: kind=Commit, msgEpoch={msg.Epoch:X16}");
            return;
        }

        if (VisitState != NeowVisitState.Active || !_owners.TryGetValue(msg.OwnerNetId, out var owner))
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"Unexpected Commit message: {msg}.", null, null);
            return;
        }

        if (owner.LastCompletedTx is { } done && done.HostTxnId == msg.HostTxnId)
        {
            if (MatchesCompletedTuple(done, msg))
            {
                _effects.SendToHost(BuildTxMessageFromCompleted(NeowWireKind.AppliedAck, owner.OwnerNetId, done));
                return;
            }

            TriggerFault(NeowWireReason.InvalidPhase, $"Conflicting Commit for completed txn {msg.HostTxnId}.", owner, null);
            return;
        }

        if (owner.ActiveTx is { } curTx && curTx.HostTxnId == msg.HostTxnId && curTx.HasLocalCommitted)
        {
            if (curTx.RequestId == msg.RequestId &&
                curTx.BaseGeneration == msg.BaseGeneration &&
                curTx.RngSeed == msg.RngSeed &&
                curTx.CandidateDigest is not null &&
                RerollDeterminism.DigestsEqual(curTx.CandidateDigest, msg.Digest))
            {
                _effects.SendToHost(BuildTxMessage(NeowWireKind.AppliedAck, owner.OwnerNetId, curTx, curTx.CandidateDigest));
                return;
            }

            TriggerFault(NeowWireReason.InvalidPhase, $"Conflicting duplicate Commit for txn {msg.HostTxnId}.", owner, curTx);
            return;
        }

        if (msg.BaseGeneration < owner.CurrentGeneration)
            return; // Stale

        if (msg.BaseGeneration > owner.CurrentGeneration)
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"Future BaseGeneration in Commit for owner {owner.OwnerNetId}.", owner, owner.ActiveTx);
            return;
        }

        ActiveTx? tx = owner.ActiveTx;
        if (owner.Phase != NeowOwnerTxPhase.Prepared ||
            tx is null ||
            tx.HostTxnId != msg.HostTxnId ||
            tx.RequestId != msg.RequestId ||
            tx.BaseGeneration != msg.BaseGeneration ||
            tx.RngSeed != msg.RngSeed ||
            tx.CandidateDigest is null ||
            !RerollDeterminism.DigestsEqual(tx.CandidateDigest, msg.Digest))
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"Commit rejected in phase={owner.Phase}: {msg}.", owner, tx);
            return;
        }

        try
        {
            _effects.CommitOwner(owner.OwnerNetId, tx.NextGeneration, tx.CandidateDigest);
        }
        catch (Exception ex)
        {
            TriggerFault(NeowWireReason.NativeFailure, $"Client CommitOwner failed for {owner.OwnerNetId}: {ex.Message}", owner, tx);
            return;
        }

        tx.HasLocalCommitted = true;
        owner.CurrentGeneration = tx.NextGeneration;
        owner.CurrentPageDigest = NeowRerollProtocolMessageV1.CloneDigest(tx.CandidateDigest);
        owner.Phase = NeowOwnerTxPhase.AppliedAwaitResume;

        LogTxEvent("publish-ok", owner, tx, _localNetId, null);
        LogTxEvent("applied-ack", owner, tx, _localNetId, null);

        _effects.SendToHost(BuildTxMessage(NeowWireKind.AppliedAck, owner.OwnerNetId, tx, tx.CandidateDigest));
    }

    private void HandleHostAppliedAck(NeowRerollProtocolMessageV1 msg, ulong senderId)
    {
        if (msg.Epoch != _epoch)
        {
            Log.Warn($"[NeowRerollMod] stale-epoch-ignored: kind=AppliedAck, sender={senderId}, msgEpoch={msg.Epoch:X16}");
            return;
        }

        if (VisitState != NeowVisitState.Active || !_owners.TryGetValue(msg.OwnerNetId, out var owner) ||
            msg.RequestId == 0UL || msg.HostTxnId == 0UL)
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"Unexpected AppliedAck from {senderId}: {msg}.", null, null);
            return;
        }

        // 1. Prioritize exact match against active transaction (by HostTxnId or BaseGeneration) so an AppliedAck
        //    arriving after Host Commit (when owner.CurrentGeneration == tx.NextGeneration > tx.BaseGeneration)
        //    is never misclassified as stale.
        if (owner.ActiveTx is { } tx &&
            (tx.HostTxnId == msg.HostTxnId || tx.BaseGeneration == msg.BaseGeneration))
        {
            if (!tx.HasLocalCommitted ||
                tx.HostTxnId != msg.HostTxnId ||
                tx.RequestId != msg.RequestId ||
                tx.BaseGeneration != msg.BaseGeneration ||
                tx.RngSeed != msg.RngSeed ||
                tx.CandidateDigest is null ||
                !RerollDeterminism.DigestsEqual(tx.CandidateDigest, msg.Digest))
            {
                TriggerFault(NeowWireReason.CandidateMismatch, $"AppliedAck tuple/digest mismatch from {senderId}: {msg}.", owner, tx);
                return;
            }

            tx.AppliedAcks.Add(senderId);
            LogTxEvent("applied-ack", owner, tx, senderId, FormatWaitingPeers(tx.AppliedAcks));

            if (tx.AppliedAcks.Count == _roster.Count && !tx.AllApplied)
            {
                tx.AllApplied = true;
                LogTxEvent("all-applied", owner, tx, _localNetId, string.Empty);

                byte[] digestCopy = NeowRerollProtocolMessageV1.CloneDigest(tx.CandidateDigest);
                var resumeMsg = BuildTxMessage(NeowWireKind.Resume, owner.OwnerNetId, tx, digestCopy);

                owner.LastCompletedTx = new CompletedTx(
                    tx.RequestId, tx.HostTxnId, tx.BaseGeneration,
                    tx.NextGeneration, tx.RngSeed, digestCopy)
                {
                    ResumeObserved = true
                };
                owner.ActiveTx = null;

                // Never regress ChoiceSubmitted or Finished back to Idle.
                if (owner.Phase == NeowOwnerTxPhase.AppliedAwaitResume)
                    owner.Phase = NeowOwnerTxPhase.Idle;

                LogTxEvent("resume", owner, tx, _localNetId, string.Empty);
                BroadcastToRemotePeers(resumeMsg);

                if (owner.OwnerNetId == _localNetId)
                    _effects.NotifyAvailabilityChanged(_localNetId);
            }
            return;
        }

        // 2. Match most recently completed transaction: identical tuple is idempotent duplicate, conflicting content faults.
        if (owner.LastCompletedTx is { } done &&
            (done.HostTxnId == msg.HostTxnId || done.BaseGeneration == msg.BaseGeneration))
        {
            if (MatchesCompletedTuple(done, msg))
            {
                Log.Info($"[NeowRerollMod] duplicate-applied-ack-discarded: owner={owner.OwnerNetId}, sender={senderId}, txn={msg.HostTxnId}");
                return;
            }

            TriggerFault(NeowWireReason.CandidateMismatch, $"Conflicting AppliedAck from {senderId} for completed txn {msg.HostTxnId}.", owner, null);
            return;
        }

        // 3. Definitely older generation (e.g. gen-1 AppliedAck arriving after gen-2 completed and gen-3 is active):
        //    both BaseGeneration and HostTxnId must be strictly older than the active/last-completed floor.
        ulong baseGenFloor = owner.ActiveTx?.BaseGeneration ?? owner.CurrentGeneration;
        ulong txnUpperBound = owner.LastCompletedTx?.HostTxnId ?? owner.ActiveTx?.HostTxnId ?? _nextHostTxnId;
        if (msg.BaseGeneration < baseGenFloor && msg.HostTxnId < txnUpperBound)
        {
            Log.Info($"[NeowRerollMod] stale-applied-ack-discarded: owner={owner.OwnerNetId}, sender={senderId}, " +
                     $"msgTxn={msg.HostTxnId}, msgBaseGen={msg.BaseGeneration}, floorGen={baseGenFloor}, upperTxn={txnUpperBound}");
            return;
        }

        // 4. Illegal future generation/txn or unknown tuple -> hard fault.
        TriggerFault(NeowWireReason.InvalidPhase,
            $"Unexpected or future AppliedAck from {senderId} for owner {owner.OwnerNetId}: {msg}.", owner, owner.ActiveTx);
    }

    private void HandleClientResume(NeowRerollProtocolMessageV1 msg)
    {
        if (msg.Epoch != _epoch)
        {
            Log.Warn($"[NeowRerollMod] stale-epoch-ignored: kind=Resume, msgEpoch={msg.Epoch:X16}");
            return;
        }

        if (VisitState != NeowVisitState.Active || !_owners.TryGetValue(msg.OwnerNetId, out var owner))
        {
            TriggerFault(NeowWireReason.InvalidPhase, $"Unexpected Resume message: {msg}.", null, null);
            return;
        }

        if (owner.ActiveTx is { } tx && tx.HostTxnId == msg.HostTxnId)
        {
            if (!tx.HasLocalCommitted ||
                tx.RequestId != msg.RequestId ||
                tx.BaseGeneration != msg.BaseGeneration ||
                tx.RngSeed != msg.RngSeed ||
                tx.CandidateDigest is null ||
                !RerollDeterminism.DigestsEqual(tx.CandidateDigest, msg.Digest))
            {
                TriggerFault(NeowWireReason.InvalidPhase, $"Resume rejected before local publish or on tuple mismatch: {msg}.", owner, tx);
                return;
            }

            owner.LastCompletedTx = new CompletedTx(
                tx.RequestId, tx.HostTxnId, tx.BaseGeneration,
                tx.NextGeneration, tx.RngSeed,
                NeowRerollProtocolMessageV1.CloneDigest(tx.CandidateDigest))
            {
                ResumeObserved = true
            };
            owner.ActiveTx = null;

            // Never regress ChoiceSubmitted or Finished back to Idle.
            if (owner.Phase == NeowOwnerTxPhase.AppliedAwaitResume)
                owner.Phase = NeowOwnerTxPhase.Idle;

            LogTxEvent("resume", owner, tx, _localNetId, string.Empty);

            // Only drive local UI availability for the local owner; remote copies update fence only.
            if (owner.OwnerNetId == _localNetId)
                _effects.NotifyAvailabilityChanged(_localNetId);
            return;
        }

        if (owner.LastCompletedTx is { } done && done.HostTxnId == msg.HostTxnId)
        {
            if (MatchesCompletedTuple(done, msg))
            {
                done.ResumeObserved = true;
                Log.Info($"[NeowRerollMod] stale-resume-ignored: role={RoleLabel}, owner={owner.OwnerNetId}, txn={msg.HostTxnId}");
                return;
            }

            TriggerFault(NeowWireReason.InvalidPhase, $"Conflicting Resume for completed txn {msg.HostTxnId}.", owner, null);
            return;
        }

        if (msg.BaseGeneration < owner.CurrentGeneration)
        {
            Log.Info($"[NeowRerollMod] stale-resume-ignored: role={RoleLabel}, owner={owner.OwnerNetId}, msgBaseGen={msg.BaseGeneration}, curGen={owner.CurrentGeneration}");
            return;
        }

        TriggerFault(NeowWireReason.InvalidPhase, $"Resume without matching committed transaction: {msg}.", owner, owner.ActiveTx);
    }

    private void HandleFaultMessage(NeowRerollProtocolMessageV1 msg, ulong senderId)
    {
        if (msg.Reason == NeowWireReason.None || msg.Epoch == 0UL)
        {
            Log.Warn($"[NeowRerollMod] invalid-fault-ignored: sender={senderId}, reason={msg.Reason}, epoch={msg.Epoch:X16}");
            return;
        }

        if (_epoch != 0UL && msg.Epoch != _epoch)
        {
            Log.Warn($"[NeowRerollMod] stale-epoch-fault-ignored: sender={senderId}, msgEpoch={msg.Epoch:X16}, activeEpoch={_epoch:X16}");
            return;
        }

        if (_epoch == 0UL)
            _epoch = msg.Epoch;

        TriggerFault(msg.Reason, $"Peer {senderId} reported protocol Fault({msg.Reason}) for owner={msg.OwnerNetId} txn={msg.HostTxnId}.",
            null, null, msg.Digest, fromRemoteFault: true);
    }

    private void TriggerFault(
        NeowWireReason reason,
        string detail,
        OwnerState? faultOwner,
        ActiveTx? faultTx,
        byte[]? observedDigest = null,
        bool fromRemoteFault = false)
    {
        if (VisitState == NeowVisitState.Faulted)
            return;

        VisitState = NeowVisitState.Faulted;
        FaultReason = reason;
        FaultDetail = detail;
        _pendingPreparesWhileAwaitReady.Clear();

        Log.Error($"[NeowRerollMod] fault: role={RoleLabel}, reason={reason}, epoch={_epoch:X16}, loc={_frozenLocation}, " +
                  $"owner={faultOwner?.OwnerNetId ?? 0UL}, req={faultTx?.RequestId ?? 0UL}, txn={faultTx?.HostTxnId ?? 0UL}, detail={detail}");

        foreach (OwnerState owner in _owners.Values)
        {
            // Clean up pre-commit candidate memory safely if baseline is still intact, then permanently fault.
            if (owner.Phase is NeowOwnerTxPhase.RequestPending or NeowOwnerTxPhase.Prepared)
            {
                try { _effects.AbortOwnerBeforeCommit(owner.OwnerNetId); }
                catch { /* Faulted unconditionally below */ }
            }

            owner.Phase = NeowOwnerTxPhase.Faulted;
            owner.ActiveTx = null;
            try { _effects.FaultOwner(owner.OwnerNetId, detail); }
            catch { /* Never throw from fault handling */ }
        }

        if (!_faultDispatched && _epoch != 0UL)
        {
            _faultDispatched = true;
            var faultMsg = new NeowRerollProtocolMessageV1
            {
                Kind = NeowWireKind.Fault,
                Reason = reason,
                Epoch = _epoch,
                OwnerNetId = faultOwner?.OwnerNetId ?? 0UL,
                RequestId = faultTx?.RequestId ?? 0UL,
                HostTxnId = faultTx?.HostTxnId ?? 0UL,
                BaseGeneration = faultTx?.BaseGeneration ?? 0UL,
                RngSeed = faultTx?.RngSeed ?? 0UL,
                Digest = observedDigest is { Length: NeowRerollProtocolMessageV1.DigestLength }
                    ? NeowRerollProtocolMessageV1.CloneDigest(observedDigest)
                    : NeowRerollProtocolMessageV1.ZeroDigest(),
                TargetLocation = _frozenLocation
            };

            try
            {
                if (_isHost)
                    BroadcastToRemotePeers(faultMsg);
                else if (!fromRemoteFault)
                    _effects.SendToHost(faultMsg);
            }
            catch (Exception ex)
            {
                Log.Warn($"[NeowRerollMod] fault-send-failed: {ex.Message}");
            }
        }

        NetError netError = MapWireReasonToNetError(reason);
        _effects.ScheduleDisconnect(netError, $"{reason}: {detail}");
        _effects.NotifyAvailabilityChanged(_localNetId);
    }

    private static NetError MapWireReasonToNetError(NeowWireReason reason) => reason switch
    {
        NeowWireReason.Incompatible => NetError.ModMismatch,
        NeowWireReason.BaselineMismatch or NeowWireReason.CandidateMismatch or NeowWireReason.InvalidPhase => NetError.StateDivergence,
        _ => NetError.InternalError
    };

    private static bool ValidateZeroControlFields(NeowRerollProtocolMessageV1 msg, out string? error)
    {
        if (msg.OwnerNetId != 0UL) { error = $"OwnerNetId={msg.OwnerNetId}"; return false; }
        if (msg.RequestId != 0UL) { error = $"RequestId={msg.RequestId}"; return false; }
        if (msg.HostTxnId != 0UL) { error = $"HostTxnId={msg.HostTxnId}"; return false; }
        if (msg.BaseGeneration != 0UL) { error = $"BaseGeneration={msg.BaseGeneration}"; return false; }
        if (msg.RngSeed != 0UL) { error = $"RngSeed={msg.RngSeed}"; return false; }
        error = null;
        return true;
    }

    private static bool MatchesCompletedTuple(CompletedTx done, NeowRerollProtocolMessageV1 msg) =>
        done.RequestId == msg.RequestId &&
        done.HostTxnId == msg.HostTxnId &&
        done.BaseGeneration == msg.BaseGeneration &&
        done.RngSeed == msg.RngSeed &&
        RerollDeterminism.DigestsEqual(done.CommittedDigest, msg.Digest);

    private NeowRerollProtocolMessageV1 BuildControlMessage(NeowWireKind kind, NeowWireReason reason, byte[] digest) =>
        new()
        {
            Kind = kind,
            Reason = reason,
            Epoch = _epoch,
            OwnerNetId = 0UL,
            RequestId = 0UL,
            HostTxnId = 0UL,
            BaseGeneration = 0UL,
            RngSeed = 0UL,
            Digest = NeowRerollProtocolMessageV1.CloneDigest(digest),
            TargetLocation = _frozenLocation
        };

    private NeowRerollProtocolMessageV1 BuildTxMessage(NeowWireKind kind, ulong ownerNetId, ActiveTx tx, byte[] digest) =>
        new()
        {
            Kind = kind,
            Reason = NeowWireReason.None,
            Epoch = _epoch,
            OwnerNetId = ownerNetId,
            RequestId = tx.RequestId,
            HostTxnId = tx.HostTxnId,
            BaseGeneration = tx.BaseGeneration,
            RngSeed = tx.RngSeed,
            Digest = NeowRerollProtocolMessageV1.CloneDigest(digest),
            TargetLocation = _frozenLocation
        };

    private NeowRerollProtocolMessageV1 BuildTxMessageFromCompleted(NeowWireKind kind, ulong ownerNetId, CompletedTx done) =>
        new()
        {
            Kind = kind,
            Reason = NeowWireReason.None,
            Epoch = _epoch,
            OwnerNetId = ownerNetId,
            RequestId = done.RequestId,
            HostTxnId = done.HostTxnId,
            BaseGeneration = done.BaseGeneration,
            RngSeed = done.RngSeed,
            Digest = NeowRerollProtocolMessageV1.CloneDigest(done.CommittedDigest),
            TargetLocation = _frozenLocation
        };

    private void BroadcastToRemotePeers(NeowRerollProtocolMessageV1 msg)
    {
        foreach (RosterMember member in _roster)
        {
            if (member.NetId == _localNetId) continue;
            _effects.SendToPeer(member.NetId, msg);
        }
    }

    private string FormatWaitingPeers(HashSet<ulong> received)
    {
        return string.Join(",", _roster.Where(m => !received.Contains(m.NetId)).Select(m => m.NetId));
    }

    private static string FormatPeerSet(HashSet<ulong> peers)
    {
        return string.Join(",", peers.OrderBy(id => id));
    }

    private void LogTxEvent(string tag, OwnerState owner, ActiveTx tx, ulong peerId, string? waiting)
    {
        string digestHex = tx.CandidateDigest is not null
            ? Convert.ToHexString(tx.CandidateDigest)
            : Convert.ToHexString(owner.CurrentPageDigest);
        string ackPart = waiting is null
            ? string.Empty
            : $", waiting=[{waiting}]";
        Log.Info($"[NeowRerollMod] {tag}: role={RoleLabel}, peer={peerId}, owner={owner.OwnerNetId}, slot={owner.SlotIndex}, " +
                 $"epoch={_epoch:X16}, loc={_frozenLocation}, req={tx.RequestId}, txn={tx.HostTxnId}, " +
                 $"baseGen={tx.BaseGeneration}, nextGen={tx.NextGeneration}, seed={tx.RngSeed}, digest={digestHex}, " +
                 $"phase={owner.Phase}{ackPart}");
    }

    private static ulong GenerateNonZeroEpoch()
    {
        Span<byte> bytes = stackalloc byte[8];
        ulong epoch;
        do
        {
            RandomNumberGenerator.Fill(bytes);
            epoch = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        }
        while (epoch == 0UL);
        return epoch;
    }

    private static long MillisecondsToTicks(int ms) =>
        (long)Math.Ceiling(ms * (Stopwatch.Frequency / 1000.0));
}
