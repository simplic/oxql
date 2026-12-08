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
    public const string Kpi = "probe.kpi_daily";

    public const string Collection = "analytics_ds_kpi_daily";

    /// <summary>One entity: a key, the scope, a name, a count and a day.</summary>
    public const string KpiTypes = """
        {
          "probe.kpi_daily": {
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

    /// <summary>What a read waits for before it answers, when it is to be held.</summary>
    public Task? Hold { get; set; }

    public ProbeDynamicSource Define(Guid organisation, string key, string types = KpiTypes, string collection = Collection)
    {
        var storage = JsonNode.Parse(types)!.AsObject()
            .Where(entry => !entry.Key.StartsWith("t_", StringComparison.Ordinal))
            .ToDictionary(entry => entry.Key, _ => new EntityStorage(collection), StringComparer.Ordinal);

        lock (gate)
            sets[organisation] = (key, new DynamicEntitySet(JsonSerializer.Deserialize<JsonElement>(types), storage));

        return this;
    }

    public void Remove(Guid organisation)
    {
        lock (gate)
            sets.Remove(organisation);
    }

    public ValueTask<string?> CacheKeyAsync(Guid organisation, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Keys);

        lock (gate)
            return ValueTask.FromResult(sets.TryGetValue(organisation, out var defined) ? defined.Key : null);
    }

    public async ValueTask<DynamicEntitySet> ReadAsync(Guid organisation, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Reads);

        if (Hold is { } hold)
            await hold.WaitAsync(cancellationToken);

        if (Fail is { } failure)
            throw failure;

        lock (gate)
            return sets[organisation].Set;
    }

    /// <summary>The Sample host with this source registered as its dynamic entities under the namespace <c>probe</c>.</summary>
    public SampleHost Host(Action<OxQL.Core.Models.OxQLOptions>? options = null) =>
        new(options, services => services.AddOxQLDynamicEntities("probe", _ => this));

    /// <summary>The revision the engine publishes for the set as it stands.</summary>
    public static string RevisionOf(string types = KpiTypes) =>
        DynamicEntityComposer.Compose(
            BindHost.Probe,
            new DynamicEntitySet(JsonSerializer.Deserialize<JsonElement>(types), new Dictionary<string, EntityStorage> { [Kpi] = new(Collection) }),
            new DynamicEntityOptions { Namespace = "probe" }).Revision;
}

/// <summary>
/// A host with dynamic entities over the test server: a contract 2 request of an organisation binds
/// against the host's model and that organisation's entities, and nobody else's request does.
/// </summary>
public class DynamicEntityHostTests
{
    private const string Query = "/OxQL/query";
    private const string Kpis = """{ "entityType": "probe.kpi_daily", "pipeline": [{ "match": { "trips": { "gte": 2 } } }, { "sort": [{ "day": "desc" }] }, { "page": { "limit": 5 } }] }""";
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
            services.AddOxQLDynamicEntities("probe", _ => source);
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

        var response = await host.Client(contract).PostAsync(Query, SampleHost.Json("""{ "entityType": "probe.kpi_daily", "pipeline": [{ "page": { "limit": 5 } }] }"""));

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
        var byNote = """{ "entityType": "probe.kpi_daily", "pipeline": [{ "match": { "note": "late" } }, { "page": { "limit": 5 } }] }""";

        (await client.PostAsync(Query, SampleHost.Json(Kpis))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync(Query, SampleHost.Json(Kpis))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync(Query, SampleHost.Json(byNote))).StatusCode.Should().Be(HttpStatusCode.BadRequest, "the entity has no such member yet");

        source.Reads.Should().Be(1);
        source.Keys.Should().Be(3, "the cache key is asked on every request");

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

        var response = await host.Client().PostAsync("/OxQL/batch", SampleHost.Json($$"""{ "queries": [{{Kpis}}, {{Customers}}, { "entityType": "probe.kpi_weekly", "pipeline": [] }] }"""));
        var body = await Read(response);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToJsonString());

        var results = body["results"]!.AsArray();

        results[0]!["items"]!.AsArray().Should().ContainSingle().Which!["trips"]!.ToJsonString().Should().Be("4");
        results[1]!["items"]!.AsArray().Should().ContainSingle();
        results[2]!["errors"]![0]!["code"]!.GetValue<string>().Should().Be(Codes.UnknownEntity);
        source.Reads.Should().Be(1);
    }

    [Fact]
    public async Task Explain_names_the_revision_of_the_organisations_entities_and_points_the_type_at_it()
    {
        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1");
        using var host = source.Host();
        var revision = ProbeDynamicSource.RevisionOf();

        var byReference = await Read(await host.Client().PostAsync("/OxQL/explain", SampleHost.Json(
            """{ "entityType": "probe.kpi_daily", "pipeline": [{ "match": { "trips": { "gte": 2 } } }] }""")));

        byReference["valid"]!.GetValue<bool>().Should().BeTrue(byReference.ToJsonString());
        byReference["revision"]!["entities"]!.AsObject().Select(pair => (pair.Key, pair.Value!.GetValue<string>())).Should().Equal(("probe", revision));

        var named = byReference["types"]!["t:probe.kpi_daily"]!.AsObject();

        named["entity"]!.GetValue<string>().Should().Be(ProbeDynamicSource.Kpi);
        named["service"]!.GetValue<string>().Should().Be("probe");
        named["entitiesRevision"]!.GetValue<string>().Should().Be(revision);
        named.ContainsKey("schemaRevision").Should().BeFalse("a dynamic entity is in no schema document");

        var written = await Read(await host.Client().PostAsync("/OxQL/explain", SampleHost.Json(
            """{ "query": { "entityType": "probe.kpi_daily", "pipeline": [{ "match": { "trips": { "gte": 2 } } }] }, "include": ["types"] }""")));

        written["valid"]!.GetValue<bool>().Should().BeTrue(written.ToJsonString());
        written["types"]!["t:probe.kpi_daily"]!["entitiesRevision"]!.GetValue<string>().Should().Be(revision);
        written["types"]!["t:probe.kpi_daily"]!.ToJsonString().Should().Contain("trips").And.Contain("revenue");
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
        types["probe.kpi_broken"] = broken;

        var source = new ProbeDynamicSource().Define(BindHost.Organisation, "v1", types.ToJsonString());
        using var host = source.Host();
        var client = host.Client();

        (await client.PostAsync(Query, SampleHost.Json(Kpis))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync(Query, SampleHost.Json(Kpis))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync(Query, SampleHost.Json("""{ "entityType": "probe.kpi_broken", "pipeline": [] }"""))).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var lines = host.Logs.Entries.Where(entry => entry.Category == typeof(DynamicEntityModels).FullName && entry.Level == LogLevel.Warning).Select(entry => entry.Message).ToList();

        lines.Should().HaveCount(2, "one line for the composition and one for its finding, however many requests it served");
        lines[0].Should().Contain(BindHost.Organisation.ToString()).And.Contain("1 accepted").And.Contain("1 findings");
        lines[1].Should().Contain("dynamic-kind-unsupported probe.kpi_broken#ratio");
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

    [Theory]
    [InlineData("Probe")]
    [InlineData("data-analytics")]
    [InlineData("probe.kpi")]
    [InlineData("")]
    public void A_namespace_that_cannot_start_an_entity_id_is_refused_where_the_host_registers(string @namespace)
    {
        var byType = () => new ServiceCollection().AddOxQLDynamicEntities<ProbeDynamicSource>(@namespace);
        var byFactory = () => new ServiceCollection().AddOxQLDynamicEntities(@namespace, _ => new ProbeDynamicSource());

        byType.Should().Throw<ArgumentException>();
        byFactory.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_source_registered_by_its_type_is_the_hosts_per_request()
    {
        using var provider = new ServiceCollection()
            .AddSingleton<IEntityModelProvider>(new StaticEntityModelProvider(BindHost.Probe))
            .AddSingleton(BindHost.Options())
            .AddOxQLDynamicEntities<ProbeDynamicSource>("probe")
            .BuildServiceProvider(validateScopes: true);

        using var first = provider.CreateScope();
        using var second = provider.CreateScope();

        first.ServiceProvider.GetRequiredService<IDynamicEntitySource>().Should().BeOfType<ProbeDynamicSource>()
            .And.BeSameAs(first.ServiceProvider.GetRequiredService<IDynamicEntitySource>())
            .And.NotBeSameAs(second.ServiceProvider.GetRequiredService<IDynamicEntitySource>());
        provider.GetRequiredService<DynamicEntityModels>().Namespace.Should().Be("probe");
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
            """{ "entityType": "vehicle.kpi_daily", "pipeline": [{ "match": { "route.from": { "eq": "Kassel" }, "trips": { "gte": 2 } } }, { "sort": [{ "day": "desc" }] }] }""")));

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
        new(new StaticEntityModelProvider(BindHost.Probe), BindHost.Options(options => options.Dynamic.CachedOrganisations = cached), "probe");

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
            "probe");
        var source = new ProbeDynamicSource().Define(First, "v1");

        var composition = (await models.ForAsync(source, First, default))!;

        composition.Entities.Should().BeEmpty();
        composition.Findings.Should().ContainSingle().Which.Code.Should().Be(OxQL.Model.BuildCodes.DynamicLimitExceeded);
        models.Namespace.Should().Be("probe");
    }
}
