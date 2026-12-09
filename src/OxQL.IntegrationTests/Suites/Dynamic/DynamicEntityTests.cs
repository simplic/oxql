using System.Globalization;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using OxQL.AspNetCore.Dynamic;
using OxQL.Core.Binding;
using OxQL.IntegrationTests.Fixtures;
using OxQL.IntegrationTests.Fleet;
using OxQL.IntegrationTests.Harness;
using OxQL.Model;
using Xunit;

namespace OxQL.IntegrationTests.Suites.Dynamic;

/// <summary>
/// Area DY: entities a host defines at runtime, per organisation. A contract 2 request queries one
/// like an entity the host declares in code: every kind of the subset in a filter, a sort, a cursor
/// walk, a projection and a count, explain with its types, a batch beside static entities. Two
/// organisations define the same id their own way and see their own rows; a set changes while the host
/// runs; what the engine does not accept of a set is left out and the rest answers; contract 1 sees
/// none of it. The name of a dynamic entity starts with the host's prefix (<c>ds_</c>), and an entry
/// named without it is left out. Every expectation is computed from <see cref="KpiCorpus"/> before the request.
/// </summary>
[Trait("Category", "Integration")]
public class DynamicEntityTests(DynamicFleet fleet) : IClassFixture<DynamicFleet>
{
    private const string Kpi = KpiCorpus.Kpi;

    private static readonly DateTime MidFebruary = new(2026, 2, 15, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateOnly EighthOfMarch = new(2026, 3, 8);

    private static bool Any<T>(IReadOnlyList<T>? values, Func<T, bool> test) => values is not null && values.Any(test);

    // ── DY1: every kind in a filter ─────────────────────────────────────────────────────────

    /// <summary>A condition as a caller writes it and the rows it is true for.</summary>
    private static readonly Dictionary<string, (string Condition, Func<KpiRow, bool> Keeps)> Conditions = new(StringComparer.Ordinal)
    {
        ["string eq"] = ("""{ "name": { "eq": "route-c" } }""", row => row.Name == "route-c"),
        ["string in"] = ("""{ "name": { "in": ["route-a", "route-f"] } }""", row => row.Name is "route-a" or "route-f"),
        ["string neq"] = ("""{ "name": { "neq": "route-a" } }""", row => row.Name != "route-a"),
        ["string gt"] = ("""{ "name": { "gt": "route-d" } }""", row => row.Name is not null && string.CompareOrdinal(row.Name, "route-d") > 0),
        ["string startsWith"] = ("""{ "name": { "startsWith": "route-" } }""", row => row.Name is not null),
        ["string endsWith"] = ("""{ "name": { "endsWith": "-b" } }""", row => row.Name == "route-b"),
        ["string contains"] = ("""{ "name": { "contains": "e-g" } }""", row => row.Name == "route-g"),
        ["string eq null"] = ("""{ "name": { "eq": null } }""", row => row.Name is null),
        ["string neq null"] = ("""{ "name": { "neq": null } }""", row => row.Name is not null),
        ["string exists"] = ("""{ "name": { "exists": true } }""", row => row.Has("name")),
        ["string not exists"] = ("""{ "name": { "exists": false } }""", row => !row.Has("name")),

        ["long eq"] = ("""{ "trips": { "eq": 24 } }""", row => row.Trips == 24),
        ["long eq beyond a double"] = ("""{ "trips": { "eq": 9007199254740993 } }""", row => row.Trips == KpiCorpus.BeyondDouble),
        ["long next to beyond a double"] = ("""{ "trips": { "eq": 9007199254740992 } }""", _ => false),
        ["long gte"] = ("""{ "trips": { "gte": 25 } }""", row => row.Trips >= 25),
        ["long lt"] = ("""{ "trips": { "lt": 10 } }""", row => row.Trips < 10),
        ["long in"] = ("""{ "trips": { "in": [0, 37, 48] } }""", row => row.Trips is 0 or 37 or 48),
        ["long eq null"] = ("""{ "trips": { "eq": null } }""", row => row.Trips is null),
        ["long as digits"] = ("""{ "trips": { "eq": "37" } }""", row => row.Trips == 37),

        ["decimal eq"] = ("""{ "revenue": { "eq": 13.25 } }""", row => row.Revenue == 13.25m),
        ["decimal eq another scale"] = ("""{ "revenue": { "eq": "13.2500" } }""", row => row.Revenue == 13.25m),
        ["decimal gte"] = ("""{ "revenue": { "gte": 20.5 } }""", row => row.Revenue >= 20.5m),
        ["decimal lte"] = ("""{ "revenue": { "lte": 3 } }""", row => row.Revenue <= 3),
        ["decimal eq null"] = ("""{ "revenue": { "eq": null } }""", row => row.Revenue is null),

        ["bool true"] = ("""{ "closed": { "eq": true } }""", row => row.Closed == true),
        ["bool false"] = ("""{ "closed": { "eq": false } }""", row => row.Closed == false),
        ["bool neq true"] = ("""{ "closed": { "neq": true } }""", row => row.Closed != true),

        ["dateTime gte"] = ("""{ "day": { "gte": "2026-02-15T00:00:00Z" } }""", row => row.Day >= MidFebruary),
        ["dateTime lt with an offset"] = ("""{ "day": { "lt": "2026-02-15T01:00:00+01:00" } }""", row => row.Day < MidFebruary),
        ["dateTime range"] = ("""{ "day": { "gte": "2026-01-10T00:00:00Z", "lt": "2026-02-15T00:00:00Z" } }""",
            row => row.Day >= new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc) && row.Day < MidFebruary),
        ["dateTime eq"] = ("""{ "day": { "eq": "2026-01-18T06:00:00Z" } }""", row => row.Day == new DateTime(2026, 1, 18, 6, 0, 0, DateTimeKind.Utc)),

        ["date eq"] = ("""{ "booked": { "eq": "2026-03-08" } }""", row => row.Booked == EighthOfMarch),
        ["date neq"] = ("""{ "booked": { "neq": "2026-03-08" } }""", row => row.Booked != EighthOfMarch),
        ["date in"] = ("""{ "booked": { "in": ["2026-03-01", "2026-03-20"] } }""", row => row.Booked == new DateOnly(2026, 3, 1) || row.Booked == new DateOnly(2026, 3, 20)),
        ["date gt"] = ("""{ "booked": { "gt": "2026-03-15" } }""", row => row.Booked > new DateOnly(2026, 3, 15)),
        ["date lte"] = ("""{ "booked": { "lte": "2026-03-03" } }""", row => row.Booked <= new DateOnly(2026, 3, 3)),
        ["date range"] = ("""{ "booked": { "gte": "2026-03-05", "lt": "2026-03-12" } }""",
            row => row.Booked >= new DateOnly(2026, 3, 5) && row.Booked < new DateOnly(2026, 3, 12)),
        ["date eq null"] = ("""{ "booked": { "eq": null } }""", row => row.Booked is null),
        ["date not exists"] = ("""{ "booked": { "exists": false } }""", row => !row.Has("booked")),

        ["guid eq"] = ($$"""{ "vehicleId": { "eq": "{{KpiCorpus.Vehicle(Org.A, 2)}}" } }""", row => row.VehicleId == KpiCorpus.Vehicle(Org.A, 2)),
        ["guid in"] = ($$"""{ "vehicleId": { "in": ["{{KpiCorpus.Vehicle(Org.A, 1)}}", "{{KpiCorpus.Vehicle(Org.A, 5)}}"] } }""",
            row => row.VehicleId == KpiCorpus.Vehicle(Org.A, 1) || row.VehicleId == KpiCorpus.Vehicle(Org.A, 5)),
        ["guid eq null"] = ("""{ "vehicleId": { "eq": null } }""", row => row.VehicleId is null),
        ["key in"] = ($$"""{ "id": { "in": ["{{KpiCorpus.A[3].Id}}", "{{KpiCorpus.A[40].Id}}", "{{KpiCorpus.B[3].Id}}"] } }""", row => row.N is 3 or 40),

        ["object member"] = ("""{ "route.from": { "eq": "Berlin" } }""", row => row.Route?.From == "Berlin"),
        ["object member long"] = ("""{ "route.stops": { "gte": 3 } }""", row => row.Route?.Stops >= 3),
        ["object member two levels down"] = ("""{ "route.geo.lat": { "gt": 48.3 } }""", row => row.Route?.Lat > 48.3m),
        ["object exists"] = ("""{ "route": { "exists": false } }""", row => !row.Has("route")),

        ["array of strings, some element"] = ("""{ "tags": { "eq": "cold" } }""", row => Any(row.Tags, tag => tag == "cold")),
        ["array of strings in"] = ("""{ "tags": { "in": ["express", "bulk"] } }""", row => Any(row.Tags, tag => tag is "express" or "bulk")),
        ["array exists"] = ("""{ "tags": { "exists": true } }""", row => row.Has("tags")),
        ["array of objects, some element"] = ("""{ "legs.km": { "gt": 60 } }""", row => Any(row.Legs, leg => leg.Km > 60)),
        ["array of objects, one element for all"] = ("""{ "legs": { "any": { "km": { "gt": 40 }, "note": { "eq": "leg-0" } } } }""",
            row => Any(row.Legs, leg => leg.Km > 40 && leg.Note == "leg-0")),

        ["unknown exists"] = ("""{ "raw": { "exists": true } }""", _ => true),

        ["and"] = ("""{ "closed": { "eq": true }, "trips": { "lt": 20 } }""", row => row.Closed == true && row.Trips < 20),
        ["or"] = ("""{ "or": [{ "name": { "eq": "route-b" } }, { "revenue": { "gt": 38 } }] }""", row => row.Name == "route-b" || row.Revenue > 38),
        ["not"] = ("""{ "not": { "trips": { "gte": 10 } } }""", row => !(row.Trips >= 10)),
    };

    public static TheoryData<string> ConditionNames => new(Conditions.Keys);

    [Theory]
    [MemberData(nameof(ConditionNames))]
    public async Task DY1_a_condition_on_every_kind_answers_the_rows_it_is_true_for(string name)
    {
        var (condition, keeps) = Conditions[name];
        var expected = KpiCorpus.Matching(Org.A, keeps);

        // A case that expects every row or none proves little; the few that do say so by their name.
        if (name is not ("long next to beyond a double" or "unknown exists"))
            expected.Should().NotBeEmpty($"'{name}' keeps rows of the corpus, or the case proves nothing").And.HaveCountLessThan(KpiCorpus.A.Count);

        (await fleet.Client().MatchIdsAsync(Kpi, condition)).Should().Equal(expected, name);
    }

    [Fact]
    public async Task DY1_a_condition_the_kind_does_not_take_is_refused_as_on_a_static_entity()
    {
        var client = fleet.Client();

        (await client.SendAsync(Kpi, """[{ "match": { "raw": { "eq": "x" } } }]""")).ShouldRefuse(Codes.NotFilterable, 400);
        (await client.SendAsync(Kpi, """[{ "match": { "route": { "eq": "Berlin" } } }]""")).ShouldRefuse(Codes.NotFilterable, 400);
        (await client.SendAsync(Kpi, """[{ "match": { "trips": { "eq": "many" } } }]""")).ShouldRefuse(Codes.InvalidOperand, 400);
        (await client.SendAsync(Kpi, """[{ "match": { "day": { "gte": "2026-02-15T00:00:00" } } }]""")).ShouldRefuse(Codes.InvalidOperand, 400);
        (await client.SendAsync(Kpi, """[{ "match": { "booked": { "eq": "2026-03-08T00:00:00Z" } } }]""")).ShouldRefuse(Codes.InvalidOperand, 400, "a day is no instant");
        (await client.SendAsync(Kpi, """[{ "match": { "booked": { "eq": "2026-02-30" } } }]""")).ShouldRefuse(Codes.InvalidOperand, 400, "no day of the calendar");
        (await client.SendAsync(Kpi, """[{ "match": { "booked_on": { "eq": "2026-03-08" } } }]""")).ShouldRefuse(Codes.UnknownPath, 400, "a storage name is no path");
        (await client.SendAsync(Kpi, """[{ "match": { "trip_count": { "eq": 1 } } }]""")).ShouldRefuse(Codes.UnknownPath, 400, "a storage name is no path");
        (await client.SendAsync(Kpi, """[{ "match": { "region": { "eq": "north" } } }]""")).ShouldRefuse(Codes.UnknownPath, 400, "the member is organisation B's");
    }

    [Fact]
    public async Task DY1_a_day_is_matched_sorted_grouped_and_answered_as_the_day_the_row_is_booked_on()
    {
        var client = fleet.Client();
        var booked = KpiCorpus.A.Where(row => row.Booked is not null).ToList();

        // The row: YYYY-MM-DD, in the order of the days, and the filter keeps exactly the days it names.
        var from = new DateOnly(2026, 3, 5);
        var to = new DateOnly(2026, 3, 12);
        var expected = KpiCorpus.Sorted(Org.A, (row => row.Booked, false))
            .Select(id => KpiCorpus.A.Single(row => row.Id == id))
            .Where(row => row.Booked >= from && row.Booked < to)
            .ToList();

        expected.Should().HaveCountGreaterThan(10);

        var walk = await client.WalkAsync(Kpi, """
            [{ "match": { "booked": { "gte": "2026-03-05", "lt": "2026-03-12" } } }, { "sort": [{ "booked": "asc" }] }, { "project": { "id": 1, "booked": 1 } }]
            """, limit: 5);

        walk.Ids.Should().Equal(expected.Select(row => row.Id));
        walk.Items.Select(item => item["booked"]!.GetValue<string>()).Should().Equal(expected.Select(row => KpiCorpus.Day(row.Booked!.Value)));
        walk.Pages.Should().BeGreaterThan(2, "the cursor carries a day");

        // A group: one row per day, and under null the rows that hold none.
        var days = KpiCorpus.A
            .GroupBy(row => row.Booked)
            .OrderBy(group => group.Key is null ? 0 : 1).ThenBy(group => group.Key)
            .Select(group => (Day: group.Key is { } day ? KpiCorpus.Day(day) : null, Rows: group.Count()))
            .ToList();

        days.Should().HaveCount(21, "twenty days and the rows without one");

        var grouped = await client.SendAsync(Kpi, """
            [{ "group": { "by": [{ "path": "booked", "as": "day" }], "fields": { "rows": { "count": true } } } }, { "sort": [{ "day": "asc" }] }]
            """);

        grouped.ShouldBeOk();
        grouped.Items.Select(item => (Day: item!["day"]?.GetValue<string>(), Rows: item["rows"]!.GetValue<int>())).Should().Equal(days);

        // The values of the path are days too.
        var values = await client.SendAsync(Kpi, """[{ "match": { "booked": { "neq": null } } }, { "values": { "path": "booked", "counts": true } }]""");

        values.ShouldBeOk();
        values.Items.Select(item => (item!["value"]!.GetValue<string>(), item["count"]!.GetValue<int>()))
            .Should().BeEquivalentTo(booked.GroupBy(row => row.Booked!.Value).Select(group => (KpiCorpus.Day(group.Key), group.Count())));
    }

    [Fact]
    public async Task DY1_a_day_stored_at_another_time_of_day_is_read_as_its_UTC_day_and_is_not_the_day_to_eq_in_or_a_group()
    {
        // What the host owes for a 'date' is midnight UTC. Three rows that break it, beside rows that keep it:
        // an afternoon of the 8th, the 8th's midnight in Berlin (23:00 UTC of the 7th), and the last millisecond of the 8th.
        var (organisation, collection, client) = await fleet.OrganisationAsync(rows: 30);
        var database = await fleet.Fleet.Fleet.DatabaseAsync(LabService.Conformance);

        BsonDocument Stray(int n, DateTime stored)
        {
            var document = KpiCorpus.Document(KpiCorpus.A[40 + n], organisation);

            document["booked_on"] = new BsonDateTime(stored);

            return document;
        }

        var afternoon = KpiCorpus.A[40].Id;
        var berlin = KpiCorpus.A[41].Id;
        var last = KpiCorpus.A[42].Id;

        await database.GetCollection<BsonDocument>(collection).InsertManyAsync(
        [
            Stray(0, new DateTime(2026, 3, 8, 15, 30, 0, DateTimeKind.Utc)),
            Stray(1, new DateTime(2026, 3, 7, 23, 0, 0, DateTimeKind.Utc)),
            Stray(2, new DateTime(2026, 3, 8, 23, 59, 59, 999, DateTimeKind.Utc)),
        ]);

        fleet.Source.Define(organisation, KpiCorpus.Types(KpiCorpus.KpiEntry()), new Dictionary<string, string> { [Kpi] = collection });

        var kept = KpiCorpus.A.Take(30).Where(row => row.Booked == EighthOfMarch).Select(row => row.Id).ToList();

        kept.Should().NotBeEmpty("rows stored at midnight are the 8th beside the strays");

        static IEnumerable<Guid> InIdOrder(IEnumerable<Guid> ids) => ids.OrderBy(id => id.Wire(), StringComparer.Ordinal);

        // The row answers the UTC day the stored instant falls on.
        var rows = await client.PullAsync(Kpi, """{ "booked": 1 }""", limit: 50);
        var days = rows.ToDictionary(row => row["id"]!.GetValue<string>(), row => row["booked"]?.GetValue<string>(), StringComparer.Ordinal);

        days[afternoon.Wire()].Should().Be("2026-03-08");
        days[berlin.Wire()].Should().Be("2026-03-07", "the host wrote a local midnight as its instant, and the engine has no zone for a day");
        days[last.Wire()].Should().Be("2026-03-08");

        // 'eq' and 'in' compare with midnight: no stray is the day its row says.
        (await client.MatchIdsAsync(Kpi, """{ "booked": { "eq": "2026-03-08" } }""")).Should().Equal(InIdOrder(kept));
        (await client.MatchIdsAsync(Kpi, """{ "booked": { "in": ["2026-03-07", "2026-03-08"] } }""")).Should().NotContain([afternoon, berlin, last]);
        (await client.MatchIdsAsync(Kpi, """{ "booked": { "neq": "2026-03-08" } }""")).Should().Contain([afternoon, berlin, last]);

        // A range is by the instant, so the half-open day finds what 'eq' does not.
        (await client.MatchIdsAsync(Kpi, """{ "booked": { "gte": "2026-03-08", "lt": "2026-03-09" } }""")).Should().Equal(InIdOrder(kept.Append(afternoon).Append(last)));
        (await client.MatchIdsAsync(Kpi, """{ "booked": { "gt": "2026-03-08" } }""")).Should().Contain([afternoon, last], "after midnight is after the day's operand");
        (await client.MatchIdsAsync(Kpi, """{ "booked": { "lte": "2026-03-08" } }""")).Should().Contain(berlin).And.NotContain([afternoon, last]);

        // A group keys by the instant and writes each key as its day: the 8th is three rows of the answer.
        var grouped = await client.SendAsync(Kpi, """
            [{ "match": { "booked": { "gte": "2026-03-07", "lt": "2026-03-09" } } },
             { "group": { "by": [{ "path": "booked", "as": "day" }], "fields": { "rows": { "count": true } } } },
             { "sort": [{ "day": "asc" }] }]
            """);

        var seventh = KpiCorpus.A.Take(30).Count(row => row.Booked == new DateOnly(2026, 3, 7));

        grouped.ShouldBeOk();
        grouped.Items.Select(item => (Day: item!["day"]!.GetValue<string>(), Rows: item["rows"]!.GetValue<int>())).Should().Equal(
            new[] { ("2026-03-07", seventh), ("2026-03-07", 1), ("2026-03-08", kept.Count), ("2026-03-08", 1), ("2026-03-08", 1) }.Where(key => key.Item2 > 0));

        // And so are the values of the path: the day is listed once for each instant the rows hold of it.
        var values = await client.SendAsync(Kpi, """
            [{ "match": { "booked": { "gte": "2026-03-08", "lt": "2026-03-09" } } }, { "values": { "path": "booked", "counts": true } }]
            """);

        values.ShouldBeOk();
        values.Items.Select(item => (item!["value"]!.GetValue<string>(), item["count"]!.GetValue<int>()))
            .Should().BeEquivalentTo(new[] { ("2026-03-08", kept.Count), ("2026-03-08", 1), ("2026-03-08", 1) });
    }

    // ── DY2: sorts and the cursor ───────────────────────────────────────────────────────────

    private static readonly Dictionary<string, (string Sort, (Func<KpiRow, IComparable?> Key, bool Descending)[] Keys)> Sorts = new(StringComparer.Ordinal)
    {
        ["none"] = ("[]", []),
        ["string asc"] = ("""[{ "name": "asc" }]""", [(row => row.Name, false)]),
        ["string desc"] = ("""[{ "name": "desc" }]""", [(row => row.Name, true)]),
        ["long desc"] = ("""[{ "trips": "desc" }]""", [(row => row.Trips, true)]),
        ["decimal asc"] = ("""[{ "revenue": "asc" }]""", [(row => row.Revenue, false)]),
        ["bool asc"] = ("""[{ "closed": "asc" }]""", [(row => row.Closed, false)]),
        ["dateTime desc"] = ("""[{ "day": "desc" }]""", [(row => row.Day, true)]),
        ["date asc"] = ("""[{ "booked": "asc" }]""", [(row => row.Booked, false)]),
        ["date desc, then long"] = ("""[{ "booked": "desc" }, { "trips": "asc" }]""", [(row => row.Booked, true), (row => row.Trips, false)]),
        ["guid asc"] = ("""[{ "vehicleId": "asc" }]""", [(row => row.VehicleId?.Wire(), false)]),
        ["object members"] = ("""[{ "route.from": "asc" }, { "route.stops": "desc" }]""", [(row => row.Route?.From, false), (row => row.Route?.Stops, true)]),
        ["two levels down"] = ("""[{ "route.geo.lat": "desc" }]""", [(row => row.Route?.Lat, true)]),
        ["key desc"] = ("""[{ "id": "desc" }]""", [(row => row.Id.Wire(), true)]),
    };

    public static TheoryData<string> SortNames => new(Sorts.Keys);

    [Theory]
    [MemberData(nameof(SortNames))]
    public async Task DY2_a_sort_on_every_sortable_kind_walks_every_row_once_in_its_order(string name)
    {
        var (sort, keys) = Sorts[name];
        var expected = KpiCorpus.Sorted(Org.A, keys);
        var stages = sort == "[]" ? """[{ "project": { "id": 1 } }]""" : $$"""[{ "sort": {{sort}} }, { "project": { "id": 1 } }]""";

        var walk = await fleet.Client().WalkAsync(Kpi, stages, limit: 7);

        walk.Ids.Should().Equal(expected, name);
        walk.Pages.Should().Be((int)Math.Ceiling(KpiCorpus.A.Count / 7.0), "57 rows in pages of seven");
    }

    [Fact]
    public async Task DY2_a_filtered_sorted_walk_and_its_count_agree_with_the_rows()
    {
        var expected = KpiCorpus.Sorted(Org.A, (row => row.Revenue, true)).Where(id => KpiCorpus.A.Single(row => row.Id == id).Closed == false).ToList();

        expected.Should().HaveCountGreaterThan(10);

        var client = fleet.Client();
        var stages = """[{ "match": { "closed": { "eq": false } } }, { "sort": [{ "revenue": "desc" }] }]""";

        (await client.WalkAsync(Kpi, stages, limit: 4)).Ids.Should().Equal(expected);

        var first = await client.SendAsync(Kpi, """[{ "match": { "closed": { "eq": false } } }, { "sort": [{ "revenue": "desc" }] }, { "page": { "limit": 4, "count": true } }]""");

        first.ShouldBeOk().ShouldHaveIds(expected.Take(4)).ShouldHaveTotal(expected.Count);
        (await client.MatchCountAsync(Kpi, """{ "closed": { "eq": false } }""")).Should().Be(expected.Count);
    }

    [Fact]
    public async Task DY2_a_sort_the_kind_does_not_take_is_refused_and_a_cursor_of_another_sort_too()
    {
        var client = fleet.Client();

        (await client.SendAsync(Kpi, """[{ "sort": [{ "raw": "asc" }] }]""")).ShouldRefuse(Codes.NotSortable, 400);
        (await client.SendAsync(Kpi, """[{ "sort": [{ "tags": "asc" }] }]""")).StatusCode.Should().Be(400);

        var byName = await client.SendAsync(Kpi, """[{ "sort": [{ "name": "asc" }] }, { "page": { "limit": 3 } }]""");
        var cursor = byName.ShouldBeOk().NextCursor!;

        (await client.SendAsync(Kpi, $$"""[{ "sort": [{ "trips": "asc" }] }, { "page": { "limit": 3, "cursor": "{{cursor}}" } }]""")).StatusCode.Should().Be(400, "a cursor belongs to the sort it was cut for");
    }

    // ── DY3: rows ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task DY3_a_row_kept_whole_holds_every_member_in_wire_terms_digit_for_digit()
    {
        var rows = await fleet.Client().PullAsync(Kpi, limit: 20);

        rows.Should().HaveCount(KpiCorpus.A.Count);

        foreach (var (row, expected) in rows.Zip(KpiCorpus.A.OrderBy(row => row.Id.Wire(), StringComparer.Ordinal)))
            KpiCorpus.Canonical(row).Should().Be(KpiCorpus.Canonical(KpiCorpus.Wire(expected)), $"row {expected.N}");

        // What the generic comparison would hide if both sides were wrong the same way.
        var beyond = rows.Single(row => row["id"]!.GetValue<string>() == KpiCorpus.A[1].Id.Wire());

        beyond["trips"]!.ToJsonString().Should().Be("9007199254740993");
        beyond["revenue"]!.ToJsonString().Should().Be("13.25");
        beyond["day"]!.GetValue<string>().Should().Be("2026-01-18T06:00:00Z");
        beyond["booked"]!.GetValue<string>().Should().Be("2026-03-08", "a day is written as a day, with no time and no zone");
        beyond["route"]!["from"]!.GetValue<string>().Should().Be("Hamburg", "the member is stored as 'origin'");
        beyond.ContainsKey("trip_count").Should().BeFalse("a row speaks wire names");
        beyond.ContainsKey("org").Should().BeFalse();
    }

    [Fact]
    public async Task DY3_a_projection_keeps_the_paths_it_names()
    {
        var rows = await fleet.Client().PullAsync(Kpi, """{ "name": 1, "trips": 1, "route.from": 1, "route.geo.lat": 1, "tags": 1, "legs.km": 1 }""", limit: 30);

        rows.Should().HaveCount(KpiCorpus.A.Count);

        foreach (var (row, source) in rows.Zip(KpiCorpus.A.OrderBy(row => row.Id.Wire(), StringComparer.Ordinal)))
        {
            var whole = KpiCorpus.Wire(source);
            var expected = new JsonObject { ["id"] = source.Id.Wire() };

            foreach (var member in new[] { "name", "trips", "tags" })
                if (whole.ContainsKey(member))
                    expected[member] = whole[member]?.DeepClone();

            if (source.Route is { } route)
                expected["route"] = new JsonObject { ["from"] = route.From, ["geo"] = new JsonObject { ["lat"] = JsonNode.Parse(KpiCorpus.Digits(route.Lat)) } };

            if (source.Legs is { } legs)
                expected["legs"] = new JsonArray(legs.Select(leg => (JsonNode?)new JsonObject { ["km"] = JsonNode.Parse(KpiCorpus.Digits(leg.Km)) }).ToArray());

            KpiCorpus.Canonical(row).Should().Be(KpiCorpus.Canonical(expected), $"row {source.N}");
        }
    }

    // ── DY4: group and unwind ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task DY4_a_group_over_a_dynamic_entity_counts_and_sums_its_rows()
    {
        var expected = KpiCorpus.A
            .GroupBy(row => row.Route?.From)
            .OrderBy(group => group.Key is null ? 0 : 1).ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => (From: group.Key, Rows: group.Count(), Revenue: group.Sum(row => row.Revenue ?? 0)))
            .ToList();

        var answer = await fleet.Client().SendAsync(Kpi, """
            [{ "group": { "by": [{ "path": "route.from", "as": "from" }], "fields": { "rows": { "count": true }, "revenue": { "sum": "revenue" } } } },
             { "sort": [{ "from": "asc" }] }]
            """);

        answer.ShouldBeOk();
        answer.Items.Select(item => (
                From: item!["from"]?.GetValue<string>(),
                Rows: item["rows"]!.GetValue<int>(),
                Revenue: decimal.Parse(item["revenue"]!.ToJsonString(), CultureInfo.InvariantCulture)))
            .Should().Equal(expected);
    }

    [Fact]
    public async Task DY4_an_unwind_of_an_array_of_objects_answers_one_row_per_element()
    {
        var expected = KpiCorpus.A
            .OrderBy(row => row.Id.Wire(), StringComparer.Ordinal)
            .SelectMany(row => (row.Legs ?? []).Where(leg => leg.Km > 30).Select(leg => (Id: row.Id.Wire(), Km: KpiCorpus.Digits(leg.Km), leg.Note)))
            .ToList();

        expected.Should().HaveCountGreaterThan(10);

        var walk = await fleet.Client().WalkAsync(Kpi, """
            [{ "unwind": { "path": "legs", "as": "leg" } }, { "match": { "leg.km": { "gt": 30 } } }, { "project": { "id": 1, "leg.km": 1, "leg.note": 1 } }]
            """, limit: 9);

        walk.Items.Select(item => (Id: item["id"]!.GetValue<string>(), Km: item["leg"]!["km"]!.ToJsonString(), Note: item["leg"]!["note"]!.GetValue<string>()))
            .Should().Equal(expected);
    }

    [Fact]
    public async Task DY4_the_values_of_a_path_are_the_ones_the_rows_hold_each_with_its_rows()
    {
        // A scalar under a collection that is not unwound: one count per element that holds the value, and
        // under null, once each, the rows without the collection; a row whose collection is empty is under no value.
        var expected = KpiCorpus.A
            .SelectMany(row => row.Legs ?? [])
            .GroupBy(leg => leg.Note, StringComparer.Ordinal)
            .Select(group => ((string?)group.Key, group.Count()))
            .Append((null, KpiCorpus.A.Count(row => row.Legs is null)))
            .OrderByDescending(value => value.Item2)
            .ToList();

        expected.Select(value => value.Item2).Should().OnlyHaveUniqueItems("the order of the list is by count").And.NotContain(0);

        var answer = await fleet.Client().SendAsync(Kpi, """[{ "values": { "path": "legs.note", "counts": true } }]""");

        answer.ShouldBeOk();
        answer.Items.Select(item => (item!["value"]?.GetValue<string>(), item["count"]!.GetValue<int>())).Should().Equal(expected);

        var cities = await fleet.Client().SendAsync(Kpi, """[{ "match": { "closed": { "eq": true } } }, { "values": { "path": "route.from", "search": "h" } }]""");

        cities.ShouldBeOk().Strings("value").Should().Equal(
            KpiCorpus.A.Where(row => row.Closed == true && row.Route?.From.StartsWith('H') == true).Select(row => row.Route!.From).Distinct());
    }

    // ── DY5: explain ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task DY5_explain_writes_the_type_of_a_dynamic_entity_and_names_the_revision_of_the_organisations_entities()
    {
        var answer = await fleet.Client().ExplainAsync($$"""
            { "query": { "entityType": "{{Kpi}}", "pipeline": [{ "match": { "route.from": { "eq": "Berlin" } } }, { "sort": [{ "day": "desc" }] }] }, "include": ["shape", "types"], "shape": { "depth": 3 } }
            """);

        answer.StatusCode.Should().Be(200, answer.ToString());
        answer.Body!["valid"]!.GetValue<bool>().Should().BeTrue(answer.ToString());

        var revision = answer.Body["revision"]!["entities"]!["conformance"]!.GetValue<string>();

        revision.Should().StartWith("sha256:").And.HaveLength("sha256:".Length + 64);

        var type = answer.Body["types"]!["t:conformance.ds_kpi"]!.AsObject();

        type["entity"]!.GetValue<string>().Should().Be(Kpi);
        type["service"]!.GetValue<string>().Should().Be("conformance");
        type["entitiesRevision"]!.GetValue<string>().Should().Be(revision);
        type.ContainsKey("schemaRevision").Should().BeFalse();

        var members = type["members"]!.AsArray().ToDictionary(row => row![0]!.GetValue<string>(), row => row![1]!.GetValue<string>(), StringComparer.Ordinal);

        members.Should().Contain(
        [
            new("id", "guid"), new("organizationId", "guid"), new("name", "string"), new("trips", "long"), new("revenue", "decimal"),
            new("closed", "bool"), new("day", "dateTime"), new("booked", "date"), new("vehicleId", "guid"), new("route.from", "string"), new("route.stops", "long"),
            new("route.geo.lat", "decimal"), new("legs.km", "decimal"), new("legs.note", "string"),
        ]);
        members.Keys.Should().Contain(["tags", "raw", "route", "legs"]).And.NotContain(["region", "trip_count"]);

        // The same organisation, a static entity: the revision of its dynamic entities is the same one.
        var beside = await fleet.Client().ExplainAsync($$"""{ "entityType": "{{Corpus.Conformance}}", "pipeline": [] }""");

        beside.Body!["revision"]!["entities"]!["conformance"]!.GetValue<string>().Should().Be(revision);

        // Another organisation's set is another revision, and an organisation without one names none.
        var other = await fleet.Client(Org.B).ExplainAsync($$"""{ "entityType": "{{Kpi}}", "pipeline": [] }""");

        other.Body!["revision"]!["entities"]!["conformance"]!.GetValue<string>().Should().StartWith("sha256:").And.NotBe(revision);

        var none = await fleet.Client().As(Org.C).ExplainAsync($$"""{ "entityType": "{{Corpus.Conformance}}", "pipeline": [] }""");

        none.Body!["valid"]!.GetValue<bool>().Should().BeTrue(none.ToString());
        none.Body["revision"]!.AsObject().ContainsKey("entities").Should().BeFalse();
    }

    [Fact]
    public async Task DY5_explain_says_what_a_request_on_a_dynamic_entity_gets_wrong()
    {
        var answer = await fleet.Client().ExplainAsync($$"""{ "entityType": "{{Kpi}}", "pipeline": [{ "match": { "region": { "eq": "north" } } }] }""");

        answer.Body!["valid"]!.GetValue<bool>().Should().BeFalse();
        answer.ErrorCodes.Should().Contain(Codes.UnknownPath);
    }

    // ── DY6: batch ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task DY6_a_batch_answers_dynamic_and_static_entities_side_by_side()
    {
        var weekly = KpiCorpus.WeeklyA.Where(row => row.Trips >= 3).Select(row => row.Id).Order().ToList();
        var statics = Corpus.AllIds(Corpus.Conformance);

        weekly.Should().NotBeEmpty();

        var answer = await fleet.Client().BatchAsync(
        [
            Json.Request(Kpi, """[{ "match": { "closed": { "eq": true } } }, { "project": { "id": 1 } }, { "page": { "limit": 100, "count": true } }]"""),
            Json.Request(KpiCorpus.Weekly, """[{ "match": { "trips": { "gte": 3 } } }, { "page": { "limit": 100 } }]"""),
            Json.Request(Corpus.Conformance, """[{ "project": { "id": 1 } }, { "page": { "limit": 500 } }]"""),
            Json.Request("conformance.ds_kpi_monthly", "[]"),
        ]);

        answer.StatusCode.Should().Be(200, answer.ToString());

        var results = answer.Results;
        var closed = KpiCorpus.Matching(Org.A, row => row.Closed == true);

        results[0].ShouldBeOk().ShouldHaveIds(closed).ShouldHaveTotal(closed.Count);
        results[1].ShouldBeOk().ShouldHaveIdsInAnyOrder(weekly);
        results[2].ShouldBeOk().ShouldHaveIds(statics);
        results[3].ShouldRefuse(Codes.UnknownEntity);
    }

    // ── DY7: two organisations ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task DY7_each_organisation_answers_exactly_its_own_rows_of_the_collection_they_share()
    {
        foreach (var org in new[] { Org.A, Org.B })
        {
            var walk = await fleet.Client(org).WalkAsync(Kpi, """[{ "project": { "id": 1, "organizationId": 1 } }]""", limit: 10);

            walk.Ids.Should().Equal(KpiCorpus.Matching(org, _ => true), $"organisation {org}");
            walk.Items.Should().OnlyContain(item => item["organizationId"]!.GetValue<string>() == org.Id().Wire());
            (await fleet.Client(org).MatchCountAsync(Kpi, """{ "id": { "neq": null } }""")).Should().Be(KpiCorpus.Rows(org).Count);
        }

        // By its id, singly or in a list, a row of the other organisation is not there.
        var foreign = KpiCorpus.B.Select(row => row.Id).ToList();

        (await fleet.Client().MatchIdsAsync(Kpi, $$"""{ "id": { "eq": "{{foreign[0]}}" } }""")).Should().BeEmpty();
        (await fleet.Client().MatchIdsAsync(Kpi, $$"""{ "id": { "in": {{Json.Ids(foreign)}} } }""")).Should().BeEmpty();
        (await fleet.Client().MatchIdsAsync(Kpi, $$"""{ "organizationId": { "eq": "{{Org.B.Id()}}" } }""")).Should().BeEmpty();
    }

    [Fact]
    public async Task DY7_one_id_is_each_organisations_own_entity()
    {
        var north = KpiCorpus.Matching(Org.B, row => row.Region == "north");

        north.Should().NotBeEmpty();

        // B defines a member A does not have.
        (await fleet.Client(Org.B).MatchIdsAsync(Kpi, """{ "region": { "eq": "north" } }""")).Should().Equal(north);
        (await fleet.Client().SendAsync(Kpi, """[{ "match": { "region": { "eq": "north" } } }]""")).ShouldRefuse(Codes.UnknownPath, 400);

        // A defines an entity B does not have.
        (await fleet.Client().SendAsync(KpiCorpus.Weekly, "[]")).ShouldBeOk().Items.Should().HaveCount(KpiCorpus.WeeklyA.Count);
        (await fleet.Client(Org.B).SendAsync(KpiCorpus.Weekly, "[]")).ShouldRefuse(Codes.UnknownEntity, 400);

        // An organisation that defines nothing has the host's own entities and no other.
        var nobody = fleet.Client().As(Org.C);

        (await nobody.SendAsync(Kpi, "[]")).ShouldRefuse(Codes.UnknownEntity, 400);
        (await nobody.SendAsync(Corpus.Conformance, """[{ "page": { "limit": 1 } }]""")).ShouldBeOk();
        fleet.Source.ReadsOf(Org.C.Id()).Should().Be(0, "an organisation without a cache key has no set to read");
    }

    [Fact]
    public async Task DY7_the_hosts_own_entities_answer_as_they_do_on_a_host_without_dynamic_entities()
    {
        foreach (var org in new[] { Org.A, Org.B })
        {
            var here = await fleet.Client(org).PullAsync(Corpus.Conformance, limit: 200);
            var there = await (await Lab.ClientAsync(LabService.Conformance, org)).PullAsync(Corpus.Conformance, limit: 200);

            here.Select(KpiCorpus.Canonical).Should().Equal(there.Select(KpiCorpus.Canonical), $"organisation {org}");
        }
    }

    // ── DY8: a set changes while the host runs ──────────────────────────────────────────────

    [Fact]
    public async Task DY8_a_set_that_changes_is_what_the_next_request_binds_against()
    {
        var (organisation, collection, client) = await fleet.OrganisationAsync(rows: 12);
        var storage = new Dictionary<string, string> { [Kpi] = collection };
        var all = KpiCorpus.A.Take(12).OrderBy(row => row.Id.Wire(), StringComparer.Ordinal).Select(row => row.Id).ToList();

        (await client.SendAsync(Kpi, "[]")).ShouldRefuse(Codes.UnknownEntity, 400, "nothing is defined yet");

        // Defined: it answers.
        fleet.Source.Define(organisation, KpiCorpus.Types(KpiCorpus.KpiEntry()), storage);

        var first = await client.SendAsync(Kpi, """[{ "project": { "id": 1 } }, { "page": { "limit": 5 } }]""");

        first.ShouldBeOk().ShouldHaveIds(all.Take(5));
        (await client.SendAsync(Kpi, """[{ "match": { "note": { "eq": "late" } } }]""")).ShouldRefuse(Codes.UnknownPath, 400);

        fleet.Source.ReadsOf(organisation).Should().Be(1, "one read serves every request of a host under one cache key");

        // Explain is answered by a host of its own in this fleet, which reads the set for itself.
        var before = (await client.ExplainAsync($$"""{ "entityType": "{{Kpi}}", "pipeline": [] }""")).Body!["revision"]!["entities"]!["conformance"]!.GetValue<string>();

        // A member is added: the next request has it, and a walk that began before goes on.
        fleet.Source.Define(organisation, KpiCorpus.Types(KpiCorpus.KpiEntry("""{ "name": "note", "storageName": "note", "kind": "string", "nullable": true }""")), storage);

        (await client.MatchIdsAsync(Kpi, """{ "note": { "eq": null } }""")).Should().Equal(all, "no row holds the new member yet");

        var second = await client.SendAsync(Kpi, $$"""[{ "project": { "id": 1 } }, { "page": { "limit": 5, "cursor": "{{first.NextCursor}}" } }]""");

        second.ShouldBeOk("a member that was added leaves a cursor of the entity valid").ShouldHaveIds(all.Skip(5).Take(5));

        var after = (await client.ExplainAsync($$"""{ "entityType": "{{Kpi}}", "pipeline": [] }""")).Body!["revision"]!["entities"]!["conformance"]!.GetValue<string>();

        after.Should().NotBe(before, "the revision is of what the organisation's entities are");

        // The entity moves to another collection: the next request reads there.
        fleet.Source.Define(organisation, KpiCorpus.Types(KpiCorpus.KpiEntry()), new Dictionary<string, string> { [Kpi] = collection + "_empty" });

        (await client.SendAsync(Kpi, "[]")).ShouldBeOk().Items.Should().BeEmpty();

        var moved = (await client.ExplainAsync($$"""{ "entityType": "{{Kpi}}", "pipeline": [] }""")).Body!["revision"]!["entities"]!["conformance"]!.GetValue<string>();

        moved.Should().Be(before, "where rows are stored is no part of what a reader is told");

        // Taken away: it is unknown again, and so says explain.
        fleet.Source.Remove(organisation);

        (await client.SendAsync(Kpi, "[]")).ShouldRefuse(Codes.UnknownEntity, 400);
        (await client.ExplainAsync($$"""{ "entityType": "{{Kpi}}", "pipeline": [] }""")).ErrorCodes.Should().Contain(Codes.UnknownEntity);
    }

    [Fact]
    public async Task DY8_requests_that_arrive_together_read_a_set_once()
    {
        var (organisation, collection, client) = await fleet.OrganisationAsync(rows: 6);

        // The host is up before the burst, so the burst measures the set and not the host's start.
        (await client.SendAsync(Corpus.Conformance, """[{ "page": { "limit": 1 } }]""")).ShouldBeOk();
        fleet.Source.Define(organisation, KpiCorpus.Types(KpiCorpus.KpiEntry()), new Dictionary<string, string> { [Kpi] = collection });

        var answers = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => client.SendAsync(Kpi, """[{ "page": { "limit": 2 } }]""")));

        answers.Should().OnlyContain(answer => answer.IsPage && answer.Items.Count == 2);
        fleet.Source.ReadsOf(organisation).Should().Be(1);
    }

    // ── DY9: what the engine does not accept ────────────────────────────────────────────────

    [Fact]
    public async Task DY9_an_entry_the_engine_does_not_accept_is_left_out_and_logged_and_the_rest_answers()
    {
        var (organisation, collection, client) = await fleet.OrganisationAsync(rows: 6);

        const string Scope = """{ "name": "organizationId", "storageName": "org", "kind": "guid", "nullable": false }""";
        const string Key = """{ "name": "id", "storageName": "_id", "kind": "guid", "nullable": false }""";

        static string Entry(string id, string properties) => $$"""  "{{id}}": { "entity": true, "properties": [{{properties}}] }""";

        var types = KpiCorpus.Types(
            KpiCorpus.KpiEntry(),
            Entry("conformance.ds_no_scope", Key),
            Entry("conformance.ds_text_key", $$"""{ "name": "id", "storageName": "_id", "kind": "string", "nullable": false }, {{Scope}}"""),
            Entry("conformance.ds_double_kind", $$"""{{Key}}, {{Scope}}, { "name": "ratio", "storageName": "ratio", "kind": "double", "nullable": true }"""),
            Entry("conformance.ds_no_storage", $"{Key}, {Scope}"),
            Entry("fleet.vehicle_kpi", $"{Key}, {Scope}"),
            Entry("conformance.kpi_plain", $"{Key}, {Scope}"),
            Entry("conformance.entity", $"{Key}, {Scope}"));

        var refused = new[] { "conformance.ds_no_scope", "conformance.ds_text_key", "conformance.ds_double_kind", "conformance.ds_no_storage", "fleet.vehicle_kpi", "conformance.kpi_plain" };
        var storage = refused.Where(id => id != "conformance.ds_no_storage").Append(Kpi).Append("conformance.entity").ToDictionary(id => id, _ => collection, StringComparer.Ordinal);

        fleet.Source.Define(organisation, types, storage);

        // The accepted entity answers.
        (await client.SendAsync(Kpi, "[]")).ShouldBeOk().Items.Should().HaveCount(6);

        // What was left out is not there.
        foreach (var id in refused)
            (await client.SendAsync(id, "[]")).ShouldRefuse(Codes.UnknownEntity, 400, id);

        // An id the host's own model has is no dynamic id (it has no prefix) and stays the host's entity: it reads its own
        // collection, where the new organisation has no row.
        (await client.SendAsync(Corpus.Conformance, "[]")).ShouldBeOk().Items.Should().BeEmpty("the collection the set named for the host's id is never read");

        // And the host says once what it left out and why.
        var host = await client.HostAsync();
        var lines = host.Logs.Entries
            .Where(entry => entry.Category == typeof(DynamicEntityModels).FullName && entry.Level == LogLevel.Warning && entry.Message.Contains(organisation.ToString(), StringComparison.Ordinal))
            .Select(entry => entry.Message)
            .ToList();

        lines.Should().Contain(line => line.Contains("1 accepted", StringComparison.Ordinal) && line.Contains("7 findings", StringComparison.Ordinal));

        foreach (var (code, target) in new[]
        {
            (BuildCodes.DynamicEntityScopeInvalid, "conformance.ds_no_scope"),
            (BuildCodes.DynamicEntityKeyInvalid, "conformance.ds_text_key"),
            (BuildCodes.DynamicKindUnsupported, "conformance.ds_double_kind#ratio"),
            (BuildCodes.DynamicEntityStorageMissing, "conformance.ds_no_storage"),
            (BuildCodes.DynamicIdInvalid, "fleet.vehicle_kpi"),
            (BuildCodes.DynamicEntityPrefixMissing, "conformance.kpi_plain"),
            (BuildCodes.DynamicEntityPrefixMissing, "conformance.entity"),
        })
            lines.Should().ContainSingle(line => line.Contains($"{code} {target}", StringComparison.Ordinal), $"{code} for {target}");
    }

    [Fact]
    public async Task DY9_a_set_that_is_no_object_leaves_the_organisation_with_the_hosts_own_entities()
    {
        var (organisation, collection, client) = await fleet.OrganisationAsync(rows: 2);

        fleet.Source.Define(organisation, """[ "conformance.ds_kpi" ]""", new Dictionary<string, string> { [Kpi] = collection });

        (await client.SendAsync(Kpi, "[]")).ShouldRefuse(Codes.UnknownEntity, 400);
        (await client.SendAsync(Corpus.Conformance, "[]")).ShouldBeOk();
    }

    [Fact]
    public async Task DY9_an_entity_named_without_the_hosts_prefix_is_left_out_and_the_same_entry_under_the_prefix_answers()
    {
        var (organisation, collection, client) = await fleet.OrganisationAsync(rows: 9);
        var all = KpiCorpus.A.Take(9).OrderBy(row => row.Id.Wire(), StringComparer.Ordinal).Select(row => row.Id).ToList();

        // The designed entry three times: under the prefix, without it, and with the prefix further in. A name of the
        // prefix and sixty-four characters beside them: the longest key a host of this design names an entity by.
        var longest = "conformance.ds_" + string.Concat(Enumerable.Repeat("trip_cost_per_km", 4));
        var entry = KpiCorpus.KpiEntry();
        var ids = new[] { Kpi, "conformance.kpi", "conformance.kpi_ds_daily", longest };

        longest.Should().HaveLength("conformance.ds_".Length + 64);

        fleet.Source.Define(
            organisation,
            KpiCorpus.Types([.. ids.Select(id => entry.Replace($"\"{Kpi}\"", $"\"{id}\"", StringComparison.Ordinal))]),
            ids.ToDictionary(id => id, _ => collection, StringComparer.Ordinal));

        // The prefixed entries are bound and queried as a dynamic entity was before there was a prefix.
        foreach (var id in new[] { Kpi, longest })
        {
            (await client.MatchIdsAsync(id, """{ "id": { "neq": null } }""")).Should().Equal(all, id);
            (await client.WalkAsync(id, """[{ "sort": [{ "trips": "desc" }] }, { "project": { "id": 1 } }]""", limit: 4)).Ids.Should().HaveCount(9, id);

            var explained = await client.ExplainAsync($$"""{ "query": { "entityType": "{{id}}", "pipeline": [{ "match": { "closed": { "eq": true } } }] }, "include": ["types"] }""");

            explained.Body!["valid"]!.GetValue<bool>().Should().BeTrue(explained.ToString());
            explained.Body["types"]![$"t:{id}"]!["entity"]!.GetValue<string>().Should().Be(id);
        }

        // The ones without it are no entities of the organisation, in a query, in a batch and in explain.
        foreach (var id in new[] { "conformance.kpi", "conformance.kpi_ds_daily" })
        {
            (await client.SendAsync(id, "[]")).ShouldRefuse(Codes.UnknownEntity, 400, id);
            (await client.ExplainAsync($$"""{ "entityType": "{{id}}", "pipeline": [] }""")).ErrorCodes.Should().Contain(Codes.UnknownEntity, id);
        }

        var batch = await client.BatchAsync([Json.Request(Kpi, """[{ "page": { "limit": 2 } }]"""), Json.Request("conformance.kpi", "[]"), Json.Request(Corpus.Conformance, """[{ "page": { "limit": 1 } }]""")]);

        batch.Results[0].ShouldBeOk().Items.Should().HaveCount(2);
        batch.Results[1].ShouldRefuse(Codes.UnknownEntity);
        batch.Results[2].ShouldBeOk();

        var host = await client.HostAsync();
        var lines = host.Logs.Entries
            .Where(line => line.Category == typeof(DynamicEntityModels).FullName && line.Level == LogLevel.Warning && line.Message.Contains(organisation.ToString(), StringComparison.Ordinal))
            .Select(line => line.Message)
            .ToList();

        lines.Should().Contain(line => line.Contains("2 accepted", StringComparison.Ordinal) && line.Contains("2 findings", StringComparison.Ordinal));
        lines.Should().ContainSingle(line => line.Contains($"{BuildCodes.DynamicEntityPrefixMissing} conformance.kpi:", StringComparison.Ordinal));
        lines.Should().ContainSingle(line => line.Contains($"{BuildCodes.DynamicEntityPrefixMissing} conformance.kpi_ds_daily:", StringComparison.Ordinal));
        lines.Should().OnlyContain(line => !line.Contains(BuildCodes.DynamicEntityPrefixMissing, StringComparison.Ordinal) || line.Contains("'conformance.ds_<name>'", StringComparison.Ordinal));
    }

    // ── DY10: no joins in this version ──────────────────────────────────────────────────────

    [Fact]
    public async Task DY10_a_dynamic_entity_declares_no_reference_so_no_join_reaches_or_leaves_it()
    {
        var client = fleet.Client();

        (await client.SendAsync(Kpi, $$"""[{ "lookup": { "from": "{{KpiCorpus.Weekly}}", "path": "kpiId", "as": "weeks" } }]"""))
            .ShouldRefuse(Codes.LookupNotDeclared, 400);
        (await client.SendAsync(Corpus.Conformance, $$"""[{ "lookup": { "from": "{{Kpi}}", "path": "vehicleId", "as": "kpis" } }]"""))
            .ShouldRefuse(Codes.LookupNotDeclared, 400);
        (await client.SendAsync(KpiCorpus.Weekly, """[{ "resolve": { "path": "kpiId", "as": "day" } }]"""))
            .ShouldRefuse(Codes.ResolveNotDeclared, 400);
    }

    // ── DY11: contract 1 ────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(1, false)]
    [InlineData(null, false)]
    [InlineData(1, true)]
    [InlineData(null, true)]
    public async Task DY11_a_contract_1_request_does_not_see_a_dynamic_entity(int? contract, bool legacyPipeline)
    {
        // LEGACY(compat.v1): the fleet's hosts answer contract 1 by the rewrite first; the variant answers it as a host that sets nothing does.
        var client = legacyPipeline
            ? fleet.Fleet.Variant(LabService.Conformance, "legacy", new Dictionary<string, string?> { ["OxQL:Compat:Legacy:Always"] = "true" }, contract: contract)
            : fleet.Client(contract: contract);

        var dynamic = await client.SendAsync(Kpi, """[{ "page": { "limit": 5 } }]""");

        dynamic.StatusCode.Should().Be(400, dynamic.ToString());
        dynamic.IsPage.Should().BeFalse();

        // The host's own entity answers under the same contract, and contract 2 beside it sees the dynamic one.
        (await client.SendAsync(Corpus.Conformance, """[{ "page": { "limit": 5 } }]""")).StatusCode.Should().Be(200);
        (await client.Contract(2).SendAsync(Kpi, """[{ "page": { "limit": 5 } }]""")).ShouldBeOk();
    }
}
