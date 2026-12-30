using System.ComponentModel;
using System.Diagnostics;

namespace PunchDesk.Reports;

internal enum ReceiptSubmission { SystemQueue, UsbSent, UsbQueued }

internal interface IReceiptPrinter
{
    bool IsSupported { get; }
    Task<string[]> GetPrinterNamesAsync();
    Task<ReceiptSubmission> PrintAsync(string printer, ReceiptPrintout receipt, UsbReceiptProfile? profile = null);
}

internal sealed class CupsReceiptPrinter : IReceiptPrinter, IDisposable
{
    private const string MacUsbBackend = "/usr/libexec/cups/backend/usb";
    private static readonly TimeSpan CupsTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan UsbTimeout = TimeSpan.FromSeconds(30);
    private static readonly SemaphoreSlim UsbAccess = new(1, 1);
    private readonly string? _usbBackend;
    private readonly Func<ProcessStartInfo, TimeSpan, Task<string>> _run;
    private readonly UsbReceiptQueue _usbQueue;

    internal CupsReceiptPrinter() : this(OperatingSystem.IsMacOS() && File.Exists(MacUsbBackend) ? MacUsbBackend : null, RunAsync)
    {
    }

    internal CupsReceiptPrinter(string? usbBackend, Func<ProcessStartInfo, TimeSpan, Task<string>> run, TimeSpan? pollInterval = null)
    {
        _usbBackend = usbBackend;
        _run = run;
        _usbQueue = new UsbReceiptQueue(FindUsbAsync, SendUsbAsync, (job, error) => QueuedPrintFailed?.Invoke(job, error),
            pollInterval ?? TimeSpan.FromSeconds(2));
    }

    internal event Action<UsbReceiptJob, Exception>? QueuedPrintFailed;

    internal int SetUsbQueueEnabled(bool enabled) => _usbQueue.SetEnabled(enabled);

    public void Dispose() => _usbQueue.Dispose();

    public bool IsSupported => OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();

    public async Task<string[]> GetPrinterNamesAsync()
    {
        var queuesTask = FindAsync(FindQueuesAsync);
        var usbTask = _usbBackend is null ? Task.FromResult<(string[] Names, Exception? Error)>(([], null))
            : FindAsync(FindUsbAsync);
        await Task.WhenAll(queuesTask, usbTask).ConfigureAwait(false);
        var (queues, queuesError) = await queuesTask.ConfigureAwait(false);
        var (usb, usbError) = await usbTask.ConfigureAwait(false);
        if (queues.Length == 0 && usb.Length == 0 && (queuesError ?? usbError) is { } error)
            throw new IOException(error.Message, error);
        return queues.Concat(usb)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();

        async Task<string[]> FindQueuesAsync()
        {
            var output = await _run(Command("/usr/bin/lpstat", "-e"), CupsTimeout).ConfigureAwait(false);
            return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        static async Task<(string[] Names, Exception? Error)> FindAsync(Func<Task<string[]>> find)
        {
            try
            {
                return (await find().ConfigureAwait(false), null);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return ([], error);
            }
        }
    }

    private async Task<string[]> FindUsbAsync()
    {
        await UsbAccess.WaitAsync().ConfigureAwait(false);
        try
        {
            var output = await _run(Command(_usbBackend!), CupsTimeout).ConfigureAwait(false);
            return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => line.Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries))
                .Where(fields => fields is ["direct", _, ..] && TryUsbParts(fields[1], out _, out _, out _))
                .Select(fields => fields[1]).ToArray();
        }
        finally
        {
            UsbAccess.Release();
        }
    }

    internal static bool IsUsb(string printer) => printer.StartsWith("usb://", StringComparison.OrdinalIgnoreCase);

    internal static string DisplayName(string printer)
    {
        if (!TryUsbParts(printer, out var manufacturer, out var model, out var query))
            return printer;

        var name = IsGeosUsb(manufacturer, model) ? "GEOS RP-3101"
            : model.StartsWith(manufacturer + " ", StringComparison.OrdinalIgnoreCase) ? model : $"{manufacturer} {model}";
        var serial = query.Split('&')
            .FirstOrDefault(parameter => parameter.StartsWith("serial=", StringComparison.Ordinal))?[7..];
        serial = serial is null ? null : Uri.UnescapeDataString(serial);
        return string.IsNullOrEmpty(serial) ? $"{name} · USB (ESC/POS)" : $"{name} · USB (ESC/POS) · {serial[^Math.Min(serial.Length, 6)..]}";
    }

    internal static UsbReceiptProfile DefaultUsbProfile(string printer) =>
        TryUsbParts(printer, out var manufacturer, out var model, out _) && IsGeosUsb(manufacturer, model)
            ? UsbReceiptProfile.Geos : UsbReceiptProfile.Default;

    private static bool TryUsbParts(string printer, out string manufacturer, out string model, out string query)
    {
        manufacturer = model = query = "";
        if (!IsUsb(printer) || printer.Any(char.IsWhiteSpace))
            return false;

        // The USB backend puts the escaped manufacturer here, including names with spaces.
        var device = printer.AsSpan("usb://".Length);
        var queryStart = device.IndexOf('?');
        if (queryStart >= 0)
        {
            query = device[(queryStart + 1)..].ToString();
            device = device[..queryStart];
        }

        var separator = device.IndexOf('/');
        if (separator <= 0 || separator == device.Length - 1)
            return false;

        manufacturer = Uri.UnescapeDataString(device[..separator].ToString());
        model = Uri.UnescapeDataString(device[(separator + 1)..].ToString());
        return true;
    }

    private static bool IsGeosUsb(string manufacturer, string model) => manufacturer.Equals("Caysn", StringComparison.OrdinalIgnoreCase)
        && model.Equals("Thermal Printer", StringComparison.OrdinalIgnoreCase);

    public async Task<ReceiptSubmission> PrintAsync(string printer, ReceiptPrintout receipt, UsbReceiptProfile? profile = null)
    {
        if (!IsUsb(printer))
        {
            await PrintQueueAsync(printer, receipt).ConfigureAwait(false);
            return ReceiptSubmission.SystemQueue;
        }

        if (_usbBackend is null || !TryUsbParts(printer, out _, out _, out _))
            throw new IOException("Прямий USB-друк на цей принтер недоступний.");
        var job = new UsbReceiptJob(printer, EscPosReceipt.Encode(receipt, profile ?? DefaultUsbProfile(printer)), receipt.Description);
        if (_usbQueue.TryEnqueue(job))
            return ReceiptSubmission.UsbQueued;

        await SendUsbAsync(job).ConfigureAwait(false);
        return ReceiptSubmission.UsbSent;
    }

    private async Task PrintQueueAsync(string printer, ReceiptPrintout receipt)
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(file, receipt.Pdf).ConfigureAwait(false);
            var media = FormattableString.Invariant($"media=Custom.{receipt.WidthMm:0.##}x{receipt.HeightMm:0.##}mm");
            await _run(Command("/usr/bin/lp", "-d", printer, "-t", "Відмітка - спліти", "-o", media,
                "-o", "print-scaling=none", file), CupsTimeout).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private async Task SendUsbAsync(UsbReceiptJob job)
    {
        await UsbAccess.WaitAsync().ConfigureAwait(false);
        try
        {
            var file = Path.GetTempFileName();
            try
            {
                await File.WriteAllBytesAsync(file, job.Payload).ConfigureAwait(false);
                // Invoke the system USB backend directly. It sends the bytes without a queue or a filter.
                var command = Command(_usbBackend!, "1", Environment.UserName, "PunchDesk splits", "1", "", file);
                command.Environment["DEVICE_URI"] = job.Printer;
                await _run(command, UsbTimeout).ConfigureAwait(false);
            }
            finally
            {
                File.Delete(file);
            }
        }
        finally
        {
            UsbAccess.Release();
        }
    }

    private static ProcessStartInfo Command(string executable, params string[] arguments)
    {
        var command = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            command.ArgumentList.Add(argument);
        return command;
    }

    private static async Task<string> RunAsync(ProcessStartInfo command, TimeSpan limit)
    {
        using var process = new Process { StartInfo = command };
        try
        {
            process.Start();
        }
        catch (Win32Exception error)
        {
            throw new IOException("Не вдалося запустити системну службу друку CUPS.", error);
        }

        using var timeout = new CancellationTokenSource(limit);
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(timeout.Token), output, errors).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            if (!process.HasExited)
                process.Kill();
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw new IOException("Принтер не відповів вчасно.");
        }

        if (process.ExitCode != 0)
        {
            var message = (await errors.ConfigureAwait(false)).Trim();
            if (command.FileName == MacUsbBackend)
                message = message.Split('\n').LastOrDefault(line => line.StartsWith("ERROR:", StringComparison.Ordinal))?[6..].Trim() ?? "";
            throw new IOException(message.Length > 0 ? message : $"Помилка CUPS, код {process.ExitCode}.");
        }
        return await output.ConfigureAwait(false);
    }
}
