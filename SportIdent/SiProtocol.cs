using System.Buffers.Binary;
using System.Diagnostics;

namespace PunchDesk.SportIdent;

// Extended serial framing checked against sportident-rs e80e8a4 (Apache-2.0).
// See sportident-rs.LICENSE.
internal sealed class SiProtocol(ISiTransport port)
{
    private const byte Start = 0x02;
    private const byte End = 0x03;
    private const byte Nak = 0x15;

    public void Send(byte command, params byte[] payload)
    {
        var bytes = new byte[payload.Length + 7];
        bytes[0] = 0xff;
        bytes[1] = Start;
        bytes[2] = command;
        bytes[3] = checked((byte)payload.Length);
        payload.CopyTo(bytes, 4);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(bytes.Length - 3), Crc(bytes.AsSpan(2, payload.Length + 2)));
        bytes[^1] = End;
        port.Write(bytes);
    }

    public void Acknowledge() => port.Write([0x06]);

    public SiFrame Read(CancellationToken token, TimeSpan? timeout = null)
    {
        var started = Stopwatch.GetTimestamp();
        TimeSpan? interval = timeout;
        byte value;
        do
        {
            value = ReadByte();
        } while (value is not (Start or Nak));

        if (value == Nak)
            throw new SiProtocolException("Станція відхилила команду (NAK).");

        // The station may send a second STX. Once the header starts, allow time for the full frame.
        if (!interval.HasValue)
        {
            started = Stopwatch.GetTimestamp();
            interval = TimeSpan.FromSeconds(2);
        }
        do
        {
            value = ReadByte();
        } while (value == Start);

        var size = ReadByte();
        var frame = new byte[size + 2];
        frame[0] = value;
        frame[1] = size;
        for (var index = 2; index < frame.Length; index++)
            frame[index] = ReadByte();

        var checksum = (ReadByte() << 8) | ReadByte();
        if (ReadByte() != End || checksum != Crc(frame))
            throw new SiProtocolException("Пошкоджений пакет SPORTident. Вставте чип повторно.");
        if (size < 2)
            throw new SiProtocolException("У пакеті SPORTident бракує коду станції.");

        return new SiFrame(value, frame[4..]);

        byte ReadByte()
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (interval is { } limit && Stopwatch.GetElapsedTime(started) >= limit)
                    throw new TimeoutException("Станція SPORTident не відповіла вчасно.");
                var received = port.ReadByte();
                if (received >= 0)
                    return (byte)received;
            }
        }
    }

    private static ushort Crc(ReadOnlySpan<byte> bytes)
    {
        var checksum = BinaryPrimitives.ReadUInt16BigEndian(bytes);
        if (bytes.Length == 2)
            return checksum;

        for (var offset = 2; offset <= bytes.Length; offset += 2)
        {
            var word = offset < bytes.Length ? bytes[offset] << 8 : 0;
            if (offset + 1 < bytes.Length)
                word |= bytes[offset + 1];

            for (var bit = 15; bit >= 0; bit--)
            {
                var polynomial = (checksum & 0x8000) != 0 ? 0x8005 : 0;
                checksum = (ushort)(((checksum << 1) | ((word >> bit) & 1)) ^ polynomial);
            }
        }

        return checksum;
    }
}

internal sealed record SiFrame(byte Command, byte[] Data);

internal sealed class SiProtocolException(string message) : Exception(message);
