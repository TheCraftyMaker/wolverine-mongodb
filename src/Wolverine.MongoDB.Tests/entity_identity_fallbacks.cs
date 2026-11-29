using JasperFx;
using JasperFx.CodeGeneration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.MongoDB.Internals;
using Wolverine.Persistence;
using Wolverine.Tracking;

namespace Wolverine.MongoDB.Tests;

#pragma warning disable CS8981

/// <summary>
/// Document shapes that Wolverine's identity convention does not cover: a <c>[BsonId]</c> member with a name of its
/// own, and a document with no identity member at all, read only through the whole-collection attributes.
/// </summary>
[Collection("mongodb")]
public class entity_identity_fallbacks
{
    private readonly AppFixture _fixture;
    public entity_identity_fallbacks(AppFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IMongoDatabase Database => _fixture.Client.GetDatabase(AppFixture.DatabaseName);

    private async Task<IHost> BuildHostAsync(Type handlerType, Type entityType)
    {
        await _fixture.ClearAll();
        await Database.DropCollectionAsync(MongoConstants.EntityCollectionName(entityType), Ct);

        return await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Dynamic;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(handlerType);
                opts.Services.AddSingleton<IMongoClient>(_fixture.Client);
                opts.UseMongoDbPersistence(AppFixture.DatabaseName);
                opts.Policies.AutoApplyTransactions();
            }).StartAsync(Ct);
    }

    [Fact]
    public async Task a_bson_id_member_keys_the_entity_through_insert_load_and_update()
    {
        using var host = await BuildHostAsync(typeof(CountryHandler), typeof(Country));

        await host.InvokeMessageAndWaitAsync(new RegisterCountry("BE", "Belgium"));
        await host.InvokeMessageAndWaitAsync(new RenameCountry("BE", "Belgique"));

        var documents = await Database.GetCollection<BsonDocument>(MongoConstants.EntityCollectionName(typeof(Country)))
            .Find(FilterDefinition<BsonDocument>.Empty).ToListAsync(Ct);
        documents.Count.ShouldBe(1);
        documents[0]["_id"].AsString.ShouldBe("BE");
        documents[0]["Name"].AsString.ShouldBe("Belgique");
    }

    [Fact]
    public async Task a_document_without_an_identity_member_is_read_by_the_whole_collection_attributes()
    {
        using var host = await BuildHostAsync(typeof(SiteSettingsHandler), typeof(SiteSettings));
        await Database.GetCollection<BsonDocument>(MongoConstants.EntityCollectionName(typeof(SiteSettings)))
            .InsertOneAsync(new BsonDocument { { "Theme", "dark" } }, cancellationToken: Ct);

        var tracked = await host.InvokeMessageAndWaitAsync(new ReadSiteSettings());

        var read = tracked.Sent.SingleMessage<SiteSettingsRead>();
        read.First.ShouldBe("dark");
        read.AllCount.ShouldBe(1);
        read.QueryableCount.ShouldBe(1);
    }
}

/// <summary>Keyed by a <c>[BsonId]</c> member that no Wolverine convention names.</summary>
public class Country
{
    [BsonId] public string IsoCode { get; set; } = "";
    public string Name { get; set; } = "";
}

public record RegisterCountry(string CountryId, string Name);
public record RenameCountry(string CountryId, string Name);

[WolverineIgnore]
public static class CountryHandler
{
    public static Insert<Country> Handle(RegisterCountry msg)
        => Storage.Insert(new Country { IsoCode = msg.CountryId, Name = msg.Name });

    public static Update<Country> Handle(RenameCountry msg, [Entity] Country country)
    {
        country.Name = msg.Name;
        return Storage.Update(country);
    }
}

/// <summary>A singleton settings document with no identity member; the stored <c>_id</c> is ignored on read.</summary>
[BsonIgnoreExtraElements]
public class SiteSettings
{
    public string Theme { get; set; } = "";
}

public record ReadSiteSettings;
public record SiteSettingsRead(string? First, int AllCount, int QueryableCount);

[WolverineIgnore]
public static class SiteSettingsHandler
{
    [NonTransactional]
    public static SiteSettingsRead Handle(ReadSiteSettings msg, [FirstOrDefault] SiteSettings? first,
        [All] IReadOnlyList<SiteSettings> all, [Queryable] IQueryable<SiteSettings> queryable)
        => new(first?.Theme, all.Count, queryable.Count());

    public static void Handle(SiteSettingsRead msg) { }
}
