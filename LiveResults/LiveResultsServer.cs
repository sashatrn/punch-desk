using System.Net;
using System.Net.ServerSentEvents;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using PunchDesk.Data;
using PunchDesk.Reports;

namespace PunchDesk.LiveResults;

internal sealed class LiveResultsServer(WebApplication app) : IAsyncDisposable
{
    public Uri GetAddress(long eventId, long? stageId = null) => new(new Uri(app.Urls.Single()),
        stageId is long selected ? $"/results/{eventId}/stages/{selected}/" : $"/results/{eventId}/");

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
                "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self'; frame-ancestors 'none'; base-uri 'none'";
            await next(context);
        });
        app.MapGet("/results/{eventId:long}/", IResult (long eventId) =>
            store.IsCompetitionActive(eventId) ? BrowserAsset("results.html", "text/html") : Results.NotFound());
        app.MapGet("/results/{eventId:long}/standings", IResult (long eventId) =>
            GetStandings(store, eventId) is { } standings ? Results.Json(standings) : Results.NotFound());
        app.MapGet("/results/{eventId:long}/events", (HttpContext context, long eventId) =>
            SendStandings(context, store, eventId, () => GetStandings(store, eventId), app.Lifetime.ApplicationStopping));
        app.MapGet("/results/{eventId:long}/logos/{side}.png", IResult (long eventId, string side) =>
            (side is "left" or "right") && store.GetPdfLogo(eventId, side == "right") is { } logo
                ? Results.Bytes(logo, "image/png") : Results.NotFound());
        app.MapGet("/results/{eventId:long}/stages/{stageId:long}/", IResult (long eventId, long stageId) =>
            StageStore(eventId, stageId) is not null ? BrowserAsset("results.html", "text/html") : Results.NotFound());
        app.MapGet("/results/{eventId:long}/stages/{stageId:long}/standings", IResult (long eventId, long stageId) =>
            StageStore(eventId, stageId) is { } scope && GetStandings(scope, eventId, stageId) is { } standings ? Results.Json(standings) : Results.NotFound());
        app.MapGet("/results/{eventId:long}/stages/{stageId:long}/events", async (HttpContext context, long eventId, long stageId) =>
        {
            if (StageStore(eventId, stageId) is { } scope)
                await SendStandings(context, store, eventId, () => GetStandings(scope, eventId, stageId), app.Lifetime.ApplicationStopping);
            else
                context.Response.StatusCode = StatusCodes.Status404NotFound;
        });
        app.MapGet("/results/{eventId:long}/summary/", IResult (long eventId) =>
            store.IsCompetitionActive(eventId) && store.GetStages(eventId).Count > 1
                ? BrowserAsset("results.html", "text/html") : Results.NotFound());
        app.MapGet("/results/{eventId:long}/summary/standings", IResult (long eventId) =>
            GetOverallStandings(store, eventId) is { } standings ? Results.Json(standings) : Results.NotFound());
        app.MapGet("/results/{eventId:long}/summary/events", (HttpContext context, long eventId) =>
            SendStandings(context, store, eventId, () => GetOverallStandings(store, eventId), app.Lifetime.ApplicationStopping));
        app.MapGet("/assets/results.css", () => BrowserAsset("results.css", "text/css"));
        app.MapGet("/assets/results.js", () => BrowserAsset("results.js", "text/javascript"));
        app.MapGet("/assets/iof-reports.LICENSE", () => BrowserAsset("iof-reports.LICENSE", "text/plain"));

        EventStore? StageStore(long eventId, long stageId) => store.IsCompetitionActive(eventId) &&
            store.GetStages(eventId).FirstOrDefault(stage => stage.Id == stageId) is { } stage ? store.ForStage(stage) : null;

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
        Func<object?> readStandings, CancellationToken applicationStopping)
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
            if (readStandings() is not { } initial)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            async IAsyncEnumerable<SseItem<object>> ReadStandings()
            {
                yield return new(initial);
                await foreach (var _ in changes.Reader.ReadAllAsync())
                {
                    if (readStandings() is { } standings)
                        yield return new(standings);
                    else
                        yield return new(false, "competition-unavailable");
                }
            }

            await TypedResults.ServerSentEvents(ReadStandings()).ExecuteAsync(context);
        }
        finally
        {
            store.ResultsChanged -= Notify;
        }
    }

    private static StageResultsReport? GetStandings(EventStore store, long eventId, long? stageId = null) =>
        StageResultsReport.Load(store, eventId) is { } standings ? standings with
        {
            Navigation = GetNavigation(store, eventId, stageId),
            Logos = LogoLinks(store, eventId)
        } : null;

    private static OverallResultsReport? GetOverallStandings(EventStore store, long eventId) =>
        store.GetOverallResults(eventId) is { } snapshot ? OverallResultsReport.From(snapshot) with
        {
            Navigation = GetNavigation(store, eventId, summary: true),
            Logos = LogoLinks(store, eventId)
        } : null;

    private static ResultsLogos? LogoLinks(EventStore store, long eventId)
    {
        var (revision, left, right) = store.GetPdfLogoInfo(eventId);
        return left || right ? new ResultsLogos(left ? Logo("left") : null, right ? Logo("right") : null) : null;

        string Logo(string side) => FormattableString.Invariant($"/results/{eventId}/logos/{side}.png?v={revision}");
    }

    private static IReadOnlyList<ResultsTab> GetNavigation(EventStore store, long eventId, long? stageId = null, bool summary = false)
    {
        var stages = store.GetStages(eventId);
        if (stages.Count < 2)
            return [];

        var activeStageId = stageId ?? stages[0].Id;
        return
        [
            ..stages.Select(stage => new ResultsTab(stage.DisplayName,
                $"/results/{eventId}/stages/{stage.Id}/", !summary && stage.Id == activeStageId)),
            new("Підсумок", $"/results/{eventId}/summary/", summary)
        ];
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
