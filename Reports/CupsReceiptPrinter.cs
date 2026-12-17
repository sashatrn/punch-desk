using System.ComponentModel;
using System.Diagnostics;

namespace PunchDesk.Reports;

internal interface IReceiptPrinter
{
    bool IsSupported { get; }
    Task<string[]> GetPrinterNamesAsync();
    Task PrintAsync(string printer, ReceiptPrintout receipt);
}

internal sealed class CupsReceiptPrinter : IReceiptPrinter
{
    public bool IsSupported => OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();

    public async Task<string[]> GetPrinterNamesAsync()
    {
        var output = await RunAsync("/usr/bin/lpstat", "-e").ConfigureAwait(false);
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public async Task PrintAsync(string printer, ReceiptPrintout receipt)
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(file, receipt.Pdf).ConfigureAwait(false);
            var media = FormattableString.Invariant($"media=Custom.{receipt.WidthMm:0.##}x{receipt.HeightMm:0.##}mm");
            await RunAsync("/usr/bin/lp", "-d", printer, "-t", "Відмітка - спліти", "-o", media,
                "-o", "print-scaling=none", file).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static async Task<string> RunAsync(string executable, params string[] arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        foreach (var argument in arguments)
            process.StartInfo.ArgumentList.Add(argument);

        try
        {
            process.Start();
        }
        catch (Win32Exception error)
        {
            throw new IOException("Не вдалося запустити системну службу друку CUPS.", error);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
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
            throw new IOException("Системна служба друку не відповіла вчасно. Перевірте чергу принтера.");
        }

        if (process.ExitCode != 0)
        {
            var message = (await errors.ConfigureAwait(false)).Trim();
            throw new IOException(message.Length > 0 ? message : $"Помилка CUPS, код {process.ExitCode}.");
        }
        return await output.ConfigureAwait(false);
    }
}
