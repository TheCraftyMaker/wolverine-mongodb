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

    [Fact]
    public void the_main_store_with_no_node_documents_judges_every_owner_dead()
        => MongoDbMessageStore.DeadOwners([3, 7], new HashSet<int>(), MessageStoreRole.Main)!
            .ShouldBe([3, 7], ignoreOrder: true);

    [Theory]
    [InlineData(MessageStoreRole.Main)]
    [InlineData(MessageStoreRole.Ancillary)]
    public void owners_that_are_live_or_any_node_are_not_dead(MessageStoreRole role)
        => MongoDbMessageStore.DeadOwners([MongoConstants.AnyNode, 3, 7, 9], new HashSet<int> { 3, 9 }, role)!
            .ShouldBe([7]);
}
