using System.Text.Json;
using FluentAssertions;
using MongoDB.Bson;
using OxQL.Core.Binding;
using OxQL.Core.Engine;
using OxQL.Core.Models;
using OxQL.Mongo;
using OxQL.Mongo.Legacy;
using OxQL.Mongo.Resolve;
using OxQL.Tests.Bind;
using Xunit;

namespace OxQL.Tests.Execute;

/// <summary>
/// The host's access policy (<see cref="IEntityAccessPolicy"/>): a denied entity is 403, on an
/// internal call no rows; a filter stands in front of the queried entity and inside every join, under
/// both contracts; an owner's answers are cached per user.
/// </summary>
public class EntityAccessTests
{
    private const string Order = "probe.order";
    private const string Nothing = """{ "$match" : { "_id" : { "$in" : [] } } }""";

    private sealed class Policy(Func<string, EntityAccess> answer) : IEntityAccessPolicy
    {
        public ValueTask<EntityAccess> EntityAsync(string entityId, CancellationToken cancellationToken) => ValueTask.FromResult(answer(entityId));
    }

    private static Policy Denying(string denied) => new(entity => entity == denied ? EntityAccess.None : EntityAccess.All);

    private static (MongoQueryEngine Engine, FakeAggregateRunner Runner, FakeRemoteClient Client) Host()
    {
        var runner = new FakeAggregateRunner();
        var client = new FakeRemoteClient();
        var options = BindHost.Options();

        return (new MongoQueryEngine(new StaticEntityModelProvider(BindHost.Probe), runner, BindHost.Cursors, options, client, cache: new OwnerFetchCache(options)), runner, client);
    }

    private static Task<QueryOutcome> RunAsync(MongoQueryEngine engine, string pipeline, RequestContext context) =>
        engine.ExecuteAsync(BindHost.Request(Order, pipeline), context);

    [Fact]
    public async Task A_queried_entity_the_caller_may_not_read_is_403_and_reads_nothing()
    {
        var (engine, runner, _) = Host();

        var outcome = await RunAsync(engine, """[{ "page": { "limit": 5 } }]""", BindHost.Context() with { Access = Denying(Order) });

        var refusal = outcome.Should().BeOfType<QueryOutcome.Refused>().Subject.Refusal;
        refusal.Status.Should().Be(403);
        refusal.Errors!.Single().Code.Should().Be(Codes.AccessDenied);
        runner.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task On_an_internal_call_a_denied_entity_answers_no_rows()
    {
        var (engine, runner, _) = Host();

        var outcome = await RunAsync(engine, """[{ "page": { "limit": 5 } }]""", BindHost.Context() with { Access = Denying(Order), Internal = true });

        outcome.Should().BeOfType<QueryOutcome.Success>();
        runner.Calls.Should().NotBeEmpty().And.OnlyContain(call => call.Stages[0] == BsonDocument.Parse(Nothing));
    }

    [Theory]
    [InlineData("""[{ "page": { "limit": 5, "count": true } }]""")]
    [InlineData("""[{ "group": { "by": [{ "path": "number", "as": "nr" }], "fields": { "n": { "count": true } } } }]""")]
    public async Task The_filter_leads_every_aggregate_of_the_query(string pipeline)
    {
        var (engine, runner, _) = Host();

        var outcome = await RunAsync(engine, pipeline, BindHost.Context() with { Access = new Policy(_ => new EntityAccess(true, """{"Number":"x"}""")) });

        outcome.Should().BeOfType<QueryOutcome.Success>(outcome is QueryOutcome.Refused refused ? BindHost.Describe(refused.Refusal) : "");
        runner.Calls.Should().NotBeEmpty().And.OnlyContain(call => call.Stages[0] == new BsonDocument("$match", new BsonDocument("Number", "x")));
    }

    [Fact]
    public async Task Without_a_policy_or_a_filter_the_stages_are_those_the_compiler_wrote()
    {
        var (plain, plainRunner, _) = Host();
        var (open, openRunner, _) = Host();

        await RunAsync(plain, """[{ "page": { "limit": 5 } }]""", BindHost.Context());
        await RunAsync(open, """[{ "page": { "limit": 5 } }]""", BindHost.Context() with { Access = new Policy(_ => EntityAccess.All) });

        openRunner.Calls[0].Stages.Should().Equal(plainRunner.Calls[0].Stages);
    }

    [Fact]
    public async Task A_join_is_filtered_by_the_entity_its_collection_stores_at_every_depth()
    {
        var order = BindHost.Probe.Entities[Order];
        var inner = new BsonDocument("$lookup", new BsonDocument { ["from"] = "unknown", ["pipeline"] = new BsonArray(), ["as"] = "u" });
        var lookup = new BsonDocument("$lookup", new BsonDocument { ["from"] = order.Collection, ["pipeline"] = new BsonArray { inner }, ["as"] = "o" });
        var facet = new BsonDocument("$facet", new BsonDocument("list", new BsonArray { lookup }));
        var before = facet.DeepClone();
        var other = BindHost.Probe.Entities.Values.First(entity => entity.Collection != order.Collection);

        var stages = await AccessFilter.ApplyAsync(Denying(Order), BindHost.Probe, other, [facet], CancellationToken.None);

        var joined = stages.Single()["$facet"]["list"][0]["$lookup"]["pipeline"].AsBsonArray;
        joined[0].Should().Be(BsonDocument.Parse(Nothing));
        joined[1]["$lookup"]["pipeline"][0].Should().Be(BsonDocument.Parse(Nothing), "no entity is stored in the collection");
        facet.Equals(before).Should().BeTrue("compiled stages are not changed");
    }

    [Fact]
    public async Task A_stage_that_reads_another_collection_unfiltered_is_not_sent()
    {
        var act = async () => await AccessFilter.ApplyAsync(Denying(""), BindHost.Probe, BindHost.Probe.Entities[Order], [new BsonDocument("$unionWith", "other")], CancellationToken.None);

        await act.Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task The_legacy_pipeline_refuses_a_denied_entity_and_empties_a_lookup_into_an_unknown_collection()
    {
        var runner = new FakeAggregateRunner();
        var options = BindHost.Options();
        var pipeline = new LegacyPipeline(new StaticEntityModelProvider(BindHost.Probe), runner, options);
        var request = JsonDocument.Parse("""{ "entityType": "probe.order", "pipeline": [{ "lookup": { "from": "secrets", "localPath": "Number", "foreignPath": "Number", "as": "s" } }, { "page": { "limit": 5 } }] }""").RootElement;

        var denied = await pipeline.ExecuteAsync(request, BindHost.Context(options, contract: 1) with { Access = Denying(Order) }, CancellationToken.None);

        denied.Should().BeOfType<QueryOutcome.Refused>().Subject.Refusal.Status.Should().Be(403);
        runner.Calls.Should().BeEmpty();

        await pipeline.ExecuteAsync(request, BindHost.Context(options, contract: 1) with { Access = Denying("") }, CancellationToken.None);

        runner.Calls.Should().ContainSingle().Which.Stages.Single(stage => stage.Contains("$lookup"))["$lookup"]["pipeline"][0].Should().Be(BsonDocument.Parse(Nothing));
    }

    [Fact]
    public async Task What_an_owner_answered_one_user_is_not_served_to_another()
    {
        const string Pipeline = """[{ "resolve": { "path": "contactNumber", "as": "contact" } }, { "project": { "number": 1, "contact.name": 1 } }, { "page": { "limit": 10 } }]""";

        var (engine, runner, client) = Host();
        runner.PageRows = [new BsonDocument { ["_id"] = new BsonBinaryData(Guid.NewGuid(), GuidRepresentation.Standard), ["Number"] = "a", ["ContactNumber"] = "c1" }];
        client.Script = (_, _, _) => new FakeRemoteClient.Answer.Rows(FakeRemoteClient.Row("number", "c1", ("name", "Alice")));

        await RunAsync(engine, Pipeline, BindHost.Context() with { UserId = "a" });
        await RunAsync(engine, Pipeline, BindHost.Context() with { UserId = "a" });
        client.Calls.Should().HaveCount(1, "the same user is served from the cache");

        client.Script = (_, _, _) => new FakeRemoteClient.Answer.Rows();
        var other = await RunAsync(engine, Pipeline, BindHost.Context() with { UserId = "b" });

        client.Calls.Should().HaveCount(2);
        JsonSerializer.Serialize(other.Should().BeOfType<QueryOutcome.Success>().Subject.Result.Items).Should().NotContain("Alice");
    }
}
