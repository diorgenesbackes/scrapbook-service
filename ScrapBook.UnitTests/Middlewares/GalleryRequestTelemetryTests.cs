using System.Diagnostics.Metrics;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using ScrapBook.Api.ExceptionHandlers;
using ScrapBook.Api.Middlewares;
using ScrapBook.Domain.Exceptions;

namespace ScrapBook.UnitTests.Middlewares;

public sealed class GalleryRequestTelemetryTests
{
    [Theory]
    [InlineData("GET", "listEventGallery", 200, "page", "success")]
    [InlineData("GET", "getEventGalleryItem", 200, "detail", "success")]
    [InlineData("POST", "grantEventGalleryMediaAccess", 200, "grant", "issued")]
    [InlineData("GET", "listEventGallery", 401, "page", "denied")]
    [InlineData("GET", "getEventGalleryItem", 404, "detail", "denied")]
    [InlineData("POST", "grantEventGalleryMediaAccess", 403, "grant", "denied")]
    [InlineData("GET", "listEventGallery", 400, "page", "rejected")]
    [InlineData("POST", "grantEventGalleryMediaAccess", 409, "grant", "rejected")]
    [InlineData("POST", "grantEventGalleryMediaAccess", 503, "grant", "failure")]
    public async Task RecordsBoundedOutcomeAndLatencyWithoutChangingResponseAsync(
        string method, string name, int status, string operation, string outcome)
    {
        var context = CreateContext(method, name);
        await using var body = new MemoryStream();
        context.Response.Body = body;
        var originalBody = status == 200
            ? "{\"senderName\":\"private-author\",\"caption\":\"private-caption\",\"url\":\"https://media.invalid/private-object?Signature=private-signature\"}"
            : "{\"code\":\"ORIGINAL_PROBLEM_CODE\"}";
        var middleware = new CorrelationMiddleware(async current =>
        {
            Assert.Same(context, current);
            current.Response.StatusCode = status;
            current.Response.ContentType = status == 200 ? "application/json" : "application/problem+json";
            current.Response.Headers.CacheControl = "no-store";
            await current.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(originalBody), current.RequestAborted);
        }, NullLogger<CorrelationMiddleware>.Instance);

        await ObserveMetricsAsync(() => middleware.InvokeAsync(context), operation, outcome);

        Assert.Equal(status, context.Response.StatusCode);
        Assert.Equal(status == 200 ? "application/json" : "application/problem+json", context.Response.ContentType);
        Assert.Equal("no-store", context.Response.Headers.CacheControl);
        Assert.Equal(originalBody, Encoding.UTF8.GetString(body.ToArray()));
    }

    [Theory]
    [InlineData(true, false, "timeout")]
    [InlineData(false, false, "failure")]
    [InlineData(true, true, "client_aborted")]
    public async Task DistinguishesHandledTimeoutFromOtherServiceFailuresAndCancellationAsync(
        bool timeout, bool abort, string outcome)
    {
        using var cancellation = new CancellationTokenSource();
        var context = CreateContext("GET", "listEventGallery");
        context.RequestAborted = cancellation.Token;
        await using var body = new MemoryStream();
        context.Response.Body = body;
        var handler = new GlobalExceptionHandler(NullLogger<GlobalExceptionHandler>.Instance);
        Exception cause = timeout
            ? new GalleryTimeoutException(new TimeoutException("private-detail"))
            : new PostgresUnavailableException();
        var middleware = new CorrelationMiddleware(async current =>
        {
            Assert.True(await handler.TryHandleAsync(current, cause, current.RequestAborted));
            if (abort) cancellation.Cancel();
        }, NullLogger<CorrelationMiddleware>.Instance);

        await ObserveMetricsAsync(() => middleware.InvokeAsync(context), "page", outcome);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Contains("DEPENDENCY_UNAVAILABLE", Encoding.UTF8.GetString(body.ToArray()));
        Assert.DoesNotContain("private-detail", Encoding.UTF8.GetString(body.ToArray()));
    }

    [Theory]
    [InlineData(true, "client_aborted")]
    [InlineData(false, "failure")]
    public async Task RethrowsCancellationAndUnexpectedFailuresWithoutWritingAResponseAsync(bool abort, string outcome)
    {
        using var cancellation = new CancellationTokenSource();
        var context = CreateContext("POST", "grantEventGalleryMediaAccess");
        context.RequestAborted = cancellation.Token;
        Exception cause = abort ? new OperationCanceledException(cancellation.Token) : new InvalidOperationException("private-object");
        var middleware = new CorrelationMiddleware(current =>
        {
            Assert.Equal(cancellation.Token, current.RequestAborted);
            if (abort) cancellation.Cancel();
            return Task.FromException(cause);
        }, NullLogger<CorrelationMiddleware>.Instance);

        await ObserveMetricsAsync(async () =>
        {
            var failure = await Record.ExceptionAsync(() => middleware.InvokeAsync(context));
            Assert.Same(cause, failure);
        }, "grant", outcome);

        Assert.False(context.Response.HasStarted);
    }

    [Theory]
    [InlineData("GET", "listEvents")]
    [InlineData("OPTIONS", "listEventGallery")]
    [InlineData("GET", null)]
    public async Task LeavesOtherRequestsOutsideGalleryMetricsAsync(string method, string? name)
    {
        var context = CreateContext(method, name);
        var middleware = new CorrelationMiddleware(current =>
        {
            current.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        }, NullLogger<CorrelationMiddleware>.Instance);

        await ObserveMetricsAsync(() => middleware.InvokeAsync(context), null, null);

        Assert.Equal(StatusCodes.Status204NoContent, context.Response.StatusCode);
    }

    private static DefaultHttpContext CreateContext(string method, string? name)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = "/api/v1/events/777/gallery/file-888/media-access";
        context.Request.QueryString = new QueryString("?cursor=private-cursor");
        context.Request.RouteValues["eventId"] = "777";
        context.Request.RouteValues["itemId"] = "file-888";
        if (name is not null)
        {
            context.SetEndpoint(new Endpoint(_ => Task.CompletedTask,
                new EndpointMetadataCollection(new EndpointNameMetadata(name)), name));
        }
        return context;
    }

    private static async Task ObserveMetricsAsync(Func<Task> run, string? operation, string? outcome)
    {
        var observing = new AsyncLocal<bool> { Value = true };
        var counts = new List<(string? Unit, long Value, KeyValuePair<string, object?>[] Tags)>();
        var durations = new List<(string? Unit, double Value, KeyValuePair<string, object?>[] Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == "ScrapBook.Gallery") current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (!observing.Value) return;
            Assert.Equal("scrapbook.gallery.requests", instrument.Name);
            counts.Add((instrument.Unit, value, tags.ToArray()));
        });
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            if (!observing.Value) return;
            Assert.Equal("scrapbook.gallery.duration", instrument.Name);
            durations.Add((instrument.Unit, value, tags.ToArray()));
        });
        listener.Start();

        await run();

        if (operation is null)
        {
            Assert.Empty(counts);
            Assert.Empty(durations);
            return;
        }
        var count = Assert.Single(counts);
        var duration = Assert.Single(durations);
        Assert.Equal(("{request}", 1L), (count.Unit, count.Value));
        Assert.Equal("s", duration.Unit);
        Assert.True(double.IsFinite(duration.Value) && duration.Value >= 0);
        foreach (var tags in new[] { count.Tags, duration.Tags })
        {
            var dimensions = tags.ToDictionary();
            Assert.Equal(2, dimensions.Count);
            Assert.Equal(operation, dimensions["operation"]);
            Assert.Equal(outcome, dimensions["outcome"]);
        }
    }
}
