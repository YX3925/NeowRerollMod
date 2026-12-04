using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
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
using MegaCrit.Sts2.Core.Runs;

namespace NeowRerollDraft;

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

    private static readonly FieldInfo? MessageTypesCacheField =
        AccessTools.DeclaredField(typeof(MessageTypes), "_cache");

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

    internal static bool ValidateRemotePeerVersionInfo(
        PeerVersionInfo local,
        PeerVersionInfo remote,
        out string reason)
    {
        if (!TryGetSnapshot(out var snapshot, out var snapError))
        {
            reason = $"local-mp-unavailable:{snapError}";
            return false;
        }

        if (!string.Equals(local.version, remote.version, StringComparison.Ordinal))
        {
            reason = $"game-version-mismatch: local='{local.version}', remote='{remote.version}'";
            return false;
        }

        if (local.branch != remote.branch)
        {
            reason = $"platform-branch-mismatch: local={local.branch}, remote={remote.branch}";
            return false;
        }

        if (local.idDatabaseHash != remote.idDatabaseHash)
        {
            reason = $"model-db-hash-mismatch: local={local.idDatabaseHash}, remote={remote.idDatabaseHash}";
            return false;
        }

        if (remote.gameplayAffectingMods is null || local.gameplayAffectingMods is null)
        {
            reason = "gameplay-mod-list-null";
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
            reason = $"protocol-marker-missing-or-duplicate: count={remoteMarkerCount}";
            return false;
        }

        if (string.Equals(remoteMarker, UnavailableMarker, StringComparison.Ordinal))
        {
            reason = "remote-protocol-marker-unavailable";
            return false;
        }

        if (!string.Equals(remoteMarker, snapshot!.LobbyMarker, StringComparison.Ordinal))
        {
            reason = $"protocol-marker-mismatch: local='{snapshot.LobbyMarker}', remote='{remoteMarker}'";
            return false;
        }

        var localSet = new HashSet<string>(local.gameplayAffectingMods, StringComparer.Ordinal);
        var remoteSet = new HashSet<string>(remote.gameplayAffectingMods, StringComparer.Ordinal);
        if (!localSet.SetEquals(remoteSet))
        {
            reason = "gameplay-mod-set-mismatch";
            return false;
        }

        reason = "ok";
        return true;
    }

    internal static bool ValidateLobbyRoster(StartRunLobby lobby, out string reason)
    {
        if (lobby is null)
        {
            reason = "lobby-null";
            return false;
        }

        if (lobby.GameMode != GameMode.Standard)
        {
            reason = $"non-standard-mode:{lobby.GameMode}";
            return false;
        }

        if (lobby.Modifiers.Count != 0)
        {
            reason = $"modifiers-present:{lobby.Modifiers.Count}";
            return false;
        }

        if (lobby.Players.Count < 2)
        {
            reason = $"insufficient-players:{lobby.Players.Count}";
            return false;
        }

        if (!TryGetSnapshot(out _, out string? snapErr))
        {
            reason = $"local-snapshot-unavailable:{snapErr}";
            return false;
        }

        PeerVersionInfo local = PeerVersionInfo.LocalDefault();
        var seenIds = new HashSet<ulong>();
        var seenSlots = new HashSet<int>();
        ulong localNetId = lobby.NetService.IsConnected ? lobby.NetService.NetId : 0UL;
        bool sawLocal = false;

        foreach (StartRunLobbyPlayer player in lobby.Players)
        {
            if (player.id == 0UL || !seenIds.Add(player.id))
            {
                reason = $"invalid-or-duplicate-player-id:{player.id}";
                return false;
            }

            if (player.slotId < 0 || !seenSlots.Add(player.slotId))
            {
                reason = $"invalid-or-duplicate-slot:{player.slotId}";
                return false;
            }

            if (player.id == localNetId)
                sawLocal = true;

            if (!ValidateRemotePeerVersionInfo(local, player.versionInfo, out string peerReason))
            {
                reason = $"peer-{player.id}-incompatible:{peerReason}";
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

    internal static bool ValidateRunSetupRoster(StartRunLobby lobby, RunState state, out string reason)
    {
        if (state is null)
        {
            reason = "run-state-null";
            return false;
        }

        if (state.Modifiers.Count != 0)
        {
            reason = $"state-modifiers-present:{state.Modifiers.Count}";
            return false;
        }

        if (!ValidateLobbyRoster(lobby, out reason))
            return false;

        if (state.Players.Count != lobby.Players.Count)
        {
            reason = $"roster-count-mismatch: lobby={lobby.Players.Count}, state={state.Players.Count}";
            return false;
        }

        var lobbyIds = new HashSet<ulong>();
        foreach (StartRunLobbyPlayer lp in lobby.Players)
            lobbyIds.Add(lp.id);

        var stateIds = new HashSet<ulong>();
        foreach (Player sp in state.Players)
        {
            if (!stateIds.Add(sp.NetId) || !lobbyIds.Contains(sp.NetId))
            {
                reason = $"state-player-not-in-lobby:{sp.NetId}";
                return false;
            }
        }

        reason = "ok";
        return true;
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
