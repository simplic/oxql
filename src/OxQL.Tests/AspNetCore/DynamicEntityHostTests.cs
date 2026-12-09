using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using OxQL.AspNetCore;
using OxQL.AspNetCore.Dynamic;
using OxQL.Core.Binding;
using OxQL.Core.Engine;
using OxQL.Model.Build;
using OxQL.Model.Dynamic;
using OxQL.Tests.Bind;
using Xunit;

namespace OxQL.Tests.AspNetCore;

/// <summary>A host's dynamic entities as a test writes them: per organisation a cache key and a set, both changeable.</summary>
internal sealed class ProbeDynamicSource : IDynamicEntitySource
{
    public const string Kpi = "probe.ds_kpi_daily";

    public const string Collection = "analytics_ds_kpi_daily";

    /// <summary>One entity: a key, the scope, a name, a count and a day.</summary>
    public const string KpiTypes = """
        {
          "probe.ds_kpi_daily": {
            "displayName": "Daily KPI",
            "entity": true,
            "properties": [
              { "name": "id", "storageName": "_id", "kind": "guid", "nullable": false },
              { "name": "organizationId", "storageName": "OrganizationId", "kind": "guid", "nullable": false },
              { "name": "name", "storageName": "name", "kind": "string", "nullable": true },
              { "name": "trips", "storageName": "trips", "kind": "long", "nullable": true },
              { "name": "revenue", "storageName": "revenue", "kind": "decimal", "nullable": true },
              { "name": "day", "storageName": "day", "kind": "dateTime", "nullable": false }
            ]
          }
        }
        """;

    private readonly Lock gate = new();
    private readonly Dictionary<Guid, (string Key, DynamicEntitySet Set)> sets = [];

    /// <summary>How often a cache key was asked for.</summary>
    public int Keys;

    /// <summary>How often a set was read.</summary>
    public int Reads;

    /// <summary>What reading a set throws, when it is to fail.</summary>
    public Exception? Fail { get; set; }

    /// <summary>What happens to the source between the question for the key and the read that follows it: run when a read begins.</summary>
    public Action? Reading { get; set; }

    /// <summary>How long every question for a cache key takes.</summary>
    public TimeSpan KeyTakes { get; set; }

    /// <summary>What a read waits for before it answers, when it is to be held.</summary>
    public Task? Hold { get; set; }

    /// <summary>What the read of one organisation's set waits for, where the organisations are to be held apart.</summary>
    public Dictionary<Guid, Task> HoldFor { get; } = [];

    /// <summary>What asking for a cache key throws, when it is to fail.</summary>
    public Exception? FailKey { get; set; }

    /// <summary>What asking for a cache key waits for before it answers, when it is to be held.</summary>
    public Task? HoldKey { get; set; }

    /// <summary>Whether a held call waits whatever its token says, as a source does that hands its token to nothing.</summary>
    public bool Deaf { get; set; }

    public ProbeDynamicSource Define(Guid organisation, string key, string types = KpiTypes, string collection = Collection)
    {
        var storage = JsonNode.Parse(types)!.AsObject()
            .Where(entry => !entry.Key.StartsWith("t_", StringComparison.Ordinal))
            .ToDictionary(entry => entry.Key, _ => new EntityStorage(collection), StringComparer.Ordinal);

        lock (gate)
            sets[organisation] = (key, new DynamicEntitySet(JsonSerializer.Deserialize<JsonElement>(types), storage));

        return this;
    }

    /// <summary>Hands the organisation another set as text, under the cache key and the storage it has: for a text no JSON node takes.</summary>
    public void Replace(Guid organisation, string types)
    {
        lock (gate)
            sets[organisation] = (sets[organisation].Key, new DynamicEntitySet(JsonSerializer.Deserialize<JsonElement>(types), sets[organisation].Set.Storage));
    }

    public void Remove(Guid organisation)
    {
        lock (gate)
            sets.Remove(organisation);
    }

    public async ValueTask<string?> CacheKeyAsync(Guid organisation, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Keys);

        if (KeyTakes > TimeSpan.Zero)
            await Task.Delay(KeyTakes, cancellationToken);

        if (HoldKey is { } hold)
            await hold.WaitAsync(Deaf ? CancellationToken.None : cancellationToken);

        if (FailKey is { } failure)
            throw failure;

        lock (gate)
            return sets.TryGetValue(organisation, out var defined) ? defined.Key : null;
    }

    public async ValueTask<DynamicEntitySet> ReadAsync(Guid organisation, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Reads);
        Reading?.Invoke();

        if ((HoldFor.GetValueOrDefault(organisation) ?? Hold) is { } hold)
            await hold.WaitAsync(Deaf ? CancellationToken.None : cancellationToken);

        if (Fail is { } failure)
            throw failure;

        // An organisation whose set went between the key and the read has an empty one, as a host's store answers.
        lock (gate)
            return sets.TryGetValue(organisation, out var defined)
                ? defined.Set
                : new DynamicEntitySet(JsonSerializer.Deserialize<JsonElement>("{}"), new Dictionary<string, EntityStorage>());
    }

    /// <summary>The Sample host with this source registered as its dynamic entities under the namespace <c>probe</c>.</summary>
    public SampleHost Host(Action<OxQL.Core.Models.OxQLOptions>? options = null) =>
        new(options, services => services.AddOxQLDynamicEntities("probe", "ds_", _ => this));

    /// <summary>The revision the engine publishes for the set as it stands.</summary>
    public static string RevisionOf(string types = KpiTypes) =>
        DynamicEntityComposer.Compose(
            BindHost.Probe,
            new DynamicEntitySet(JsonSerializer.Deserialize<JsonElement>(types), new Dictionary<string, EntityStorage> { [Kpi] = new(Collection) }),
            new DynamicEntityOptions { Namespace = "probe", Prefix = "ds_" }).Revision;
}

/// <summary>
/// A host with dynamic entities over the test server: a contract 2 request of an organisation binds
/// against the host's model and that organisation's entities, and nobody else's request does.
/// </summary>
public class DynamicEntityHostTests
{
    private const string Query = "/OxQL/query";
    private const string Kpis = """{ "entityType": "probe.ds_kpi_daily", "pipeline": [{ "match": { "trips": { "gte": 2 } } }, { "sort": [{ "day": "desc" }] }, { "page": { "limit": 5 } }] }""";
    private const string Customers = """{ "entityType": "probe.customer", "pipeline": [{ "page": { "limit": 1 } }] }""";

    private static readonly Guid Other = Guid.Parse("5b0c7d0e-6f0f-4f43-9e0e-0d4c6f3f2a11");
    private static readonly Guid Row = Guid.Parse("0e2a6a9c-1f4d-4c53-8b1b-1a2f7f0f9b01");

    private static BsonDocument KpiRow() => new()
    {
        ["_id"] = new BsonBinaryData(Row, GuidRepresentation.Standard),
        ["OrganizationId"] = new BsonBinaryData(BindHost.Organisation, GuidRepresentation.Standard),
        ["name"] = "Monday",
        ["trips"] = 4L,
        ["revenue"] = new BsonDecimal128(1234.50m),
        ["day"] = new BsonDateTime(new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc)),
    };

    private static async Task<JsonObject> Read(HttpResponseMessage response) => (await SampleHost.Body(response))!.AsObject();

    [Fact]
    public async Task A_query_on_a_dynamic_entity_runs_on_its_collection_scoped_to_the_organisation_and_answers_in_wire_terms()
    {
        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1");
        using var host = source.Host();

        host.Runner.PageRows = [KpiRow()];

        var response = await host.Client().PostAsync(Query, SampleHost.Json(Kpis));
        var body = await Read(response);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToJsonString());

        var call = host.Runner.Calls.First(made => !made.Stages[^1].Contains("$count"));

        call.Entity.Id.Should().Be(ProbeDynamicSource.Kpi);
        call.Entity.IsDynamic.Should().BeTrue();
        call.Entity.Collection.Should().Be(ProbeDynamicSource.Collection);
        call.Stages[0].ToJson().Should().Be(new BsonDocument("$match", new BsonDocument("OrganizationId", new BsonBinaryData(BindHost.Organisation, GuidRepresentation.Standard))).ToJson());
        call.Stages.Should().Contain(stage => stage.Contains("$match") && stage["$match"].AsBsonDocument.Contains("trips"));
        call.Stages.Should().Contain(stage => stage.Contains("$sort") && stage["$sort"].AsBsonDocument.Contains("day"));

        var row = body["items"]!.AsArray().Single()!.AsObject();

        row["id"]!.GetValue<string>().Should().Be(Row.ToString());
        row["organizationId"]!.GetValue<string>().Should().Be(BindHost.Organisation.ToString());
        row["name"]!.GetValue<string>().Should().Be("Monday");
        row["trips"]!.ToJsonString().Should().Be("4");
        row["revenue"]!.ToJsonString().Should().Be("1234.5");
        row["day"]!.GetValue<string>().Should().Be("2026-12-07T00:00:00Z");
    }

    [Fact]
    public async Task An_organisation_without_the_entity_does_not_have_it()
    {
        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1");
        using var host = source.Host();

        var response = await host.Client(organisation: Other).PostAsync(Query, SampleHost.Json(Kpis));
        var body = await Read(response);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        body["errors"]![0]!["code"]!.GetValue<string>().Should().Be(Codes.UnknownEntity);
        host.Runner.Calls.Should().BeEmpty();
        source.Reads.Should().Be(0, "an organisation without a cache key has no set to read");
    }

    private sealed class EntityPolicy(Func<string, EntityAccess> answer) : IEntityAccessPolicy
    {
        public List<string> Asked { get; } = [];

        public ValueTask<EntityAccess> EntityAsync(string entityId, CancellationToken cancellationToken)
        {
            lock (Asked)
                Asked.Add(entityId);

            return ValueTask.FromResult(answer(entityId));
        }
    }

    private static SampleHost HostWith(ProbeDynamicSource source, IEntityAccessPolicy policy) =>
        new(null, services =>
        {
            services.AddOxQLDynamicEntities("probe", "ds_", _ => source);
            services.AddScoped(_ => policy);
        });

    [Fact]
    public async Task The_hosts_access_policy_is_asked_for_a_dynamic_entity_by_its_id_and_a_denied_one_is_403()
    {
        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1");
        var policy = new EntityPolicy(entity => entity == ProbeDynamicSource.Kpi ? EntityAccess.None : EntityAccess.All);
        using var host = HostWith(source, policy);

        var response = await host.Client().PostAsync(Query, SampleHost.Json(Kpis));
        var body = await Read(response);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, body.ToJsonString());
        body["errors"]![0]!["code"]!.GetValue<string>().Should().Be(Codes.AccessDenied);
        policy.Asked.Should().Contain(ProbeDynamicSource.Kpi);
        host.Runner.Calls.Should().BeEmpty();

        // The host's own entities are as readable as the policy says: the denial is the dynamic entity's alone.
        (await host.Client().PostAsync(Query, SampleHost.Json(Customers))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_filter_of_the_access_policy_stands_in_front_of_a_dynamic_entitys_rows_beside_the_scope()
    {
        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1");
        var policy = new EntityPolicy(entity => entity == ProbeDynamicSource.Kpi ? new EntityAccess(true, """{"name":"Monday"}""") : EntityAccess.All);
        using var host = HostWith(source, policy);

        host.Runner.PageRows = [KpiRow()];

        var response = await host.Client().PostAsync(Query, SampleHost.Json(Kpis));

        response.StatusCode.Should().Be(HttpStatusCode.OK, (await Read(response)).ToJsonString());
        host.Runner.Calls.Should().NotBeEmpty().And.OnlyContain(call =>
            call.Stages.Any(stage => stage == new BsonDocument("$match", new BsonDocument("name", "Monday")))
            && call.Stages.Any(stage => stage.Contains("$match") && stage["$match"].AsBsonDocument.Contains("OrganizationId")));
    }

    [Fact]
    public async Task Two_organisations_define_one_id_each_its_own_way()
    {
        var wide = ProbeDynamicSource.KpiTypes.Replace(
            """{ "name": "trips", "storageName": "trips", "kind": "long", "nullable": true },""",
            """{ "name": "trips", "storageName": "trip_count", "kind": "long", "nullable": true },""",
            StringComparison.Ordinal);
        var source = new ProbeDynamicSource()
            .Define(BindHost.Organisation, "v1")
            .Define(Other, "v1", wide, "analytics_ds_other");
        using var host = source.Host();

        (await host.Client().PostAsync(Query, SampleHost.Json(Kpis))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await host.Client(organisation: Other).PostAsync(Query, SampleHost.Json(Kpis))).StatusCode.Should().Be(HttpStatusCode.OK);

        var pages = host.Runner.Calls.Where(made => !made.Stages[^1].Contains("$count")).ToList();

        pages.Select(page => page.Entity.Collection).Should().Equal(ProbeDynamicSource.Collection, "analytics_ds_other");
        pages[0].Stages.Should().Contain(stage => stage.Contains("$match") && stage["$match"].AsBsonDocument.Contains("trips"));
        pages[1].Stages.Should().Contain(stage => stage.Contains("$match") && stage["$match"].AsBsonDocument.Contains("trip_count"));
        pages[1].Stages[0]["$match"]["OrganizationId"].Equals(new BsonBinaryData(Other, GuidRepresentation.Standard)).Should().BeTrue();
    }

    [Fact]
    public async Task The_hosts_own_entities_are_the_same_ones_for_an_organisation_with_dynamic_entities()
    {
        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1");
        using var host = source.Host();

        (await host.Client().PostAsync(Query, SampleHost.Json(Customers))).StatusCode.Should().Be(HttpStatusCode.OK);

        host.Runner.Calls.Should().NotBeEmpty();
        host.Runner.Calls.Should().OnlyContain(call => ReferenceEquals(call.Entity, BindHost.Probe.Entities["probe.customer"]));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(null)]
    public async Task A_contract_1_request_does_not_see_a_dynamic_entity(int? contract)
    {
        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1");
        using var host = source.Host();

        var response = await host.Client(contract).PostAsync(Query, SampleHost.Json("""{ "entityType": "probe.ds_kpi_daily", "pipeline": [{ "page": { "limit": 5 } }] }"""));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        host.Runner.Calls.Should().BeEmpty();
        source.Keys.Should().Be(0, "contract 1 was written before there were dynamic entities and asks for none");
    }

    [Fact]
    public async Task A_set_is_read_once_for_as_long_as_its_cache_key_stays_and_again_when_it_changes()
    {
        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1");
        using var host = source.Host();
        var client = host.Client();
        var byNote = """{ "entityType": "probe.ds_kpi_daily", "pipeline": [{ "match": { "note": "late" } }, { "page": { "limit": 5 } }] }""";

        (await client.PostAsync(Query, SampleHost.Json(Kpis))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync(Query, SampleHost.Json(Kpis))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync(Query, SampleHost.Json(byNote))).StatusCode.Should().Be(HttpStatusCode.BadRequest, "the entity has no such member yet");

        source.Reads.Should().Be(1);
        source.Keys.Should().Be(4, "the cache key is asked on every request, and once more after the one read");

        // The organisation adds a member: its source names another cache key from then on.
        source.Define(BindHost.Organisation, "v2", ProbeDynamicSource.KpiTypes.Replace(
            """{ "name": "day",""",
            """{ "name": "note", "storageName": "note", "kind": "string", "nullable": true }, { "name": "day",""",
            StringComparison.Ordinal));

        (await client.PostAsync(Query, SampleHost.Json(byNote))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync(Query, SampleHost.Json(Kpis))).StatusCode.Should().Be(HttpStatusCode.OK, "a stored query of the members it had keeps binding");
        source.Reads.Should().Be(2);

        // And takes the entity away again.
        source.Remove(BindHost.Organisation);

        (await client.PostAsync(Query, SampleHost.Json(Kpis))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        source.Reads.Should().Be(2);
    }

    [Fact]
    public async Task A_batch_binds_its_static_and_its_dynamic_queries_against_one_model()
    {
        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1");
        using var host = source.Host();

        host.Runner.PageRows = [KpiRow()];

        var response = await host.Client().PostAsync("/OxQL/batch", SampleHost.Json($$"""{ "queries": [{{Kpis}}, {{Customers}}, { "entityType": "probe.ds_kpi_weekly", "pipeline": [] }] }"""));
        var body = await Read(response);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToJsonString());

        var results = body["results"]!.AsArray();

        results[0]!["items"]!.AsArray().Should().ContainSingle().Which!["trips"]!.ToJsonString().Should().Be("4");
        results[1]!["items"]!.AsArray().Should().ContainSingle();
        results[2]!["errors"]![0]!["code"]!.GetValue<string>().Should().Be(Codes.UnknownEntity);
        source.Keys.Should().Be(2, "a batch asks for the cache key once, not once a query, and the read it made asks once more");
        source.Reads.Should().Be(1);
    }

    /// <summary>
    /// A source whose set changes between any two requests: every question a request asks for the cache
    /// key names another key, and only the set read under the first has the member <c>note</c>. A set
    /// stays as it is while it is read: the question that follows a read names the key it was read under.
    /// </summary>
    private sealed class ChangingSource : IDynamicEntitySource
    {
        /// <summary>How often a request asked for the key; the question the engine asks after a read is not counted.</summary>
        public int Keys;

        private int read;

        public ValueTask<string?> CacheKeyAsync(Guid organisation, CancellationToken cancellationToken) =>
            ValueTask.FromResult<string?>("v" + (Interlocked.Exchange(ref read, 0) == 1 ? Volatile.Read(ref Keys) : Interlocked.Increment(ref Keys)));

        public ValueTask<DynamicEntitySet> ReadAsync(Guid organisation, CancellationToken cancellationToken)
        {
            var types = Volatile.Read(ref Keys) == 1
                ? ProbeDynamicSource.KpiTypes.Replace("""{ "name": "day",""", """{ "name": "note", "storageName": "note", "kind": "string", "nullable": true }, { "name": "day",""", StringComparison.Ordinal)
                : ProbeDynamicSource.KpiTypes;

            Volatile.Write(ref read, 1);

            return ValueTask.FromResult(new DynamicEntitySet(
                JsonSerializer.Deserialize<JsonElement>(types),
                new Dictionary<string, EntityStorage> { [ProbeDynamicSource.Kpi] = new(ProbeDynamicSource.Collection) }));
        }
    }

    private const string ByNote = """{ "entityType": "probe.ds_kpi_daily", "pipeline": [{ "match": { "note": { "eq": "late" } } }, { "page": { "limit": 1 } }] }""";

    [Fact]
    public async Task The_queries_of_a_batch_bind_against_the_set_as_the_batch_found_it_whatever_the_source_says_in_between()
    {
        var source = new ChangingSource();
        using var host = new SampleHost(null, services => services.AddOxQLDynamicEntities("probe", "ds_", _ => source));

        var body = await Read(await host.Client().PostAsync("/OxQL/batch", SampleHost.Json($$"""{ "queries": [{{ByNote}}, {{ByNote}}, {{ByNote}}] }""")));

        // A query that asked for the key again would bind against the set without the member and be refused for it.
        body["results"]!.AsArray().Should().HaveCount(3).And.OnlyContain(result => result!["items"] != null, body.ToJsonString());
        source.Keys.Should().Be(1);

        // The next request is another request: it asks again and finds the set as it is by then.
        var next = await Read(await host.Client().PostAsync("/OxQL/batch", SampleHost.Json($$"""{ "queries": [{{ByNote}}, {{ByNote}}] }""")));

        next["results"]!.AsArray().Should().OnlyContain(result => result!["errors"]![0]!["code"]!.GetValue<string>() == Codes.UnknownPath);
        source.Keys.Should().Be(2);
    }

    private sealed class FixedScope : OxQL.AspNetCore.Scope.IOxQLScopeProvider
    {
        public ValueTask<Guid?> OrganisationAsync(Microsoft.AspNetCore.Http.HttpContext? httpContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult<Guid?>(BindHost.Organisation);
    }

    [Theory]
    [InlineData(false, 4)]
    [InlineData(true, 4)]
    [InlineData(true, 1)]
    public async Task One_batch_asks_for_the_cache_key_once_on_the_public_and_on_the_internal_route(bool internalCall, int concurrency)
    {
        var source = new ChangingSource();
        var options = BindHost.Options(configure =>
        {
            configure.Compat.Enabled = false;
            configure.Execution.BatchConcurrency = concurrency;
        });
        var models = new StaticEntityModelProvider(BindHost.Probe);
        var service = new OxQLQueryService(
            new OxQL.Mongo.MongoQueryEngine(models, new OxQL.Tests.Execute.FakeAggregateRunner(), BindHost.Cursors, options),
            new FixedScope(),
            options,
            models,
            dynamicSource: source,
            dynamicModels: new DynamicEntityModels(models, options, "probe", "ds_"));
        var batch = new OxQL.Core.Models.BatchRequest { Queries = [BindHost.Parse(ByNote), BindHost.Parse(ByNote), BindHost.Parse(ByNote)] };

        var results = (await service.BatchAsync(batch, internalCall)).Should().BeOfType<OxQL.AspNetCore.Batch.BatchOutcome.Success>().Subject.Response.Results;

        results.Should().HaveCount(3).And.OnlyContain(result => result!["items"] != null);
        source.Keys.Should().Be(1);
    }

    [Fact]
    public async Task A_query_of_a_batch_is_given_what_is_left_of_the_batchs_deadline_once_the_source_has_answered()
    {
        // Every question for the key takes 300 ms. The batch's first query waits for the key, the set and the key again
        // before it has a context: some 600 ms of the batch's five seconds are gone before the engine is asked.
        var source = new ProbeDynamicSource { KeyTakes = TimeSpan.FromMilliseconds(300) }.Define(BindHost.Organisation, "v1");
        using var host = source.Host();

        host.Runner.PageRows = [KpiRow()];

        var body = await Read(await host.Client().PostAsync("/OxQL/batch", SampleHost.Json($$"""{ "maxTimeMs": 5000, "queries": [{{Kpis}}, {{Customers}}] }""")));

        body["results"]!.AsArray().Should().HaveCount(2).And.OnlyContain(result => result!["items"] != null, body.ToJsonString());
        source.Keys.Should().Be(2, "the batch asks once, and the composition once more after its read");

        var given = host.Runner.Calls.Select(call => call.Options.MaxTimeMs).ToList();

        given.Should().HaveCount(2);
        given.Should().OnlyContain(allowance => allowance > 0 && allowance <= 5000 - 550, "the engine is given what is left after the wait for the source, not what was left before it");
        given[1].Should().BeLessThanOrEqualTo(given[0], "one deadline for the batch");
    }

    [Fact]
    public async Task A_batch_whose_deadline_passed_while_the_source_was_waited_for_leaves_its_queries_nothing_and_the_read_is_kept()
    {
        var source = new ProbeDynamicSource { KeyTakes = TimeSpan.FromMilliseconds(200) }.Define(BindHost.Organisation, "v1");
        using var host = source.Host();
        var client = host.Client();

        host.Runner.PageRows = [KpiRow()];

        // The host is up before the batch, so the batch's 150 ms are the source's to use up and not the start's.
        (await client.PostAsync(Query, SampleHost.Json(Customers.Replace("probe.customer", "probe.nothing", StringComparison.Ordinal)))).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var keys = source.Keys;
        var reads = source.Reads;

        var body = await Read(await client.PostAsync("/OxQL/batch", SampleHost.Json($$"""{ "maxTimeMs": 150, "queries": [{{Kpis}}, {{Customers}}] }""")));

        // A query with nothing left is given one millisecond, as a query is that starts after its batch's deadline.
        host.Runner.Calls.Select(call => call.Options.MaxTimeMs).Should().Equal([1, 1], body.ToJsonString());

        // The read is not the batch's to cut short: it ran under its own deadline, and what it composed serves the next request.
        (source.Reads - reads).Should().Be(0, "the request before the batch read the set");
        (source.Keys - keys).Should().Be(1);
    }

    [Fact]
    public async Task A_batch_whose_set_cannot_be_read_fails_each_of_its_queries_with_the_one_read()
    {
        var source = new ProbeDynamicSource { Fail = new InvalidDataException("definitions store down") }.Define(BindHost.Organisation, "v1");
        using var host = source.Host();

        var body = await Read(await host.Client().PostAsync("/OxQL/batch", SampleHost.Json($$"""{ "queries": [{{Kpis}}, {{Customers}}, {{Kpis}}] }""")));

        body["results"]!.AsArray().Should().HaveCount(3).And.OnlyContain(result => result!["errors"]![0]!["code"]!.GetValue<string>() == Codes.InternalError, body.ToJsonString());
        body.ToJsonString().Should().NotContain("definitions store down");
        source.Keys.Should().Be(1);
        source.Reads.Should().Be(1, "the later queries are not made to wait for a read that has failed once in this batch");
    }

    [Fact]
    public async Task Explain_names_the_revision_of_the_organisations_entities_and_points_the_type_at_it()
    {
        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1");
        using var host = source.Host();
        var revision = ProbeDynamicSource.RevisionOf();

        var byReference = await Read(await host.Client().PostAsync("/OxQL/explain", SampleHost.Json(
            """{ "entityType": "probe.ds_kpi_daily", "pipeline": [{ "match": { "trips": { "gte": 2 } } }] }""")));

        byReference["valid"]!.GetValue<bool>().Should().BeTrue(byReference.ToJsonString());
        byReference["revision"]!["entities"]!.AsObject().Select(pair => (pair.Key, pair.Value!.GetValue<string>())).Should().Equal(("probe", revision));

        var named = byReference["types"]!["t:probe.ds_kpi_daily"]!.AsObject();

        named["entity"]!.GetValue<string>().Should().Be(ProbeDynamicSource.Kpi);
        named["service"]!.GetValue<string>().Should().Be("probe");
        named["entitiesRevision"]!.GetValue<string>().Should().Be(revision);
        named.ContainsKey("schemaRevision").Should().BeFalse("a dynamic entity is in no schema document");

        var written = await Read(await host.Client().PostAsync("/OxQL/explain", SampleHost.Json(
            """{ "query": { "entityType": "probe.ds_kpi_daily", "pipeline": [{ "match": { "trips": { "gte": 2 } } }] }, "include": ["types"] }""")));

        written["valid"]!.GetValue<bool>().Should().BeTrue(written.ToJsonString());
        written["types"]!["t:probe.ds_kpi_daily"]!["entitiesRevision"]!.GetValue<string>().Should().Be(revision);
        written["types"]!["t:probe.ds_kpi_daily"]!.ToJsonString().Should().Contain("trips").And.Contain("revenue");
        host.Runner.Calls.Should().BeEmpty("an explain runs nothing");
    }

    [Fact]
    public async Task Explain_of_a_static_entity_names_the_organisations_entities_too_and_no_other_organisations()
    {
        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1");
        using var host = source.Host();
        var explain = SampleHost.Json(Customers);

        var mine = await Read(await host.Client().PostAsync("/OxQL/explain", explain));

        mine["revision"]!["entities"]!["probe"]!.GetValue<string>().Should().Be(ProbeDynamicSource.RevisionOf());

        var theirs = await Read(await host.Client(organisation: Other).PostAsync("/OxQL/explain", SampleHost.Json(Customers)));

        theirs["valid"]!.GetValue<bool>().Should().BeTrue();
        theirs["revision"]!.AsObject().ContainsKey("entities").Should().BeFalse("an organisation without dynamic entities is answered as before there were any");
    }

    [Fact]
    public async Task Explain_stops_naming_the_organisations_entities_once_none_is_accepted_any_more()
    {
        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1");
        using var host = source.Host();
        var client = host.Client();

        (await Read(await client.PostAsync("/OxQL/explain", SampleHost.Json(Customers))))["revision"]!["entities"]!["probe"]!.GetValue<string>()
            .Should().Be(ProbeDynamicSource.RevisionOf());

        // The organisation's only entity gets a member outside the subset: the set is still there, and nothing of it is accepted.
        source.Define(BindHost.Organisation, "v2", ProbeDynamicSource.KpiTypes.Replace("\"kind\": \"long\"", "\"kind\": \"double\"", StringComparison.Ordinal));

        var refused = await Read(await client.PostAsync("/OxQL/explain", SampleHost.Json(Customers)));

        refused["valid"]!.GetValue<bool>().Should().BeTrue();
        refused["revision"]!.AsObject().ContainsKey("entities").Should().BeFalse("a reader that holds a set reads the absence as a change and reads the set again");

        source.Remove(BindHost.Organisation);

        (await Read(await client.PostAsync("/OxQL/explain", SampleHost.Json(Customers))))["revision"]!.AsObject().ContainsKey("entities").Should().BeFalse();
    }

    private static string KpiTypesUnder(string @namespace) =>
        ProbeDynamicSource.KpiTypes.Replace("\"probe.ds_kpi_daily\"", $"\"{@namespace}.ds_kpi_daily\"", StringComparison.Ordinal);

    /// <summary>A host's own model with entities under two namespaces, which the model builder takes.</summary>
    private static OxQL.Model.EntityModel TwoNamespaces()
    {
        const string Note = """
            { "entity": true, "properties": [
                { "name": "id", "kind": "guid", "nullable": false },
                { "name": "organizationId", "kind": "guid", "nullable": false },
                { "name": "text", "kind": "string", "nullable": true } ] }
            """;

        return DocumentModelBuilder.Build(
            $$"""{ "schemaVersion": "1.1", "types": { "probe.note": {{Note}}, "zeta.note": {{Note}} } }""",
            new DocumentModelOptions { Storage = new Dictionary<string, EntityStorage> { ["probe.note"] = new("notes"), ["zeta.note"] = new("zeta_notes") } });
    }

    [Fact]
    public async Task Explain_names_the_organisations_entities_under_the_namespace_they_are_registered_for()
    {
        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1", KpiTypesUnder("zeta"));
        using var host = new SampleHost(null, services => services.AddOxQLDynamicEntities("zeta", "ds_", _ => source)) { Model = TwoNamespaces() };
        var client = host.Client();

        // The pipeline enters an entity of the other namespace: the schema is named for that one, the dynamic entities for theirs.
        var entered = await Read(await client.PostAsync("/OxQL/explain", SampleHost.Json("""{ "entityType": "probe.note", "pipeline": [] }""")));

        entered["valid"]!.GetValue<bool>().Should().BeTrue(entered.ToJsonString());
        entered["revision"]!["schema"]!.AsObject().Select(pair => pair.Key).Should().Equal("probe");
        entered["revision"]!["entities"]!.AsObject().Select(pair => pair.Key).Should().Equal("zeta");

        // A request that enters nothing is named for the host's own model, as it was before there were dynamic entities.
        var unknown = await Read(await client.PostAsync("/OxQL/explain", SampleHost.Json("""{ "entityType": "zeta.nothing", "pipeline": [] }""")));

        unknown["revision"]!["schema"]!.AsObject().Select(pair => pair.Key).Should().Equal("probe");
        unknown["revision"]!["entities"]!.AsObject().Select(pair => pair.Key).Should().Equal("zeta");
    }

    [Fact]
    public async Task A_host_without_entities_of_its_own_is_named_for_its_dynamic_ones()
    {
        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1", KpiTypesUnder("zeta"));
        using var host = new SampleHost(null, services => services.AddOxQLDynamicEntities("zeta", "ds_", _ => source))
        {
            Model = DocumentModelBuilder.Build("""{ "schemaVersion": "1.1", "types": {} }"""),
        };
        var client = host.Client();

        var entered = await Read(await client.PostAsync("/OxQL/explain", SampleHost.Json("""{ "entityType": "zeta.ds_kpi_daily", "pipeline": [] }""")));
        var unknown = await Read(await client.PostAsync("/OxQL/explain", SampleHost.Json("""{ "entityType": "zeta.nothing", "pipeline": [] }""")));

        entered["valid"]!.GetValue<bool>().Should().BeTrue(entered.ToJsonString());

        foreach (var body in new[] { entered, unknown })
        {
            body["revision"]!["schema"]!.AsObject().Select(pair => pair.Key).Should().Equal("zeta");
            body["revision"]!["entities"]!.AsObject().Select(pair => pair.Key).Should().Equal("zeta");
        }
    }

    [Fact]
    public void A_host_whose_own_entities_are_under_another_namespace_than_its_dynamic_ones_refuses_to_start()
    {
        using var host = new SampleHost(null, services => services.AddOxQLDynamicEntities("zeta", "ds_", _ => new ProbeDynamicSource()));

        var act = () => host.CreateClient();

        act.Should().Throw<InvalidOperationException>().WithMessage("*dynamic entities are registered under the namespace 'zeta'*'probe'*");
    }

    [Fact]
    public async Task A_host_without_dynamic_entities_answers_explain_as_before()
    {
        using var host = new SampleHost();

        var body = await Read(await host.Client().PostAsync("/OxQL/explain", SampleHost.Json(Customers)));

        body["revision"]!.AsObject().Select(pair => pair.Key).Should().Equal("schema", "addons");
    }

    [Fact]
    public async Task What_the_engine_leaves_out_of_a_set_is_logged_once_per_composition_and_the_rest_answers()
    {
        var types = JsonNode.Parse(ProbeDynamicSource.KpiTypes)!.AsObject();
        var broken = types[ProbeDynamicSource.Kpi]!.DeepClone().AsObject();

        broken["properties"]!.AsArray().Add(new JsonObject { ["name"] = "ratio", ["storageName"] = "ratio", ["kind"] = "double", ["nullable"] = true });
        types["probe.ds_kpi_broken"] = broken;

        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1", types.ToJsonString());
        using var host = source.Host();
        var client = host.Client();

        (await client.PostAsync(Query, SampleHost.Json(Kpis))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync(Query, SampleHost.Json(Kpis))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync(Query, SampleHost.Json("""{ "entityType": "probe.ds_kpi_broken", "pipeline": [] }"""))).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var lines = host.Logs.Entries.Where(entry => entry.Category == typeof(DynamicEntityModels).FullName && entry.Level == LogLevel.Warning).Select(entry => entry.Message).ToList();

        lines.Should().HaveCount(2, "one line for the composition and one for its finding, however many requests it served");
        lines[0].Should().Contain(BindHost.Organisation.ToString()).And.Contain("1 accepted").And.Contain("1 findings");
        lines[1].Should().Contain("dynamic-kind-unsupported probe.ds_kpi_broken#ratio");
    }

    [Fact]
    public async Task A_source_that_fails_is_a_coded_500_and_the_next_request_reads_again()
    {
        var source = new ProbeDynamicSource { Fail = new InvalidDataException("definitions store down") }.Define(BindHost.Organisation, "v1");
        using var host = source.Host();
        var client = host.Client();

        var failed = await client.PostAsync(Query, SampleHost.Json(Kpis));

        failed.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        (await Read(failed))["errors"]![0]!["code"]!.GetValue<string>().Should().Be(Codes.InternalError);
        (await failed.Content.ReadAsStringAsync()).Should().NotContain("definitions store down");

        source.Fail = null;

        (await client.PostAsync(Query, SampleHost.Json(Kpis))).StatusCode.Should().Be(HttpStatusCode.OK);
        source.Reads.Should().Be(2);
    }

    [Fact]
    public async Task A_source_that_cannot_name_its_cache_key_is_a_coded_500_and_the_next_request_asks_again()
    {
        var source = new ProbeDynamicSource { FailKey = new InvalidDataException("definitions store down") }.Define(BindHost.Organisation, "v1");
        using var host = source.Host();
        var client = host.Client();

        var failed = await client.PostAsync(Query, SampleHost.Json(Customers));

        failed.StatusCode.Should().Be(HttpStatusCode.InternalServerError, "the model of the organisation's request is not known, whichever entity it names");
        (await Read(failed))["errors"]![0]!["code"]!.GetValue<string>().Should().Be(Codes.InternalError);
        (await failed.Content.ReadAsStringAsync()).Should().NotContain("definitions store down");
        source.Reads.Should().Be(0);

        source.FailKey = null;

        (await client.PostAsync(Query, SampleHost.Json(Kpis))).StatusCode.Should().Be(HttpStatusCode.OK);
        source.Keys.Should().Be(3, "the question that failed, the next request's, and the one after its read");
        source.Reads.Should().Be(1);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_source_that_does_not_answer_is_a_coded_500_once_its_time_is_up(bool key, bool deaf)
    {
        var never = new TaskCompletionSource();
        var source = new ProbeDynamicSource { Deaf = deaf }.Define(BindHost.Organisation, "v1");

        if (key)
            source.HoldKey = never.Task;
        else
            source.Hold = never.Task;

        using var host = source.Host(options => options.Dynamic.ReadTimeoutMs = 200);
        var client = host.Client();

        // The request names an entity of the host's own: it waits for the organisation's model all the same, and no longer than the host says.
        var failed = await client.PostAsync(Query, SampleHost.Json(Customers)).WaitAsync(TimeSpan.FromSeconds(60));

        failed.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        (await Read(failed))["errors"]![0]!["code"]!.GetValue<string>().Should().Be(Codes.InternalError);

        source.Hold = source.HoldKey = null;

        (await client.PostAsync(Query, SampleHost.Json(Kpis))).StatusCode.Should().Be(HttpStatusCode.OK, "nothing is kept of a read that was given up");
    }

    [Fact]
    public async Task An_organisation_with_an_entry_the_json_reader_refuses_keeps_the_hosts_entities_and_its_other_ones()
    {
        // Half of a surrogate pair in a description: the entry is left out, and the organisation's requests are answered.
        var types = "{ \"probe.ds_kpi_broken\": { \"description\": \"\\ud800\", \"entity\": true, \"properties\": [] }," + ProbeDynamicSource.KpiTypes.TrimStart()[1..];
        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1");

        source.Replace(BindHost.Organisation, types);

        using var host = source.Host();
        var client = host.Client();

        (await client.PostAsync(Query, SampleHost.Json(Customers))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync(Query, SampleHost.Json(Kpis))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync(Query, SampleHost.Json("""{ "entityType": "probe.ds_kpi_broken", "pipeline": [] }"""))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        source.Reads.Should().Be(1);
        host.Logs.Entries.Should().Contain(entry => entry.Category == typeof(DynamicEntityModels).FullName && entry.Message.Contains("dynamic-member-invalid probe.ds_kpi_broken"));
    }

    [Fact]
    public async Task A_member_stored_under_a_name_of_the_compilers_own_never_reaches_a_pipeline()
    {
        // An unwind keeps the element's index under '__oxIx0' while it runs and unsets it: a stored member of that name would be lost on the way.
        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1", ProbeDynamicSource.KpiTypes.Replace(
            """{ "name": "day",""",
            """{ "name": "position", "storageName": "__oxIx0", "kind": "long", "nullable": true }, { "name": "tags", "storageName": "tags", "kind": "array", "of": { "kind": "string" }, "nullable": true }, { "name": "day",""",
            StringComparison.Ordinal));
        using var host = source.Host();

        var response = await host.Client().PostAsync(Query, SampleHost.Json(
            """{ "entityType": "probe.ds_kpi_daily", "pipeline": [{ "unwind": { "path": "tags", "as": "tag" } }, { "project": { "position": 1, "tag": 1 } }, { "page": { "limit": 5 } }] }"""));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Read(response))["errors"]![0]!["code"]!.GetValue<string>().Should().Be(Codes.UnknownEntity);
        host.Runner.Calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Probe")]
    [InlineData("data-analytics")]
    [InlineData("probe.kpi")]
    [InlineData("")]
    public void A_namespace_that_cannot_start_an_entity_id_is_refused_where_the_host_registers(string @namespace)
    {
        var byType = () => new ServiceCollection().AddOxQLDynamicEntities<ProbeDynamicSource>(@namespace, "ds_");
        var byFactory = () => new ServiceCollection().AddOxQLDynamicEntities(@namespace, "ds_", _ => new ProbeDynamicSource());

        byType.Should().Throw<ArgumentException>();
        byFactory.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_source_registered_by_its_type_is_the_hosts_per_request()
    {
        using var provider = new ServiceCollection()
            .AddSingleton<IEntityModelProvider>(new StaticEntityModelProvider(BindHost.Probe))
            .AddSingleton(BindHost.Options())
            .AddOxQLDynamicEntities<ProbeDynamicSource>("probe", "ds_")
            .BuildServiceProvider(validateScopes: true);

        using var first = provider.CreateScope();
        using var second = provider.CreateScope();

        first.ServiceProvider.GetRequiredService<IDynamicEntitySource>().Should().BeOfType<ProbeDynamicSource>()
            .And.BeSameAs(first.ServiceProvider.GetRequiredService<IDynamicEntitySource>())
            .And.NotBeSameAs(second.ServiceProvider.GetRequiredService<IDynamicEntitySource>());
        provider.GetRequiredService<DynamicEntityModels>().Namespace.Should().Be("probe");
        provider.GetRequiredService<DynamicEntityModels>().Prefix.Should().Be("ds_");
    }

    // ── the prefix ──────────────────────────────────────────────────────────────────────────

    public static TheoryData<string?> NoPrefix => new() { null, "" };

    public static TheoryData<string> BadPrefix => new() { " ", "Ds_", "_ds", "1ds", "ds-", "ds.", "ds_ ", "probe.ds_", "a2345678901234567" };

    [Theory]
    [MemberData(nameof(NoPrefix))]
    public void A_host_that_names_no_prefix_for_its_dynamic_entities_does_not_start(string? prefix)
    {
        // Where the host registers, by either overload.
        var byType = () => new ServiceCollection().AddOxQLDynamicEntities<ProbeDynamicSource>("probe", prefix!);
        var byFactory = () => new ServiceCollection().AddOxQLDynamicEntities("probe", prefix!, _ => new ProbeDynamicSource());

        byType.Should().Throw<ArgumentException>().WithMessage("*need a name prefix, and none is given*'probe.ds_<name>'*").And.ParamName.Should().Be("prefix");
        byFactory.Should().Throw<ArgumentException>().WithMessage("*need a name prefix, and none is given*");

        // And so the host: the registration is part of its start.
        using var host = new SampleHost(null, services => services.AddOxQLDynamicEntities("probe", prefix!, _ => new ProbeDynamicSource()));

        var start = () => host.CreateClient();

        start.Should().Throw<ArgumentException>().WithMessage("*need a name prefix*");

        // The models themselves, for a host that builds them by hand.
        var byHand = () => new DynamicEntityModels(new StaticEntityModelProvider(BindHost.Probe), BindHost.Options(), "probe", prefix!);

        byHand.Should().Throw<ArgumentException>().WithMessage("*need a name prefix*");
    }

    [Theory]
    [MemberData(nameof(BadPrefix))]
    public void A_host_whose_prefix_is_outside_the_grammar_does_not_start(string prefix)
    {
        var byType = () => new ServiceCollection().AddOxQLDynamicEntities<ProbeDynamicSource>("probe", prefix);
        var byFactory = () => new ServiceCollection().AddOxQLDynamicEntities("probe", prefix, _ => new ProbeDynamicSource());

        byType.Should().Throw<ArgumentException>().WithMessage("*cannot be the name prefix*at most 16 characters*").And.ParamName.Should().Be("prefix");
        byFactory.Should().Throw<ArgumentException>().WithMessage("*cannot be the name prefix*");

        using var host = new SampleHost(null, services => services.AddOxQLDynamicEntities("probe", prefix, _ => new ProbeDynamicSource()));

        var start = () => host.CreateClient();

        start.Should().Throw<ArgumentException>().WithMessage("*cannot be the name prefix*");

        var byHand = () => new DynamicEntityModels(new StaticEntityModelProvider(BindHost.Probe), BindHost.Options(), "probe", prefix);

        byHand.Should().Throw<ArgumentException>().WithMessage("*cannot be the name prefix*");
    }

    [Fact]
    public void A_host_with_a_source_of_dynamic_entities_and_no_registration_for_them_does_not_start()
    {
        // The source alone, by hand: nothing names a namespace or a prefix, and before this the host started without dynamic entities.
        using var host = new SampleHost(null, services => services.AddScoped<IDynamicEntitySource>(_ => new ProbeDynamicSource()));

        var start = () => host.CreateClient();

        start.Should().Throw<InvalidOperationException>().WithMessage("*IDynamicEntitySource*AddOxQLDynamicEntities(namespace, prefix*");
    }

    /// <summary>A host's own model under <c>probe</c> and <c>zeta</c>; the entity <paramref name="named"/> is one of them.</summary>
    private static OxQL.Model.EntityModel Declaring(string named, string? retired = null)
    {
        var note = $$"""
            { "entity": true,{{(retired is null ? "" : $" \"aliases\": [\"{retired}\"],")}} "properties": [
                { "name": "id", "kind": "guid", "nullable": false },
                { "name": "organizationId", "kind": "guid", "nullable": false },
                { "name": "text", "kind": "string", "nullable": true } ] }
            """;
        const string Plain = """
            { "entity": true, "properties": [
                { "name": "id", "kind": "guid", "nullable": false },
                { "name": "organizationId", "kind": "guid", "nullable": false } ] }
            """;

        return DocumentModelBuilder.Build(
            $$"""{ "schemaVersion": "1.1", "types": { "{{named}}": {{note}}, "probe.plain": {{Plain}}, "zeta.plain": {{Plain}} } }""",
            new DocumentModelOptions
            {
                Storage = new Dictionary<string, EntityStorage> { [named] = new("notes"), ["probe.plain"] = new("plain"), ["zeta.plain"] = new("zeta_plain") },
            });
    }

    [Theory]
    [InlineData("probe.ds_note", null, "an entity whose name starts with the prefix")]
    [InlineData("probe.ds_", null, "an entity whose name is the prefix")]
    [InlineData("probe.ds_note.archive", null, "an id of more segments whose name starts with the prefix")]
    [InlineData("probe.note", "probe.ds_note_old", "a retired id that starts with the prefix")]
    public void A_host_that_declares_an_entity_named_with_the_prefix_does_not_start(string named, string? retired, string because)
    {
        var declared = retired ?? named;
        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1");

        using var host = new SampleHost(null, services => services.AddOxQLDynamicEntities("probe", "ds_", _ => source)) { Model = Declaring(named, retired) };

        var start = () => host.CreateClient();

        start.Should().Throw<InvalidOperationException>(because)
            .WithMessage($"*namespace 'probe' with the name prefix 'ds_'*declares '{declared}' in code*rename the host's own, or register another prefix*");
        source.Keys.Should().Be(0);
    }

    [Fact]
    public async Task A_name_with_the_prefix_stops_a_host_only_in_the_namespace_of_its_dynamic_entities_and_only_at_its_start()
    {
        var model = Declaring("probe.ds_note");

        // The same model, the dynamic entities under the other namespace: 'probe.ds_note' is no name a dynamic entity of 'zeta' can have.
        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1", KpiTypesUnder("zeta"));

        using (var zeta = new SampleHost(null, services => services.AddOxQLDynamicEntities("zeta", "ds_", _ => source)) { Model = model })
        {
            var client = zeta.Client();

            (await client.PostAsync(Query, SampleHost.Json("""{ "entityType": "zeta.ds_kpi_daily", "pipeline": [{ "page": { "limit": 1 } }] }"""))).StatusCode.Should().Be(HttpStatusCode.OK);
            (await client.PostAsync(Query, SampleHost.Json("""{ "entityType": "probe.ds_note", "pipeline": [{ "page": { "limit": 1 } }] }"""))).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // Another prefix under the same namespace: the name is free again.
        using (var other = new SampleHost(null, services => services.AddOxQLDynamicEntities("probe", "dyn_", _ => new ProbeDynamicSource())) { Model = model })
            other.Invoking(host => host.CreateClient()).Should().NotThrow();

        // A name that only has the prefix inside it, or a part of it, is the host's to use.
        using (var near = new SampleHost(null, services => services.AddOxQLDynamicEntities("probe", "ds_", _ => new ProbeDynamicSource())) { Model = Declaring("probe.ads_note", "probe.ds") })
            near.Invoking(host => host.CreateClient()).Should().NotThrow();
    }

    [Fact]
    public async Task An_entry_without_the_prefix_is_left_out_and_logged_and_the_entries_beside_it_answer()
    {
        var types = JsonNode.Parse(ProbeDynamicSource.KpiTypes)!.AsObject();

        types["probe.kpi_plain"] = types[ProbeDynamicSource.Kpi]!.DeepClone();
        types["probe.ds_kpi_weekly"] = types[ProbeDynamicSource.Kpi]!.DeepClone();
        // An id of the host's own model: before the prefix it was 'taken', now it is no dynamic id at all.
        types["probe.customer"] = types[ProbeDynamicSource.Kpi]!.DeepClone();

        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1", types.ToJsonString());
        using var host = source.Host();
        var client = host.Client();

        (await client.PostAsync(Query, SampleHost.Json(Kpis))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync(Query, SampleHost.Json("""{ "entityType": "probe.ds_kpi_weekly", "pipeline": [{ "page": { "limit": 1 } }] }"""))).StatusCode.Should().Be(HttpStatusCode.OK);

        var plain = await client.PostAsync(Query, SampleHost.Json("""{ "entityType": "probe.kpi_plain", "pipeline": [] }"""));

        plain.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Read(plain))["errors"]![0]!["code"]!.GetValue<string>().Should().Be(Codes.UnknownEntity);

        // The host's own entity is the host's own: its collection, not the one the set named for the id.
        (await client.PostAsync(Query, SampleHost.Json(Customers))).StatusCode.Should().Be(HttpStatusCode.OK);
        host.Runner.Calls.Where(call => call.Entity.Id == "probe.customer").Should().OnlyContain(call => ReferenceEquals(call.Entity, BindHost.Probe.Entities["probe.customer"]));

        var lines = host.Logs.Entries.Where(entry => entry.Category == typeof(DynamicEntityModels).FullName && entry.Level == LogLevel.Warning).Select(entry => entry.Message).ToList();

        lines.Should().HaveCount(3);
        lines[0].Should().Contain("2 accepted").And.Contain("2 findings");
        lines[1].Should().Contain("dynamic-entity-prefix-missing probe.customer").And.Contain("'probe.ds_<name>'");
        lines[2].Should().Contain("dynamic-entity-prefix-missing probe.kpi_plain");
    }

    [Fact]
    public async Task A_name_of_the_prefix_and_sixty_four_characters_is_queried_and_explained_like_any_other()
    {
        var id = "probe.ds_" + string.Concat(Enumerable.Repeat("trip_cost_per_km", 4));

        id.Should().HaveLength("probe.ds_".Length + 64);

        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1", ProbeDynamicSource.KpiTypes.Replace(ProbeDynamicSource.Kpi, id, StringComparison.Ordinal));
        using var host = source.Host();
        var client = host.Client();

        var page = await client.PostAsync(Query, SampleHost.Json($$"""{ "entityType": "{{id}}", "pipeline": [{ "match": { "trips": { "gte": 2 } } }, { "sort": [{ "day": "desc" }] }, { "page": { "limit": 5 } }] }"""));

        page.StatusCode.Should().Be(HttpStatusCode.OK, await page.Content.ReadAsStringAsync());
        host.Runner.Calls.Should().Contain(call => call.Entity.Id == id && call.Entity.IsDynamic);

        var explained = await Read(await client.PostAsync("/OxQL/explain", SampleHost.Json($$"""{ "query": { "entityType": "{{id}}", "pipeline": [] }, "include": ["types"] }""")));

        explained["valid"]!.GetValue<bool>().Should().BeTrue(explained.ToJsonString());
        explained["types"]![$"t:{id}"]!["entity"]!.GetValue<string>().Should().Be(id);
        host.Logs.Entries.Should().NotContain(entry => entry.Category == typeof(DynamicEntityModels).FullName && entry.Level >= LogLevel.Warning);
    }

    /// <summary>The Sample host's own source: the file its configuration names, as it ships.</summary>
    [Fact]
    public async Task The_sample_host_reads_its_dynamic_entities_from_the_file_its_configuration_names()
    {
        using var host = new SampleHost { Model = ClrModelBuilder.Build([typeof(OxQL.Sample.Models.VehicleBase).Assembly]) };
        using var configured = host.WithWebHostBuilder(builder => builder.UseSetting(OxQL.Sample.Dynamic.FileDynamicEntitySource.FileKey, SampleFile()));

        var client = configured.CreateClient();

        client.DefaultRequestHeaders.Add("X-OxQL-Contract", "2");
        client.DefaultRequestHeaders.Add("OrganizationId", BindHost.Organisation.ToString());

        var explained = await Read(await client.PostAsync("/OxQL/explain", SampleHost.Json(
            """{ "entityType": "vehicle.ds_kpi_daily", "pipeline": [{ "match": { "route.from": { "eq": "Kassel" }, "trips": { "gte": 2 } } }, { "sort": [{ "day": "desc" }] }] }""")));

        explained["valid"]!.GetValue<bool>().Should().BeTrue(explained.ToJsonString());
        explained["revision"]!["entities"]!["vehicle"]!.GetValue<string>().Should().StartWith("sha256:");
        configured.Services.GetRequiredService<DynamicEntityModels>().Namespace.Should().Be("vehicle");
        host.Logs.Entries.Should().NotContain(entry => entry.Category == typeof(DynamicEntityModels).FullName && entry.Level >= LogLevel.Warning, "the file that ships is accepted whole");

        static string SampleFile([System.Runtime.CompilerServices.CallerFilePath] string source = "") =>
            Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "OxQL.Sample", "dynamic-entities.sample.json"));
    }
}

/// <summary>The models a host keeps per organisation: read once per cache key, by one request at a time, and no more of them than the host is told to keep.</summary>
public class DynamicEntityModelsTests
{
    private static readonly Guid First = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Second = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid Third = Guid.Parse("33333333-3333-4333-8333-333333333333");

    private static DynamicEntityModels Models(int cached = 256) =>
        new(new StaticEntityModelProvider(BindHost.Probe), BindHost.Options(options => options.Dynamic.CachedOrganisations = cached), "probe", "ds_");

    [Fact]
    public async Task An_organisation_without_a_cache_key_has_no_composition_and_its_set_is_not_read()
    {
        var source = new ProbeDynamicSource();

        (await Models().ForAsync(source, First, default)).Should().BeNull();
        source.Reads.Should().Be(0);
    }

    [Fact]
    public async Task One_composition_serves_every_request_under_one_cache_key()
    {
        var source = new ProbeDynamicSource().Define(First, "v1");
        var models = Models();

        var composition = await models.ForAsync(source, First, default);

        composition!.Entities.Should().Equal(ProbeDynamicSource.Kpi);
        composition.Model.Entities["probe.customer"].Should().BeSameAs(BindHost.Probe.Entities["probe.customer"]);
        (await models.ForAsync(source, First, default)).Should().BeSameAs(composition);
        source.Reads.Should().Be(1);

        source.Define(First, "v2");

        var next = await models.ForAsync(source, First, default);

        next.Should().NotBeSameAs(composition);
        next!.Revision.Should().Be(composition.Revision, "the same set under another cache key is published under the same revision");
        source.Reads.Should().Be(2);
    }

    private static readonly string WithNote = ProbeDynamicSource.KpiTypes.Replace(
        """{ "name": "day",""",
        """{ "name": "note", "storageName": "note", "kind": "string", "nullable": true }, { "name": "day",""",
        StringComparison.Ordinal);

    private static bool HasNote(DynamicEntityComposition? composition) => composition!.Model.Entities[ProbeDynamicSource.Kpi].Path("note") is not null;

    [Fact]
    public async Task The_key_is_asked_once_more_after_a_read_and_not_on_every_request()
    {
        var source = new ProbeDynamicSource().Define(First, "v1");
        var models = Models();

        await models.ForAsync(source, First, default);

        source.Keys.Should().Be(2, "once by the request, once after the read");
        source.Reads.Should().Be(1);

        await models.ForAsync(source, First, default);
        await models.ForAsync(source, First, default);

        source.Keys.Should().Be(4, "a request that finds the key it has a composition for asks once");
        source.Reads.Should().Be(1);
    }

    [Fact]
    public async Task A_set_that_changes_between_the_key_and_the_read_is_not_kept_under_the_key_it_was_not_read_for()
    {
        // A request finds the key 'a'; before it reads, a structure is added (key 'b'), so the read answers b's set.
        var source = new ProbeDynamicSource().Define(First, "a");
        var changes = 0;

        source.Reading = () =>
        {
            if (Interlocked.Increment(ref changes) == 1)
                source.Define(First, "b", WithNote);
        };

        var models = Models();
        var first = await models.ForAsync(source, First, default);

        HasNote(first).Should().BeTrue("the request is answered with the set as the source had it");
        source.Reads.Should().Be(2, "the key was another one after the read, so the set was read again under that one");
        source.Keys.Should().Be(3);

        // Kept under 'b': a request that finds 'b' reads nothing.
        (await models.ForAsync(source, First, default)).Should().BeSameAs(first);
        source.Reads.Should().Be(2);

        // The structure is deleted again and the source names 'a' as it did before. What was read under 'a' the
        // first time was b's set: kept under 'a', it would be answered now.
        source.Define(First, "a");

        var again = await models.ForAsync(source, First, default);

        HasNote(again).Should().BeFalse("the key 'a' names the set without the member, whatever was read while it was first named");
        again!.Revision.Should().Be(ProbeDynamicSource.RevisionOf());
        source.Reads.Should().Be(3);
    }

    [Fact]
    public async Task The_requests_that_waited_for_a_read_whose_key_moved_on_are_answered_once_with_what_the_second_read_found()
    {
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();
        var rereading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new ProbeDynamicSource { Hold = first.Task }.Define(First, "a");
        var reads = 0;

        // The second read of the organisation is held as well, so requests can arrive while it runs.
        source.Reading = () =>
        {
            if (Interlocked.Increment(ref reads) == 2)
            {
                source.Hold = second.Task;
                rereading.SetResult();
            }
        };

        var models = Models(cached: 1);

        // One request reads and nine wait for it, all under 'a'. While the read runs a structure is added: the read answers b's set.
        var early = Enumerable.Range(0, 10).Select(_ => models.ForAsync(source, First, default).AsTask()).ToList();

        source.Define(First, "b", WithNote);
        first.SetResult();
        await rereading.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // The key moved on to 'b' and the set is read again. Requests that find 'b' wait for that read and start none.
        var late = Enumerable.Range(0, 5).Select(_ => models.ForAsync(source, First, default).AsTask()).ToList();

        // Another organisation is read meanwhile: the read in flight keeps its place in a cache of one.
        source.HoldFor[Second] = Task.CompletedTask;
        source.Define(Second, "v1");
        (await models.ForAsync(source, Second, default)).Should().NotBeNull();

        early.Concat(late).Should().OnlyContain(task => !task.IsCompleted);
        second.SetResult();

        var compositions = await Task.WhenAll(early.Concat(late));

        compositions.Should().HaveCount(15).And.OnlyContain(composition => ReferenceEquals(composition, compositions[0]) && HasNote(composition));
        source.Reads.Should().Be(3, "two for the organisation whose key moved on, one for the other");

        // Kept under 'b', the key the source named before and after the second read.
        (await models.ForAsync(source, First, default)).Should().BeSameAs(compositions[0]);
        source.Reads.Should().Be(3);
    }

    [Fact]
    public async Task A_set_that_changes_during_every_read_is_answered_as_read_last_and_not_kept()
    {
        var source = new ProbeDynamicSource().Define(First, "k0");
        var changes = 0;

        // Every read finds the source changed since the key was named: the set is the one with the member from the third change on.
        source.Reading = () =>
        {
            var change = Interlocked.Increment(ref changes);

            source.Define(First, $"k{change}", change >= 3 ? WithNote : ProbeDynamicSource.KpiTypes);
        };

        var models = Models();
        var first = await models.ForAsync(source, First, default);

        source.Reads.Should().Be(DynamicEntityModels.ReadAttempts).And.Be(3);
        source.Keys.Should().Be(4, "once by the request and once after each read");
        HasNote(first).Should().BeTrue("the request is answered with the set as it was read last");

        // Nothing was kept, under any of the keys: the next request reads again, although the key is the one named last.
        source.Reading = null;

        var next = await models.ForAsync(source, First, default);

        next.Should().NotBeSameAs(first);
        source.Reads.Should().Be(4);

        // That read found the key before and after it: it is kept.
        (await models.ForAsync(source, First, default)).Should().BeSameAs(next);
        source.Reads.Should().Be(4);
    }

    [Fact]
    public async Task A_set_that_is_gone_after_the_read_answers_the_request_and_the_ones_that_waited_that_there_is_none()
    {
        var release = new TaskCompletionSource();
        var source = new ProbeDynamicSource { Hold = release.Task }.Define(First, "v1");

        source.Reading = () => source.Remove(First);

        var models = Models();
        var asking = Enumerable.Range(0, 6).Select(_ => models.ForAsync(source, First, default).AsTask()).ToList();

        release.SetResult();

        (await Task.WhenAll(asking)).Should().OnlyContain(composition => composition == null);
        source.Reads.Should().Be(1);

        // Nothing is kept: the organisation defines a set again, under the key it had, and it is read.
        source.Reading = null;
        source.Hold = null;
        source.Define(First, "v1");

        (await models.ForAsync(source, First, default)).Should().NotBeNull();
        source.Reads.Should().Be(2);
    }

    [Fact]
    public async Task A_source_that_fails_when_it_is_asked_for_the_key_after_the_read_fails_the_request_and_the_ones_that_waited()
    {
        var release = new TaskCompletionSource();
        var failure = new InvalidDataException("down");
        var source = new ProbeDynamicSource { Hold = release.Task }.Define(First, "v1");

        source.Reading = () => source.FailKey = failure;

        var models = Models();
        var asking = Enumerable.Range(0, 6).Select(_ => models.ForAsync(source, First, default).AsTask()).ToList();

        release.SetResult();

        foreach (var asked in asking)
            (await ((Func<Task>)(() => asked)).Should().ThrowAsync<InvalidDataException>()).Which.Should().BeSameAs(failure);

        source.Reads.Should().Be(1);

        // Nothing is kept of it.
        source.Reading = null;
        source.FailKey = null;

        (await models.ForAsync(source, First, default)).Should().NotBeNull();
        source.Reads.Should().Be(2);
    }

    [Fact]
    public async Task Requests_that_ask_at_the_same_time_read_the_set_once()
    {
        var release = new TaskCompletionSource();
        var source = new ProbeDynamicSource { Hold = release.Task }.Define(First, "v1");
        var models = Models();

        var asking = Enumerable.Range(0, 16).Select(_ => models.ForAsync(source, First, default).AsTask()).ToList();

        asking.Should().OnlyContain(task => !task.IsCompleted);
        release.SetResult();

        var compositions = await Task.WhenAll(asking);

        compositions.Should().OnlyContain(composition => ReferenceEquals(composition, compositions[0]));
        source.Reads.Should().Be(1);
    }

    [Fact]
    public async Task A_request_that_waited_for_one_that_was_given_up_reads_the_set_itself()
    {
        var release = new TaskCompletionSource();
        var source = new ProbeDynamicSource { Hold = release.Task }.Define(First, "v1");
        var models = Models();
        using var givenUp = new CancellationTokenSource();

        var reading = models.ForAsync(source, First, givenUp.Token).AsTask();
        var waiting = models.ForAsync(source, First, default).AsTask();

        givenUp.Cancel();

        await ((Func<Task>)(() => reading)).Should().ThrowAsync<OperationCanceledException>();

        release.SetResult();

        (await waiting)!.Entities.Should().Equal(ProbeDynamicSource.Kpi);
        source.Reads.Should().Be(2);
    }

    [Fact]
    public async Task The_requests_that_waited_for_a_read_that_failed_fail_with_it_and_nobody_reads_again_for_them()
    {
        var release = new TaskCompletionSource();
        var failure = new InvalidDataException("down");
        var source = new ProbeDynamicSource { Hold = release.Task, Fail = failure }.Define(First, "v1");
        var models = Models();

        var asking = Enumerable.Range(0, 10).Select(_ => models.ForAsync(source, First, default).AsTask()).ToList();

        release.SetResult();

        foreach (var asked in asking)
            (await ((Func<Task>)(() => asked)).Should().ThrowAsync<InvalidDataException>()).Which.Should().BeSameAs(failure);

        source.Reads.Should().Be(1, "ten requests asked while one read ran");

        // Nothing is kept of the failure: the next request reads again.
        source.Fail = null;

        (await models.ForAsync(source, First, default)).Should().NotBeNull();
        source.Reads.Should().Be(2);
    }

    private static DynamicEntityModels Within(int milliseconds) =>
        new(new StaticEntityModelProvider(BindHost.Probe), BindHost.Options(options => options.Dynamic.ReadTimeoutMs = milliseconds), "probe", "ds_");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_read_the_source_does_not_answer_in_time_fails_the_request_and_the_ones_that_waited(bool deaf)
    {
        var never = new TaskCompletionSource();
        var source = new ProbeDynamicSource { Hold = never.Task, Deaf = deaf }.Define(First, "v1");
        var models = Within(150);

        var asking = Enumerable.Range(0, 5).Select(_ => models.ForAsync(source, First, default).AsTask()).ToList();

        foreach (var asked in asking)
            (await ((Func<Task>)(() => asked.WaitAsync(TimeSpan.FromSeconds(60)))).Should().ThrowAsync<TimeoutException>())
                .WithMessage("*did not answer with the set within 150 ms*OxQL:Dynamic:ReadTimeoutMs*");

        source.Reads.Should().Be(1);

        source.Hold = null;

        (await models.ForAsync(source, First, default)).Should().NotBeNull("the next request reads again");
        source.Reads.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cache_key_the_source_does_not_name_in_time_fails_the_request(bool deaf)
    {
        var never = new TaskCompletionSource();
        var source = new ProbeDynamicSource { HoldKey = never.Task, Deaf = deaf }.Define(First, "v1");

        (await ((Func<Task>)(() => Within(150).ForAsync(source, First, default).AsTask().WaitAsync(TimeSpan.FromSeconds(60)))).Should().ThrowAsync<TimeoutException>())
            .WithMessage("*did not answer for the cache key within 150 ms*");
        source.Reads.Should().Be(0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task A_host_that_sets_no_deadline_waits_for_its_source(int milliseconds)
    {
        var release = new TaskCompletionSource();
        var source = new ProbeDynamicSource { Hold = release.Task, HoldKey = release.Task }.Define(First, "v1");

        var asking = Within(milliseconds).ForAsync(source, First, default).AsTask();

        await Task.Delay(300);
        asking.IsCompleted.Should().BeFalse();
        release.SetResult();

        (await asking)!.Entities.Should().Equal(ProbeDynamicSource.Kpi);
    }

    [Fact]
    public async Task A_caller_that_gives_up_ends_its_request_whatever_the_source_does_with_its_token()
    {
        var never = new TaskCompletionSource();
        var source = new ProbeDynamicSource { Hold = never.Task, Deaf = true }.Define(First, "v1");
        using var givenUp = new CancellationTokenSource();

        var asking = Models().ForAsync(source, First, givenUp.Token).AsTask();

        givenUp.Cancel();

        await ((Func<Task>)(() => asking.WaitAsync(TimeSpan.FromSeconds(60)))).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_cache_key_that_cannot_be_named_fails_the_request_and_nothing_is_kept()
    {
        var source = new ProbeDynamicSource { FailKey = new InvalidDataException("down") }.Define(First, "v1");
        var models = Models();

        await ((Func<Task>)(() => models.ForAsync(source, First, default).AsTask())).Should().ThrowAsync<InvalidDataException>();
        source.Reads.Should().Be(0);

        source.FailKey = null;

        (await models.ForAsync(source, First, default)).Should().NotBeNull();
        source.Keys.Should().Be(3, "the question that failed, the next request's, and the one after its read");
        source.Reads.Should().Be(1);
    }

    [Fact]
    public async Task A_read_that_fails_is_not_kept()
    {
        var source = new ProbeDynamicSource { Fail = new InvalidDataException("down") }.Define(First, "v1");
        var models = Models();

        await ((Func<Task>)(() => models.ForAsync(source, First, default).AsTask())).Should().ThrowAsync<InvalidDataException>();

        source.Fail = null;

        (await models.ForAsync(source, First, default)).Should().NotBeNull();
        source.Reads.Should().Be(2);
    }

    [Fact]
    public async Task The_host_keeps_the_organisations_used_last()
    {
        var source = new ProbeDynamicSource().Define(First, "v1").Define(Second, "v1").Define(Third, "v1");
        var models = Models(cached: 2);

        var first = await models.ForAsync(source, First, default);

        await models.ForAsync(source, Second, default);
        (await models.ForAsync(source, First, default)).Should().BeSameAs(first);
        await models.ForAsync(source, Third, default);
        source.Reads.Should().Be(3);

        (await models.ForAsync(source, First, default)).Should().BeSameAs(first, "it was used after the second");
        (await models.ForAsync(source, Third, default)).Should().NotBeNull();
        source.Reads.Should().Be(3);

        await models.ForAsync(source, Second, default);
        source.Reads.Should().Be(4, "the second was dropped for the third");
    }

    [Fact]
    public async Task An_organisation_whose_set_is_being_read_keeps_its_place_whoever_else_asks()
    {
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();
        var source = new ProbeDynamicSource().Define(First, "v1").Define(Second, "v1");
        var models = Models(cached: 1);

        source.HoldFor[First] = first.Task;
        source.HoldFor[Second] = second.Task;

        var one = models.ForAsync(source, First, default).AsTask();
        var other = models.ForAsync(source, Second, default).AsTask();
        var again = models.ForAsync(source, First, default).AsTask();

        source.Reads.Should().Be(2, "two organisations asked: the first one's read was not dropped for the second, so its next request waits for it");

        first.SetResult();

        (await again).Should().BeSameAs(await one);

        second.SetResult();

        var kept = await other;

        // Both reads have ended, and the host is back at the one organisation it keeps: the one read last.
        source.HoldFor.Clear();

        (await models.ForAsync(source, Second, default)).Should().BeSameAs(kept);
        source.Reads.Should().Be(2);

        await models.ForAsync(source, First, default);
        source.Reads.Should().Be(3, "the first was dropped once the second had been read");
    }

    [Fact]
    public async Task More_organisations_than_the_host_keeps_are_each_answered_with_their_own_set()
    {
        var organisations = Enumerable.Range(1, 12).Select(index => new Guid(index, 0, 0, new byte[8])).ToList();
        var source = new ProbeDynamicSource();
        var models = Models(cached: 3);

        foreach (var organisation in organisations)
            source.Define(organisation, "v1", collection: "kpi_" + organisation.ToString("N")[..8]);

        for (var round = 0; round < 3; round++)
        {
            var compositions = await Task.WhenAll(organisations.Select(organisation => models.ForAsync(source, organisation, default).AsTask()));

            compositions.Select(composition => composition!.Model.Entities[ProbeDynamicSource.Kpi].Collection)
                .Should().Equal(organisations.Select(organisation => "kpi_" + organisation.ToString("N")[..8]));
        }

        source.Reads.Should().BeInRange(12, 36, "an organisation the host dropped is read again, and none is read twice at once");
    }

    [Fact]
    public async Task A_host_checks_a_set_when_it_is_saved_against_what_its_requests_would_accept()
    {
        var set = new DynamicEntitySet(
            JsonSerializer.Deserialize<JsonElement>(ProbeDynamicSource.KpiTypes),
            new Dictionary<string, EntityStorage> { [ProbeDynamicSource.Kpi] = new(ProbeDynamicSource.Collection) });
        var source = new ProbeDynamicSource().Define(First, "v1");
        var models = Models();

        var saved = models.Compose(set);

        saved.Findings.Should().BeEmpty();
        saved.Namespace.Should().Be("probe");
        saved.Prefix.Should().Be("ds_");
        saved.Entities.Should().Equal(ProbeDynamicSource.Kpi);
        source.Keys.Should().Be(0, "nothing is read from a source");

        var asked = (await models.ForAsync(source, First, default))!;

        asked.Should().NotBeSameAs(saved, "nothing is kept of a set that was only checked");
        asked.Types.Should().Be(saved.Types);
        asked.Revision.Should().Be(saved.Revision);

        // The limits are the host's own, not the composer's defaults.
        var narrow = new DynamicEntityModels(new StaticEntityModelProvider(BindHost.Probe), BindHost.Options(options => options.Dynamic.MaxPaths = 3), "probe", "ds_");

        narrow.Compose(set).Findings.Should().ContainSingle().Which.Should().Match<OxQL.Model.BuildFinding>(finding =>
            finding.Code == OxQL.Model.BuildCodes.DynamicLimitExceeded && finding.Detail == "paths");
    }

    [Fact]
    public async Task A_host_whose_own_entities_are_under_another_namespace_is_refused_before_a_set_is_read()
    {
        var models = new DynamicEntityModels(new StaticEntityModelProvider(BindHost.Probe), BindHost.Options(), "zeta", "ds_");
        var source = new ProbeDynamicSource().Define(First, "v1");
        var set = new DynamicEntitySet(JsonSerializer.Deserialize<JsonElement>("{}"), new Dictionary<string, EntityStorage>());

        models.Invoking(dynamic => dynamic.Verify()).Should().Throw<InvalidOperationException>().WithMessage("*'zeta'*'probe'*AddOxQLDynamicEntities*");
        models.Invoking(dynamic => dynamic.Compose(set)).Should().Throw<InvalidOperationException>();
        await ((Func<Task>)(() => models.ForAsync(source, First, default).AsTask())).Should().ThrowAsync<InvalidOperationException>();
        source.Keys.Should().Be(0);
    }

    [Fact]
    public async Task A_host_that_declares_an_entity_named_with_the_prefix_is_refused_before_a_set_is_read()
    {
        // The probe host declares 'probe.order' and has retired 'probe.orders_old'; 'or' is where both begin.
        var source = new ProbeDynamicSource().Define(First, "v1");
        var set = new DynamicEntitySet(JsonSerializer.Deserialize<JsonElement>("{}"), new Dictionary<string, EntityStorage>());
        var models = new DynamicEntityModels(new StaticEntityModelProvider(BindHost.Probe), BindHost.Options(), "probe", "or");

        models.Invoking(dynamic => dynamic.Verify()).Should().Throw<InvalidOperationException>()
            .WithMessage("*namespace 'probe' with the name prefix 'or'*'probe.order', 'probe.orders_old'*AddOxQLDynamicEntities*");
        models.Invoking(dynamic => dynamic.Compose(set)).Should().Throw<InvalidOperationException>();
        await ((Func<Task>)(() => models.ForAsync(source, First, default).AsTask())).Should().ThrowAsync<InvalidOperationException>();
        source.Keys.Should().Be(0);

        // The same host under a prefix none of its names has, and under another namespace than the names are in.
        new DynamicEntityModels(new StaticEntityModelProvider(BindHost.Probe), BindHost.Options(), "probe", "ord_").Invoking(dynamic => dynamic.Verify()).Should().NotThrow();
        new DynamicEntityModels(new StaticEntityModelProvider(BindHost.Probe), BindHost.Options(), "zeta", "or").Invoking(dynamic => dynamic.Verify())
            .Should().Throw<InvalidOperationException>().WithMessage("*'zeta'*'probe'*", "that host is refused for its namespace, as before");
    }

    [Fact]
    public void A_host_without_entities_of_its_own_names_the_namespace_of_its_dynamic_ones_itself()
    {
        var empty = new StaticEntityModelProvider(DocumentModelBuilder.Build("""{ "schemaVersion": "1.1", "types": {} }"""));

        new DynamicEntityModels(empty, BindHost.Options(), "zeta", "ds_").Invoking(dynamic => dynamic.Verify()).Should().NotThrow();
        Models().Invoking(dynamic => dynamic.Verify()).Should().NotThrow();
    }

    [Fact]
    public async Task An_organisation_that_has_no_set_any_more_is_dropped()
    {
        var source = new ProbeDynamicSource().Define(First, "v1");
        var models = Models();

        await models.ForAsync(source, First, default);
        source.Remove(First);

        (await models.ForAsync(source, First, default)).Should().BeNull();

        source.Define(First, "v1");

        (await models.ForAsync(source, First, default)).Should().NotBeNull();
        source.Reads.Should().Be(2, "the same cache key after a time without a set is read again");
    }

    [Fact]
    public async Task The_bounds_are_the_options_of_the_host()
    {
        var models = new DynamicEntityModels(
            new StaticEntityModelProvider(BindHost.Probe),
            BindHost.Options(options => options.Dynamic.MaxPaths = 3),
            "probe",
            "ds_");
        var source = new ProbeDynamicSource().Define(First, "v1");

        var composition = (await models.ForAsync(source, First, default))!;

        composition.Entities.Should().BeEmpty();
        composition.Findings.Should().ContainSingle().Which.Code.Should().Be(OxQL.Model.BuildCodes.DynamicLimitExceeded);
        models.Namespace.Should().Be("probe");
        models.Prefix.Should().Be("ds_");
        composition.Prefix.Should().Be("ds_", "a composition names the prefix it was composed under, also when nothing was accepted");
    }
}
