namespace PunchDesk.Reports;

internal sealed record UsbReceiptJob(string Printer, byte[] Payload, string Description);

internal sealed class UsbReceiptQueue(Func<Task<string[]>> discover, Func<UsbReceiptJob, Task> send,
    Action<UsbReceiptJob, Exception> reportFailure, TimeSpan pollInterval) : IDisposable
{
    private readonly object _gate = new();
    private readonly LinkedList<UsbReceiptJob> _waiting = new();
    private bool _enabled = true;
    private bool _running;
    private bool _closed;

    internal bool TryEnqueue(UsbReceiptJob job)
    {
        lock (_gate)
        {
            if (_closed)
                throw new IOException("Чергу USB-друку закрито.");
            if (!_enabled)
                return false;

            _waiting.AddLast(job);
            if (!_running)
            {
                _running = true;
                _ = Task.Run(PrintWaitingAsync);
            }
            return true;
        }
    }

    internal int SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            _enabled = enabled;
            if (enabled)
                return 0;

            var discarded = _waiting.Count;
            _waiting.Clear();
            return discarded;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _closed = true;
            _waiting.Clear();
        }
    }

    private async Task PrintWaitingAsync()
    {
        while (true)
        {
            lock (_gate)
            {
                if (_waiting.Count == 0)
                {
                    _running = false;
                    return;
                }
            }

            string[] online;
            try
            {
                online = await discover().ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A failed probe does not establish that any printer is ready to receive data.
                online = [];
            }

            var job = TakeNextOnline(online);
            if (job is null)
            {
                await Task.Delay(pollInterval).ConfigureAwait(false);
                continue;
            }

            try
            {
                await send(job).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Once submission starts, the printer may have received the data even on error.
                reportFailure(job, error);
            }
        }
    }

    private UsbReceiptJob? TakeNextOnline(string[] online)
    {
        lock (_gate)
        {
            for (var node = _waiting.First; node is not null; node = node.Next)
            {
                if (!online.Contains(node.Value.Printer, StringComparer.Ordinal))
                    continue;

                _waiting.Remove(node);
                return node.Value;
            }
            return null;
        }
    }
}
