using System.Globalization;
using System.Net;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using PunchDesk.Data;

namespace PunchDesk.LiveResults;

internal sealed class LiveResultsServer(WebApplication app) : IAsyncDisposable
{
    public Uri GetAddress(long eventId) => new(new Uri(app.Urls.Single()), $"/results/{eventId}/");

    public static async Task<LiveResultsServer> StartAsync(EventStore store)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Listen(IPAddress.Loopback, 0);
        });

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (context.Request.Host.Host != "127.0.0.1")
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
            context.Response.Headers.ContentSecurityPolicy =
                "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'";
            await next(context);
        });
        app.MapGet("/results/{eventId:long}/", () => BrowserAsset("results.html", "text/html"));
        app.MapGet("/results/{eventId:long}/standings", IResult (long eventId) =>
            GetStandings(store, eventId) is { } standings ? Results.Json(standings) : Results.NotFound());
        app.MapGet("/results/{eventId:long}/events", (HttpContext context, long eventId) =>
            SendStandings(context, store, eventId, app.Lifetime.ApplicationStopping));
        app.MapGet("/assets/results.css", () => BrowserAsset("results.css", "text/css"));
        app.MapGet("/assets/results.js", () => BrowserAsset("results.js", "text/javascript"));
        app.MapGet("/assets/iof-reports.LICENSE", () => BrowserAsset("iof-reports.LICENSE", "text/plain"));

        try
        {
            await app.StartAsync().ConfigureAwait(false);
            return new LiveResultsServer(app);
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static IResult BrowserAsset(string name, string mimeType) => Results.Stream(
        typeof(LiveResultsServer).Assembly.GetManifestResourceStream($"PunchDesk.LiveResults.Browser.{name}")!,
        $"{mimeType}; charset=utf-8");

    private static async Task SendStandings(HttpContext context, EventStore store, long eventId,
        CancellationToken applicationStopping)
    {
        // A waiting update can subsume older notifications because each message contains the full current standings.
        var changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropWrite
        });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, applicationStopping);
        using var stopReading = stop.Token.Register(() => changes.Writer.TryComplete());

        void Notify(long changedEventId)
        {
            if (changedEventId == eventId)
                changes.Writer.TryWrite(true);
        }

        // Subscribe before reading the initial snapshot so a concurrent commit cannot be lost.
        store.ResultsChanged += Notify;
        try
        {
            if (GetStandings(store, eventId) is not { } initial)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            async IAsyncEnumerable<object> ReadStandings()
            {
                yield return initial;
                await foreach (var _ in changes.Reader.ReadAllAsync())
                {
                    if (GetStandings(store, eventId) is { } standings)
                        yield return standings;
                }
            }

            await TypedResults.ServerSentEvents(ReadStandings()).ExecuteAsync(context);
        }
        finally
        {
            store.ResultsChanged -= Notify;
        }
    }

    private static object? GetStandings(EventStore store, long eventId)
    {
        if (store.GetResults(eventId) is not { } snapshot)
            return null;

        return new
        {
            title = snapshot.Competition.DisplayName,
            date = snapshot.Competition.DisplayDate,
            simulated = snapshot.HasSimulatedResults,
            showPoints = snapshot.Competition.Scoring == ResultScoring.ThousandPoints,
            groups = snapshot.Groups.Select(group => new
            {
                group.Name,
                rows = group.Rows.Select(result => new
                {
                    result.Place, result.Name, result.Club, result.Points,
                    time = FormatDuration(result.Elapsed),
                    behind = result.Behind > TimeSpan.Zero ? $"+{FormatDuration(result.Behind)}" : null,
                    status = result.Status switch
                    {
                        ReadoutStatus.Ok => "Зараховано",
                        ReadoutStatus.CourseError => "Помилки на дистанції",
                        ReadoutStatus.Incomplete => "Неповна зчитка",
                        ReadoutStatus.InvalidTime => "Некоректний час",
                        _ => "Потребує перевірки"
                    }
                })
            })
        };
    }

    private static string? FormatDuration(TimeSpan? value)
    {
        if (value is not { Ticks: > 0 } duration)
            return null;

        var hours = (long)duration.TotalHours;
        var hoursPrefix = hours == 0 ? "" : $"{hours}:";
        var seconds = $"{duration.Minutes:00}:{duration.Seconds:00}";
        var fraction = duration.Ticks % TimeSpan.TicksPerSecond;
        return hoursPrefix + seconds + (fraction == 0
            ? ""
            : "," + fraction.ToString("0000000", CultureInfo.InvariantCulture).TrimEnd('0'));
    }

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await app.StopAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            // App disposal releases the listener even when an active request delayed shutdown.
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }
}
