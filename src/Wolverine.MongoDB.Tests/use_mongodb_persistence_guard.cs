using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Shouldly;
using Wolverine.Persistence.Durability;
using Xunit;

namespace Wolverine.MongoDB.Tests;

/// <summary>
/// Argument and repeat-call validation of <see cref="WolverineMongoDbExtensions.UseMongoDbPersistence"/>.
/// None of these facts needs Docker or a running host.
/// </summary>
public class use_mongodb_persistence_guard
{
    [Fact]
    public void a_second_call_is_refused_and_registers_nothing_more()
    {
        var options = new WolverineOptions();
        options.UseMongoDbPersistence("guard_first");
        var stores = options.Services.Count(x => x.ServiceType == typeof(IMessageStore));
        var databases = options.Services.Count(x => x.ServiceType == typeof(IMongoDatabase));

        var ex = Should.Throw<InvalidOperationException>(() => options.UseMongoDbPersistence("guard_second"));

        ex.Message.ShouldContain("guard_second");
        options.Services.Count(x => x.ServiceType == typeof(IMessageStore)).ShouldBe(stores);
        options.Services.Count(x => x.ServiceType == typeof(IMongoDatabase)).ShouldBe(databases);
    }

    [Fact]
    public void a_second_call_with_the_same_database_name_is_refused_too()
    {
        var options = new WolverineOptions();
        options.UseMongoDbPersistence("guard_same");

        Should.Throw<InvalidOperationException>(() => options.UseMongoDbPersistence("guard_same"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void a_missing_database_name_is_refused_at_the_call(string? databaseName)
        => Should.Throw<ArgumentException>(() => new WolverineOptions().UseMongoDbPersistence(databaseName!));
}
