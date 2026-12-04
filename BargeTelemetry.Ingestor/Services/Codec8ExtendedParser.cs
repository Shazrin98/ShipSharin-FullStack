using System.Buffers.Binary;
using System.Text;

namespace BargeTelemetry.Ingestor.Services;

public sealed record TeltonikaIoValue(ushort Id, long RawValue);

public sealed record TeltonikaAvlRecord(
    DateTimeOffset RecordedAt,
    byte Priority,
    double Longitude,
    double Latitude,
    short AltitudeMeters,
    ushort AngleDeg,
    byte Satellites,
    ushort SpeedKmh,
    ushort EventId,
    IReadOnlyDictionary<ushort, long> IoValues
);

public static class Codec8ExtendedParser
{
    public static string ReadImeiHandshake(ReadOnlySpan<byte> buffer, out int bytesConsumed)
    {
        bytesConsumed = 0;
        if (buffer.Length < 2)
            throw new InvalidDataException("Incomplete IMEI length header.");

        ushort imeiLength = BinaryPrimitives.ReadUInt16BigEndian(buffer[..2]);
        int totalNeeded = 2 + imeiLength;

        if (imeiLength == 0 || imeiLength > 32 || buffer.Length < totalNeeded)
            throw new InvalidDataException($"Invalid or incomplete IMEI frame (length={imeiLength}).");

        string imei = Encoding.ASCII.GetString(buffer.Slice(2, imeiLength)).Trim();
        bytesConsumed = totalNeeded;
        return imei;
    }

    public static IReadOnlyList<TeltonikaAvlRecord> ParseAvlPacket(ReadOnlySpan<byte> frame)
    {
        // Minimum frame size: 4 (preamble) + 4 (length) + 1 (codec) + 1 (n1) + 1 (n2) + 4 (crc) = 15 bytes
        if (frame.Length < 15)
            throw new InvalidDataException("AVL frame too short.");

        uint preamble = BinaryPrimitives.ReadUInt32BigEndian(frame[..4]);
        if (preamble != 0)
            throw new InvalidDataException($"Invalid preamble: 0x{preamble:X8}");

        uint dataFieldLength = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(4, 4));
        int expectedTotalLength = 4 + 4 + checked((int)dataFieldLength) + 4;

        if (frame.Length != expectedTotalLength)
            throw new InvalidDataException(
                $"Frame length mismatch: got {frame.Length}, expected {expectedTotalLength}.");

        ReadOnlySpan<byte> dataField = frame.Slice(8, checked((int)dataFieldLength));
        uint expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(8 + checked((int)dataFieldLength), 4));
        ushort actualCrc = ComputeCrc16Ibm(dataField);

        if (expectedCrc != actualCrc)
            throw new InvalidDataException(
                $"CRC-16 mismatch: packet=0x{expectedCrc:X4}, computed=0x{actualCrc:X4}");

        int pos = 0;
        byte codecId = dataField[pos++];
        if (codecId != 0x8E)
            throw new NotSupportedException($"Unsupported codec 0x{codecId:X2}; expected Codec 8 Extended (0x8E).");

        byte recordCount1 = dataField[pos++];
        var records = new List<TeltonikaAvlRecord>(recordCount1);

        for (int r = 0; r < recordCount1; r++)
        {
            long timestampMs = BinaryPrimitives.ReadInt64BigEndian(dataField.Slice(pos, 8));
            pos += 8;

            byte priority = dataField[pos++];

            // GPS Element (15 bytes)
            int rawLon = BinaryPrimitives.ReadInt32BigEndian(dataField.Slice(pos, 4));
            pos += 4;
            int rawLat = BinaryPrimitives.ReadInt32BigEndian(dataField.Slice(pos, 4));
            pos += 4;
            short altitude = BinaryPrimitives.ReadInt16BigEndian(dataField.Slice(pos, 2));
            pos += 2;
            ushort angle = BinaryPrimitives.ReadUInt16BigEndian(dataField.Slice(pos, 2));
            pos += 2;
            byte satellites = dataField[pos++];
            ushort speed = BinaryPrimitives.ReadUInt16BigEndian(dataField.Slice(pos, 2));
            pos += 2;

            // IO Element (Codec 8 Extended uses 2-byte counts)
            ushort eventId = BinaryPrimitives.ReadUInt16BigEndian(dataField.Slice(pos, 2));
            pos += 2;
            ushort totalIoCount = BinaryPrimitives.ReadUInt16BigEndian(dataField.Slice(pos, 2));
            pos += 2;

            var ioMap = new Dictionary<ushort, long>(totalIoCount);

            // 1-byte IO elements
            ushort count1 = BinaryPrimitives.ReadUInt16BigEndian(dataField.Slice(pos, 2));
            pos += 2;
            for (int i = 0; i < count1; i++)
            {
                ushort id = BinaryPrimitives.ReadUInt16BigEndian(dataField.Slice(pos, 2));
                pos += 2;
                byte val = dataField[pos++];
                ioMap[id] = val;
            }

            // 2-byte IO elements
            ushort count2 = BinaryPrimitives.ReadUInt16BigEndian(dataField.Slice(pos, 2));
            pos += 2;
            for (int i = 0; i < count2; i++)
            {
                ushort id = BinaryPrimitives.ReadUInt16BigEndian(dataField.Slice(pos, 2));
                pos += 2;
                ushort val = BinaryPrimitives.ReadUInt16BigEndian(dataField.Slice(pos, 2));
                pos += 2;
                ioMap[id] = val;
            }

            // 4-byte IO elements
            ushort count4 = BinaryPrimitives.ReadUInt16BigEndian(dataField.Slice(pos, 2));
            pos += 2;
            for (int i = 0; i < count4; i++)
            {
                ushort id = BinaryPrimitives.ReadUInt16BigEndian(dataField.Slice(pos, 2));
                pos += 2;
                uint val = BinaryPrimitives.ReadUInt32BigEndian(dataField.Slice(pos, 4));
                pos += 4;
                ioMap[id] = val;
            }

            // 8-byte IO elements
            ushort count8 = BinaryPrimitives.ReadUInt16BigEndian(dataField.Slice(pos, 2));
            pos += 2;
            for (int i = 0; i < count8; i++)
            {
                ushort id = BinaryPrimitives.ReadUInt16BigEndian(dataField.Slice(pos, 2));
                pos += 2;
                long val = BinaryPrimitives.ReadInt64BigEndian(dataField.Slice(pos, 8));
                pos += 8;
                ioMap[id] = val;
            }

            // Variable-length (NX) IO elements in Codec 8 Extended
            if (pos + 2 <= dataField.Length)
            {
                ushort countX = BinaryPrimitives.ReadUInt16BigEndian(dataField.Slice(pos, 2));
                pos += 2;
                for (int i = 0; i < countX; i++)
                {
                    ushort id = BinaryPrimitives.ReadUInt16BigEndian(dataField.Slice(pos, 2));
                    pos += 2;
                    ushort len = BinaryPrimitives.ReadUInt16BigEndian(dataField.Slice(pos, 2));
                    pos += 2;
                    // Store byte length or skip safely if non-numeric payload
                    pos += len;
                    ioMap[id] = len;
                }
            }

            records.Add(new TeltonikaAvlRecord(
                RecordedAt: DateTimeOffset.FromUnixTimeMilliseconds(timestampMs),
                Priority: priority,
                Longitude: rawLon / 10_000_000.0,
                Latitude: rawLat / 10_000_000.0,
                AltitudeMeters: altitude,
                AngleDeg: angle,
                Satellites: satellites,
                SpeedKmh: speed,
                EventId: eventId,
                IoValues: ioMap
            ));
        }

        byte recordCount2 = dataField[pos++];
        if (recordCount1 != recordCount2)
            throw new InvalidDataException($"Record count mismatch: N1={recordCount1}, N2={recordCount2}");

        return records;
    }

    // Teltonika uses CRC-16/IBM (poly 0xA001 reflected, init 0x0000)
    public static ushort ComputeCrc16Ibm(ReadOnlySpan<byte> data)
    {
        ushort crc = 0x0000;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
            {
                if ((crc & 0x0001) != 0)
                    crc = (ushort)((crc >> 1) ^ 0xA001);
                else
                    crc >>= 1;
            }
        }
        return crc;
    }
}