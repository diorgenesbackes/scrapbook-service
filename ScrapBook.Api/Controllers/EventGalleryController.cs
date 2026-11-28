using Microsoft.AspNetCore.Mvc;
using ScrapBook.Api.Guards;
using ScrapBook.Api.Options;
using ScrapBook.Api.Readers;
using ScrapBook.Application.Services;
using ScrapBook.Domain.Exceptions;
using ScrapBook.Domain.Requests;
using ScrapBook.Domain.Responses;

namespace ScrapBook.Api.Controllers;

[ApiController]
[Route("api/v1/events/{eventId}/gallery")]
public sealed class EventGalleryController(EventGalleryService gallery) : ControllerBase
{
    [HttpGet(Name = "listEventGallery")]
    public async Task<EventGalleryPageResponse> ListAsync(string eventId, CancellationToken cancellationToken)
    {
        var account = EventRequestGuard.RequireAccount(HttpContext);
        return await RunWithinBudgetAsync(
            token => gallery.ListAsync(account, eventId, ReadQuery("filter"), ReadQuery("cursor"), token), cancellationToken);
    }

    [HttpGet("{itemId}", Name = "getEventGalleryItem")]
    public async Task<GalleryItemResponse> GetAsync(string eventId, string itemId, CancellationToken cancellationToken)
    {
        var account = EventRequestGuard.RequireAccount(HttpContext);
        return await RunWithinBudgetAsync(token => gallery.GetAsync(account, eventId, itemId, token), cancellationToken);
    }

    [HttpPost("{itemId}/media-access", Name = "grantEventGalleryMediaAccess")]
    [RequestSizeLimit(1024)]
    public async Task<GalleryMediaAccessResponse> GrantAsync(string eventId, string itemId,
        [FromServices] PublicUiOriginOptions ui, [FromServices] IWebHostEnvironment environment,
        CancellationToken cancellationToken)
    {
        var account = EventRequestGuard.RequireAccount(HttpContext);
        EventRequestGuard.VerifyOrigin(Request, ui, environment);
        return await RunWithinBudgetAsync(async token =>
        {
            var request = await HttpJsonBodyReader.ReadAsync<GalleryMediaAccessRequest>(Request, token);
            return await gallery.GrantAsync(account, eventId, itemId, request, token);
        }, cancellationToken);
    }

    private static async Task<T> RunWithinBudgetAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var result = await operation(budget.Token);
            budget.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new GalleryTimeoutException(error);
        }
    }

    private string? ReadQuery(string name)
    {
        var values = Request.Query[name];
        return values.Count switch
        {
            0 => null,
            1 => values[0],
            _ => throw new EventRequestValidationException(name)
        };
    }
}
