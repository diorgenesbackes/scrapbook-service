using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace ScrapBook.Api.Diagnostics;

internal static class GalleryRequestTelemetry
{
    private const string Grant = "grant";
    private static readonly object TimeoutKey = new();
    private static readonly Meter Meter = new("ScrapBook.Gallery");
    private static readonly Counter<long> Requests = Meter.CreateCounter<long>("scrapbook.gallery.requests", "{request}");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("scrapbook.gallery.duration", "s",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.05, 0.1, 0.25, 0.5, 1, 2] });

    public static string? GetOperation(Endpoint? endpoint, string method) =>
        endpoint?.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName switch
        {
            "listEventGallery" when HttpMethods.IsGet(method) => "page",
            "getEventGalleryItem" when HttpMethods.IsGet(method) => "detail",
            "grantEventGalleryMediaAccess" when HttpMethods.IsPost(method) => Grant,
            _ => null
        };

    public static void MarkTimeout(HttpContext context) => context.Items[TimeoutKey] = true;

    public static bool IsTimeout(HttpContext context) => context.Items.ContainsKey(TimeoutKey);

    public static void Record(string operation, int status, bool completed, bool aborted, bool timedOut, TimeSpan elapsed)
    {
        var outcome = (aborted, completed, timedOut, status) switch
        {
            (true, _, _, _) => "client_aborted",
            (_, false, _, _) => "failure",
            (_, _, true, _) => "timeout",
            (_, _, _, >= 500) => "failure",
            (_, _, _, 401 or 403 or 404) => "denied",
            (_, _, _, >= 400) => "rejected",
            (_, _, _, >= 200 and < 300) when operation == Grant => "issued",
            _ => "success"
        };
        var tags = new TagList { { "operation", operation }, { "outcome", outcome } };
        Requests.Add(1, tags);
        Duration.Record(elapsed.TotalSeconds, tags);
    }
}
