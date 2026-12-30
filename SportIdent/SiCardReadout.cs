using System.Buffers.Binary;
using PunchDesk.Data;

namespace PunchDesk.SportIdent;

// Four-byte punch records cross-checked with sportident-rs e80e8a4. See sportident-rs.LICENSE.
internal static class SiCardReadout
{
    public const byte HeaderBlock = 0;
    public const int BlockSize = 128;
    public const int PunchSize = 4;

    // SI-Card9 starts its punch list in block 0, just after the personal data.
    private static readonly Format Card9 = new(Series: 1, Capacity: 50, HeaderPunchOffset: 56, FirstPunchBlock: 1);
    private static readonly Format LongCard = new(Series: 15, Capacity: 128, HeaderPunchOffset: BlockSize, FirstPunchBlock: 4);

    internal sealed record Format(byte Series, int Capacity, int HeaderPunchOffset, byte FirstPunchBlock);

    public static int ReadChip(ReadOnlySpan<byte> number) => (number[0] << 16) | (number[1] << 8) | number[2];

    internal static Format? GetFormat(int chip) => chip switch
    {
        >= 1_000_000 and <= 1_999_999 => Card9,
        >= 8_000_000 and <= 9_999_999 => LongCard,
        _ => null
    };

    public static int PunchCount(byte[] header, int expectedChip, Format format)
    {
        if (ReadChip(header.AsSpan(25, 3)) != expectedChip || (header[24] & 0x0f) != format.Series)
            throw new SiProtocolException("Номер або тип чипа змінився під час зчитування.");
        if (header[22] > format.Capacity)
            throw new SiProtocolException("У пам’яті чипа некоректна кількість КП.");
        return header[22];
    }

    public static CardReadoutInput Decode(int chip, Format format, byte[] header, byte[] data, DateTimeOffset received, TimeZoneInfo zone)
    {
        var count = PunchCount(header, chip, format);
        if (data.Length < count * PunchSize)
            throw new SiProtocolException("Зі станції отримано неповний список КП.");

        var punches = new List<CardPunch>(count);
        var reference = TimeZoneInfo.ConvertTime(received.AddMinutes(5), zone).DateTime;
        for (var index = 0; index < count; index++)
        {
            var punch = data.AsSpan(index * PunchSize, PunchSize);
            if (DecodeTime(punch, reference, zone) is not { } time)
                continue;

            var code = ((punch[0] & 0xc0) << 2) | punch[1];
            if (code == 0)
                throw new SiProtocolException("У пам’яті чипа знайдено КП з нульовим кодом.");
            punches.Add(new CardPunch(code, time));
        }

        return new CardReadoutInput(chip, received,
            DecodeTime(header.AsSpan(12, 4), reference, zone, timingPoint: true),
            DecodeTime(header.AsSpan(16, 4), reference, zone, timingPoint: true), punches);
    }

    private static DateTimeOffset? DecodeTime(ReadOnlySpan<byte> punch, DateTime reference, TimeZoneInfo zone,
        bool timingPoint = false)
    {
        var seconds = BinaryPrimitives.ReadUInt16BigEndian(punch[2..]);
        if (seconds == 0xeeee || BinaryPrimitives.ReadUInt32BigEndian(punch) == 0)
            return null;
        if (seconds >= 43200)
            throw new SiProtocolException("У пам’яті чипа некоректний час відмітки.");

        var flags = punch[0];
        var weekday = (flags >> 1) & 7;
        if (weekday == 7)
            throw new SiProtocolException("У пам’яті чипа некоректний день тижня.");
        var daysBack = ((int)reference.DayOfWeek - weekday + 7) % 7;
        var timestamp = reference.Date.AddDays(-daysBack).AddSeconds(seconds + (flags & 1) * 43200);
        if (timingPoint && (flags & 0x80) != 0)
            timestamp = timestamp.AddTicks((long)punch[1] * TimeSpan.TicksPerSecond / 256);
        if (timestamp > reference)
            timestamp = timestamp.AddDays(-7);
        return new DateTimeOffset(timestamp, zone.GetUtcOffset(timestamp));
    }
}
