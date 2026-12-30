using System.Diagnostics;
using System.Text;
using PunchDesk.Data;

namespace PunchDesk.SportIdent;

internal sealed record SiScanRequest(bool FullReadout, Func<CardReadoutInput?, Task> Apply);

internal sealed class SiReader(ISiTransport transport)
{
    private const byte DirectMode = 0xf0;
    private const byte Configuration = 0x83;
    private const byte Inserted = 0xe8;
    private const byte Removed = 0xe7;
    private const byte CardBlock = 0xef;
    private const string SupportedCardHint = "Вставте SI-Card8, SI-Card9, SI-Card10, SI-Card11 або SIAC.";
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan CardBlockTimeout = TimeSpan.FromSeconds(5);
    private readonly SiProtocol _protocol = new(transport);
    private int? _presentChip;
    private SiFrame? _pending;

    public async Task RunAsync(Func<string, Task> connected, Func<int, Task<SiScanRequest?>> select,
        Func<string, Task> reportError, CancellationToken token)
    {
        await connected(Connect(token)).ConfigureAwait(false);

        while (!token.IsCancellationRequested)
        {
            try
            {
                var frame = _pending ?? _protocol.Read(token);
                _pending = null;
                if (frame.Command == Removed)
                {
                    _presentChip = null;
                    continue;
                }
                if (frame.Command is 0xe5 or 0xe6)
                    throw new SiProtocolException($"SI-Card5 і SI-Card6 ще не підтримуються. {SupportedCardHint}");
                if (frame.Command != Inserted)
                    continue;
                if (frame.Data.Length != 4)
                    throw new SiProtocolException("Станція надіслала неповний номер чипа.");

                var chip = SiCardReadout.ReadChip(frame.Data.AsSpan(1));
                if (_presentChip == chip)
                    continue;
                _presentChip = chip;

                if (SiCardReadout.GetFormat(chip) is not { } format)
                    throw new SiProtocolException($"Чип {chip} не підтримується. {SupportedCardHint}");
                var received = DateTimeOffset.Now;
                var request = await select(chip).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var result = request?.FullReadout == true ? ReadCard(chip, format, received, token) : null;
                token.ThrowIfCancellationRequested();
                try
                {
                    _protocol.Acknowledge();
                }
                finally
                {
                    // Deliver a decoded card even if the station disconnects before it can acknowledge it.
                    if (request is not null)
                        await request.Apply(result).ConfigureAwait(false);
                }
            }
            catch (Exception error) when (error is SiProtocolException or TimeoutException)
            {
                await reportError(error.Message).ConfigureAwait(false);
            }
        }
    }

    private string Connect(CancellationToken token)
    {
        try
        {
            EnterDirectMode(token);
        }
        catch (TimeoutException)
        {
            transport.SetSpeed(4800);
            EnterDirectMode(token);
        }

        _protocol.Send(Configuration, 0, 0x80);
        var frame = ReadReply(Configuration, token);
        if (frame.Data.Length != 129 || frame.Data[0] != 0)
            throw new SiProtocolException("Станція повернула неповну конфігурацію SPORTident.");

        var mode = frame.Data[114];
        var flags = frame.Data[117];
        if (mode != 5 || (flags & 3) != 1)
            throw new SiProtocolException("Для BSM7 у Config+ виберіть Readout, розширений протокол і вимкніть Auto send.");

        var firmware = Encoding.ASCII.GetString(frame.Data, 6, 3);
        return firmware.All(char.IsAsciiDigit) ? $"прошивка {firmware[0]}.{firmware[1..]}" : "з’єднання активне";
    }

    private void EnterDirectMode(CancellationToken token)
    {
        _protocol.Send(DirectMode, (byte)'M');
        var reply = ReadReply(DirectMode, token);
        if (reply.Data is not [(byte)'M'])
            throw new SiProtocolException("Станція не підтвердила прямий режим SPORTident.");
    }

    private SiFrame ReadReply(byte command, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            var frame = _protocol.Read(token, ReplyTimeout - Stopwatch.GetElapsedTime(started));
            if (frame.Command == command)
                return frame;

            // A card already in the reader can be reported before the configuration reply.
            if (frame.Command is Inserted or 0xe5 or 0xe6)
                _pending = frame;
            else if (frame.Command == Removed)
                _pending = null;
            else
                throw new SiProtocolException("Станція повернула несподівану відповідь під час підключення.");
        }
    }

    private CardReadoutInput ReadCard(int chip, SiCardReadout.Format format, DateTimeOffset received, CancellationToken token)
    {
        var header = ReadBlock(SiCardReadout.HeaderBlock, token);
        var count = SiCardReadout.PunchCount(header, chip, format);
        var data = new byte[count * SiCardReadout.PunchSize];
        var offset = 0;
        var blockOffset = format.FirstPunchOffset;
        for (var index = format.FirstPunchBlock; offset < data.Length; index++)
        {
            var block = index == SiCardReadout.HeaderBlock ? header : ReadBlock(index, token);
            var length = Math.Min(block.Length - blockOffset, data.Length - offset);
            block.AsSpan(blockOffset, length).CopyTo(data.AsSpan(offset));
            offset += length;
            blockOffset = 0;
        }
        return SiCardReadout.Decode(chip, format, header, data, received, TimeZoneInfo.Local);
    }

    private byte[] ReadBlock(byte index, CancellationToken token)
    {
        _protocol.Send(CardBlock, index);
        var started = Stopwatch.GetTimestamp();
        SiFrame frame;
        do
        {
            frame = _protocol.Read(token, CardBlockTimeout - Stopwatch.GetElapsedTime(started));
        } while (frame.Command == Inserted && frame.Data.Length == 4
                 && SiCardReadout.ReadChip(frame.Data.AsSpan(1)) == _presentChip);

        switch (frame.Command)
        {
            case Removed:
                _presentChip = null;
                throw new SiProtocolException("Чип вийняли до завершення зчитування. Вставте його знову.");
            case Inserted:
                _presentChip = null;
                _pending = frame;
                throw new SiProtocolException("Чип змінився під час зчитування.");
            case CardBlock when frame.Data.Length == SiCardReadout.BlockSize + 1 && frame.Data[0] == index:
                return frame.Data[1..];
            default:
                throw new SiProtocolException("Станція повернула неправильний блок чипа SPORTident.");
        }
    }
}
