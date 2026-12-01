using MongoDB.Driver;
using Shouldly;
using Wolverine.MongoDB.Internals;
using Xunit;

namespace Wolverine.MongoDB.Tests;

/// <summary>
/// Validation of explicit collection mappings against what a real MongoDB server accepts, so each rule
/// is pinned to server behaviour rather than to a remembered limit.
/// </summary>
[Collection("mongodb")]
public class collection_mapping_validation
{
    private const string ProbeDatabase = "mapping_validation";
    private readonly AppFixture _fixture;

    public collection_mapping_validation(AppFixture fixture) => _fixture = fixture;

    private IMongoDatabase Database => _fixture.Client.GetDatabase(ProbeDatabase);

    private static MongoDbPersistenceOptions options() => new();

    [Fact]
    public void mapping_an_open_generic_type_is_refused()
    {
        var ex = Should.Throw<ArgumentException>(
            () => options().MapEntityCollection(typeof(OpenBox<>), "open_boxes"));

        ex.Message.ShouldContain("closed");
    }

    [Fact]
    public void mapping_an_open_generic_saga_is_refused()
        => Should.Throw<ArgumentException>(
            () => options().MapSagaCollection(typeof(OpenSaga<>), "wolverine_saga_open"));

    [Fact]
    public void mapping_a_closed_generic_type_is_accepted()
        => Should.NotThrow(() => options().MapEntityCollection(typeof(OpenBox<int>), "int_boxes"));

    /// <summary>
    /// The limit is on the namespace <c>database.collection</c>: the longest name the server creates is
    /// the one that makes the namespace exactly 255 bytes, and one byte more is refused.
    /// </summary>
    [Fact]
    public async Task the_server_limit_is_255_bytes_for_the_whole_namespace()
    {
        var ct = TestContext.Current.CancellationToken;
        var fits = new string('a', 255 - ProbeDatabase.Length - 1);
        var tooLong = fits + "a";

        await Database.DropCollectionAsync(fits, ct);
        await Database.CreateCollectionAsync(fits, cancellationToken: ct);
        await Should.ThrowAsync<MongoCommandException>(
            () => Database.CreateCollectionAsync(tooLong, cancellationToken: ct));
    }

    [Fact]
    public void a_name_that_overflows_the_namespace_is_refused_when_mappings_are_applied()
    {
        const string database = "mapping_validation_length";
        var fits = new string('a', 255 - database.Length - 1);

        var ex = Should.Throw<ArgumentException>(() => MongoCollectionNaming.ApplyMappings(database,
            new Dictionary<Type, MongoCollectionMapping>
            {
                [typeof(LongNameDoc)] = new(fits + "a", false)
            }));
        ex.Message.ShouldContain("255");

        Should.NotThrow(() => MongoCollectionNaming.ApplyMappings(database,
            new Dictionary<Type, MongoCollectionMapping>
            {
                [typeof(LongNameDoc)] = new(fits, false)
            }));
    }

    [Fact]
    public void the_length_is_counted_in_utf8_bytes()
    {
        const string database = "mapping_validation_utf8";
        var twoByteChars = new string('é', (255 - database.Length - 1) / 2 + 1);

        Should.Throw<ArgumentException>(() => MongoCollectionNaming.ApplyMappings(database,
            new Dictionary<Type, MongoCollectionMapping>
            {
                [typeof(Utf8Doc)] = new(twoByteChars, false)
            }));
    }

    [Fact]
    public async Task a_name_with_a_capital_system_prefix_is_accepted_by_the_server_and_by_the_mapping()
    {
        var ct = TestContext.Current.CancellationToken;
        await Database.DropCollectionAsync("System.audit", ct);
        await Database.CreateCollectionAsync("System.audit", cancellationToken: ct);

        Should.NotThrow(() => options().MapEntityCollection<SystemDoc>("System.audit"));
    }

    [Fact]
    public async Task the_server_refuses_the_lowercase_system_prefix_and_so_does_the_mapping()
    {
        var ct = TestContext.Current.CancellationToken;
        await Should.ThrowAsync<MongoCommandException>(
            () => Database.CreateCollectionAsync("system.audit", cancellationToken: ct));

        Should.Throw<ArgumentException>(() => options().MapEntityCollection<SystemDoc>("system.audit"));
    }

    public class OpenBox<T>
    {
        public Guid Id { get; set; }
    }

    public class OpenSaga<T> : Saga
    {
        public Guid Id { get; set; }
    }

    public class LongNameDoc
    {
        public Guid Id { get; set; }
    }

    public class Utf8Doc
    {
        public Guid Id { get; set; }
    }

    public class SystemDoc
    {
        public Guid Id { get; set; }
    }
}
