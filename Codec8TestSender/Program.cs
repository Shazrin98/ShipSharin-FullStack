using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

const string host = "127.0.0.1";
const int port = 5027;
const string imei = "865124072509872";

byte[] BuildImeiHandshake(string imeiStr)
{
    byte[] imeiBytes = Encoding.ASCII.GetBytes(imeiStr);
    byte[] packet = new byte[2 + imeiBytes.Length];
    BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0, 2), (ushort)imeiBytes.Length);
    imeiBytes.CopyTo(packet, 2);
    return packet;
}

ushort ComputeCrc16Ibm(ReadOnlySpan<byte> data)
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

// (MinutesAgo, Lon, Lat, SpeedKmh, AngleDeg, Ain1Mv)
var tripPoints = new (int MinsAgo, double Lon, double Lat, ushort Speed, ushort Angle, ushort Ain1Mv)[]
{
    (6, 101.2400000, 2.9400000, 14, 45, 12727), // 1. Outbound loaded (~3.500m), outside dump zone
    (4, 101.2700000, 2.9700000,  6, 45, 12727), // 2. Inside Sample Dump Zone (~3.500m)
    (2, 101.3200000, 3.0200000, 15, 45,  3636)  // 3. Exited Sample Dump Zone emptied (~1.000m) -> completes & clones
};

byte[] BuildCodec8ExtendedPacket(
    IReadOnlyList<(int MinsAgo, double Lon, double Lat, ushort Speed, ushort Angle, ushort Ain1Mv)> pts)
{
    using var ms = new MemoryStream();
    using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

    void WriteU16(ushort v) { Span<byte> s = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(s, v); bw.Write(s); }
    void WriteU32(uint v)   { Span<byte> s = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(s, v); bw.Write(s); }
    void WriteI32(int v)    { Span<byte> s = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(s, v); bw.Write(s); }
    void WriteI16(short v)  { Span<byte> s = stackalloc byte[2]; BinaryPrimitives.WriteInt16BigEndian(s, v); bw.Write(s); }
    void WriteI64(long v)   { Span<byte> s = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(s, v); bw.Write(s); }

    bw.Write((byte)0x8E);          // Codec 8 Extended
    bw.Write((byte)pts.Count);     // N1 record count

    DateTimeOffset baseNow = DateTimeOffset.UtcNow;

    foreach (var pt in pts)
    {
        long tsMs = baseNow.AddMinutes(-pt.MinsAgo).ToUnixTimeMilliseconds();
        WriteI64(tsMs);
        bw.Write((byte)0); // Priority

        WriteI32((int)Math.Round(pt.Lon * 10_000_000));
        WriteI32((int)Math.Round(pt.Lat * 10_000_000));
        WriteI16(10);
        WriteU16(pt.Angle);
        bw.Write((byte)9);
        WriteU16(pt.Speed);

        WriteU16(9); // Event IO ID
        WriteU16(4); // Total IO elements

        // 1-byte IO: IO 21 (GSM = 5), IO 113 (Battery = 100)
        WriteU16(2);
        WriteU16(21);  bw.Write((byte)5);
        WriteU16(113); bw.Write((byte)100);

        // 2-byte IO: IO 9 (AIN 1 mV), IO 66 (Ext Volt = 12232 mV)
        WriteU16(2);
        WriteU16(9);  WriteU16(pt.Ain1Mv);
        WriteU16(66); WriteU16(12232);

        WriteU16(0); // 4-byte IO count
        WriteU16(0); // 8-byte IO count
        WriteU16(0); // NX IO count
    }

    bw.Write((byte)pts.Count); // N2 record count
    bw.Flush();

    byte[] dataField = ms.ToArray();
    ushort crc = ComputeCrc16Ibm(dataField);

    using var full = new MemoryStream();
    Span<byte> buf4 = stackalloc byte[4];

    BinaryPrimitives.WriteUInt32BigEndian(buf4, 0);
    full.Write(buf4);

    BinaryPrimitives.WriteUInt32BigEndian(buf4, (uint)dataField.Length);
    full.Write(buf4);

    full.Write(dataField);

    BinaryPrimitives.WriteUInt32BigEndian(buf4, crc);
    full.Write(buf4);

    return full.ToArray();
}

using var client = new TcpClient();
await client.ConnectAsync(host, port);
await using var stream = client.GetStream();

await stream.WriteAsync(BuildImeiHandshake(imei));
byte[] imeiAck = new byte[1];
await stream.ReadAsync(imeiAck);
Console.WriteLine($"IMEI ACK: 0x{imeiAck[0]:X2}");
if (imeiAck[0] != 0x01) return;

byte[] avlPacket = BuildCodec8ExtendedPacket(tripPoints);
await stream.WriteAsync(avlPacket);

byte[] recAck = new byte[4];
await stream.ReadAsync(recAck);
Console.WriteLine($"Accepted records: {BinaryPrimitives.ReadInt32BigEndian(recAck)}");