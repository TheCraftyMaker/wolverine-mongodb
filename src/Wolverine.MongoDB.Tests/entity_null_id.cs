using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Shouldly;
using Wolverine.MongoDB.Internals;

namespace Wolverine.MongoDB.Tests;

public class NullIdProbeDoc
{
    public string Id { get; set; } = null!;
    public string Name { get; set; } = "";
}

[Collection("mongodb")]
public class entity_null_id
{
    private readonly AppFixture _fixture;
    public entity_null_id(AppFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task upsert_of_an_entity_with_a_null_id_names_the_member_without_blaming_the_class_map()
    {
        var database = _fixture.Client.GetDatabase(AppFixture.DatabaseName);
        using var session = await _fixture.Client.StartSessionAsync(cancellationToken: TestContext.Current.CancellationToken);

        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await MongoEntityOperations.UpsertAsync(
                database, session, new NullIdProbeDoc { Name = "x" }, TestContext.Current.CancellationToken));

        BsonClassMap.LookupClassMap(typeof(NullIdProbeDoc)).IdMemberMap.MemberName.ShouldBe("Id");
        ex.Message.ShouldNotContain("has no mapped _id member");
        ex.Message.ShouldContain("Id");
        ex.Message.ShouldContain("no value");
    }

    [Fact]
    public async Task delete_of_an_entity_with_a_null_id_names_the_member()
    {
        var database = _fixture.Client.GetDatabase(AppFixture.DatabaseName);
        using var session = await _fixture.Client.StartSessionAsync(cancellationToken: TestContext.Current.CancellationToken);

        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await MongoEntityOperations.DeleteAsync(
                database, session, new NullIdProbeDoc { Name = "x" }, TestContext.Current.CancellationToken));

        ex.Message.ShouldContain("no value");
    }
}
