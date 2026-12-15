using System.Globalization;
using System.Net;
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
        app.MapGet("/results/{eventId:long}/standings", (long eventId) => GetStandings(store, eventId));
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

    private static IResult GetStandings(EventStore store, long eventId)
    {
        if (store.GetResults(eventId) is not { } snapshot)
            return Results.NotFound();

        return Results.Json(new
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
        });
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
