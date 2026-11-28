using ScrapBook.Domain.Entities;
using ScrapBook.Domain.Interfaces;
using ScrapBook.Domain.Models;

namespace ScrapBook.UnitTests.Services;

internal sealed class EventGalleryAccessRepositoryStub : IEventRepository
{
    public Func<EventEntity?> Read { get; set; } = () => null;
    public List<(long AccountId, long EventId)> Reads { get; } = [];

    public Task<EventEntity?> FindLinkedAsync(long accountId, long eventId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Reads.Add((accountId, eventId));
        return Task.FromResult(Read());
    }

    public Task<IReadOnlyList<EventEntity>> ListLinkedAsync(long accountId, long? beforeId, int limit,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<PublicEventModel?> FindByCodeAsync(string code, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<EventEntity?> FindCreationAsync(long accountId, byte[] keyHash, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task InsertAsync(EventEntity item, EventMemberEntity member, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}
