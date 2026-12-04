using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Runs;

namespace NeowRerollDraft;

// Mod-defined encoding, not a claim about the native packet format.
public static class RerollDeterminism
{
    public static ulong DeriveSeed(Neow model, string eventVisitKey, ulong generation,
        string seedDomain, int algorithmVersion)
    {
        if (model.Owner is null || string.IsNullOrWhiteSpace(eventVisitKey) ||
            string.IsNullOrWhiteSpace(seedDomain) || algorithmVersion <= 0)
            throw new ArgumentException("Missing deterministic seed input.");

        return DeriveSeedForSlot(
            model.Owner.RunState.Rng.Seed,
            model.Owner.RunState.GetPlayerSlotIndex(model.Owner),
            model.Id.Entry,
            eventVisitKey,
            generation,
            seedDomain,
            algorithmVersion);
    }

    public static ulong DeriveSeedForSlot(
        ulong runSeed,
        int playerSlot,
        string eventIdEntry,
        string eventVisitKey,
        ulong generation,
        string seedDomain,
        int algorithmVersion)
    {
        if (string.IsNullOrEmpty(eventIdEntry) || string.IsNullOrWhiteSpace(eventVisitKey) ||
            string.IsNullOrEmpty(seedDomain) || algorithmVersion <= 0 || playerSlot < 0)
            throw new ArgumentException("Missing deterministic seed input.");

        using var bytes = new MemoryStream();
        using (var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true))
        {
            // Fixed order. BinaryWriter integers are little-endian; strings are length-prefixed UTF-8.
            writer.Write(seedDomain);
            writer.Write(algorithmVersion);
            writer.Write(eventVisitKey);
            writer.Write(runSeed);
            writer.Write(playerSlot);
            writer.Write(eventIdEntry);
            writer.Write(generation);
        }
        byte[] digest = SHA256.HashData(bytes.ToArray());
        return BinaryPrimitives.ReadUInt64LittleEndian(digest);
    }

    public static byte[] OptionDigestBytes(ulong generation, ulong seed, IReadOnlyList<EventOption> options)
    {
        using var bytes = new MemoryStream();
        using (var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(generation);
            writer.Write(seed);
            writer.Write(options.Count);
            for (int i = 0; i < options.Count; i++)
            {
                writer.Write(options[i].TextKey);
                writer.Write(options[i].Relic?.Id.Entry
                    ?? throw new InvalidOperationException("Expected a native relic option."));
            }
        }
        return SHA256.HashData(bytes.ToArray());
    }

    public static string OptionDigest(ulong generation, ulong seed, IReadOnlyList<EventOption> options)
    {
        return Convert.ToHexString(OptionDigestBytes(generation, seed, options));
    }

    public static string FormatMultiplayerEventVisitKey(RunLocation location, string eventIdEntry)
    {
        if (string.IsNullOrEmpty(eventIdEntry))
            throw new ArgumentException("Event ID entry must be non-empty.", nameof(eventIdEntry));

        string act = location.mapLocation.actIndex.ToString(CultureInfo.InvariantCulture);
        string coord = location.mapLocation.coord is { } c
            ? $"{c.col.ToString(CultureInfo.InvariantCulture)},{c.row.ToString(CultureInfo.InvariantCulture)}"
            : "~";
        string room = location.roomId is { } r
            ? r.ToString(CultureInfo.InvariantCulture)
            : "~";

        return $"neow-mp-v1|act={act}|coord={coord}|room={room}|event={eventIdEntry}";
    }

    public static byte[] ComputeConfigDigest(
        string seedDomain,
        int algorithmVersion,
        ulong? maxRerolls,
        bool allowModifierRuns,
        bool allowDebugOverride,
        int handshakeTimeoutMs,
        int transactionTimeoutMs)
    {
        if (string.IsNullOrEmpty(seedDomain))
            throw new ArgumentException("Seed domain must be non-empty.", nameof(seedDomain));
        if (allowModifierRuns || allowDebugOverride)
            throw new ArgumentException("Modifier and debug override rules must remain false.");
        if (handshakeTimeoutMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(handshakeTimeoutMs), "Handshake timeout must be positive.");
        if (transactionTimeoutMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(transactionTimeoutMs), "Transaction timeout must be positive.");

        using var bytes = new MemoryStream();
        using (var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("NeowRerollConfig/v1");
            writer.Write(seedDomain); // Exact Ordinal original string; no trim/case-fold
            writer.Write(algorithmVersion);
            writer.Write(maxRerolls.HasValue);
            if (maxRerolls.HasValue)
                writer.Write(maxRerolls.Value);
            writer.Write(allowModifierRuns);
            writer.Write(allowDebugOverride);
            writer.Write(handshakeTimeoutMs);
            writer.Write(transactionTimeoutMs);
        }
        return SHA256.HashData(bytes.ToArray());
    }

    public static byte[] ComputeVisitBaselineDigest(
        byte[] configDigest,
        string eventVisitKey,
        ulong runSeed,
        IReadOnlyList<(int SlotIndex, ulong NetId, byte[] BaselineDigest)> sortedRosterBaselines)
    {
        if (configDigest is null || configDigest.Length != 32)
            throw new ArgumentException("Config digest must be 32 bytes.", nameof(configDigest));
        if (string.IsNullOrEmpty(eventVisitKey))
            throw new ArgumentException("Event visit key must be non-empty.", nameof(eventVisitKey));
        if (sortedRosterBaselines is null || sortedRosterBaselines.Count == 0)
            throw new ArgumentException("Roster baselines must be non-empty.", nameof(sortedRosterBaselines));

        using var bytes = new MemoryStream();
        using (var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("NeowVisit/v1");
            writer.Write(configDigest);
            writer.Write(eventVisitKey);
            writer.Write(runSeed);
            writer.Write(sortedRosterBaselines.Count);

            int previousSlot = -1;
            var seenNetIds = new HashSet<ulong>();
            for (int i = 0; i < sortedRosterBaselines.Count; i++)
            {
                var entry = sortedRosterBaselines[i];
                if (entry.SlotIndex <= previousSlot)
                    throw new ArgumentException("Roster baselines must be strictly ascending by native slot.");
                if (!seenNetIds.Add(entry.NetId))
                    throw new ArgumentException($"Duplicate player NetId {entry.NetId} in baseline digest.");
                if (entry.BaselineDigest is null || entry.BaselineDigest.Length != 32)
                    throw new ArgumentException("Per-player baseline digest must be 32 bytes.");

                previousSlot = entry.SlotIndex;
                writer.Write(entry.SlotIndex);
                writer.Write(entry.NetId);
                writer.Write(entry.BaselineDigest);
            }
        }
        return SHA256.HashData(bytes.ToArray());
    }

    public static bool DigestsEqual(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) =>
        a.Length == 32 && b.Length == 32 && a.SequenceEqual(b);
}
