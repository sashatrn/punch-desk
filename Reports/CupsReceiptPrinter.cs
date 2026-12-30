using System.ComponentModel;
using System.Diagnostics;

namespace PunchDesk.Reports;

internal interface IReceiptPrinter
{
    bool IsSupported { get; }
    Task<string[]> GetPrinterNamesAsync();
    Task PrintAsync(string printer, ReceiptPrintout receipt);
}

internal sealed class CupsReceiptPrinter(string? usbBackend, Func<ProcessStartInfo, TimeSpan, Task<string>> run) : IReceiptPrinter
{
    private const string MacUsbBackend = "/usr/libexec/cups/backend/usb";
    private static readonly TimeSpan CupsTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan UsbTimeout = TimeSpan.FromSeconds(30);
    private static readonly SemaphoreSlim UsbAccess = new(1, 1);

    internal CupsReceiptPrinter() : this(OperatingSystem.IsMacOS() && File.Exists(MacUsbBackend) ? MacUsbBackend : null, RunAsync)
    {
    }

    public bool IsSupported => OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();

    public async Task<string[]> GetPrinterNamesAsync()
    {
        var queuesTask = FindAsync(FindQueuesAsync);
        var usbTask = usbBackend is null ? Task.FromResult<(string[] Names, Exception? Error)>(([], null))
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
            var output = await run(Command("/usr/bin/lpstat", "-e"), CupsTimeout).ConfigureAwait(false);
            return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        async Task<string[]> FindUsbAsync()
        {
            await UsbAccess.WaitAsync().ConfigureAwait(false);
            try
            {
                var output = await run(Command(usbBackend!), CupsTimeout).ConfigureAwait(false);
                return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(line => line.Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries))
                    .Where(fields => fields is ["direct", _, ..] && IsGeosUsb(fields[1]))
                    .Select(fields => fields[1]).ToArray();
            }
            finally
            {
                UsbAccess.Release();
            }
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

    internal static bool IsUsb(string printer) => printer.StartsWith("usb://", StringComparison.OrdinalIgnoreCase);

    internal static string DisplayName(string printer)
    {
        if (!IsGeosUsb(printer))
            return printer;

        var serial = new Uri(printer).Query.TrimStart('?').Split('&')
            .FirstOrDefault(parameter => parameter.StartsWith("serial=", StringComparison.Ordinal))?[7..];
        return serial is { Length: >= 6 } ? $"GEOS RP-3101 · USB (ESC/POS) · {serial[^6..]}"
            : "GEOS RP-3101 · USB (ESC/POS)";
    }

    private static bool IsGeosUsb(string printer) => Uri.TryCreate(printer, UriKind.Absolute, out var uri)
        && IsUsb(printer) && uri.Host.Equals("Caysn", StringComparison.OrdinalIgnoreCase)
        && Uri.UnescapeDataString(uri.AbsolutePath).Equals("/Thermal Printer", StringComparison.OrdinalIgnoreCase);

    public Task PrintAsync(string printer, ReceiptPrintout receipt) => IsUsb(printer)
        ? PrintUsbAsync(printer, receipt) : PrintQueueAsync(printer, receipt);

    private async Task PrintQueueAsync(string printer, ReceiptPrintout receipt)
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(file, receipt.Pdf).ConfigureAwait(false);
            var media = FormattableString.Invariant($"media=Custom.{receipt.WidthMm:0.##}x{receipt.HeightMm:0.##}mm");
            await run(Command("/usr/bin/lp", "-d", printer, "-t", "Відмітка - спліти", "-o", media,
                "-o", "print-scaling=none", file), CupsTimeout).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private async Task PrintUsbAsync(string printer, ReceiptPrintout receipt)
    {
        if (usbBackend is null || !IsGeosUsb(printer))
            throw new IOException("Прямий USB-друк на цей принтер недоступний.");

        await UsbAccess.WaitAsync().ConfigureAwait(false);
        try
        {
            var file = Path.GetTempFileName();
            try
            {
                await File.WriteAllBytesAsync(file, EscPosReceipt.Encode(receipt)).ConfigureAwait(false);
                // Invoke the system USB backend directly. It sends the bytes without a queue or a filter.
                var command = Command(usbBackend, "1", Environment.UserName, "PunchDesk splits", "1", "", file);
                command.Environment["DEVICE_URI"] = printer;
                await run(command, UsbTimeout).ConfigureAwait(false);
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
