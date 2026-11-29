using MongoDB.Driver;
using OrderDemo.Domain.Aggregates;

namespace OrderDemo.Infrastructure.Persistence;

/// <summary>
/// Repository abstraction for <see cref="Product"/> inventory (write side).
/// The read and the update accept an <see cref="IClientSessionHandle"/> so they
/// participate in the same MongoDB transaction as the order write: a read on the
/// session sees the reservations the transaction has already made.
/// </summary>
public interface IInventoryRepository
{
    Task<Product?> FindByIdAsync(Guid productId, IClientSessionHandle session, CancellationToken ct = default);
    Task UpdateAsync(Product product, IClientSessionHandle session, CancellationToken ct = default);
    Task AddAsync(Product product, CancellationToken ct = default);
}
