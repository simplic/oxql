using System.Globalization;
using System.Text.Json.Nodes;
using MongoDB.Bson;
using OxQL.IntegrationTests.Fixtures;

namespace OxQL.IntegrationTests.Suites.Dynamic;

/// <summary>One leg of a row's route.</summary>
public sealed record KpiLeg(decimal Km, string Note);

/// <summary>The route of a row.</summary>
public sealed record KpiRoute(string From, long Stops, decimal Lat, decimal Lon);

/// <summary>
/// One designed row of the dynamic entity <c>conformance.ds_kpi</c>. A value that is <c>null</c> is
/// stored as <c>null</c> unless <see cref="Absent"/> names its member, in which case the document
/// does not hold it: the operators tell the two apart only by <c>exists</c>.
/// </summary>
public sealed record KpiRow(
    Org Org,
    int N,
    Guid Id,
    string? Name,
    long? Trips,
    decimal? Revenue,
    bool? Closed,
    DateTime Day,
    DateOnly? Booked,
    Guid? VehicleId,
    KpiRoute? Route,
    IReadOnlyList<string>? Tags,
    IReadOnlyList<KpiLeg>? Legs,
    BsonValue Raw,
    string? Region,
    IReadOnlySet<string> Absent)
{
    /// <summary>Whether the document holds the member, a stored <c>null</c> included.</summary>
    public bool Has(string member) => !Absent.Contains(member);
}

/// <summary>
/// The rows of the dynamic entities, the definitions the two organisations give for them, and the
/// oracle: what every case expects is computed here, from the rows, before the request is sent.
/// Organisation B's rows mirror A's on every member a case filters by and lie in the same
/// collection, so a scope that does not fire shows as extra rows.
/// </summary>
public static class KpiCorpus
{
    public const string Kpi = "conformance.ds_kpi";

    public const string Weekly = "conformance.ds_kpi_weekly";

    public const string KpiCollection = "dyn_kpi";

    public const string WeeklyCollection = "dyn_kpi_weekly";

    /// <summary>The id space of the rows and the one of the vehicles their <c>vehicleId</c> names (none of the corpus's).</summary>
    private const string RowSpace = "d0000001";
    private const string VehicleSpace = "d0000002";
    private const string WeeklySpace = "d0000003";

    /// <summary>A whole number no IEEE double holds: the wire carries every digit of a long.</summary>
    public const long BeyondDouble = 9007199254740993;

    /// <summary>The first of the twenty days a row is booked on; several rows share each.</summary>
    public static readonly DateOnly FirstBooking = new(2026, 3, 1);

    private static readonly string[] Cities = ["Berlin", "Hamburg", "Kassel", "Ulm"];
    private static readonly string[] TagPool = ["cold", "express", "bulk"];
    private static readonly string[] Regions = ["north", "south", "west"];

    public static readonly IReadOnlyList<KpiRow> A = Enumerable.Range(0, 57).Select(n => Make(Org.A, n)).ToList();

    public static readonly IReadOnlyList<KpiRow> B = Enumerable.Range(0, 23).Select(n => Make(Org.B, n)).ToList();

    /// <summary>The weekly rows of organisation A: the week and how many trips it had.</summary>
    public static readonly IReadOnlyList<(Guid Id, long Week, long Trips)> WeeklyA =
        Enumerable.Range(1, 9).Select(week => (Ids.Of(WeeklySpace, Org.A, week), (long)week, (long)(week * 11 % 7))).ToList();

    public static IReadOnlyList<KpiRow> Rows(Org org) => org == Org.A ? A : B;

    public static Guid Vehicle(Org org, int n) => Ids.Of(VehicleSpace, org, n);

    private static KpiRow Make(Org org, int n)
    {
        var absent = new HashSet<string>(StringComparer.Ordinal);

        void Leave(bool condition, string member)
        {
            if (condition)
                absent.Add(member);
        }

        Leave(n % 11 == 0, "name");
        Leave(n % 8 == 3, "revenue");
        Leave(n % 5 == 4, "closed");
        Leave(n % 10 == 7, "route");
        Leave(n % 6 == 5, "tags");
        Leave(n % 7 == 6, "legs");
        Leave(n % 13 == 12, "booked");
        Leave(org != Org.B, "region");

        return new KpiRow(
            org,
            n,
            Ids.Of(RowSpace, org, n + 1),
            Name: n % 11 is 0 or 5 ? null : $"route-{(char)('a' + n % 7)}",
            Trips: n % 9 == 4 ? null : n == 1 ? BeyondDouble : n * 37 % 50,
            Revenue: n % 8 == 3 ? null : n * 13 % 40 + n % 4 * 0.25m,
            Closed: n % 5 == 4 ? null : n % 2 == 0,
            Day: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(n * 17 % 90).AddHours(n % 3 * 6),
            Booked: n % 13 is 12 or 6 ? null : FirstBooking.AddDays(n * 7 % 20),
            VehicleId: n % 4 == 3 ? null : Vehicle(org, n % 6 + 1),
            Route: n % 10 == 7 ? null : new KpiRoute(Cities[n % 4], n % 5, 48 + n * 0.01m, 11.5m),
            Tags: n % 6 == 5 ? null : n % 6 == 4 ? [] : TagPool.Where((_, bit) => ((n % 7 + 1) & (1 << bit)) != 0).ToList(),
            Legs: n % 7 == 6 ? null : Enumerable.Range(0, n % 3).Select(leg => new KpiLeg(10.5m * (leg + 1) + n, $"leg-{leg}")).ToList(),
            Raw: (n % 3) switch { 0 => "x", 1 => n, _ => new BsonDocument("a", 1) },
            Region: org == Org.B ? Regions[n % 3] : null,
            absent);
    }

    // ── the definitions ─────────────────────────────────────────────────────────────────────

    private const string KpiMembers = """
              { "name": "id", "storageName": "_id", "kind": "guid", "nullable": false },
              { "name": "organizationId", "storageName": "org", "kind": "guid", "nullable": false },
              { "name": "name", "storageName": "name", "kind": "string", "nullable": true, "displayName": "Name" },
              { "name": "trips", "storageName": "trip_count", "kind": "long", "nullable": true },
              { "name": "revenue", "storageName": "revenue", "kind": "decimal", "nullable": true },
              { "name": "closed", "storageName": "closed", "kind": "bool", "nullable": true },
              { "name": "day", "storageName": "day", "kind": "dateTime", "nullable": false },
              { "name": "booked", "storageName": "booked_on", "kind": "date", "nullable": true },
              { "name": "vehicleId", "storageName": "vehicle", "kind": "guid", "nullable": true },
              { "name": "route", "storageName": "route", "kind": "object", "type": "#/types/t_kpiRoute", "nullable": true },
              { "name": "tags", "storageName": "tags", "kind": "array", "of": { "kind": "string" }, "nullable": true },
              { "name": "legs", "storageName": "legs", "kind": "array", "of": { "kind": "object", "type": "#/types/t_kpiLeg" }, "nullable": true },
              { "name": "raw", "storageName": "raw", "kind": "unknown", "nullable": true }
        """;

    private const string Structural = """
          "t_kpiRoute": {
            "properties": [
              { "name": "from", "storageName": "origin", "kind": "string", "nullable": true },
              { "name": "stops", "storageName": "stops", "kind": "long", "nullable": true },
              { "name": "geo", "storageName": "geo", "kind": "object", "type": "#/types/t_kpiGeo", "nullable": true }
            ]
          },
          "t_kpiGeo": {
            "properties": [
              { "name": "lat", "storageName": "lat", "kind": "decimal", "nullable": true },
              { "name": "lon", "storageName": "lon", "kind": "decimal", "nullable": true }
            ]
          },
          "t_kpiLeg": {
            "properties": [
              { "name": "km", "storageName": "km", "kind": "decimal", "nullable": true },
              { "name": "note", "storageName": "note", "kind": "string", "nullable": true }
            ]
          }
        """;

    private const string WeeklyEntry = """
          "conformance.ds_kpi_weekly": {
            "displayName": "Weekly KPI",
            "entity": true,
            "properties": [
              { "name": "id", "storageName": "_id", "kind": "guid", "nullable": false },
              { "name": "organizationId", "storageName": "org", "kind": "guid", "nullable": false },
              { "name": "week", "storageName": "week", "kind": "long", "nullable": false },
              { "name": "trips", "storageName": "trips", "kind": "long", "nullable": true },
              { "name": "kpiId", "storageName": "kpi", "kind": "guid", "nullable": true }
            ]
          }
        """;

    /// <summary>The <c>conformance.ds_kpi</c> entry with <paramref name="extra"/> members after the designed ones.</summary>
    public static string KpiEntry(string extra = "") =>
        $$"""
          "conformance.ds_kpi": {
            "displayName": "KPI",
            "entity": true,
            "properties": [
        {{KpiMembers.TrimEnd()}}{{(extra.Length == 0 ? "" : ",\n" + extra)}}
            ]
          }
        """;

    /// <summary>What organisation A defines: the KPI entity with every kind of the subset, and a weekly one.</summary>
    public static string TypesA => $$"""{ {{KpiEntry()}}, {{WeeklyEntry}}, {{Structural}} }""";

    /// <summary>What organisation B defines under the same id: A's members and a <c>region</c> of its own.</summary>
    public static string TypesB => $$"""{ {{KpiEntry("""{ "name": "region", "storageName": "region", "kind": "string", "nullable": true }""")}}, {{Structural}} }""";

    /// <summary>The pool of one organisation: the given entries and the structural types the KPI entity holds.</summary>
    public static string Types(params string[] entries) => $$"""{ {{string.Join(", ", entries)}}, {{Structural}} }""";

    public static readonly IReadOnlyDictionary<string, string> StorageA = new Dictionary<string, string> { [Kpi] = KpiCollection, [Weekly] = WeeklyCollection };

    public static readonly IReadOnlyDictionary<string, string> StorageB = new Dictionary<string, string> { [Kpi] = KpiCollection };

    // ── storage ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The document a host stores for a row: storage names, standard GUIDs, Int64, Decimal128, BSON dates,
    /// and a day as the BSON date of its midnight in UTC.
    /// </summary>
    public static BsonDocument Document(KpiRow row) => Document(row, row.Org.Id());

    /// <summary>The same document under another organisation: the rows a case writes for an organisation of its own.</summary>
    public static BsonDocument Document(KpiRow row, Guid organisation)
    {
        var document = new BsonDocument
        {
            ["_id"] = Binary(row.Id),
            ["org"] = Binary(organisation),
        };

        void Put(string member, string storage, BsonValue? value)
        {
            if (row.Has(member))
                document[storage] = value ?? BsonNull.Value;
        }

        Put("name", "name", row.Name);
        Put("trips", "trip_count", row.Trips is { } trips ? new BsonInt64(trips) : null);
        Put("revenue", "revenue", row.Revenue is { } revenue ? new BsonDecimal128(revenue) : null);
        Put("closed", "closed", row.Closed is { } closed ? (BsonValue)closed : null);
        document["day"] = new BsonDateTime(row.Day);
        Put("booked", "booked_on", row.Booked is { } booked ? Midnight(booked) : null);
        Put("vehicleId", "vehicle", row.VehicleId is { } vehicle ? Binary(vehicle) : null);
        Put("route", "route", row.Route is { } route
            ? new BsonDocument
            {
                ["origin"] = route.From,
                ["stops"] = new BsonInt64(route.Stops),
                ["geo"] = new BsonDocument { ["lat"] = new BsonDecimal128(route.Lat), ["lon"] = new BsonDecimal128(route.Lon) },
            }
            : null);
        Put("tags", "tags", row.Tags is { } tags ? new BsonArray(tags) : null);
        Put("legs", "legs", row.Legs is { } legs
            ? new BsonArray(legs.Select(leg => new BsonDocument { ["km"] = new BsonDecimal128(leg.Km), ["note"] = leg.Note }))
            : null);
        document["raw"] = row.Raw;
        Put("region", "region", row.Region);

        return document;
    }

    public static BsonDocument WeeklyDocument((Guid Id, long Week, long Trips) row) => new()
    {
        ["_id"] = Binary(row.Id),
        ["org"] = Binary(Org.A.Id()),
        ["week"] = new BsonInt64(row.Week),
        ["trips"] = new BsonInt64(row.Trips),
        ["kpi"] = Binary(A[(int)row.Week].Id),
    };

    private static BsonBinaryData Binary(Guid value) => new(value, GuidRepresentation.Standard);

    /// <summary>A day as a host stores a <c>date</c> member: the BSON date of 00:00:00.000 UTC of that day.</summary>
    public static BsonDateTime Midnight(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));

    // ── the wire ────────────────────────────────────────────────────────────────────────────

    /// <summary>A decimal as contract 2 writes it: every digit, no exponent, no trailing fractional zeros.</summary>
    public static string Digits(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);

    /// <summary>A day as contract 2 writes it and takes it as an operand.</summary>
    public static string Day(DateOnly value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>An instant as contract 2 writes it.</summary>
    public static string Instant(DateTime value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    /// The row as contract 2 answers it whole: wire names, a stored <c>null</c> as <c>null</c>, a member the
    /// document does not hold not in the row, and the <c>unknown</c> member by its stored type.
    /// </summary>
    public static JsonObject Wire(KpiRow row)
    {
        var wire = new JsonObject
        {
            ["id"] = row.Id.Wire(),
            ["organizationId"] = row.Org.Id().Wire(),
        };

        void Put(string member, JsonNode? value)
        {
            if (row.Has(member))
                wire[member] = value;
        }

        Put("name", row.Name);
        Put("trips", row.Trips is { } trips ? Number(trips.ToString(CultureInfo.InvariantCulture)) : null);
        Put("revenue", row.Revenue is { } revenue ? Number(Digits(revenue)) : null);
        Put("closed", row.Closed is { } closed ? closed : null);
        wire["day"] = Instant(row.Day);
        Put("booked", row.Booked is { } booked ? Day(booked) : null);
        Put("vehicleId", row.VehicleId?.Wire());
        Put("route", row.Route is { } route
            ? new JsonObject
            {
                ["from"] = route.From,
                ["stops"] = Number(route.Stops.ToString(CultureInfo.InvariantCulture)),
                ["geo"] = new JsonObject { ["lat"] = Number(Digits(route.Lat)), ["lon"] = Number(Digits(route.Lon)) },
            }
            : null);
        Put("tags", row.Tags is { } tags ? new JsonArray(tags.Select(tag => (JsonNode?)tag).ToArray()) : null);
        Put("legs", row.Legs is { } legs
            ? new JsonArray(legs.Select(leg => (JsonNode?)new JsonObject { ["km"] = Number(Digits(leg.Km)), ["note"] = leg.Note }).ToArray())
            : null);
        wire["raw"] = row.Raw switch
        {
            BsonString text => text.Value,
            BsonInt32 number => number.Value,
            _ => new JsonObject { ["a"] = 1 },
        };
        Put("region", row.Region);

        return wire;
    }

    private static JsonNode Number(string digits) => JsonNode.Parse(digits)!;

    /// <summary>A JSON value as text with every object's members in name order: what two answers are compared by, digit for digit.</summary>
    public static string Canonical(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject members => "{" + string.Join(",", members.OrderBy(member => member.Key, StringComparer.Ordinal).Select(member => $"\"{member.Key}\":{Canonical(member.Value)}")) + "}",
        JsonArray elements => "[" + string.Join(",", elements.Select(Canonical)) + "]",
        _ => node.ToJsonString(),
    };

    // ── the oracle ──────────────────────────────────────────────────────────────────────────

    /// <summary>The ids of the rows a predicate keeps, in id order: what a match answers under the default sort.</summary>
    public static IReadOnlyList<Guid> Matching(Org org, Func<KpiRow, bool> keep) =>
        Rows(org).Where(keep).OrderBy(row => row.Id.Wire(), StringComparer.Ordinal).Select(row => row.Id).ToList();

    /// <summary>
    /// The ids in the order a sort answers them: by each key in turn, <c>null</c> and absent first
    /// ascending and last descending, then by id ascending.
    /// </summary>
    public static IReadOnlyList<Guid> Sorted(Org org, params (Func<KpiRow, IComparable?> Key, bool Descending)[] keys)
    {
        IOrderedEnumerable<KpiRow>? ordered = null;

        foreach (var (key, descending) in keys)
        {
            var comparer = Comparer<IComparable?>.Create((left, right) => (left, right) switch
            {
                (null, null) => 0,
                (null, _) => -1,
                (_, null) => 1,
                _ => left.CompareTo(right),
            });

            ordered = (ordered, descending) switch
            {
                (null, false) => Rows(org).OrderBy(key, comparer),
                (null, true) => Rows(org).OrderByDescending(key, comparer),
                (_, false) => ordered.ThenBy(key, comparer),
                _ => ordered.ThenByDescending(key, comparer),
            };
        }

        return (ordered is null ? Rows(org).OrderBy(Text, StringComparer.Ordinal) : ordered.ThenBy(Text, StringComparer.Ordinal)).Select(row => row.Id).ToList();

        static string Text(KpiRow row) => row.Id.Wire();
    }
}
