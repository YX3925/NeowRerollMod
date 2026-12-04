using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Models.Events;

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

        using var bytes = new MemoryStream();
        using (var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true))
        {
            // Fixed order. BinaryWriter integers are little-endian; strings are length-prefixed UTF-8.
            writer.Write(seedDomain);
            writer.Write(algorithmVersion);
            writer.Write(eventVisitKey);
            writer.Write(model.Owner.RunState.Rng.Seed);
            writer.Write(model.Owner.RunState.GetPlayerSlotIndex(model.Owner));
            writer.Write(model.Id.Entry);
            writer.Write(generation);
        }
        byte[] digest = SHA256.HashData(bytes.ToArray());
        return BinaryPrimitives.ReadUInt64LittleEndian(digest);
    }

    public static string OptionDigest(ulong generation, ulong seed, IReadOnlyList<EventOption> options)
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
        return Convert.ToHexString(SHA256.HashData(bytes.ToArray()));
    }
}
