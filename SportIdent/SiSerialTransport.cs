using System.IO.Ports;

namespace PunchDesk.SportIdent;

internal interface ISiTransport : IDisposable
{
    void SetSpeed(int baud);
    void Write(byte[] bytes);
    int ReadByte();
}

internal sealed class SiSerialTransport : ISiTransport
{
    private readonly SerialPort _port;

    public SiSerialTransport(string name)
    {
        _port = new SerialPort(name, 38400, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None, ReadTimeout = 200, WriteTimeout = 1000
        };

        try
        {
            _port.Open();
            _port.DiscardInBuffer();
        }
        catch
        {
            _port.Dispose();
            throw;
        }
    }

    public static string[] GetPortNames() => (OperatingSystem.IsMacOS()
        ? Directory.GetFiles("/dev", "cu.*") : SerialPort.GetPortNames()).Order(StringComparer.Ordinal).ToArray();

    public void SetSpeed(int baud)
    {
        if (_port.BaudRate == baud)
            return;
        _port.BaudRate = baud;
        _port.DiscardInBuffer();
    }

    public void Write(byte[] bytes) => _port.Write(bytes, 0, bytes.Length);

    public int ReadByte()
    {
        try
        {
            return _port.ReadByte();
        }
        catch (TimeoutException)
        {
            return -1;
        }
    }

    public void Dispose() => _port.Dispose();
}
