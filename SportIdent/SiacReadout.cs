using System.Buffers.Binary;
using PunchDesk.Data;

namespace PunchDesk.SportIdent;

// SIAC record layout cross-checked with sportident-rs e80e8a4. See sportident-rs.LICENSE.
internal static class SiacReadout
{
    // Physical block addresses verified with a BSM7-USB and an SIAC.
    public const byte HeaderBlock = 0;
    public const byte FirstPunchBlock = 4;
    public const int BlockSize = 128;
    public const int PunchesPerBlock = BlockSize / 4;

    public static int ReadChip(ReadOnlySpan<byte> number) => (number[0] << 16) | (number[1] << 8) | number[2];

    public static bool IsSiac(int chip) => chip is >= 8_000_000 and <= 8_999_999;

    public static int PunchCount(byte[] header, int expectedChip)
    {
        if (ReadChip(header.AsSpan(25, 3)) != expectedChip || (header[24] & 0x0f) != 0x0f)
            throw new SiProtocolException("Номер або тип чипа змінився під час зчитування.");
        if (header[22] > 128)
            throw new SiProtocolException("У пам’яті SIAC некоректна кількість КП.");
        return header[22];
    }

    public static CardReadoutInput Decode(int chip, byte[] header, byte[] data, DateTimeOffset received, TimeZoneInfo zone)
    {
        var count = PunchCount(header, chip);
        if (data.Length < count * 4)
            throw new SiProtocolException("Зі станції отримано неповний список КП.");

        var punches = new List<CardPunch>(count);
        var reference = TimeZoneInfo.ConvertTime(received.AddMinutes(5), zone).DateTime;
        for (var index = 0; index < count; index++)
        {
            var punch = data.AsSpan(index * 4, 4);
            if (DecodeTime(punch, reference, zone) is not { } time)
                continue;

            var code = ((punch[0] & 0xc0) << 2) | punch[1];
            if (code == 0)
                throw new SiProtocolException("У пам’яті SIAC знайдено КП з нульовим кодом.");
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
            throw new SiProtocolException("У пам’яті SIAC некоректний час відмітки.");

        var flags = punch[0];
        var weekday = (flags >> 1) & 7;
        if (weekday == 7)
            throw new SiProtocolException("У пам’яті SIAC некоректний день тижня.");
        var daysBack = ((int)reference.DayOfWeek - weekday + 7) % 7;
        var timestamp = reference.Date.AddDays(-daysBack).AddSeconds(seconds + (flags & 1) * 43200);
        if (timingPoint && (flags & 0x80) != 0)
            timestamp = timestamp.AddTicks((long)punch[1] * TimeSpan.TicksPerSecond / 256);
        if (timestamp > reference)
            timestamp = timestamp.AddDays(-7);
        return new DateTimeOffset(timestamp, zone.GetUtcOffset(timestamp));
    }
}
