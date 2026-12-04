using Shouldly;
using Wolverine.MongoDB.Internals;
using Wolverine.Persistence.Durability;

namespace Wolverine.MongoDB.Tests;

/// <summary>
/// <see cref="MongoDbMessageStore.DeadOwners"/>, the pure decision of the dead-node sweep. No MongoDB needed.
/// </summary>
public class dead_owner_judgement
{
    [Theory]
    [InlineData(MessageStoreRole.Ancillary)]
    [InlineData(MessageStoreRole.Tenant)]
    [InlineData(MessageStoreRole.Composite)]
    public void an_empty_live_list_from_the_main_store_judges_no_owner(MessageStoreRole role)
        => MongoDbMessageStore.DeadOwners([3, 7], new HashSet<int>(), role).ShouldBeNull();
}
