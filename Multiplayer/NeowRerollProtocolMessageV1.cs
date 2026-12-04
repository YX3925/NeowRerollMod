using System;
using System.Buffers.Binary;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Runs;

namespace NeowRerollDraft;

public enum NeowWireKind : byte
{
    VisitOpen = 1,
    VisitAck = 2,
    VisitReady = 3,
    Request = 4,
    Prepare = 5,
    DigestAck = 6,
    Commit = 7,
    AppliedAck = 8,
    Resume = 9,
    Fault = 10
}

public enum NeowWireReason : byte
{
    None = 0,
    Incompatible = 1,
    BaselineMismatch = 2,
    CandidateMismatch = 3,
    InvalidPhase = 4,
    NativeFailure = 5,
    Timeout = 6,
    PeerLost = 7
}

// Single public concrete INetMessage subtype in this assembly, discovered automatically by MessageTypes.Initialize().
public struct NeowRerollProtocolMessageV1 : INetMessage, IRunLocationTargetedMessage
{
    public const uint Magic = 0x3157524E; // "NRW1" little-endian
    public const byte ProtocolMajor = 1;
    public const int DigestLength = 32;

    // NetMessageBus header: 1-byte type ID + 8-byte senderId = 9 bytes.
    // Payload before RunLocation: 4 (Magic) + 1 (Major) + 1 (Kind) + 1 (Reason) + 6 * 8 (ulongs) + 32 (Digest) = 87 bytes.
    // RunLocation: 1 (hasRoom) + [4 roomId] + 4 (actIndex) + 1 (hasCoord) + [16 coord] = 6..26 bits => total 97..100 bytes.
    internal const int BusHeaderBytes = 9;
    internal const int FixedPayloadBytes = 87;
    internal const int MinimumPacketBytes = 97;
    internal const int MaximumPacketBytes = 100;

    public NeowWireKind Kind;
    public NeowWireReason Reason;
    public ulong Epoch;
    public ulong OwnerNetId;
    public ulong RequestId;
    public ulong HostTxnId;
    public ulong BaseGeneration;
    public ulong RngSeed;
    public byte[] Digest;
    public RunLocation TargetLocation;

    public bool WireValid { get; private set; }
    public RunLocation Location => TargetLocation;
    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public bool ShouldBuffer => true;
    public LogLevel LogLevel => LogLevel.VeryDebug;

    public void Serialize(PacketWriter writer)
    {
        if (Digest is null || Digest.Length != DigestLength)
            throw new ArgumentException("Neow protocol digest must be 32 bytes.");

        writer.WriteUInt(Magic);
        writer.WriteByte(ProtocolMajor);
        writer.WriteByte((byte)Kind);
        writer.WriteByte((byte)Reason);
        writer.WriteULong(Epoch);
        writer.WriteULong(OwnerNetId);
        writer.WriteULong(RequestId);
        writer.WriteULong(HostTxnId);
        writer.WriteULong(BaseGeneration);
        writer.WriteULong(RngSeed);
        writer.WriteBytes(Digest, DigestLength);
        writer.Write(TargetLocation);
    }

    public void Deserialize(PacketReader reader)
    {
        this = default;
        const int minimumPayloadBits = (FixedPayloadBytes * 8) + 6;
        if (reader.Buffer is null || (reader.Buffer.Length * 8) - reader.BitPosition < minimumPayloadBits)
            return;

        uint magic = reader.ReadUInt();
        byte protocol = reader.ReadByte();
        Kind = (NeowWireKind)reader.ReadByte();
        Reason = (NeowWireReason)reader.ReadByte();
        Epoch = reader.ReadULong();
        OwnerNetId = reader.ReadULong();
        RequestId = reader.ReadULong();
        HostTxnId = reader.ReadULong();
        BaseGeneration = reader.ReadULong();
        RngSeed = reader.ReadULong();
        Digest = new byte[DigestLength];
        reader.ReadBytes(Digest, DigestLength);

        // Bounds-check variable-width RunLocation bit-by-bit before invoking native reader.Read<RunLocation>().
        int locationStartBit = reader.BitPosition;
        int totalBits = reader.Buffer.Length * 8;
        if (!TryValidateRunLocationBitBounds(reader.Buffer, locationStartBit, totalBits, out _, out _, out _, out _))
            return;

        // Read<RunLocation>() uses the native variable-width format. The ingress
        // guard and bit-bounds check above have already verified it will not overrun reader.Buffer.
        TargetLocation = reader.Read<RunLocation>();

        WireValid = magic == Magic &&
            protocol == ProtocolMajor &&
            Enum.IsDefined(Kind) &&
            Enum.IsDefined(Reason);
    }

    public override string ToString()
    {
        string digestPrefix = Digest is { Length: DigestLength }
            ? Convert.ToHexString(Digest, 0, 4)
            : "invalid";
        return $"NeowRerollProtocolMessageV1(kind={Kind}, reason={Reason}, epoch={Epoch:X16}, " +
               $"owner={OwnerNetId}, req={RequestId}, txn={HostTxnId}, baseGen={BaseGeneration}, " +
               $"loc={TargetLocation}, digest={digestPrefix}..)";
    }

    internal static byte[] ZeroDigest() => new byte[DigestLength];

    internal static byte[] CloneDigest(byte[] digest)
    {
        if (digest is null || digest.Length != DigestLength)
            throw new ArgumentException("Digest must be 32 bytes.", nameof(digest));
        var copy = new byte[DigestLength];
        Buffer.BlockCopy(digest, 0, copy, 0, DigestLength);
        return copy;
    }

    internal static bool ValidateLocationRoundTrip(RunLocation location, out string? error)
    {
        error = null;
        try
        {
            var writer = new PacketWriter { WarnOnGrow = false };
            writer.Write(location);
            int expectedBits = 6 + (location.roomId.HasValue ? 4 : 0) + (location.mapLocation.coord.HasValue ? 16 : 0);
            if (writer.BitPosition != expectedBits)
            {
                error = $"Unexpected RunLocation bit width: actual={writer.BitPosition}, expected={expectedBits}.";
                return false;
            }

            int byteLen = (writer.BitPosition + 7) / 8;
            var buffer = new byte[byteLen];
            Buffer.BlockCopy(writer.Buffer, 0, buffer, 0, byteLen);

            var reader = new PacketReader();
            reader.Reset(buffer);
            RunLocation decoded = reader.Read<RunLocation>();
            if (decoded != location)
            {
                error = $"RunLocation round-trip mismatch: original={location}, decoded={decoded}.";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = $"RunLocation round-trip threw {ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    // Strict ingress validator invoked before NetMessageBus.TryDeserializeMessage / BroadcastMessage.
    internal static bool TryInspectIngressPacket(
        byte[] packetBytes,
        out ulong embeddedSenderId,
        out NeowWireKind kind,
        out NeowWireReason reason,
        out string? error)
    {
        embeddedSenderId = 0;
        kind = default;
        reason = default;
        error = null;

        if (packetBytes is null || packetBytes.Length < MinimumPacketBytes || packetBytes.Length > MaximumPacketBytes)
        {
            error = $"Packet length {packetBytes?.Length ?? -1} outside allowed range [{MinimumPacketBytes}..{MaximumPacketBytes}].";
            return false;
        }

        var reader = new PacketReader();
        reader.Reset(packetBytes);

        // Header: 1-byte message ID + 8-byte embedded senderId
        _ = reader.ReadByte();
        embeddedSenderId = reader.ReadULong();

        // Fixed payload: 87 bytes (bit 72..768)
        uint magic = reader.ReadUInt();
        if (magic != Magic)
        {
            error = $"Invalid protocol magic 0x{magic:X8}.";
            return false;
        }

        byte major = reader.ReadByte();
        if (major != ProtocolMajor)
        {
            error = $"Unsupported protocol major {major}.";
            return false;
        }

        byte kindByte = reader.ReadByte();
        kind = (NeowWireKind)kindByte;
        if (!Enum.IsDefined(kind))
        {
            error = $"Undefined wire kind {kindByte}.";
            return false;
        }

        byte reasonByte = reader.ReadByte();
        reason = (NeowWireReason)reasonByte;
        if (!Enum.IsDefined(reason))
        {
            error = $"Undefined wire reason {reasonByte}.";
            return false;
        }

        // Skip 6 ulongs (48 bytes) + 32-byte digest => reader reaches bit 768 (byte 96)
        _ = reader.ReadULong(); // Epoch
        _ = reader.ReadULong(); // OwnerNetId
        _ = reader.ReadULong(); // RequestId
        _ = reader.ReadULong(); // HostTxnId
        _ = reader.ReadULong(); // BaseGeneration
        _ = reader.ReadULong(); // RngSeed
        var scratchDigest = new byte[DigestLength];
        reader.ReadBytes(scratchDigest, DigestLength);

        // Location starts at bit 768 (0-based byte 96, bit 0).
        // Validate bit budget BEFORE reading each optional field so truncated frames never throw IndexOutOfRangeException.
        int totalBits = packetBytes.Length * 8;
        int locationStartBit = reader.BitPosition;
        if (totalBits - locationStartBit < 6)
        {
            error = $"Truncated RunLocation prefix: remainingBits={totalBits - locationStartBit} (< 6).";
            return false;
        }

        bool hasRoom = reader.ReadBool();
        if (hasRoom)
        {
            // Need roomId (4) + actIndex (4) + hasCoord (1) = 9 remaining bits before reading across byte boundary.
            if (totalBits - reader.BitPosition < 9)
            {
                error = $"Truncated RunLocation with hasRoom=true: packetBytes={packetBytes.Length}, remainingBits={totalBits - reader.BitPosition} (< 9).";
                return false;
            }
            _ = reader.ReadInt(4);
        }

        if (totalBits - reader.BitPosition < 5)
        {
            error = $"Truncated RunLocation actIndex/hasCoord: remainingBits={totalBits - reader.BitPosition} (< 5).";
            return false;
        }

        _ = reader.ReadInt(4); // actIndex
        bool hasCoord = reader.ReadBool();

        int expectedBits = 768 + 6 + (hasRoom ? 4 : 0) + (hasCoord ? 16 : 0);
        int expectedBytes = (expectedBits + 7) / 8;
        if (packetBytes.Length != expectedBytes)
        {
            error = $"Exact packet byte length mismatch: actual={packetBytes.Length}, expected={expectedBytes} (hasRoom={hasRoom}, hasCoord={hasCoord}).";
            return false;
        }

        if (hasCoord)
        {
            if (totalBits - reader.BitPosition < 16)
            {
                error = $"Truncated RunLocation coord payload: remainingBits={totalBits - reader.BitPosition} (< 16).";
                return false;
            }
            _ = reader.ReadByte();
            _ = reader.ReadByte();
        }

        if (reader.BitPosition != expectedBits)
        {
            error = $"Unexpected bit cursor after ingress inspection: actual={reader.BitPosition}, expected={expectedBits}.";
            return false;
        }

        return true;
    }

    // Read-only bit-bounded inspector for native OptionIndexChosenMessage (Host pre-relay pre-check).
    internal static bool TryInspectOptionIndexChosenPacket(
        byte[] packetBytes,
        out ulong embeddedSenderId,
        out OptionIndexType optionType,
        out uint optionIndex,
        out RunLocation location,
        out string? error)
    {
        embeddedSenderId = 0;
        optionType = default;
        optionIndex = 0;
        location = default;
        error = null;

        if (packetBytes is null || packetBytes.Length < BusHeaderBytes)
        {
            error = $"OptionIndexChosenMessage shorter than bus header ({packetBytes?.Length ?? -1} < {BusHeaderBytes}).";
            return false;
        }

        int maxEnumVal = 0;
        foreach (int v in Enum.GetValues(typeof(OptionIndexType)))
        {
            if (v > maxEnumVal) maxEnumVal = v;
        }
        int enumBits = (int)Math.Ceiling(Math.Log2(maxEnumVal) + 1.0);
        int totalBits = packetBytes.Length * 8;
        int minBits = (BusHeaderBytes * 8) + enumBits + 4 + 6;
        if (totalBits < minBits)
        {
            error = $"Truncated OptionIndexChosenMessage: totalBits={totalBits} < minBits={minBits}.";
            return false;
        }

        var reader = new PacketReader();
        reader.Reset(packetBytes);
        _ = reader.ReadByte(); // message ID
        embeddedSenderId = reader.ReadULong();
        optionType = reader.ReadEnum<OptionIndexType>();
        optionIndex = reader.ReadUInt(4);

        if (!TryValidateRunLocationBitBounds(packetBytes, reader.BitPosition, totalBits, out _, out _, out _, out error))
            return false;

        location = reader.Read<RunLocation>();
        return true;
    }

    // Pure bit-level bounds check for native RunLocation at any bit offset without overrunning buffer.
    private static bool TryValidateRunLocationBitBounds(
        byte[] buffer,
        int startBit,
        int totalBits,
        out bool hasRoom,
        out bool hasCoord,
        out int expectedEndBit,
        out string? error)
    {
        hasRoom = false;
        hasCoord = false;
        expectedEndBit = startBit;
        error = null;

        if (startBit < 0 || totalBits - startBit < 6)
        {
            error = $"Truncated RunLocation prefix: remainingBits={totalBits - startBit} (< 6).";
            return false;
        }

        int cursor = startBit;
        hasRoom = ReadBit(buffer, cursor);
        cursor += 1;

        if (hasRoom)
        {
            if (totalBits - cursor < 9)
            {
                error = $"Truncated RunLocation with hasRoom=true: remainingBits={totalBits - cursor} (< 9).";
                return false;
            }
            cursor += 4; // roomId
        }

        if (totalBits - cursor < 5)
        {
            error = $"Truncated RunLocation actIndex/hasCoord: remainingBits={totalBits - cursor} (< 5).";
            return false;
        }

        cursor += 4; // actIndex
        hasCoord = ReadBit(buffer, cursor);
        cursor += 1;

        if (hasCoord)
        {
            if (totalBits - cursor < 16)
            {
                error = $"Truncated RunLocation with hasCoord=true: remainingBits={totalBits - cursor} (< 16).";
                return false;
            }
            cursor += 16; // col (8) + row (8)
        }

        expectedEndBit = cursor;
        return true;
    }

    private static bool ReadBit(byte[] buffer, int bitPosition)
    {
        int byteIndex = bitPosition >> 3;
        int bitOffset = bitPosition & 7;
        return ((buffer[byteIndex] >> bitOffset) & 1) != 0;
    }

    internal static bool IsAllowedFromClientToHost(NeowWireKind kind) =>
        kind is NeowWireKind.VisitAck
            or NeowWireKind.Request
            or NeowWireKind.DigestAck
            or NeowWireKind.AppliedAck
            or NeowWireKind.Fault;

    internal static bool IsAllowedFromHostToClient(NeowWireKind kind) =>
        kind is NeowWireKind.VisitOpen
            or NeowWireKind.VisitReady
            or NeowWireKind.Prepare
            or NeowWireKind.Commit
            or NeowWireKind.Resume
            or NeowWireKind.Fault;

    internal static bool TryReadBusHeader(byte[] packetBytes, out byte messageTypeId, out ulong embeddedSenderId)
    {
        if (packetBytes is null || packetBytes.Length < BusHeaderBytes)
        {
            messageTypeId = 0;
            embeddedSenderId = 0;
            return false;
        }

        messageTypeId = packetBytes[0];
        embeddedSenderId = BinaryPrimitives.ReadUInt64LittleEndian(packetBytes.AsSpan(1, 8));
        return true;
    }
}
