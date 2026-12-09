using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using MongoDB.Bson;
using OxQL.Model;
using OxQL.Model.Build;
using OxQL.Model.Dynamic;
using OxQL.Tests.Model.Fixtures;
using Xunit;

namespace OxQL.Tests.Model;

/// <summary>
/// The composition of a host's model with one organisation's dynamic entities: what the subset
/// admits, what each rule leaves out, what is published of the accepted set, and that the host's
/// own model is read and never written.
/// </summary>
public class DynamicEntityComposerTests
{
    private const string Kpi = "probe.ds_kpi_daily";

    private static readonly DynamicEntityOptions Options = new() { Namespace = "probe", Prefix = "ds_" };

    private static readonly EntityModel Host = ProbeModel.Document();

    /// <summary>One entity that uses every kind of the subset, and the two structural types it holds.</summary>
    private const string Full = """
        {
          "probe.ds_kpi_daily": {
            "displayName": "Daily KPI",
            "description": "One row per day and vehicle.",
            "entity": true,
            "properties": [
              { "name": "id", "storageName": "_id", "kind": "guid", "nullable": false },
              { "name": "organizationId", "storageName": "OrganizationId", "kind": "guid", "nullable": false },
              { "name": "name", "storageName": "name", "kind": "string", "nullable": true, "displayName": "Title",
                "constraints": { "maxLength": 80 } },
              { "name": "trips", "storageName": "trips", "kind": "long", "nullable": true },
              { "name": "revenue", "storageName": "revenue", "kind": "decimal", "nullable": true,
                "deprecated": { "replacedBy": "netRevenue", "note": "Gross of discounts." } },
              { "name": "netRevenue", "storageName": "net_revenue", "kind": "decimal", "nullable": true,
                "description": "Revenue after discounts." },
              { "name": "closed", "storageName": "closed", "kind": "bool", "nullable": false },
              { "name": "day", "storageName": "day", "kind": "dateTime", "nullable": false },
              { "name": "vehicleId", "storageName": "vehicleId", "kind": "guid", "nullable": true },
              { "name": "route", "storageName": "route", "kind": "object", "type": "#/types/t_kpiRoute", "nullable": true },
              { "name": "stops", "storageName": "stops", "kind": "array", "of": { "kind": "object", "type": "#/types/t_kpiStop" }, "nullable": true },
              { "name": "tags", "storageName": "tags", "kind": "array", "of": { "kind": "string" }, "nullable": true },
              { "name": "raw", "storageName": "raw", "kind": "unknown", "nullable": true }
            ]
          },
          "t_kpiRoute": {
            "description": "Where the day went.",
            "properties": [
              { "name": "from", "storageName": "from", "kind": "string", "nullable": true },
              { "name": "first", "storageName": "first", "kind": "object", "type": "#/types/t_kpiStop", "nullable": true }
            ]
          },
          "t_kpiStop": {
            "properties": [
              { "name": "id", "storageName": "Id", "kind": "guid", "nullable": false },
              { "name": "city", "storageName": "city", "kind": "string", "nullable": true },
              { "name": "weight", "storageName": "weight", "kind": "decimal", "nullable": true }
            ]
          }
        }
        """;

    private static readonly IReadOnlyDictionary<string, EntityStorage> KpiStorage =
        new Dictionary<string, EntityStorage>(StringComparer.Ordinal) { [Kpi] = new("analytics_ds_kpi_daily") };

    private static DynamicEntitySet Set(string types, IReadOnlyDictionary<string, EntityStorage>? storage = null) =>
        new(JsonSerializer.Deserialize<JsonElement>(types), storage ?? KpiStorage);

    private static DynamicEntitySet Set(JsonNode types, IReadOnlyDictionary<string, EntityStorage>? storage = null) =>
        Set(types.ToJsonString(), storage);

    private static DynamicEntityComposition Compose(string types, IReadOnlyDictionary<string, EntityStorage>? storage = null, DynamicEntityOptions? options = null) =>
        DynamicEntityComposer.Compose(Host, Set(types, storage), options ?? Options);

    /// <summary>The full set with one change made to it.</summary>
    private static DynamicEntityComposition Changed(Action<JsonObject> change, IReadOnlyDictionary<string, EntityStorage>? storage = null)
    {
        var types = JsonNode.Parse(Full)!.AsObject();

        change(types);

        return DynamicEntityComposer.Compose(Host, Set(types, storage), Options);
    }

    private static JsonObject Property(JsonObject types, string entry, string name) =>
        types[entry]!["properties"]!.AsArray().Select(property => property!.AsObject()).Single(property => property["name"]!.GetValue<string>() == name);

    private static JsonObject NewProperty(string name, string kind = "string") =>
        new() { ["name"] = name, ["storageName"] = name, ["kind"] = kind, ["nullable"] = true };

    private static string Canonical(EntityModel model) => ModelAssembler.Canonical(model.Entities.Values, model.TypePool.Values);

    [Fact]
    public void An_entity_of_every_kind_of_the_subset_is_composed_into_the_model()
    {
        var composition = Compose(Full);

        composition.Findings.Should().BeEmpty();
        composition.Entities.Should().Equal(Kpi);

        var entity = composition.Model.Entities[Kpi];

        entity.IsDynamic.Should().BeTrue();
        entity.ClrType.Should().BeNull();
        entity.Collection.Should().Be("analytics_ds_kpi_daily");
        entity.Database.Should().BeNull();
        entity.Extendable.Should().BeFalse();
        entity.DisplayName.Should().Be("Daily KPI");
        entity.Root.Description.Should().Be("One row per day and vehicle.");
        entity.Key!.Wire.Should().Be("id");
        entity.Key.Storage.Should().Be("_id");
        entity.Display!.Wire.Should().Be("name");
        entity.Namespace.Should().Be("probe");
        entity.RetiredIds.Should().BeEmpty();

        PathSnapshot.Of(entity).Select(path => $"{path.Wire} -> {path.Storage} {path.Kind}/{path.LeafKind} f={path.Filterable} s={path.Sortable} a={path.CollectionAncestors}").Should().Equal(
            "id -> _id guid/guid f=True s=True a=0",
            "organizationId -> OrganizationId guid/guid f=True s=True a=0",
            "name -> name string/string f=True s=True a=0",
            "trips -> trips long/long f=True s=True a=0",
            "revenue -> revenue decimal/decimal f=True s=True a=0",
            "netRevenue -> net_revenue decimal/decimal f=True s=True a=0",
            "closed -> closed bool/bool f=True s=True a=0",
            "day -> day dateTime/dateTime f=True s=True a=0",
            "vehicleId -> vehicleId guid/guid f=True s=True a=0",
            "route -> route object/object f=False s=False a=0",
            "route.from -> route.from string/string f=True s=True a=0",
            "route.first -> route.first object/object f=False s=False a=0",
            "route.first.id -> route.first.Id guid/guid f=True s=True a=0",
            "route.first.city -> route.first.city string/string f=True s=True a=0",
            "route.first.weight -> route.first.weight decimal/decimal f=True s=True a=0",
            "stops -> stops array/object f=False s=False a=0",
            "stops.id -> stops.Id guid/guid f=True s=False a=1",
            "stops.city -> stops.city string/string f=True s=False a=1",
            "stops.weight -> stops.weight decimal/decimal f=True s=False a=1",
            "tags -> tags array/string f=True s=False a=0",
            "raw -> raw unknown/unknown f=False s=False a=0");
    }

    [Fact]
    public void Each_kind_is_bound_in_the_one_representation_the_host_stores_it_in()
    {
        var entity = Compose(Full).Model.Entities[Kpi];

        entity.Path("id")!.Shape.Representation.Should().Be(new Representation(BsonType.Binary, GuidRepresentation.Standard));
        entity.Path("organizationId")!.Shape.Representation.Should().Be(new Representation(BsonType.Binary, GuidRepresentation.Standard));
        entity.Path("name")!.Shape.Representation.Should().Be(Representation.Of(BsonType.String));
        entity.Path("trips")!.Shape.Representation.Should().Be(Representation.Of(BsonType.Int64));
        entity.Path("revenue")!.Shape.Representation.Should().Be(Representation.Of(BsonType.Decimal128));
        entity.Path("closed")!.Shape.Representation.Should().Be(Representation.Of(BsonType.Boolean));
        entity.Path("day")!.Shape.Representation.Should().Be(Representation.Of(BsonType.DateTime));
        entity.Path("tags")!.Shape.Leaf.Representation.Should().Be(Representation.Of(BsonType.String));
        entity.Path("raw")!.Shape.Representation.Should().Be(Representation.None);
    }

    [Fact]
    public void A_day_is_a_member_and_the_element_of_an_array_bound_as_a_date_and_published_as_one()
    {
        var composition = Changed(types =>
        {
            var properties = types[Kpi]!["properties"]!.AsArray();

            properties.Add(NewProperty("booked", "date"));
            properties.Add(new JsonObject
            {
                // Written another way than the canonical form has it: the members in another order.
                ["of"] = new JsonObject { ["kind"] = "date" },
                ["nullable"] = true,
                ["kind"] = "array",
                ["storageName"] = "days_off",
                ["name"] = "daysOff",
            });
        });

        composition.Findings.Should().BeEmpty();
        composition.Entities.Should().Equal(Kpi);

        var entity = composition.Model.Entities[Kpi];

        // One representation: a BSON date, which the binder reads as midnight UTC of the day.
        entity.Path("booked")!.Shape.Kind.Should().Be(Kind.Date);
        entity.Path("booked")!.Shape.Representation.Should().Be(Representation.Of(BsonType.DateTime));
        entity.Path("daysOff")!.Shape.Kind.Should().Be(Kind.Array);
        entity.Path("daysOff")!.Shape.Leaf.Kind.Should().Be(Kind.Date);
        entity.Path("daysOff")!.Shape.Leaf.Representation.Should().Be(Representation.Of(BsonType.DateTime));

        // A dateTime beside it stays one: the two kinds are told apart by what the set says.
        entity.Path("day")!.Shape.Kind.Should().Be(Kind.DateTime);

        composition.Types.Should().Contain(
            """{"name":"raw","storageName":"raw","kind":"unknown","nullable":true},"""
            + """{"name":"booked","storageName":"booked","kind":"date","nullable":true},"""
            + """{"name":"daysOff","storageName":"days_off","kind":"array","of":{"kind":"date"},"nullable":true}]}""");
        composition.Revision.Should().Be("sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(composition.Types))));
        composition.Revision.Should().NotBe(Compose(Full).Revision);
    }

    [Fact]
    public void A_day_says_no_more_than_a_member_of_another_kind_may()
    {
        // No stored representation of its own (a day as text) and no array of arrays through it.
        Changed(types => types[Kpi]!["properties"]!.AsArray().Add(new JsonObject
            {
                ["name"] = "booked", ["storageName"] = "booked", ["kind"] = "date", ["nullable"] = true, ["storedAs"] = "string",
            }))
            .Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding =>
                finding.Code == BuildCodes.DynamicFeatureUnsupported && finding.Target == $"{Kpi}#booked");

        Changed(types => types[Kpi]!["properties"]!.AsArray().Add(new JsonObject
            {
                ["name"] = "booked", ["storageName"] = "booked", ["kind"] = "date", ["nullable"] = true, ["of"] = new JsonObject { ["kind"] = "date" },
            }))
            .Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding =>
                finding.Code == BuildCodes.DynamicMemberInvalid && finding.Target == $"{Kpi}#booked");
    }

    [Fact]
    public void What_a_member_says_beside_its_shape_is_read_as_a_static_members_is()
    {
        var entity = Compose(Full).Model.Entities[Kpi];

        entity.Path("name")!.Member.DisplayName.Should().Be("Title");
        entity.Path("name")!.Member.Constraints.Should().Be(new ConstraintsDef { MaxLength = 80 });
        entity.Path("name")!.Member.Nullable.Should().BeTrue();
        entity.Path("closed")!.Member.Nullable.Should().BeFalse();
        entity.Path("netRevenue")!.Member.Description.Should().Be("Revenue after discounts.");
        entity.Path("netRevenue")!.Member.Deprecated.Should().BeNull();
        entity.Path("revenue")!.Member.Deprecated.Should().Be(new DeprecationDef { ReplacedBy = "netRevenue", Note = "Gross of discounts." });
        entity.Path("route")!.Shape.Type!.Description.Should().Be("Where the day went.");
    }

    [Fact]
    public void The_composed_model_holds_the_hosts_entities_and_types_by_reference_beside_the_new_ones()
    {
        var composition = Compose(Full);

        composition.Model.Should().NotBeSameAs(Host);
        composition.Model.Entities.Keys.Should().Equal(Host.Entities.Keys.Append(Kpi).Order(StringComparer.Ordinal));
        composition.Model.TypePool.Keys.Should().Equal(Host.TypePool.Keys.Concat([Kpi, "t_kpiRoute", "t_kpiStop"]).Order(StringComparer.Ordinal));

        foreach (var (id, entity) in Host.Entities)
            composition.Model.Entities[id].Should().BeSameAs(entity);

        foreach (var (id, type) in Host.TypePool)
            composition.Model.TypePool[id].Should().BeSameAs(type);

        composition.Model.RetiredIds.Should().BeSameAs(Host.RetiredIds);
        composition.Model.Findings.Should().BeSameAs(Host.Findings);
        composition.Model.TryResolve("probe.orders_old", out var order, out var retired).Should().BeTrue();
        order.Should().BeSameAs(Host.Entities["probe.order"]);
        retired.Should().BeTrue();
        composition.Model.Fingerprint.Should().NotBe(Host.Fingerprint);
        Compose(Full).Model.Fingerprint.Should().Be(composition.Model.Fingerprint, "equal models have equal fingerprints");
    }

    [Fact]
    public void The_accepted_set_is_published_in_canonical_form_with_what_follows_from_the_members()
    {
        var composition = Compose(Full);

        composition.Types.Should().Be(
            """{"probe.ds_kpi_daily":{"displayName":"Daily KPI","description":"One row per day and vehicle.","entity":true,"aliases":[],"key":["id"],"display":"name","extendable":false,"queryable":true,"notFilterable":[],"notSortable":[],"items":[],"properties":["""
            + """{"name":"id","kind":"guid","nullable":false},"""
            + """{"name":"organizationId","kind":"guid","nullable":false},"""
            + """{"name":"name","storageName":"name","kind":"string","nullable":true,"displayName":"Title","constraints":{"maxLength":80}},"""
            + """{"name":"trips","storageName":"trips","kind":"long","nullable":true},"""
            + """{"name":"revenue","storageName":"revenue","kind":"decimal","nullable":true,"deprecated":{"replacedBy":"netRevenue","note":"Gross of discounts."}},"""
            + """{"name":"netRevenue","storageName":"net_revenue","kind":"decimal","nullable":true,"description":"Revenue after discounts."},"""
            + """{"name":"closed","storageName":"closed","kind":"bool","nullable":false},"""
            + """{"name":"day","storageName":"day","kind":"dateTime","nullable":false},"""
            + """{"name":"vehicleId","storageName":"vehicleId","kind":"guid","nullable":true},"""
            + """{"name":"route","storageName":"route","kind":"object","type":"#/types/t_kpiRoute","nullable":true},"""
            + """{"name":"stops","storageName":"stops","kind":"array","of":{"kind":"object","type":"#/types/t_kpiStop"},"nullable":true},"""
            + """{"name":"tags","storageName":"tags","kind":"array","of":{"kind":"string"},"nullable":true},"""
            + """{"name":"raw","storageName":"raw","kind":"unknown","nullable":true}]},"""
            + "\"t_kpiRoute\":" + """{"description":"Where the day went.","properties":["""
            + """{"name":"from","storageName":"from","kind":"string","nullable":true},"""
            + """{"name":"first","storageName":"first","kind":"object","type":"#/types/t_kpiStop","nullable":true}]},"""
            + "\"t_kpiStop\":" + """{"properties":["""
            + """{"name":"id","storageName":"Id","kind":"guid","nullable":false},"""
            + """{"name":"city","storageName":"city","kind":"string","nullable":true},"""
            + """{"name":"weight","storageName":"weight","kind":"decimal","nullable":true}]}}""");

        composition.Revision.Should().Be("sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(composition.Types))));
    }

    [Fact]
    public void The_same_set_written_another_way_is_published_as_the_same_bytes_under_the_same_revision()
    {
        var types = JsonNode.Parse(Full)!.AsObject();

        // The entries in another order, the members of one in another order, what follows stated, absent members as null, a bare pointer.
        var reordered = new JsonObject();

        foreach (var (id, entry) in types.Reverse().ToList())
            reordered[id] = entry!.DeepClone();

        var kpi = reordered[Kpi]!.AsObject();
        var restated = new JsonObject
        {
            ["properties"] = kpi["properties"]!.DeepClone(),
            ["items"] = new JsonArray(),
            ["notSortable"] = new JsonArray(),
            ["notFilterable"] = new JsonArray(),
            ["queryable"] = true,
            ["extendable"] = false,
            ["display"] = "name",
            ["key"] = new JsonArray("id"),
            ["aliases"] = new JsonArray(),
            ["operations"] = null,
            ["entity"] = true,
            ["description"] = "One row per day and vehicle.",
            ["displayName"] = "Daily KPI",
        };

        reordered[Kpi] = restated;
        Property(reordered, Kpi, "route")["type"] = "t_kpiRoute";
        Property(reordered, Kpi, "trips")["description"] = null;
        reordered["t_kpiStop"]!["entity"] = false;

        var composition = DynamicEntityComposer.Compose(Host, Set(reordered), Options);

        composition.Findings.Should().BeEmpty();
        composition.Types.Should().Be(Compose(Full).Types);
        composition.Revision.Should().Be(Compose(Full).Revision);
    }

    [Fact]
    public void What_is_published_reads_back_as_the_model_that_binds()
    {
        var composition = Compose(Full);
        var document = $$"""{"schemaVersion":"1.1","types":{{composition.Types}}}""";
        var read = DocumentModelBuilder.Build(document, new DocumentModelOptions { Storage = KpiStorage });

        read.Findings.Should().BeEmpty();
        PathSnapshot.Of(read.Entities[Kpi]).Should().Equal(PathSnapshot.Of(composition.Model.Entities[Kpi]));
        read.Entities[Kpi].Paths.Select(path => path.Shape.Leaf.Representation)
            .Should().Equal(composition.Model.Entities[Kpi].Paths.Select(path => path.Shape.Leaf.Representation));
    }

    [Fact]
    public void A_text_outside_ascii_is_published_escaped()
    {
        var composition = Changed(types => types[Kpi]!["displayName"] = "Tägliche Kennzahl");

        composition.Types.Should().Contain("\"displayName\":\"T\\u00E4gliche Kennzahl\"");
        composition.Types.Should().MatchRegex("^[\\x20-\\x7E]+$");
        composition.Model.Entities[Kpi].DisplayName.Should().Be("Tägliche Kennzahl");
    }

    [Fact]
    public void The_hosts_model_says_after_a_composition_what_it_said_before()
    {
        var host = ProbeModel.Document();
        var before = Canonical(host);
        var fingerprint = host.Fingerprint;
        var entities = host.Entities.ToList();
        var pool = host.TypePool.ToList();
        var paths = host.Entities.Values.ToDictionary(entity => entity.Id, entity => entity.Paths);

        var compositions = new DynamicEntityComposition[64];

        Parallel.For(0, compositions.Length, index =>
        {
            // Every second one leaves the entity out, so both ways through the composer run side by side.
            var types = JsonNode.Parse(Full)!.AsObject();

            if (index % 2 == 1)
                Property(types, "t_kpiStop", "city")["kind"] = "int";

            compositions[index] = DynamicEntityComposer.Compose(host, Set(types), Options);
        });

        Canonical(host).Should().Be(before);
        host.Fingerprint.Should().Be(fingerprint);
        host.Entities.Should().Equal(entities);
        host.TypePool.Should().Equal(pool);
        host.Entities.Values.Should().OnlyContain(entity => ReferenceEquals(entity.Paths, paths[entity.Id]) && !entity.IsDynamic);

        for (var index = 0; index < compositions.Length; index++)
        {
            if (index % 2 == 1)
            {
                compositions[index].Model.Should().BeSameAs(host);
                continue;
            }

            compositions[index].Types.Should().Be(compositions[0].Types);
            compositions[index].Model.Fingerprint.Should().Be(compositions[0].Model.Fingerprint);
            compositions[index].Model.Entities[Kpi].Should().NotBeSameAs(compositions[(index + 2) % compositions.Length].Model.Entities[Kpi], "each composition builds entities of its own");
        }
    }

    [Fact]
    public void A_set_that_is_no_types_object_describes_nothing()
    {
        var composition = Compose("[]");

        composition.Model.Should().BeSameAs(Host);
        composition.Entities.Should().BeEmpty();
        composition.Types.Should().Be("{}");
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding => finding.Code == BuildCodes.DynamicSetUnreadable && finding.Target == "probe");
    }

    [Fact]
    public void An_empty_set_is_the_hosts_own_model()
    {
        var composition = Compose("{}");

        composition.Model.Should().BeSameAs(Host);
        composition.Findings.Should().BeEmpty();
        composition.Types.Should().Be("{}");
        composition.Revision.Should().Be("sha256:" + Convert.ToHexStringLower(SHA256.HashData("{}"u8)));
    }

    [Theory]
    [InlineData("probe.ds_Kpi")]
    [InlineData("probe.ds_kpi-daily")]
    [InlineData("probe.")]
    [InlineData("probe..ds_kpi")]
    [InlineData("probe.ds_kpi.")]
    [InlineData("probe.ds_kpi..daily")]
    [InlineData("probe.1kpi")]
    [InlineData("probe.Kpi")]
    [InlineData("probe")]
    [InlineData("ds_kpi_daily")]
    [InlineData("other.ds_kpi_daily")]
    [InlineData("probes.ds_kpi_daily")]
    [InlineData("t_")]
    [InlineData("t_Stop")]
    [InlineData("T_stop")]
    public void An_id_that_is_neither_an_entity_id_of_the_namespace_nor_a_structural_id_is_left_out(string id)
    {
        var composition = Changed(types => types[id] = types[Kpi]!.DeepClone(), Storage(Kpi, id));

        composition.Entities.Should().Equal(Kpi);
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding => finding.Code == BuildCodes.DynamicIdInvalid && finding.Target == id);
    }

    [Fact]
    public void An_id_of_more_than_two_segments_is_an_entity_id()
    {
        var composition = Changed(types => types["probe.ds_kpi.daily_2"] = types[Kpi]!.DeepClone(), Storage(Kpi, "probe.ds_kpi.daily_2"));

        composition.Findings.Should().BeEmpty();
        composition.Entities.Should().Equal("probe.ds_kpi.daily_2", Kpi);
    }

    [Theory]
    [InlineData("probe.kpi_daily", "the name has no prefix")]
    [InlineData("probe.kpi.ds_daily", "the prefix is not where the name begins")]
    [InlineData("probe.ds_", "the name is the prefix and nothing more")]
    [InlineData("probe.ds_.daily", "the first segment is the prefix and nothing more")]
    [InlineData("probe.ds", "the name is a part of the prefix")]
    [InlineData("probe.d_s_kpi", "the name starts with something like the prefix")]
    [InlineData("probe.xds_kpi", "the prefix is inside the name")]
    [InlineData("probe.order", "an entity of the host is no dynamic one, and says so before it is said to be taken")]
    [InlineData("probe.orders_old", "and so is a retired id of the host")]
    public void An_entity_whose_name_does_not_start_with_the_prefix_is_left_out_and_its_neighbours_stay(string id, string because)
    {
        var composition = Changed(types =>
            {
                types[id] = types[Kpi]!.DeepClone();
                types["probe.ds_kpi_other"] = types[Kpi]!.DeepClone();
            },
            Storage(Kpi, id, "probe.ds_kpi_other"));

        composition.Entities.Should().Equal([Kpi, "probe.ds_kpi_other"], because);
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding =>
            finding.Code == BuildCodes.DynamicEntityPrefixMissing && finding.Target == id && finding.Detail == "ds_" && finding.Message.Contains("'probe.ds_<name>'"));

        // The host's own model is as it was: its entities by reference, and no entry under the id that was left out.
        composition.Model.Entities["probe.order"].Should().BeSameAs(Host.Entities["probe.order"]);
        composition.Model.Entities.Keys.Should().BeEquivalentTo(Host.Entities.Keys.Append(Kpi).Append("probe.ds_kpi_other"));
        composition.Types.Should().NotContain($"\"{id}\"");
    }

    [Fact]
    public void An_entry_without_the_prefix_has_that_one_finding_whatever_else_it_breaks()
    {
        // No scope, an unsupported kind, no storage, a member of the format outside the subset: the id is judged first.
        var composition = Compose(FullAnd("probe.kpi_broken", """
            { "entity": true, "snapshotOf": "probe.customer", "properties": [ { "name": "id", "storageName": "_id", "kind": "double", "nullable": false } ] }
            """));

        composition.Entities.Should().Equal(Kpi);
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding =>
            finding.Code == BuildCodes.DynamicEntityPrefixMissing && finding.Target == "probe.kpi_broken");
    }

    [Fact]
    public void A_structural_type_carries_no_prefix_and_a_set_of_entries_without_it_is_the_hosts_own_model()
    {
        // t_kpiRoute and t_kpiStop are structural ids as before; only an entity is named with the prefix.
        Compose(Full).Model.TypePool.Keys.Should().Contain(["t_kpiRoute", "t_kpiStop"]);

        var composition = Compose(Full.Replace("probe.ds_kpi_daily", "probe.kpi_daily", StringComparison.Ordinal), Storage("probe.kpi_daily"));

        composition.Model.Should().BeSameAs(Host);
        composition.Entities.Should().BeEmpty();
        composition.Types.Should().Be("{}");
        composition.Findings.Should().ContainSingle().Which.Code.Should().Be(BuildCodes.DynamicEntityPrefixMissing);
    }

    [Theory]
    [InlineData("ds_", "probe.ds_kpi_daily")]
    [InlineData("d", "probe.ds_kpi_daily")]
    [InlineData("ds_kpi_dail", "probe.ds_kpi_daily")]
    [InlineData("a234567890123456", "probe.a234567890123456x")]
    [InlineData("t_", "probe.t_kpi")]
    public void The_prefix_is_the_hosts_to_choose_and_the_composition_names_it(string prefix, string id)
    {
        var composition = DynamicEntityComposer.Compose(
            Host,
            Set(Full.Replace("probe.ds_kpi_daily", id, StringComparison.Ordinal), Storage(id)),
            Options with { Prefix = prefix });

        composition.Findings.Should().BeEmpty();
        composition.Entities.Should().Equal(id);
        composition.Namespace.Should().Be("probe");
        composition.Prefix.Should().Be(prefix);
    }

    [Fact]
    public void A_composition_that_accepts_nothing_names_the_prefix_too()
    {
        Compose("{}").Prefix.Should().Be("ds_");
        Compose("[]").Prefix.Should().Be("ds_");
    }

    [Fact]
    public void A_name_of_the_prefix_and_sixty_four_characters_is_an_entity_id()
    {
        // The longest key a host of this design names an entity by, behind the prefix.
        var id = "probe.ds_" + new string('k', 63) + "9";
        var composition = Compose(Full.Replace("probe.ds_kpi_daily", id, StringComparison.Ordinal), Storage(id));

        composition.Findings.Should().BeEmpty();
        composition.Entities.Should().Equal(id);
        composition.Model.Entities[id].Id.Should().HaveLength("probe.".Length + 3 + 64);
        composition.Types.Should().StartWith($"{{\"{id}\":");
    }

    /// <summary>
    /// The second line of defence: a host is refused when one of its own entities is named with the prefix
    /// (<c>DynamicEntityModels</c>), and the composer, which is handed any model, still takes no id of it.
    /// The probe host's <c>order</c> and its retired <c>orders_old</c> start with <c>or</c>.
    /// </summary>
    [Theory]
    [InlineData("probe.order", "an entity of the host")]
    [InlineData("probe.orders_old", "a retired id of the host")]
    public void An_entity_id_the_hosts_model_has_is_left_out(string id, string because)
    {
        var composition = DynamicEntityComposer.Compose(
            Host,
            Set(JsonNode.Parse(Full)!.AsObject().With(types =>
                {
                    types[id] = types[Kpi]!.DeepClone();
                    types["probe.or_kpi"] = types[Kpi]!.DeepClone();
                    types.Remove(Kpi);
                }),
                Storage(id, "probe.or_kpi")),
            Options with { Prefix = "or" });

        composition.Entities.Should().Equal(new[] { "probe.or_kpi" }, because);
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding => finding.Code == BuildCodes.DynamicIdTaken && finding.Target == id);
        composition.Model.Entities["probe.order"].Should().BeSameAs(Host.Entities["probe.order"]);
    }

    [Fact]
    public void A_structural_id_of_the_hosts_pool_is_left_out_with_the_entity_that_holds_it()
    {
        var composition = Changed(types =>
        {
            types["t_address"] = types["t_kpiStop"]!.DeepClone();
            Property(types, Kpi, "route")["type"] = "#/types/t_address";
        });

        composition.Model.Should().BeSameAs(Host);
        composition.Findings.Select(finding => (finding.Code, finding.Target, finding.Detail)).Should().Equal(
            (BuildCodes.DynamicIdTaken, "t_address", null),
            (BuildCodes.DynamicTypeUnresolved, Kpi, "t_address"));
    }

    [Fact]
    public void An_id_the_set_names_twice_describes_neither_entry()
    {
        var types = Full.TrimEnd().TrimEnd('}') + """, "t_kpiStop": { "properties": [] } }""";
        var composition = Compose(types);

        composition.Model.Should().BeSameAs(Host);
        composition.Findings.Select(finding => (finding.Code, finding.Target)).Should().Equal(
            (BuildCodes.DynamicIdTaken, "t_kpiStop"),
            (BuildCodes.DynamicTypeUnresolved, Kpi));
    }

    [Fact]
    public void An_entry_says_which_of_the_two_it_is_as_its_id_does()
    {
        Changed(types => types[Kpi]!.AsObject().Remove("entity")).Findings
            .Should().ContainSingle().Which.Code.Should().Be(BuildCodes.DynamicIdInvalid);
        Changed(types => types[Kpi]!["entity"] = false).Findings
            .Should().ContainSingle().Which.Code.Should().Be(BuildCodes.DynamicIdInvalid);
        Changed(types => types[Kpi]!["entity"] = "yes").Findings
            .Should().ContainSingle().Which.Code.Should().Be(BuildCodes.DynamicIdInvalid);

        var structural = Changed(types => types["t_kpiStop"]!["entity"] = true);

        structural.Model.Should().BeSameAs(Host);
        structural.Findings.Select(finding => (finding.Code, finding.Target)).Should().Equal(
            (BuildCodes.DynamicIdInvalid, "t_kpiStop"),
            (BuildCodes.DynamicTypeUnresolved, Kpi));
    }

    [Fact]
    public void An_entry_that_is_no_object_or_has_no_property_list_is_left_out()
    {
        Changed(types => types[Kpi] = "entity").Findings.Should().ContainSingle().Which.Code.Should().Be(BuildCodes.DynamicMemberInvalid);
        Changed(types => types[Kpi]!.AsObject().Remove("properties")).Findings.Select(finding => finding.Code).Should().Contain(BuildCodes.DynamicMemberInvalid);
        Changed(types => types[Kpi]!["properties"] = new JsonObject()).Findings.Select(finding => finding.Code).Should().Contain(BuildCodes.DynamicMemberInvalid);
        Changed(types => types[Kpi]!["properties"]!.AsArray().Add("name")).Findings.Should().ContainSingle().Which.Code.Should().Be(BuildCodes.DynamicMemberInvalid);
    }

    [Theory]
    [InlineData("Trips")]
    [InlineData("1trips")]
    [InlineData("trips.total")]
    [InlineData("trips-total")]
    [InlineData("_trips")]
    [InlineData("")]
    [InlineData(null)]
    public void A_member_without_a_wire_name_leaves_the_entity_out(string? name)
    {
        var composition = Changed(types => Property(types, Kpi, "trips")["name"] = name);

        composition.Model.Should().BeSameAs(Host);
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding => finding.Code == BuildCodes.DynamicMemberInvalid && finding.Target == Kpi);
    }

    [Fact]
    public void Two_members_of_one_name_leave_the_entity_out()
    {
        var composition = Changed(types => types[Kpi]!["properties"]!.AsArray().Add(NewProperty("trips").With(property => property["storageName"] = "trips2")));

        composition.Model.Should().BeSameAs(Host);
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding => finding.Code == BuildCodes.DynamicMemberInvalid && finding.Target == $"{Kpi}#trips");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a.b")]
    [InlineData("$trips")]
    [InlineData("trips*")]
    [InlineData("trips#1")]
    public void A_member_says_where_it_is_stored_in_one_element_name(string? storageName)
    {
        var composition = Changed(types => Property(types, Kpi, "trips")["storageName"] = storageName);

        composition.Model.Should().BeSameAs(Host);
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding => finding.Code == BuildCodes.DynamicMemberInvalid && finding.Target == $"{Kpi}#trips");
    }

    [Fact]
    public void A_storage_name_that_is_no_text_or_is_taken_leaves_the_entity_out()
    {
        Changed(types => Property(types, Kpi, "trips")["storageName"] = 7).Findings
            .Should().ContainSingle().Which.Code.Should().Be(BuildCodes.DynamicMemberInvalid);

        var taken = Changed(types => Property(types, Kpi, "trips")["storageName"] = "revenue");

        taken.Model.Should().BeSameAs(Host);
        taken.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding => finding.Code == BuildCodes.DynamicMemberInvalid && finding.Target == $"{Kpi}#revenue" && finding.Detail == "revenue");
    }

    [Fact]
    public void A_member_says_whether_it_can_be_null()
    {
        Changed(types => Property(types, Kpi, "trips").Remove("nullable")).Findings
            .Should().ContainSingle().Which.Should().Match<BuildFinding>(finding => finding.Code == BuildCodes.DynamicMemberInvalid && finding.Target == $"{Kpi}#trips");
        Changed(types => Property(types, Kpi, "trips")["nullable"] = "no").Findings
            .Should().ContainSingle().Which.Code.Should().Be(BuildCodes.DynamicMemberInvalid);
    }

    [Theory]
    [InlineData("int")]
    [InlineData("double")]
    [InlineData("timeSpan")]
    [InlineData("enum")]
    [InlineData("binary")]
    [InlineData("dictionary")]
    [InlineData("String")]
    [InlineData("number")]
    [InlineData(null)]
    public void A_kind_outside_the_subset_leaves_the_entity_out(string? kind)
    {
        var composition = Changed(types => Property(types, Kpi, "trips")["kind"] = kind);

        composition.Model.Should().BeSameAs(Host);
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding =>
            finding.Code == BuildCodes.DynamicKindUnsupported && finding.Target == $"{Kpi}#trips" && finding.Detail == kind);
    }

    [Theory]
    [InlineData("""{ "kind": "array", "of": { "kind": "string" } }""", BuildCodes.DynamicFeatureUnsupported)]
    [InlineData("""{ "kind": "array" }""", BuildCodes.DynamicKindUnsupported)]
    [InlineData("""{ "kind": "int" }""", BuildCodes.DynamicKindUnsupported)]
    [InlineData("""{ "kind": "object" }""", BuildCodes.DynamicTypeUnresolved)]
    [InlineData("""{ "kind": "string", "type": "#/types/t_kpiStop" }""", BuildCodes.DynamicMemberInvalid)]
    [InlineData("""{ "kind": "string", "nullable": true }""", BuildCodes.DynamicFeatureUnsupported)]
    [InlineData("""{ "kind": "string", "storedAs": "codePoint" }""", BuildCodes.DynamicFeatureUnsupported)]
    public void The_elements_of_an_array_are_a_scalar_an_object_or_unknown_and_say_no_more_than_their_shape(string of, string code)
    {
        var composition = Changed(types => Property(types, Kpi, "tags")["of"] = JsonNode.Parse(of));

        composition.Model.Should().BeSameAs(Host);
        composition.Findings.Select(finding => (finding.Code, finding.Target)).Should().Contain((code, $"{Kpi}#tags"));
    }

    [Fact]
    public void A_shape_carries_only_what_its_kind_has()
    {
        Changed(types => Property(types, Kpi, "tags").Remove("of")).Findings
            .Should().ContainSingle().Which.Code.Should().Be(BuildCodes.DynamicMemberInvalid);
        Changed(types => Property(types, Kpi, "trips")["of"] = new JsonObject { ["kind"] = "long" }).Findings
            .Should().ContainSingle().Which.Code.Should().Be(BuildCodes.DynamicMemberInvalid);
        Changed(types => Property(types, Kpi, "trips")["type"] = "#/types/t_kpiStop").Findings
            .Should().ContainSingle().Which.Code.Should().Be(BuildCodes.DynamicMemberInvalid);
        Changed(types => Property(types, Kpi, "raw")["type"] = "#/types/t_kpiStop").Findings
            .Should().ContainSingle().Which.Code.Should().Be(BuildCodes.DynamicMemberInvalid);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("#/types/probe.order")]
    [InlineData("#/types/probe.ds_kpi_daily")]
    [InlineData("#/definitions/t_kpiStop")]
    public void An_object_points_at_a_structural_type(string? pointer)
    {
        var composition = Changed(types => Property(types, Kpi, "route")["type"] = pointer);

        composition.Model.Should().BeSameAs(Host);
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding => finding.Code == BuildCodes.DynamicTypeUnresolved && finding.Target == $"{Kpi}#route");
    }

    [Theory]
    [InlineData("#/types/t_missing", "t_missing", "a type the set does not have")]
    [InlineData("#/types/t_address", "t_address", "a type of the host's pool is not one of the set")]
    public void An_object_points_at_a_type_of_its_own_set(string pointer, string type, string because)
    {
        var composition = Changed(types => Property(types, Kpi, "route")["type"] = pointer);

        composition.Model.Should().BeSameAs(Host, because);
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding =>
            finding.Code == BuildCodes.DynamicTypeUnresolved && finding.Target == Kpi && finding.Detail == type);
    }

    [Fact]
    public void A_type_that_holds_itself_leaves_out_the_entity_that_holds_it()
    {
        var direct = Changed(types => types["t_kpiStop"]!["properties"]!.AsArray().Add(
            new JsonObject { ["name"] = "next", ["storageName"] = "next", ["kind"] = "object", ["type"] = "#/types/t_kpiStop", ["nullable"] = true }));

        direct.Model.Should().BeSameAs(Host);
        direct.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding => finding.Code == BuildCodes.DynamicTypeUnresolved && finding.Target == Kpi);

        var around = Changed(types => types["t_kpiStop"]!["properties"]!.AsArray().Add(
            new JsonObject { ["name"] = "routes", ["storageName"] = "routes", ["kind"] = "array", ["of"] = new JsonObject { ["kind"] = "object", ["type"] = "#/types/t_kpiRoute" }, ["nullable"] = true }));

        around.Model.Should().BeSameAs(Host);
        around.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding => finding.Code == BuildCodes.DynamicTypeUnresolved && finding.Target == Kpi);
    }

    [Fact]
    public void A_type_held_twice_without_holding_itself_is_sound()
    {
        // t_kpiStop is held by the entity and by t_kpiRoute, which the entity holds too: a diamond, no cycle.
        var composition = Compose(Full);

        composition.Findings.Should().BeEmpty();
        composition.Model.Entities[Kpi].Path("route.first")!.Shape.Type.Should().BeSameAs(composition.Model.Entities[Kpi].Path("stops")!.Shape.Leaf.Type);
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("string")]
    [InlineData("storage")]
    [InlineData("nullable")]
    [InlineData("stated")]
    public void The_key_is_the_member_id_a_guid_that_is_never_null_stored_under_the_document_key(string how)
    {
        var composition = Changed(types =>
        {
            var id = Property(types, Kpi, "id");

            switch (how)
            {
                case "remove":
                    types[Kpi]!["properties"]!.AsArray().Remove(id);
                    break;
                case "string":
                    id["kind"] = "string";
                    break;
                case "storage":
                    id["storageName"] = "Id";
                    break;
                case "nullable":
                    id["nullable"] = true;
                    break;
                default:
                    types[Kpi]!["key"] = new JsonArray("day");
                    break;
            }
        });

        composition.Model.Should().BeSameAs(Host);
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding => finding.Code == BuildCodes.DynamicEntityKeyInvalid && finding.Target == Kpi);
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("string")]
    [InlineData("nullable")]
    public void The_rows_are_scoped_by_the_member_organizationId_a_guid_that_is_never_null(string how)
    {
        var composition = Changed(types =>
        {
            var scope = Property(types, Kpi, "organizationId");

            switch (how)
            {
                case "remove":
                    types[Kpi]!["properties"]!.AsArray().Remove(scope);
                    break;
                case "string":
                    scope["kind"] = "string";
                    break;
                default:
                    scope["nullable"] = true;
                    break;
            }
        });

        composition.Model.Should().BeSameAs(Host);
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding => finding.Code == BuildCodes.DynamicEntityScopeInvalid && finding.Target == Kpi);
    }

    [Theory]
    [InlineData("aliases", """["probe.ds_kpi_old"]""")]
    [InlineData("aliases", "\"probe.ds_kpi_old\"")]
    [InlineData("extendable", "true")]
    [InlineData("queryable", "false")]
    [InlineData("notFilterable", """["name"]""")]
    [InlineData("notSortable", """["name"]""")]
    [InlineData("items", """[{ "path": "stops", "aliases": [] }]""")]
    [InlineData("display", "\"day\"")]
    [InlineData("operations", """{ "get": { "method": "GET", "route": "/Kpi/{id}" } }""")]
    [InlineData("kind", "\"enum\"")]
    [InlineData("values", """[{ "name": "A", "value": 0 }]""")]
    [InlineData("flags", "false")]
    [InlineData("discriminator", """{ "element": "_t", "form": "scalar" }""")]
    [InlineData("variants", """[{ "name": "Other", "type": "#/types/t_kpiStop" }]""")]
    [InlineData("baseVariant", "\"Kpi\"")]
    [InlineData("clrName", "\"Kpi\"")]
    [InlineData("collection", "\"users\"")]
    public void An_entity_entry_says_nothing_the_subset_does_not_have(string member, string value)
    {
        var composition = Changed(types => types[Kpi]![member] = JsonNode.Parse(value));

        composition.Model.Should().BeSameAs(Host);
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding =>
            finding.Code == BuildCodes.DynamicFeatureUnsupported && finding.Target == Kpi && finding.Detail == member);
    }

    [Fact]
    public void An_entity_without_a_display_member_states_none()
    {
        var composition = Changed(types =>
        {
            types[Kpi]!["properties"]!.AsArray().Remove(Property(types, Kpi, "name"));
            types[Kpi]!["display"] = "name";
        });

        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding => finding.Code == BuildCodes.DynamicFeatureUnsupported && finding.Detail == "display");

        var without = Changed(types => types[Kpi]!["properties"]!.AsArray().Remove(Property(types, Kpi, "name")));

        without.Findings.Should().BeEmpty();
        without.Model.Entities[Kpi].Display.Should().BeNull();
        without.Types.Should().NotContain("\"display\"");
    }

    [Theory]
    [InlineData("displayName", "\"Stop\"")]
    [InlineData("key", """["id"]""")]
    [InlineData("aliases", "[]")]
    public void A_structural_entry_carries_a_description_and_its_properties_only(string member, string value)
    {
        var composition = Changed(types => types["t_kpiStop"]![member] = JsonNode.Parse(value));

        composition.Model.Should().BeSameAs(Host);
        composition.Findings.Select(finding => (finding.Code, finding.Target, finding.Detail)).Should().Equal(
            (BuildCodes.DynamicFeatureUnsupported, "t_kpiStop", member),
            (BuildCodes.DynamicTypeUnresolved, Kpi, "t_kpiRoute"));
    }

    [Theory]
    [InlineData("value", """{ "kind": "string" }""")]
    [InlineData("snapshotOf", "\"probe.customer\"")]
    [InlineData("references", """{ "entity": "probe.customer", "field": "id", "joinable": true, "inferred": false }""")]
    [InlineData("referenceCases", """[{ "targets": [{ "entity": "probe.customer" }] }]""")]
    [InlineData("values", """[{ "value": "a" }]""")]
    [InlineData("onlyFor", """["Other"]""")]
    [InlineData("stored", "false")]
    [InlineData("stored", "true")]
    [InlineData("storedAs", "\"document\"")]
    [InlineData("relation", """{ "name": "vehicle" }""")]
    [InlineData("byVariant", """{ "Other": "a" }""")]
    [InlineData("required", "true")]
    public void A_property_says_nothing_the_subset_does_not_have(string member, string value)
    {
        var composition = Changed(types => Property(types, Kpi, "vehicleId")[member] = JsonNode.Parse(value));

        composition.Model.Should().BeSameAs(Host);
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding =>
            finding.Code == BuildCodes.DynamicFeatureUnsupported && finding.Target == $"{Kpi}#vehicleId" && finding.Detail == member);
    }

    [Theory]
    [InlineData("displayName", "7")]
    [InlineData("description", "[]")]
    [InlineData("constraints", "\"short\"")]
    [InlineData("constraints", """{ "maxLength": "80" }""")]
    [InlineData("constraints", """{ "maxLength": -1 }""")]
    [InlineData("constraints", """{ "min": 0 }""")]
    [InlineData("deprecated", "true")]
    [InlineData("deprecated", """{ "since": 2 }""")]
    public void What_a_property_says_beside_its_shape_has_the_formats_types(string member, string value)
    {
        var composition = Changed(types => Property(types, Kpi, "name")[member] = JsonNode.Parse(value));

        composition.Model.Should().BeSameAs(Host);
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding =>
            finding.Code == BuildCodes.DynamicMemberInvalid && finding.Target == $"{Kpi}#name");
    }

    [Fact]
    public void A_longest_length_is_a_strings_and_the_two_objects_are_closed()
    {
        Changed(types => Property(types, Kpi, "trips")["constraints"] = new JsonObject { ["maxLength"] = 3 }).Findings
            .Should().ContainSingle().Which.Code.Should().Be(BuildCodes.DynamicMemberInvalid);
        Changed(types => Property(types, Kpi, "trips")["constraints"] = new JsonObject { ["min"] = "0", ["max"] = "99", ["step"] = "1" }).Findings
            .Should().ContainSingle().Which.Should().Match<BuildFinding>(finding => finding.Code == BuildCodes.DynamicFeatureUnsupported && finding.Detail == "step");
        Changed(types => Property(types, Kpi, "trips")["deprecated"] = new JsonObject { ["until"] = "2027" }).Findings
            .Should().ContainSingle().Which.Should().Match<BuildFinding>(finding => finding.Code == BuildCodes.DynamicFeatureUnsupported && finding.Detail == "until");

        var bounds = Changed(types =>
        {
            Property(types, Kpi, "trips")["constraints"] = new JsonObject { ["max"] = "99", ["min"] = "0" };
            Property(types, Kpi, "trips")["deprecated"] = new JsonObject();
            Property(types, Kpi, "closed")["constraints"] = new JsonObject();
        });

        bounds.Findings.Should().BeEmpty();
        bounds.Model.Entities[Kpi].Path("trips")!.Member.Constraints.Should().Be(new ConstraintsDef { Min = "0", Max = "99" });
        bounds.Model.Entities[Kpi].Path("trips")!.Member.Deprecated.Should().Be(new DeprecationDef());
        bounds.Model.Entities[Kpi].Path("closed")!.Member.Constraints.Should().BeNull();
        bounds.Types.Should().Contain("""{"name":"trips","storageName":"trips","kind":"long","nullable":true,"constraints":{"min":"0","max":"99"},"deprecated":{}}""");
    }

    [Fact]
    public void A_member_written_twice_leaves_the_entry_out()
    {
        var types = Full.Replace("\"entity\": true,", "\"entity\": true, \"entity\": true,", StringComparison.Ordinal);
        var composition = Compose(types);

        composition.Model.Should().BeSameAs(Host);
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding => finding.Code == BuildCodes.DynamicMemberInvalid && finding.Detail == "entity");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("system.users")]
    [InlineData("kpi$daily")]
    public void An_entity_without_a_collection_mongo_takes_is_left_out(string? collection)
    {
        var storage = new Dictionary<string, EntityStorage>(StringComparer.Ordinal);

        if (collection is not null)
            storage[Kpi] = new EntityStorage(collection);

        var composition = Compose(Full, storage);

        composition.Model.Should().BeSameAs(Host);
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding => finding.Code == BuildCodes.DynamicEntityStorageMissing && finding.Target == Kpi);
    }

    [Fact]
    public void An_entity_may_name_its_database()
    {
        var named = Compose(Full, new Dictionary<string, EntityStorage> { [Kpi] = new("kpi", "analytics") });

        named.Model.Entities[Kpi].Database.Should().Be("analytics");

        Compose(Full, new Dictionary<string, EntityStorage> { [Kpi] = new("kpi", "") }).Findings
            .Should().ContainSingle().Which.Code.Should().Be(BuildCodes.DynamicEntityStorageMissing);
        Compose(Full, new Dictionary<string, EntityStorage> { [Kpi] = new("kpi", "a.b") }).Findings
            .Should().ContainSingle().Which.Code.Should().Be(BuildCodes.DynamicEntityStorageMissing);
    }

    [Fact]
    public void One_entity_that_breaks_a_rule_is_left_out_and_the_rest_of_the_set_stays()
    {
        var composition = Changed(
            types =>
            {
                types["probe.ds_kpi_broken"] = types[Kpi]!.DeepClone();
                types["probe.ds_kpi_other"] = types[Kpi]!.DeepClone();
                Property(types, "probe.ds_kpi_broken", "trips")["kind"] = "int";
            },
            Storage(Kpi, "probe.ds_kpi_broken", "probe.ds_kpi_other"));

        composition.Entities.Should().Equal(Kpi, "probe.ds_kpi_other");
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding =>
            finding.Code == BuildCodes.DynamicKindUnsupported && finding.Target == "probe.ds_kpi_broken#trips");
        composition.Model.Entities.Should().NotContainKey("probe.ds_kpi_broken");
        composition.Types.Should().NotContain("kpi_broken");
    }

    [Fact]
    public void A_type_that_breaks_a_rule_takes_out_the_entities_that_reach_it_and_no_other()
    {
        var composition = Changed(
            types =>
            {
                types["probe.ds_kpi_flat"] = new JsonObject
                {
                    ["entity"] = true,
                    ["properties"] = new JsonArray(
                        new JsonObject { ["name"] = "id", ["storageName"] = "_id", ["kind"] = "guid", ["nullable"] = false },
                        new JsonObject { ["name"] = "organizationId", ["storageName"] = "org", ["kind"] = "guid", ["nullable"] = false }),
                };

                // The entity reaches the stop directly and through the route.
                Property(types, "t_kpiStop", "city").Remove("storageName");
            },
            Storage(Kpi, "probe.ds_kpi_flat"));

        composition.Entities.Should().Equal("probe.ds_kpi_flat");
        composition.Findings.Select(finding => (finding.Code, finding.Target, finding.Detail)).Should().Equal(
            (BuildCodes.DynamicMemberInvalid, "t_kpiStop#city", null),
            (BuildCodes.DynamicTypeUnresolved, Kpi, "t_kpiRoute"));
        composition.Model.Entities["probe.ds_kpi_flat"].Path("organizationId")!.Storage.Should().Be("org");
        composition.Model.TypePool.Should().NotContainKey("t_kpiRoute").And.NotContainKey("t_kpiStop");
        composition.Types.Should().Be(
            """{"probe.ds_kpi_flat":{"entity":true,"aliases":[],"key":["id"],"extendable":false,"queryable":true,"notFilterable":[],"notSortable":[],"items":[],"properties":[{"name":"id","kind":"guid","nullable":false},{"name":"organizationId","storageName":"org","kind":"guid","nullable":false}]}}""");
    }

    [Fact]
    public void A_structural_type_no_accepted_entity_reaches_is_not_published()
    {
        var composition = Changed(types => types["t_orphan"] = new JsonObject { ["properties"] = new JsonArray(NewProperty("a")) });

        composition.Findings.Should().BeEmpty();
        composition.Model.TypePool.Should().NotContainKey("t_orphan");
        composition.Types.Should().Be(Compose(Full).Types);
    }

    [Fact]
    public void The_entities_past_the_limit_are_left_out_in_the_order_of_their_ids()
    {
        var composition = DynamicEntityComposer.Compose(
            Host,
            Set(
                JsonNode.Parse(Full)!.AsObject().With(types =>
                {
                    types["probe.ds_kpi_a"] = types[Kpi]!.DeepClone();
                    types["probe.ds_kpi_z"] = types[Kpi]!.DeepClone();
                    types["probe.ds_kpi_0"] = "broken";
                }),
                Storage(Kpi, "probe.ds_kpi_a", "probe.ds_kpi_z")),
            Options with { MaxEntities = 2 });

        composition.Entities.Should().Equal("probe.ds_kpi_a", Kpi);
        composition.Findings.Select(finding => (finding.Code, finding.Target, finding.Detail)).Should().Equal(
            (BuildCodes.DynamicMemberInvalid, "probe.ds_kpi_0", null),
            (BuildCodes.DynamicLimitExceeded, "probe.ds_kpi_z", "entities"));
    }

    [Fact]
    public void An_entity_with_more_paths_than_a_dynamic_entity_has_is_left_out_with_the_types_only_it_reached()
    {
        var composition = DynamicEntityComposer.Compose(
            Host,
            Set(
                JsonNode.Parse(Full)!.AsObject().With(types => types["probe.ds_kpi_flat"] = new JsonObject
                {
                    ["entity"] = true,
                    ["properties"] = new JsonArray(
                        new JsonObject { ["name"] = "id", ["storageName"] = "_id", ["kind"] = "guid", ["nullable"] = false },
                        new JsonObject { ["name"] = "organizationId", ["storageName"] = "org", ["kind"] = "guid", ["nullable"] = false }),
                }),
                Storage(Kpi, "probe.ds_kpi_flat")),
            Options with { MaxPaths = 20 });

        composition.Entities.Should().Equal("probe.ds_kpi_flat");
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding =>
            finding.Code == BuildCodes.DynamicLimitExceeded && finding.Target == Kpi && finding.Detail == "paths");
        composition.Model.TypePool.Keys.Should().Equal(Host.TypePool.Keys.Append("probe.ds_kpi_flat").Order(StringComparer.Ordinal));
        composition.Types.Should().StartWith("{\"probe.ds_kpi_flat\":").And.NotContain("t_kpi");

        DynamicEntityComposer.Compose(Host, Set(Full), Options with { MaxPaths = 21 }).Findings.Should().BeEmpty("the entity has 21 paths");
    }

    // ---- the two limits together ----------------------------------------------------------------

    /// <summary>An entity of the key, the scope and <paramref name="members"/> further members.</summary>
    private static string Flat(int members = 0, string before = "", string properties = "") => $$"""
        {
          {{before}}
          "entity": true,
          "properties": [
            { "name": "id", "storageName": "_id", "kind": "guid", "nullable": false },
            { "name": "organizationId", "storageName": "org", "kind": "guid", "nullable": false }
            {{string.Concat(Enumerable.Range(0, members).Select(index => $$""", { "name": "m{{index}}", "storageName": "m{{index}}", "kind": "long", "nullable": true }"""))}}
            {{properties}}
          ]
        }
        """;

    [Fact]
    public void An_entity_left_out_for_its_paths_takes_no_place_of_the_entity_limit()
    {
        var composition = DynamicEntityComposer.Compose(
            Host,
            Set(
                $$"""{ "probe.ds_a_wide": {{Flat(10)}}, "probe.ds_b": {{Flat()}}, "probe.ds_c": {{Flat()}}, "probe.ds_d": {{Flat()}} }""",
                Storage("probe.ds_a_wide", "probe.ds_b", "probe.ds_c", "probe.ds_d")),
            Options with { MaxEntities = 2, MaxPaths = 5 });

        composition.Entities.Should().Equal(["probe.ds_b", "probe.ds_c"], "the limit counts the entities that are accepted");
        composition.Findings.Select(finding => (finding.Code, finding.Target, finding.Detail)).Should().Equal(
            (BuildCodes.DynamicLimitExceeded, "probe.ds_a_wide", "paths"),
            (BuildCodes.DynamicLimitExceeded, "probe.ds_d", "entities"));
    }

    [Fact]
    public void The_findings_come_in_one_order_however_the_set_is_written()
    {
        // An id that cannot be read, an entry that breaks a rule of its own, then what leaves whole entities out, by id whichever rule it was.
        var entries = new[]
        {
            $$""" "probe.ds_f_storage": {{Flat()}} """,
            $$""" "probe.ds_e_type": {{Flat(properties: """, { "name": "held", "storageName": "held", "kind": "object", "type": "#/types/t_gone", "nullable": true }""")}} """,
            $$""" "probe.ds_d": {{Flat()}} """,
            $$""" "probe.ds_c_wide": {{Flat(10)}} """,
            $$""" "probe.ds_b_kind": {{Flat(properties: """, { "name": "ratio", "storageName": "ratio", "kind": "double", "nullable": true }""")}} """,
            $$""" "probe.ds_a": {{Flat()}} """,
            $$""" "probe.ds_g": {{Flat()}} """,
            $$""" "probe.ds_x\ud800": {{Flat()}} """,
        };
        var storage = Storage("probe.ds_a", "probe.ds_b_kind", "probe.ds_c_wide", "probe.ds_d", "probe.ds_e_type", "probe.ds_g");
        var options = Options with { MaxEntities = 2, MaxPaths = 5 };

        var forwards = DynamicEntityComposer.Compose(Host, Set("{" + string.Join(",", entries) + "}", storage), options);
        var backwards = DynamicEntityComposer.Compose(Host, Set("{" + string.Join(",", entries.Reverse()) + "}", storage), options);

        forwards.Entities.Should().Equal("probe.ds_a", "probe.ds_d");
        forwards.Findings.Select(finding => (finding.Code, finding.Target, finding.Detail)).Should().Equal(
            (BuildCodes.DynamicIdInvalid, "probe", null),
            (BuildCodes.DynamicKindUnsupported, "probe.ds_b_kind#ratio", "double"),
            (BuildCodes.DynamicLimitExceeded, "probe.ds_c_wide", "paths"),
            (BuildCodes.DynamicTypeUnresolved, "probe.ds_e_type", "t_gone"),
            (BuildCodes.DynamicEntityStorageMissing, "probe.ds_f_storage", null),
            (BuildCodes.DynamicLimitExceeded, "probe.ds_g", "entities"));
        backwards.Findings.Should().Equal(forwards.Findings);
        backwards.Types.Should().Be(forwards.Types);
    }

    // ---- what a set cannot do to the host -------------------------------------------------------

    /// <summary>The full set and one more entity, written as text: a text the JSON reader refuses does not pass a JSON node.</summary>
    private static string FullAnd(string id, string entry) => "{ \"" + id + "\": " + entry + "," + Full.TrimStart()[1..];

    [Theory]
    [InlineData("\"description\": \"\\ud800\",", "")]
    [InlineData("\"displayName\": \"\\udc00 x\",", "")]
    [InlineData("\"x\\ud800\": 1,", "")]
    [InlineData("", ", { \"name\": \"note\", \"storageName\": \"note\", \"kind\": \"string\", \"nullable\": true, \"description\": \"\\ud83d\" }")]
    [InlineData("", ", { \"name\": \"note\", \"storageName\": \"n\\ud800\", \"kind\": \"string\", \"nullable\": true }")]
    [InlineData("", ", { \"name\": \"n\\ud800\", \"storageName\": \"note\", \"kind\": \"string\", \"nullable\": true }")]
    [InlineData("", ", { \"name\": \"note\", \"storageName\": \"note\", \"kind\": \"\\ud800\", \"nullable\": true }")]
    [InlineData("", ", { \"name\": \"note\", \"storageName\": \"note\", \"kind\": \"object\", \"type\": \"#/types/t_\\ud800\", \"nullable\": true }")]
    [InlineData("", ", { \"name\": \"note\", \"storageName\": \"note\", \"kind\": \"string\", \"nullable\": true, \"deprecated\": { \"note\": \"\\ud800\" } }")]
    [InlineData("", ", { \"name\": \"note\", \"storageName\": \"note\", \"kind\": \"string\", \"nullable\": true, \"n\\ud800\": true }")]
    public void A_text_the_json_reader_refuses_leaves_out_the_entry_it_stands_in_and_no_other(string before, string properties)
    {
        // Half of a surrogate pair, written as an escape: valid JSON, and no text.
        var composition = Compose(FullAnd("probe.ds_kpi_broken", Flat(before: before, properties: properties)), Storage(Kpi, "probe.ds_kpi_broken"));

        composition.Entities.Should().Equal(Kpi);
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding =>
            finding.Code == BuildCodes.DynamicMemberInvalid && finding.Target.StartsWith("probe.ds_kpi_broken", StringComparison.Ordinal));
        composition.Types.Should().Be(Compose(Full).Types);
    }

    [Fact]
    public void Such_a_text_in_a_structural_type_leaves_out_the_type_and_the_entities_that_hold_it()
    {
        var composition = Compose(
            FullAnd("probe.ds_kpi_flat", Flat()).Replace("\"description\": \"Where the day went.\"", "\"description\": \"\\udfff\"", StringComparison.Ordinal),
            Storage(Kpi, "probe.ds_kpi_flat"));

        composition.Entities.Should().Equal("probe.ds_kpi_flat");
        composition.Findings.Select(finding => (finding.Code, finding.Target, finding.Detail)).Should().Equal(
            (BuildCodes.DynamicMemberInvalid, "t_kpiRoute", "description"),
            (BuildCodes.DynamicTypeUnresolved, Kpi, "t_kpiRoute"));
    }

    [Fact]
    public void An_id_the_json_reader_refuses_leaves_out_its_entry_and_names_the_set()
    {
        var composition = Compose(FullAnd("probe.ds_b\\ud800", Flat()));

        composition.Entities.Should().Equal(Kpi);
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding => finding.Code == BuildCodes.DynamicIdInvalid && finding.Target == "probe");
    }

    /// <summary>A storage table that fails when it is asked, as a host's own dictionary may.</summary>
    private sealed class FailingStorage : IReadOnlyDictionary<string, EntityStorage>
    {
        public EntityStorage this[string key] => throw new InvalidDataException("secret of the store");

        public IEnumerable<string> Keys => [];

        public IEnumerable<EntityStorage> Values => [];

        public int Count => 0;

        public bool ContainsKey(string key) => throw new InvalidDataException("secret of the store");

        public bool TryGetValue(string key, out EntityStorage value) => throw new InvalidDataException("secret of the store");

        public IEnumerator<KeyValuePair<string, EntityStorage>> GetEnumerator() => Enumerable.Empty<KeyValuePair<string, EntityStorage>>().GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void A_set_that_cannot_be_read_at_all_is_refused_whole_and_the_host_keeps_its_own_model()
    {
        var failing = () => DynamicEntityComposer.Compose(Host, Set(Full, new FailingStorage()), Options);

        var failed = failing.Should().NotThrow().Subject;

        failed.Model.Should().BeSameAs(Host);
        failed.Entities.Should().BeEmpty();
        failed.Types.Should().Be("{}");
        failed.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding =>
            finding.Code == BuildCodes.DynamicSetUnreadable && finding.Target == "probe" && finding.Message.Contains("InvalidDataException") && !finding.Message.Contains("secret"));

        // A set whose document the host has disposed of by the time it is composed.
        var document = JsonDocument.Parse(Full);
        var disposed = new DynamicEntitySet(document.RootElement, KpiStorage);

        document.Dispose();

        var gone = () => DynamicEntityComposer.Compose(Host, disposed, Options);

        gone.Should().NotThrow().Subject.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding =>
            finding.Code == BuildCodes.DynamicSetUnreadable && finding.Message.Contains("ObjectDisposedException"));
    }

    [Theory]
    [InlineData("__oxIx0")]
    [InlineData("__oxFlat")]
    [InlineData("__")]
    [InlineData("__trips")]
    public void A_member_is_not_stored_under_a_name_the_engine_adds_to_a_row_itself(string storageName)
    {
        // The compiler keeps its own fields under '__' while a pipeline runs, and removes them: a stored member there would be overwritten and unset.
        var root = Changed(types => Property(types, Kpi, "trips")["storageName"] = storageName);

        root.Model.Should().BeSameAs(Host);
        root.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding =>
            finding.Code == BuildCodes.DynamicMemberInvalid && finding.Target == $"{Kpi}#trips" && finding.Detail == storageName);

        var nested = Changed(types => Property(types, "t_kpiStop", "city")["storageName"] = storageName);

        nested.Model.Should().BeSameAs(Host);
        nested.Findings.Select(finding => (finding.Code, finding.Target)).Should().Equal(
            (BuildCodes.DynamicMemberInvalid, "t_kpiStop#city"),
            (BuildCodes.DynamicTypeUnresolved, Kpi));
    }

    [Theory]
    [InlineData("_trips")]
    [InlineData("trips__")]
    [InlineData("tr__ips")]
    public void An_underscore_elsewhere_in_a_storage_name_is_the_hosts_to_use(string storageName)
    {
        var composition = Changed(types => Property(types, Kpi, "trips")["storageName"] = storageName);

        composition.Findings.Should().BeEmpty();
        composition.Model.Entities[Kpi].Path("trips")!.Storage.Should().Be(storageName);
    }

    /// <summary>An entity that holds the first of <paramref name="length"/> types, each of which holds the next; the last holds <paramref name="last"/>, or a text.</summary>
    private static DynamicEntitySet Chain(int length, string? last = null)
    {
        var types = new JsonObject
        {
            ["probe.ds_kpi_deep"] = JsonNode.Parse(Flat(properties: """, { "name": "next", "storageName": "next", "kind": "object", "type": "#/types/t_c0", "nullable": true }""")),
            ["probe.ds_kpi_flat"] = JsonNode.Parse(Flat()),
        };

        for (var index = 0; index < length; index++)
            types[$"t_c{index}"] = new JsonObject
            {
                ["properties"] = new JsonArray(index < length - 1 || last is not null
                    ? new JsonObject { ["name"] = "next", ["storageName"] = "next", ["kind"] = "object", ["type"] = "#/types/" + (index < length - 1 ? $"t_c{index + 1}" : last), ["nullable"] = true }
                    : new JsonObject { ["name"] = "leaf", ["storageName"] = "leaf", ["kind"] = "string", ["nullable"] = true }),
            };

        return Set(types, Storage("probe.ds_kpi_deep", "probe.ds_kpi_flat"));
    }

    [Theory]
    [InlineData(31, null)]
    [InlineData(200, "paths")]
    [InlineData(5_000, "paths")]
    [InlineData(100_000, "paths")]
    public void A_chain_of_types_of_any_length_is_read_without_a_call_inside_a_call(int length, string? refused)
    {
        // The stack of the thread that composes is not the set's to use up: 100,000 types in a row are read like 31.
        var composition = DynamicEntityComposer.Compose(Host, Chain(length), Options);

        if (refused is null)
        {
            composition.Findings.Should().BeEmpty("the leaf is the 32nd segment, the deepest a path goes");
            composition.Entities.Should().Equal("probe.ds_kpi_deep", "probe.ds_kpi_flat");
            return;
        }

        composition.Entities.Should().Equal("probe.ds_kpi_flat");
        composition.Findings.Should().ContainSingle().Which.Should().Match<BuildFinding>(finding =>
            finding.Code == BuildCodes.DynamicLimitExceeded && finding.Target == "probe.ds_kpi_deep" && finding.Detail == refused);
    }

    [Theory]
    [InlineData("t_c0")]
    [InlineData("t_c99999")]
    [InlineData("t_missing")]
    [InlineData("probe.ds_kpi_flat")]
    public void A_type_at_the_end_of_a_long_chain_that_cannot_be_held_takes_out_everything_above_it(string last)
    {
        // A circle through the whole chain, a type that holds itself, one that is not there, and an entity.
        var composition = DynamicEntityComposer.Compose(Host, Chain(100_000, last), Options);

        composition.Entities.Should().Equal("probe.ds_kpi_flat");
        composition.Findings.Should().Contain(finding => finding.Code == BuildCodes.DynamicTypeUnresolved && finding.Target == "probe.ds_kpi_deep" && finding.Detail == "t_c0");
    }

    [Fact]
    public void The_paths_read_for_the_entities_of_one_set_are_bounded_and_what_comes_after_is_left_out_unread()
    {
        // Two entities of ten paths at most: one composition reads forty paths, the ones of entities it leaves out included.
        var narrow = Options with { MaxEntities = 2, MaxPaths = 10 };

        DynamicEntityComposer.WorkOf(narrow).Should().Be(40);
        DynamicEntityComposer.WorkOf(Options).Should().Be(2L * 200 * 1000);

        // In the order of the ids: an entity of two paths, ten that are read to the limit of ten paths and left out, and one of two paths.
        var dense = Enumerable.Range(0, 10).Select(index => $"probe.ds_m{index:00}").ToArray();
        string[] ids = ["probe.ds_a", .. dense, "probe.ds_z"];
        var types = "{ " + string.Join(", ", ids.Select(id => $"\"{id}\": {(dense.Contains(id) ? Flat(12) : Flat())}")) + " }";

        var composition = DynamicEntityComposer.Compose(Host, Set(types, Storage(ids)), narrow);

        // 2 + 10 + 10 + 10 + 10 paths are read: the budget is spent after the fourth dense entity.
        composition.Entities.Should().Equal(["probe.ds_a"], "an entity before the dense ones is accepted as it was");
        composition.Findings.Select(finding => (finding.Code, finding.Target, finding.Detail)).Should().Equal(
        [
            .. dense.Take(4).Select(id => (BuildCodes.DynamicLimitExceeded, id, (string?)"paths")),
            .. dense.Skip(4).Select(id => (BuildCodes.DynamicLimitExceeded, id, (string?)"work")),
            (BuildCodes.DynamicLimitExceeded, "probe.ds_z", "work"),
        ]);
        composition.Findings.Last().Message.Should().Contain("40 paths").And.Contain("left out unread");

        // The same set written backwards is cut at the same entity.
        var backwards = "{ " + string.Join(", ", ids.Reverse().Select(id => $"\"{id}\": {(dense.Contains(id) ? Flat(12) : Flat())}")) + " }";

        DynamicEntityComposer.Compose(Host, Set(backwards, Storage(ids)), narrow).Findings.Should().BeEquivalentTo(composition.Findings, order => order.WithStrictOrdering());

        // With room for the ten, every one of them is read and left out for its paths, and the entity after them is accepted.
        var wide = DynamicEntityComposer.Compose(Host, Set(types, Storage(ids)), narrow with { MaxEntities = 6 });

        wide.Entities.Should().Equal("probe.ds_a", "probe.ds_z");
        wide.Findings.Should().HaveCount(10).And.OnlyContain(finding => finding.Detail == "paths");
    }

    [Fact]
    public void A_set_at_both_limits_is_not_cut_for_its_work_also_beside_as_many_entities_that_are_left_out()
    {
        // Three entities of exactly ten paths each, every one behind an entity that is read to the limit and left out.
        var narrow = Options with { MaxEntities = 3, MaxPaths = 10 };
        string[] ids = ["probe.ds_a_dense", "probe.ds_b", "probe.ds_c_dense", "probe.ds_d", "probe.ds_e_dense", "probe.ds_f", "probe.ds_g"];
        var types = "{ " + string.Join(", ", ids.Select(id => $"\"{id}\": {(id.EndsWith("_dense", StringComparison.Ordinal) ? Flat(30) : Flat(8))}")) + " }";

        var composition = DynamicEntityComposer.Compose(Host, Set(types, Storage(ids)), narrow);

        composition.Entities.Should().Equal("probe.ds_b", "probe.ds_d", "probe.ds_f");
        composition.Model.Entities["probe.ds_f"].Paths.Should().HaveCount(10);
        composition.Findings.Select(finding => (finding.Target, finding.Detail)).Should().Equal(
            ("probe.ds_a_dense", "paths"), ("probe.ds_c_dense", "paths"), ("probe.ds_e_dense", "paths"), ("probe.ds_g", "entities"));
    }

    [Fact]
    public void Ten_thousand_entities_that_are_each_left_out_for_their_paths_cost_one_composition_no_more_than_its_budget()
    {
        // Each entity holds a tree of some 300,000 paths and is read to the limit of 1,000. Without a budget for the
        // composition that is ten million paths; with it, 400 entities are read and the rest is left out unread.
        const int Levels = 6, Fan = 8, Entities = 10_000;
        var types = new JsonObject();

        for (var level = 0; level < Levels; level++)
            types[$"t_l{level}"] = new JsonObject
            {
                ["properties"] = new JsonArray([.. Enumerable.Range(0, Fan).Select(member => (JsonNode)(level == Levels - 1
                    ? new JsonObject { ["name"] = $"m{member}", ["storageName"] = $"m{member}", ["kind"] = "string", ["nullable"] = true }
                    : new JsonObject { ["name"] = $"m{member}", ["storageName"] = $"m{member}", ["kind"] = "object", ["type"] = $"#/types/t_l{level + 1}", ["nullable"] = true }))]),
            };

        // A valid entity first in the order of the ids, and one last.
        var dense = Enumerable.Range(0, Entities).Select(index => $"probe.ds_e{index:00000}").ToArray();
        string[] ids = ["probe.ds_a", .. dense, "probe.ds_z"];

        foreach (var id in ids)
            types[id] = JsonNode.Parse(dense.Contains(id)
                ? Flat(properties: """, { "name": "tree", "storageName": "tree", "kind": "object", "type": "#/types/t_l0", "nullable": true }""")
                : Flat());

        var set = Set(types, Storage(ids));

        DynamicEntityComposer.Compose(Host, Set(Full), Options);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var composition = DynamicEntityComposer.Compose(Host, set, Options);

        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        watch.Stop();

        composition.Entities.Should().Equal(["probe.ds_a"], "the entity before the dense ones is accepted");

        var byDetail = composition.Findings.ToLookup(finding => finding.Detail);

        composition.Findings.Should().HaveCount(Entities + 1).And.OnlyContain(finding => finding.Code == BuildCodes.DynamicLimitExceeded);
        byDetail["paths"].Should().HaveCount(400, "twice two hundred entities of a thousand paths are read, less the two paths of the first");
        byDetail["work"].Should().HaveCount(Entities - 400 + 1);
        byDetail["work"].Select(finding => finding.Target).Should().Contain("probe.ds_z", "what follows a set that spends the budget is left out whatever it is");

        allocated.Should().BeLessThan(700L * 1024 * 1024, $"the composition allocated {allocated / (1024 * 1024)} MiB");
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void An_entity_costs_no_more_than_the_paths_it_may_have_before_it_is_left_out()
    {
        // Six levels of eight members each: a few hundred characters describe some 300,000 paths an entity.
        const int Levels = 6, Fan = 8, Entities = 200;
        var types = new JsonObject();

        for (var level = 0; level < Levels; level++)
            types[$"t_l{level}"] = new JsonObject
            {
                ["properties"] = new JsonArray([.. Enumerable.Range(0, Fan).Select(member => (JsonNode)(level == Levels - 1
                    ? new JsonObject { ["name"] = $"m{member}", ["storageName"] = $"m{member}", ["kind"] = "string", ["nullable"] = true }
                    : new JsonObject { ["name"] = $"m{member}", ["storageName"] = $"m{member}", ["kind"] = "object", ["type"] = $"#/types/t_l{level + 1}", ["nullable"] = true }))]),
            };

        var ids = Enumerable.Range(0, Entities).Select(index => $"probe.ds_e{index:000}").ToArray();

        foreach (var id in ids)
            types[id] = JsonNode.Parse(Flat(properties: """, { "name": "tree", "storageName": "tree", "kind": "object", "type": "#/types/t_l0", "nullable": true }"""));

        var set = Set(types, Storage(ids));

        // Warm, so the measurement is the composition's own.
        DynamicEntityComposer.Compose(Host, Set(Full), Options);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var composition = DynamicEntityComposer.Compose(Host, set, Options);

        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        watch.Stop();

        composition.Entities.Should().BeEmpty();
        composition.Findings.Should().HaveCount(Entities).And.OnlyContain(finding => finding.Code == BuildCodes.DynamicLimitExceeded && finding.Detail == "paths");

        // Indexed to the ceiling of a static entity (20,000 paths) the set allocated 1.7 GiB and took seconds; at the limit of
        // a dynamic one (1,000) it is a twentieth. The bounds are far above what it takes and far below what it took.
        allocated.Should().BeLessThan(600L * 1024 * 1024, $"the composition allocated {allocated / (1024 * 1024)} MiB");
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30));
    }

    [Theory]
    [InlineData("Probe")]
    [InlineData("data-analytics")]
    [InlineData("probe.kpi")]
    [InlineData("")]
    public void A_namespace_that_is_no_id_segment_is_the_hosts_mistake(string @namespace)
    {
        var compose = () => DynamicEntityComposer.Compose(Host, Set(Full), new DynamicEntityOptions { Namespace = @namespace, Prefix = "ds_" });

        compose.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("Ds_")]
    [InlineData("_ds")]
    [InlineData("1ds")]
    [InlineData("ds-")]
    [InlineData("ds.")]
    [InlineData("ds_ ")]
    [InlineData("dś_")]
    [InlineData("a2345678901234567")]
    public void A_prefix_that_is_none_is_the_hosts_mistake(string? prefix)
    {
        var compose = () => DynamicEntityComposer.Compose(Host, Set(Full), new DynamicEntityOptions { Namespace = "probe", Prefix = prefix! });

        DynamicEntityComposer.IsPrefix(prefix).Should().BeFalse();
        compose.Should().Throw<ArgumentException>().WithMessage("*prefix*at most 16 characters*");
    }

    [Theory]
    [InlineData("d")]
    [InlineData("ds_")]
    [InlineData("ds")]
    [InlineData("d9__x")]
    [InlineData("a234567890123456")]
    public void A_prefix_is_a_lower_case_letter_and_then_letters_digits_and_underscores_up_to_sixteen(string prefix)
    {
        DynamicEntityComposer.IsPrefix(prefix).Should().BeTrue();
        DynamicEntityComposer.MaxPrefixLength.Should().Be(16);
    }

    [Fact]
    public void A_limit_below_one_is_the_hosts_mistake()
    {
        var entities = () => DynamicEntityComposer.Compose(Host, Set(Full), Options with { MaxEntities = 0 });
        var paths = () => DynamicEntityComposer.Compose(Host, Set(Full), Options with { MaxPaths = 0 });

        entities.Should().Throw<ArgumentException>();
        paths.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_host_without_entities_of_its_own_takes_dynamic_ones()
    {
        var empty = DocumentModelBuilder.Build("""{"schemaVersion":"1.1","types":{}}""");
        var composition = DynamicEntityComposer.Compose(empty, Set(Full), Options);

        composition.Findings.Should().BeEmpty();
        composition.Model.Entities.Keys.Should().Equal(Kpi);
        composition.Model.TypePool.Keys.Should().Equal(Kpi, "t_kpiRoute", "t_kpiStop");
    }

    private static Dictionary<string, EntityStorage> Storage(params string[] ids) =>
        ids.ToDictionary(id => id, id => new EntityStorage("analytics_ds_" + id.Replace('.', '_')), StringComparer.Ordinal);
}

/// <summary>A change to a JSON object written where the object is made.</summary>
internal static class JsonObjectChanges
{
    public static JsonObject With(this JsonObject node, Action<JsonObject> change)
    {
        change(node);

        return node;
    }
}
