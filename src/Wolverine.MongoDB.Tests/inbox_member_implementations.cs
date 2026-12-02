using Shouldly;
using Wolverine.MongoDB.Internals;
using Wolverine.Persistence.Durability;

namespace Wolverine.MongoDB.Tests;

#pragma warning disable CS8981

/// <summary>
/// This fact does not need MongoDB, so it runs without Docker. <see cref="IMessageInbox.DeleteIncomingEnvelopeAsync"/> has a default body that
/// marks the row handled instead of deleting it, so a store that does not implement the member compiles and
/// silently keeps the row.
/// </summary>
public class inbox_member_implementations
{
    [Fact]
    public void the_store_implements_delete_incoming_envelope_itself()
    {
        var map = typeof(MongoDbMessageStore).GetInterfaceMap(typeof(IMessageInbox));
        var index = Array.FindIndex(map.InterfaceMethods,
            m => m.Name == nameof(IMessageInbox.DeleteIncomingEnvelopeAsync));

        index.ShouldBeGreaterThanOrEqualTo(0);
        map.TargetMethods[index].DeclaringType.ShouldBe(typeof(MongoDbMessageStore));
    }
}
