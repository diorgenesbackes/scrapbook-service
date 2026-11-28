using System.Diagnostics;
using ScrapBook.Api.Diagnostics;

namespace ScrapBook.Api.Middlewares;

public sealed partial class CorrelationMiddleware(RequestDelegate next, ILogger<CorrelationMiddleware> logger)
{
    public const string HeaderName = "X-Correlation-Id";

    public async Task InvokeAsync(HttpContext context)
    {
        var values = context.Request.Headers[HeaderName];
        var correlation = values.Count == 1 && values[0] is { Length: 36 } header
            && Guid.TryParseExact(header, "D", out var parsed) && parsed != Guid.Empty ? parsed : Guid.NewGuid();
        context.Items[HeaderName] = correlation;
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[HeaderName] = correlation.ToString("D");
            return Task.CompletedTask;
        });

        var started = Stopwatch.GetTimestamp();
        var endpoint = context.GetEndpoint();
        var route = (endpoint as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
        var method = context.Request.Method switch
        {
            "GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE" or "OPTIONS" => context.Request.Method,
            _ => "OTHER"
        };
        var galleryOperation = GalleryRequestTelemetry.GetOperation(endpoint, context.Request.Method);
        var activity = Activity.Current;
        using var scope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["correlationId"] = correlation,
            ["traceId"] = activity?.TraceId.ToString(),
            ["spanId"] = activity?.SpanId.ToString(),
            ["requestId"] = context.TraceIdentifier,
            ["route"] = route,
            ["operation"] = route,
            ["httpMethod"] = method
        });

        var completed = false;
        try
        {
            await next(context);
            completed = true;
        }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(started);
            var aborted = context.RequestAborted.IsCancellationRequested;
            var status = context.Response.StatusCode;
            var timedOut = galleryOperation is not null && GalleryRequestTelemetry.IsTimeout(context);
            if (galleryOperation is not null)
            {
                GalleryRequestTelemetry.Record(galleryOperation, status, completed, aborted, timedOut, elapsed);
            }

            if (aborted)
            {
                LogAborted(logger, elapsed.TotalMilliseconds, "client_aborted");
            }
            else
            {
                var outcome = status switch
                {
                    >= 500 when completed && timedOut => "timeout",
                    >= 500 => "failure",
                    >= 400 => "rejected",
                    _ => "success"
                };
                LogCompleted(logger, status, elapsed.TotalMilliseconds, outcome);
            }
        }
    }

    public static Guid GetCorrelation(HttpContext context) =>
        context.Items.TryGetValue(HeaderName, out var value) && value is Guid correlation ? correlation : Guid.NewGuid();

    [LoggerMessage(EventId = 1000, EventName = "http.request.completed", Level = LogLevel.Information,
        Message = "Requisição concluída com {StatusCode} em {DurationMs} ms ({Outcome})")]
    private static partial void LogCompleted(ILogger logger, int statusCode, double durationMs, string outcome);

    [LoggerMessage(EventId = 1001, EventName = "http.request.aborted", Level = LogLevel.Information,
        Message = "Requisição cancelada pelo cliente em {DurationMs} ms ({Outcome})")]
    private static partial void LogAborted(ILogger logger, double durationMs, string outcome);
}
