using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Runs;

namespace NeowRerollDraft;

internal enum PeerCompatibilityFailureKind
{
    None = 0,
    ModMismatch = 1,
    VersionMismatch = 2
}

internal sealed record FrozenMultiplayerConfig(
    string SeedDomain,
    int AlgorithmVersion,
    ulong? MaxRerolls,
    bool AllowModifierRuns,
    bool AllowDebugOverride,
    int HandshakeTimeoutMs,
    int TransactionTimeoutMs,
    byte[] ConfigDigest,
    bool IsValid,
    string? ValidationError);

internal sealed record CompatibilitySnapshot(
    int MessageCount,
    int ProtocolMessageId,
    int OptionIndexChosenMessageId,
    int JoinRequestMessageId,
    int JoinResponseMessageId,
    int InitialGameInfoMessageId,
    string GameDllMvid,
    byte[] ModDllSha256,
    byte[] WireMapHash,
    string LobbyMarker);

internal static class NeowMultiplayerCompatibility
{
    internal const string MarkerPrefix = "NeowRerollProtocol-";
    internal const string UnavailableMarker = "NeowRerollProtocol-unavailable";
    internal const int DefaultHandshakeTimeoutMs = 20000;
    internal const int DefaultTransactionTimeoutMs = 10000;

    private sealed class HostHandshakeRecord
    {
        public readonly ulong HostNetId;
        public readonly NetClient Transport;
        public readonly PeerVersionInfo HostVersion;

        public HostHandshakeRecord(ulong hostNetId, NetClient transport, PeerVersionInfo hostVersion)
        {
            HostNetId = hostNetId;
            Transport = transport;
            HostVersion = ClonePeerVersionInfo(hostVersion);
        }
    }

    private static readonly FieldInfo? MessageTypesCacheField =
        AccessTools.DeclaredField(typeof(MessageTypes), "_cache");

    private static readonly ConditionalWeakTable<INetGameService, HostHandshakeRecord> ClientHostRecords = new();

    private static FrozenMultiplayerConfig? _frozenConfig;
    private static bool _mpPatchesInstalled;
    private static string? _mpInitError;

    private static object? _cachedTableInstance;
    private static CompatibilitySnapshot? _cachedSnapshot;
    private static string? _cachedSnapshotError;
    private static bool _tableLoggedForCache;

    internal static FrozenMultiplayerConfig Config =>
        _frozenConfig ?? throw new InvalidOperationException("Multiplayer compatibility config has not been frozen.");

    internal static bool IsMpPatchesInstalled => _mpPatchesInstalled;
    internal static string? MpInitError => _mpInitError;

    internal static void FreezeConfig(
        string? seedDomain,
        int algorithmVersion,
        ulong? maxRerolls,
        bool allowModifierRuns,
        bool allowDebugOverride,
        int handshakeTimeoutMs,
        int transactionTimeoutMs)
    {
        if (_frozenConfig is not null)
            return;

        string domain = seedDomain ?? string.Empty;
        string? error = null;

        if (string.IsNullOrEmpty(domain))
            error = "seed.domain must be non-empty (exact Ordinal value).";
        else if (algorithmVersion != 1)
            error = $"Multiplayer only supports seed.algorithmVersion == 1 (got {algorithmVersion}).";
        else if (allowModifierRuns)
            error = "rules.allowModifierRuns must remain false in v0.2.0.";
        else if (allowDebugOverride)
            error = "rules.allowDebugOverride must remain false in v0.2.0.";
        else if (handshakeTimeoutMs <= 0)
            error = $"network.handshakeTimeoutMs must be positive (got {handshakeTimeoutMs}).";
        else if (transactionTimeoutMs <= 0)
            error = $"network.transactionTimeoutMs must be positive (got {transactionTimeoutMs}).";

        byte[] digest = error is null
            ? RerollDeterminism.ComputeConfigDigest(
                domain,
                algorithmVersion,
                maxRerolls,
                allowModifierRuns,
                allowDebugOverride,
                handshakeTimeoutMs,
                transactionTimeoutMs)
            : new byte[NeowRerollProtocolMessageV1.DigestLength];

        _frozenConfig = new FrozenMultiplayerConfig(
            domain,
            algorithmVersion,
            maxRerolls,
            allowModifierRuns,
            allowDebugOverride,
            handshakeTimeoutMs,
            transactionTimeoutMs,
            digest,
            error is null,
            error);

        if (error is not null)
        {
            Log.Error($"[NeowRerollMod] lobby-preflight: multiplayer config invalid ({error}); MP will advertise unavailable.");
        }
        else
        {
            Log.Info($"[NeowRerollMod] lobby-preflight: config-frozen domain='{domain}', algo={algorithmVersion}, " +
                     $"maxRerolls={(maxRerolls.HasValue ? maxRerolls.Value.ToString() : "unlimited")}, " +
                     $"handshakeMs={handshakeTimeoutMs}, txMs={transactionTimeoutMs}, " +
                     $"configDigest={Convert.ToHexString(digest)}");
        }
    }

    internal static void SetMultiplayerPatchesState(bool installed, string? error = null)
    {
        _mpPatchesInstalled = installed;
        _mpInitError = error;
        // Invalidate any prior snapshot cache so marker reflects patch availability.
        _cachedTableInstance = null;
        _cachedSnapshot = null;
        _cachedSnapshotError = null;
        _tableLoggedForCache = false;
        if (!installed)
        {
            ClearAllClientHostHandshakes();
        }
    }

    internal static bool IsRealMultiplayerService(INetGameService? netService) =>
        netService is not null && netService.Type is (NetGameType.Host or NetGameType.Client);

    internal static bool IsStandardLobbyCandidate(StartRunLobby? lobby) =>
        lobby is not null &&
        lobby.GameMode == GameMode.Standard &&
        !lobby.IsCustom &&
        lobby.Modifiers is { Count: 0 };

    internal static bool IsStandardRunStateCandidate(IRunState? state) =>
        state is not null &&
        state.GameMode == GameMode.Standard &&
        !state.IsCustomGame &&
        state.Modifiers is { Count: 0 };

    internal static void RecordClientHostHandshake(
        INetGameService service,
        NetClient transport,
        ulong hostNetId,
        PeerVersionInfo hostVersion)
    {
        if (service is null || transport is null || hostNetId == 0UL)
            return;

        ClientHostRecords.AddOrUpdate(service, new HostHandshakeRecord(hostNetId, transport, hostVersion));
    }

    internal static void ClearClientHostHandshake(INetGameService? service)
    {
        if (service is not null)
        {
            ClientHostRecords.Remove(service);
        }
    }

    internal static void ClearAllClientHostHandshakes()
    {
        ClientHostRecords.Clear();
    }

    internal static bool TryGetClientHostHandshake(
        INetGameService? service,
        out ulong hostNetId,
        out PeerVersionInfo hostVersion,
        out string reason)
    {
        hostNetId = 0UL;
        hostVersion = default;

        if (service is not INetClientGameService clientService || service.Type != NetGameType.Client)
        {
            reason = "client-service-invalid";
            return false;
        }

        if (!service.IsConnected)
        {
            reason = "client-service-not-connected";
            return false;
        }

        if (clientService.NetClient is not { } currentTransport)
        {
            reason = "client-transport-null";
            return false;
        }

        ulong currentHostNetId = currentTransport.HostNetId;
        if (currentHostNetId == 0UL)
        {
            reason = "client-host-netid-zero";
            return false;
        }

        if (!ClientHostRecords.TryGetValue(service, out HostHandshakeRecord? record))
        {
            reason = "client-host-handshake-missing";
            return false;
        }

        if (!ReferenceEquals(record.Transport, currentTransport))
        {
            reason = "client-transport-changed";
            return false;
        }

        if (record.HostNetId != currentHostNetId)
        {
            reason = $"client-host-netid-mismatch: recorded={record.HostNetId}, current={currentHostNetId}";
            return false;
        }

        hostNetId = record.HostNetId;
        hostVersion = ClonePeerVersionInfo(record.HostVersion);
        reason = "ok";
        return true;
    }

    internal static void OnMessageTypesInitialized()
    {
        if (TryGetSnapshot(out var snap, out var err))
        {
            Log.Info($"[NeowRerollMod] message-table: ready count={snap!.MessageCount}, " +
                     $"protocolId={snap.ProtocolMessageId}, optionChosenId={snap.OptionIndexChosenMessageId}, " +
                     $"joinRequestId={snap.JoinRequestMessageId}, joinResponseId={snap.JoinResponseMessageId}, " +
                     $"initialGameInfoId={snap.InitialGameInfoMessageId}, gameMvid={snap.GameDllMvid}, " +
                     $"marker={snap.LobbyMarker}");
        }
        else
        {
            Log.Warn($"[NeowRerollMod] message-table: unavailable ({err})");
        }
    }

    internal static bool TryGetSnapshot(out CompatibilitySnapshot? snapshot, out string? error)
    {
        snapshot = null;
        error = null;

        if (!_mpPatchesInstalled)
        {
            error = _mpInitError ?? "mp-patches-not-installed";
            return false;
        }

        if (_frozenConfig is null || !_frozenConfig.IsValid)
        {
            error = _frozenConfig?.ValidationError ?? "mp-config-not-frozen";
            return false;
        }

        // Never force MessageTypes.Initialize(); only inspect after game initialization completes.
        object? cacheObj = TryGetMessageTypesCache();
        if (cacheObj is null)
        {
            error = "message-table-not-initialized";
            return false;
        }

        if (ReferenceEquals(cacheObj, _cachedTableInstance))
        {
            snapshot = _cachedSnapshot;
            error = _cachedSnapshotError;
            return snapshot is not null;
        }

        _cachedTableInstance = cacheObj;
        _cachedSnapshot = null;
        _cachedSnapshotError = null;
        _tableLoggedForCache = false;

        try
        {
            int count = MessageTypes.Count;
            if (count <= 0 || count > 256)
            {
                _cachedSnapshotError = $"message-table-out-of-range: count={count} (must be 1..256).";
                LogTableFailureOnce(_cachedSnapshotError);
                error = _cachedSnapshotError;
                return false;
            }

            int protocolId = MessageTypes.TypeToId<NeowRerollProtocolMessageV1>();
            int optionId = MessageTypes.TypeToId<OptionIndexChosenMessage>();
            int joinReqId = MessageTypes.TypeToId<ClientLobbyJoinRequestMessage>();
            int joinRespId = MessageTypes.TypeToId<ClientLobbyJoinResponseMessage>();
            int initialInfoId = MessageTypes.TypeToId<InitialGameInfoMessage>();

            var seenTypes = new HashSet<Type>();
            var seenIdentities = new HashSet<string>(StringComparer.Ordinal);
            Assembly modAssembly = typeof(ModEntry).Assembly;
            int modMessageTypesCount = 0;

            byte[] wireMapHash;
            using (var ms = new MemoryStream())
            using (var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(count);
                for (int id = 0; id < count; id++)
                {
                    if (!MessageTypes.TryGetMessageType(id, out Type? type) || type is null)
                    {
                        _cachedSnapshotError = $"message-table-gap: id={id} did not resolve.";
                        LogTableFailureOnce(_cachedSnapshotError);
                        error = _cachedSnapshotError;
                        return false;
                    }

                    if (!seenTypes.Add(type))
                    {
                        _cachedSnapshotError = $"message-table-duplicate-type: {type.FullName}";
                        LogTableFailureOnce(_cachedSnapshotError);
                        error = _cachedSnapshotError;
                        return false;
                    }

                    string fullName = type.FullName ?? type.Name;
                    string asmFullName = type.Assembly.FullName ?? string.Empty;
                    string asmMvid = type.Module.ModuleVersionId.ToString("D");
                    string identity = $"{fullName}|{asmFullName}|{asmMvid}";
                    if (!seenIdentities.Add(identity))
                    {
                        _cachedSnapshotError = $"message-table-duplicate-identity: {identity}";
                        LogTableFailureOnce(_cachedSnapshotError);
                        error = _cachedSnapshotError;
                        return false;
                    }

                    if (type.Assembly == modAssembly)
                    {
                        modMessageTypesCount++;
                    }

                    writer.Write(id);
                    writer.Write(fullName);
                    writer.Write(asmFullName);
                    writer.Write(asmMvid);
                }

                writer.Flush();
                wireMapHash = SHA256.HashData(ms.ToArray());
            }

            if (modMessageTypesCount != 1)
            {
                _cachedSnapshotError = $"mod-message-type-count-invalid: expected 1, found {modMessageTypesCount}.";
                LogTableFailureOnce(_cachedSnapshotError);
                error = _cachedSnapshotError;
                return false;
            }

            if (!MessageTypes.TryGetMessageType(protocolId, out Type? protoRoundTrip) ||
                protoRoundTrip != typeof(NeowRerollProtocolMessageV1))
            {
                _cachedSnapshotError = $"protocol-id-roundtrip-failed: id={protocolId}.";
                LogTableFailureOnce(_cachedSnapshotError);
                error = _cachedSnapshotError;
                return false;
            }

            if (!MessageTypes.TryGetMessageType(optionId, out Type? optRoundTrip) ||
                optRoundTrip != typeof(OptionIndexChosenMessage))
            {
                _cachedSnapshotError = $"option-chosen-id-roundtrip-failed: id={optionId}.";
                LogTableFailureOnce(_cachedSnapshotError);
                error = _cachedSnapshotError;
                return false;
            }

            if (!MessageTypes.TryGetMessageType(joinReqId, out Type? joinRoundTrip) ||
                joinRoundTrip != typeof(ClientLobbyJoinRequestMessage))
            {
                _cachedSnapshotError = $"join-request-id-roundtrip-failed: id={joinReqId}.";
                LogTableFailureOnce(_cachedSnapshotError);
                error = _cachedSnapshotError;
                return false;
            }

            if (!MessageTypes.TryGetMessageType(joinRespId, out Type? joinRespRoundTrip) ||
                joinRespRoundTrip != typeof(ClientLobbyJoinResponseMessage))
            {
                _cachedSnapshotError = $"join-response-id-roundtrip-failed: id={joinRespId}.";
                LogTableFailureOnce(_cachedSnapshotError);
                error = _cachedSnapshotError;
                return false;
            }

            if (!MessageTypes.TryGetMessageType(initialInfoId, out Type? initialInfoRoundTrip) ||
                initialInfoRoundTrip != typeof(InitialGameInfoMessage))
            {
                _cachedSnapshotError = $"initial-game-info-id-roundtrip-failed: id={initialInfoId}.";
                LogTableFailureOnce(_cachedSnapshotError);
                error = _cachedSnapshotError;
                return false;
            }

            string gameDllMvid = typeof(MessageTypes).Module.ModuleVersionId.ToString("D");
            if (!TryComputeAssemblySha256(modAssembly, out byte[] modDllSha256, out string? hashError))
            {
                _cachedSnapshotError = hashError ?? "mod-dll-hash-failed";
                LogTableFailureOnce(_cachedSnapshotError);
                error = _cachedSnapshotError;
                return false;
            }

            string marker = ComputeLobbyMarker(
                NeowRerollProtocolMessageV1.ProtocolMajor,
                gameDllMvid,
                modDllSha256,
                _frozenConfig.ConfigDigest,
                wireMapHash);

            _cachedSnapshot = new CompatibilitySnapshot(
                count,
                protocolId,
                optionId,
                joinReqId,
                joinRespId,
                initialInfoId,
                gameDllMvid,
                modDllSha256,
                wireMapHash,
                marker);

            LogTableSuccessOnce(_cachedSnapshot);
            snapshot = _cachedSnapshot;
            return true;
        }
        catch (Exception ex)
        {
            _cachedSnapshotError = $"message-table-exception: {ex.GetType().Name}: {ex.Message}";
            LogTableFailureOnce(_cachedSnapshotError);
            error = _cachedSnapshotError;
            return false;
        }
    }

    internal static string GetLocalLobbyMarker()
    {
        return TryGetSnapshot(out var snapshot, out _)
            ? snapshot!.LobbyMarker
            : UnavailableMarker;
    }

    internal static void AugmentLocalPeerVersionInfo(ref PeerVersionInfo result)
    {
        string marker = GetLocalLobbyMarker();
        var copied = result.gameplayAffectingMods is null
            ? new List<string>(1)
            : new List<string>(result.gameplayAffectingMods.Count + 1);

        if (result.gameplayAffectingMods is not null)
        {
            foreach (string entry in result.gameplayAffectingMods)
            {
                if (!string.IsNullOrEmpty(entry) &&
                    !entry.StartsWith(MarkerPrefix, StringComparison.Ordinal))
                {
                    copied.Add(entry);
                }
            }
        }

        copied.Add(marker);
        result.gameplayAffectingMods = copied;
    }

    internal static bool ValidateLocalPeerVersionInfo(PeerVersionInfo local, out string reason) =>
        ValidateLocalPeerVersionInfo(local, out _, out reason);

    private static bool ValidateLocalPeerVersionInfo(
        PeerVersionInfo local,
        out CompatibilitySnapshot? snapshot,
        out string reason)
    {
        if (!TryGetSnapshot(out snapshot, out string? snapError) || snapshot is null)
        {
            reason = $"local-snapshot-unavailable:{snapError}";
            return false;
        }

        if (local.gameplayAffectingMods is null)
        {
            reason = "local-gameplay-mod-list-null";
            return false;
        }

        string? localMarker = null;
        int localMarkerCount = 0;
        foreach (string mod in local.gameplayAffectingMods)
        {
            if (mod is not null && mod.StartsWith(MarkerPrefix, StringComparison.Ordinal))
            {
                localMarkerCount++;
                localMarker = mod;
            }
        }

        if (localMarkerCount != 1 || string.IsNullOrEmpty(localMarker))
        {
            reason = $"local-marker-missing-or-duplicate: count={localMarkerCount}";
            return false;
        }

        if (string.Equals(localMarker, UnavailableMarker, StringComparison.Ordinal))
        {
            reason = "local-marker-unavailable";
            return false;
        }

        if (!string.Equals(localMarker, snapshot.LobbyMarker, StringComparison.Ordinal))
        {
            reason = $"local-marker-stale: cached='{localMarker}', current='{snapshot.LobbyMarker}'";
            return false;
        }

        reason = "ok";
        return true;
    }

    internal static bool ValidateRemotePeerVersionInfo(
        PeerVersionInfo local,
        PeerVersionInfo remote,
        out string reason) =>
        ValidateRemotePeerVersionInfo(local, remote, out _, out reason);

    internal static bool ValidateRemotePeerVersionInfo(
        PeerVersionInfo local,
        PeerVersionInfo remote,
        out PeerCompatibilityFailureKind failureKind,
        out string reason)
    {
        if (!ValidateLocalPeerVersionInfo(local, out CompatibilitySnapshot? snapshot, out string localReason))
        {
            failureKind = PeerCompatibilityFailureKind.ModMismatch;
            reason = localReason;
            return false;
        }

        return ValidateRemotePeerVersionInfoWithSnapshot(local, remote, snapshot!, out failureKind, out reason);
    }

    private static bool ValidateRemotePeerVersionInfoWithSnapshot(
        PeerVersionInfo local,
        PeerVersionInfo remote,
        CompatibilitySnapshot snapshot,
        out PeerCompatibilityFailureKind failureKind,
        out string reason)
    {
        if (remote.gameplayAffectingMods is null)
        {
            failureKind = PeerCompatibilityFailureKind.ModMismatch;
            reason = "remote-gameplay-mod-list-null";
            return false;
        }

        string? remoteMarker = null;
        int remoteMarkerCount = 0;
        foreach (string mod in remote.gameplayAffectingMods)
        {
            if (mod is not null && mod.StartsWith(MarkerPrefix, StringComparison.Ordinal))
            {
                remoteMarkerCount++;
                remoteMarker = mod;
            }
        }

        if (remoteMarkerCount != 1 || string.IsNullOrEmpty(remoteMarker))
        {
            failureKind = PeerCompatibilityFailureKind.ModMismatch;
            reason = $"remote-marker-missing-or-duplicate: count={remoteMarkerCount}";
            return false;
        }

        if (string.Equals(remoteMarker, UnavailableMarker, StringComparison.Ordinal))
        {
            failureKind = PeerCompatibilityFailureKind.ModMismatch;
            reason = "remote-marker-unavailable";
            return false;
        }

        if (!string.Equals(remoteMarker, snapshot.LobbyMarker, StringComparison.Ordinal))
        {
            failureKind = PeerCompatibilityFailureKind.ModMismatch;
            reason = $"remote-marker-mismatch: local='{snapshot.LobbyMarker}', remote='{remoteMarker}'";
            return false;
        }

        if (!string.Equals(local.version, remote.version, StringComparison.Ordinal))
        {
            failureKind = PeerCompatibilityFailureKind.ModMismatch;
            reason = $"game-version-mismatch: local='{local.version}', remote='{remote.version}'";
            return false;
        }

        if (local.idDatabaseHash != remote.idDatabaseHash)
        {
            failureKind = PeerCompatibilityFailureKind.ModMismatch;
            reason = $"model-db-hash-mismatch: local={local.idDatabaseHash}, remote={remote.idDatabaseHash}";
            return false;
        }

        var localSet = new HashSet<string>(local.gameplayAffectingMods!, StringComparer.Ordinal);
        var remoteSet = new HashSet<string>(remote.gameplayAffectingMods, StringComparer.Ordinal);
        if (!localSet.SetEquals(remoteSet))
        {
            failureKind = PeerCompatibilityFailureKind.ModMismatch;
            reason = "gameplay-mod-set-mismatch";
            return false;
        }

        if (local.branch != remote.branch)
        {
            failureKind = PeerCompatibilityFailureKind.VersionMismatch;
            reason = $"platform-branch-mismatch: local={local.branch}, remote={remote.branch}";
            return false;
        }

        failureKind = PeerCompatibilityFailureKind.None;
        reason = "ok";
        return true;
    }

    internal static bool ValidateLobbyRoster(StartRunLobby? lobby, out string reason)
    {
        if (lobby is null)
        {
            reason = "lobby-null";
            return false;
        }

        if (lobby.NetService is not { } netService)
        {
            reason = "net-service-null";
            return false;
        }

        if (!IsRealMultiplayerService(netService))
        {
            reason = $"non-multiplayer-service:{netService.Type}";
            return false;
        }

        if (!netService.IsConnected)
        {
            reason = "net-service-not-connected";
            return false;
        }

        if (lobby.GameMode != GameMode.Standard)
        {
            reason = $"non-standard-mode:{lobby.GameMode}";
            return false;
        }

        if (lobby.IsCustom)
        {
            reason = "custom-lobby-not-supported";
            return false;
        }

        if (lobby.Modifiers is null || lobby.Modifiers.Count != 0)
        {
            reason = $"modifiers-present:{lobby.Modifiers?.Count ?? -1}";
            return false;
        }

        if (lobby.Players is null || lobby.Players.Count < 2 || lobby.Players.Count > 4)
        {
            reason = $"invalid-player-count:{lobby.Players?.Count ?? -1}";
            return false;
        }

        PeerVersionInfo localVersion = netService.LocalVersion;
        if (!ValidateLocalPeerVersionInfo(localVersion, out CompatibilitySnapshot? snapshot, out string localReason))
        {
            reason = localReason;
            return false;
        }

        if (netService.Type == NetGameType.Host)
        {
            return ValidateLobbyRosterAsHost(lobby, netService, localVersion, snapshot!, out reason);
        }

        return ValidateLobbyRosterAsClient(lobby, netService, localVersion, snapshot!, out reason);
    }

    private static bool ValidateLobbyRosterAsHost(
        StartRunLobby lobby,
        INetGameService netService,
        PeerVersionInfo localVersion,
        CompatibilitySnapshot snapshot,
        out string reason)
    {
        if (netService is not INetHostGameService hostService)
        {
            reason = "host-service-interface-missing";
            return false;
        }

        if (!TryGetLocalNetId(hostService, out ulong localNetId))
        {
            reason = "host-local-netid-unavailable";
            return false;
        }

        bool localIsModded = localVersion.IsModded();
        var seenIds = new HashSet<ulong>();
        var seenSlots = new HashSet<int>();
        bool sawLocal = false;

        foreach (StartRunLobbyPlayer player in lobby.Players)
        {
            if (player.id == 0UL || !seenIds.Add(player.id))
            {
                reason = $"invalid-or-duplicate-player-id:{player.id}";
                return false;
            }

            if (player.slotId < 0 || player.slotId > 3 || !seenSlots.Add(player.slotId))
            {
                reason = $"invalid-or-duplicate-slot:{player.slotId}";
                return false;
            }

            if (player.id == localNetId)
            {
                sawLocal = true;
                if (player.isModded != localIsModded)
                {
                    reason = $"local-host-ismodded-mismatch: row={player.isModded}, local={localIsModded}";
                    return false;
                }
                continue;
            }

            PeerVersionInfo? remoteVersion = hostService.GetVersionInfoForPeer(player.id);
            if (!remoteVersion.HasValue)
            {
                reason = $"peer-{player.id}-version-missing";
                return false;
            }

            if (!ValidateRemotePeerVersionInfoWithSnapshot(
                    localVersion, remoteVersion.Value, snapshot, out _, out string peerReason))
            {
                reason = $"peer-{player.id}-incompatible:{peerReason}";
                return false;
            }

            bool remoteIsModded = remoteVersion.Value.IsModded();
            if (player.isModded != remoteIsModded)
            {
                reason = $"peer-{player.id}-ismodded-mismatch: row={player.isModded}, remote={remoteIsModded}";
                return false;
            }
        }

        if (!sawLocal)
        {
            reason = $"local-netid-not-in-lobby:{localNetId}";
            return false;
        }

        reason = "ok";
        return true;
    }

    private static bool ValidateLobbyRosterAsClient(
        StartRunLobby lobby,
        INetGameService netService,
        PeerVersionInfo localVersion,
        CompatibilitySnapshot snapshot,
        out string reason)
    {
        if (!TryGetClientHostHandshake(netService, out ulong hostNetId, out PeerVersionInfo hostVersion, out string hostRecordReason))
        {
            reason = hostRecordReason;
            return false;
        }

        if (!TryGetLocalNetId(netService, out ulong localNetId))
        {
            reason = "client-local-netid-unavailable";
            return false;
        }

        if (hostNetId == localNetId)
        {
            reason = $"client-host-netid-equals-local:{localNetId}";
            return false;
        }

        if (!ValidateRemotePeerVersionInfoWithSnapshot(
                localVersion, hostVersion, snapshot, out _, out string hostCompatReason))
        {
            reason = $"host-{hostNetId}-incompatible:{hostCompatReason}";
            return false;
        }

        bool localIsModded = localVersion.IsModded();
        bool hostIsModded = hostVersion.IsModded();
        var seenIds = new HashSet<ulong>();
        var seenSlots = new HashSet<int>();
        bool sawLocal = false;
        bool sawHost = false;

        foreach (StartRunLobbyPlayer player in lobby.Players)
        {
            if (player.id == 0UL || !seenIds.Add(player.id))
            {
                reason = $"invalid-or-duplicate-player-id:{player.id}";
                return false;
            }

            if (player.slotId < 0 || player.slotId > 3 || !seenSlots.Add(player.slotId))
            {
                reason = $"invalid-or-duplicate-slot:{player.slotId}";
                return false;
            }

            if (player.id == localNetId)
            {
                sawLocal = true;
                if (player.isModded != localIsModded)
                {
                    reason = $"local-client-ismodded-mismatch: row={player.isModded}, local={localIsModded}";
                    return false;
                }
            }
            else if (player.id == hostNetId)
            {
                sawHost = true;
                if (player.isModded != hostIsModded)
                {
                    reason = $"host-{hostNetId}-ismodded-mismatch: row={player.isModded}, host={hostIsModded}";
                    return false;
                }
            }
            else if (!player.isModded)
            {
                reason = $"peer-{player.id}-unmodded-in-lobby";
                return false;
            }
        }

        if (!sawLocal)
        {
            reason = $"local-netid-not-in-lobby:{localNetId}";
            return false;
        }

        if (!sawHost)
        {
            reason = $"host-netid-not-in-lobby:{hostNetId}";
            return false;
        }

        reason = "ok";
        return true;
    }

    internal static bool ValidatePlayersMatchLobby(
        StartRunLobby? lobby,
        IReadOnlyList<Player>? players,
        out string reason)
    {
        if (lobby is null)
        {
            reason = "lobby-null";
            return false;
        }

        if (players is null)
        {
            reason = "players-null";
            return false;
        }

        if (players.Count != lobby.Players.Count)
        {
            reason = $"roster-count-mismatch: lobby={lobby.Players.Count}, players={players.Count}";
            return false;
        }

        var lobbyIds = new HashSet<ulong>();
        foreach (StartRunLobbyPlayer lp in lobby.Players)
        {
            if (lp.id == 0UL || !lobbyIds.Add(lp.id))
            {
                reason = $"invalid-or-duplicate-lobby-player-id:{lp.id}";
                return false;
            }
        }

        var playerIds = new HashSet<ulong>();
        foreach (Player p in players)
        {
            if (p is null)
            {
                reason = "player-element-null";
                return false;
            }

            if (p.NetId == 0UL || !playerIds.Add(p.NetId) || !lobbyIds.Contains(p.NetId))
            {
                reason = $"player-netid-mismatch-or-duplicate:{p.NetId}";
                return false;
            }
        }

        if (playerIds.Count != lobbyIds.Count)
        {
            reason = $"player-netid-set-mismatch: lobby={lobbyIds.Count}, players={playerIds.Count}";
            return false;
        }

        reason = "ok";
        return true;
    }

    internal static bool ValidateRunSetupRoster(StartRunLobby? lobby, RunState? state, out string reason)
    {
        if (state is null)
        {
            reason = "run-state-null";
            return false;
        }

        if (state.GameMode != GameMode.Standard)
        {
            reason = $"state-non-standard-mode:{state.GameMode}";
            return false;
        }

        if (state.IsCustomGame)
        {
            reason = "state-custom-game-not-supported";
            return false;
        }

        if (state.Modifiers is null || state.Modifiers.Count != 0)
        {
            reason = $"state-modifiers-present:{state.Modifiers?.Count ?? -1}";
            return false;
        }

        if (!ValidateLobbyRoster(lobby, out reason))
            return false;

        return ValidatePlayersMatchLobby(lobby, state.Players, out reason);
    }

    private static PeerVersionInfo ClonePeerVersionInfo(PeerVersionInfo source)
    {
        return new PeerVersionInfo
        {
            version = source.version,
            branch = source.branch,
            idDatabaseHash = source.idDatabaseHash,
            gameplayAffectingMods = source.gameplayAffectingMods is null
                ? null
                : new List<string>(source.gameplayAffectingMods),
            otherMods = source.otherMods is null
                ? null
                : new List<string>(source.otherMods)
        };
    }

    private static bool TryGetLocalNetId(INetGameService netService, out ulong localNetId)
    {
        localNetId = 0UL;
        try
        {
            localNetId = netService.NetId;
            return localNetId != 0UL;
        }
        catch (InvalidOperationException)
        {
            localNetId = 0UL;
            return false;
        }
    }

    internal static string ComputeLobbyMarker(
        byte wireMajor,
        string gameDllMvid,
        byte[] modDllSha256,
        byte[] configDigest,
        byte[] wireMapHash)
    {
        if (modDllSha256.Length != 32 || configDigest.Length != 32 || wireMapHash.Length != 32)
            throw new ArgumentException("All lobby marker component hashes must be 32 bytes.");

        using var ms = new MemoryStream();
        using (var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("NeowRerollLobby/v1");
            writer.Write((int)wireMajor);
            writer.Write(gameDllMvid);
            writer.Write(modDllSha256);
            writer.Write(configDigest);
            writer.Write(wireMapHash);
        }

        return MarkerPrefix + Convert.ToHexString(SHA256.HashData(ms.ToArray()));
    }

    private static object? TryGetMessageTypesCache()
    {
        if (MessageTypesCacheField is not null)
        {
            return MessageTypesCacheField.GetValue(null);
        }

        // Fallback if reflection field lookup somehow failed: probe Count safely.
        try
        {
            _ = MessageTypes.Count;
            return new object();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static bool TryComputeAssemblySha256(Assembly assembly, out byte[] hash, out string? error)
    {
        hash = Array.Empty<byte>();
        error = null;
        try
        {
            string location = assembly.Location;
            if (string.IsNullOrWhiteSpace(location) || !File.Exists(location))
            {
                error = "mod-assembly-location-unavailable";
                return false;
            }

            using FileStream stream = File.OpenRead(location);
            hash = SHA256.HashData(stream);
            return hash.Length == 32;
        }
        catch (Exception ex)
        {
            error = $"mod-assembly-hash-error:{ex.GetType().Name}:{ex.Message}";
            return false;
        }
    }

    private static void LogTableSuccessOnce(CompatibilitySnapshot snap)
    {
        if (_tableLoggedForCache) return;
        _tableLoggedForCache = true;
        Log.Info($"[NeowRerollMod] message-table: count={snap.MessageCount}, " +
                 $"protocolId={snap.ProtocolMessageId}, optionChosenId={snap.OptionIndexChosenMessageId}, " +
                 $"joinRequestId={snap.JoinRequestMessageId}, joinResponseId={snap.JoinResponseMessageId}, " +
                 $"initialGameInfoId={snap.InitialGameInfoMessageId}, gameMvid={snap.GameDllMvid}, " +
                 $"modSha256={Convert.ToHexString(snap.ModDllSha256)}, " +
                 $"wireMapHash={Convert.ToHexString(snap.WireMapHash)}, marker={snap.LobbyMarker}");
    }

    private static void LogTableFailureOnce(string reason)
    {
        if (_tableLoggedForCache) return;
        _tableLoggedForCache = true;
        Log.Error($"[NeowRerollMod] message-table: validation-failed ({reason}); advertising {UnavailableMarker}.");
    }
}
