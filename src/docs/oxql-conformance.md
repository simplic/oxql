# OxQL conformance suite

`src/OxQL.IntegrationTests` checks the engine end to end: real HTTP requests into the engine's
own controller, a real MongoDB server, and a designed data set whose every answer is known
before the request is sent. It complements `src/OxQL.Tests`, which tests binding, compilation
and encoding without a server.

A case states its expected answer first (the row ids, their order, the count, or the refusal
code), computes it from the corpus rather than from the engine, and then asserts it. "The server
answered 200" is not a case.

## Running it

```bash
dotnet test src/oxql.slnx                                   # everything
dotnet test src/OxQL.Tests                                  # the unit tests only
dotnet test src/OxQL.IntegrationTests                       # the conformance suite only
dotnet test src/OxQL.IntegrationTests --filter "FullyQualifiedName~Suites.Shipment"
dotnet test src/OxQL.IntegrationTests --filter "FullyQualifiedName~SH03"
dotnet test src/OxQL.IntegrationTests --filter "FullyQualifiedName~Suites.Report"   # the report scenarios
```

Every test class carries `[Trait("Category", "Integration")]`; the benchmarks in `Perf/` carry `Category=Perf`.

**MongoDB.** The suite starts its own server; nothing needs to be installed. On first use
EphemeralMongo downloads the official `mongod` binaries for the platform (checked against their
SHA-256 and cached in the user's local application data), then starts a single-node replica set on
a random port. One server serves the whole run and stops at process exit. The first run needs
network access for the download; later runs start the server in well under a second.

| variable | effect |
|---|---|
| `OXQL_TEST_MONGO=<connection string>` | use an existing server and start none; the databases the run created are dropped at exit |
| `OXQL_TEST_MONGO_VERSION=6\|7\|8` | the major version EphemeralMongo starts (default 8, latest patch) |
| `OXQL_TEST_MONGO_BIN=<directory>` | start the `mongod` in that directory instead of a downloaded one (pins an exact version) |

When no server can be provided, every test fails with one message naming these variables.
Nothing is skipped for want of a server: a skipped case is not a passing case. The only skips
are opt-in tools, each reported as skipped with the variable that turns it on: the fixture exporter
and the fleet server of `Suites/Report`, the four benchmarks in `Perf/` and the one in `OxQL.Tests`
(`EngineOverheadBench`), and the two load tests, which run for seconds and measure under contention:
the explain flood of `ExplainRemoteFleetTests.T5` and the owner that goes and comes back under load
of `OwnerRowsUnderLoadTests` (`OXQL_LOAD=1`).

## How it is built

| folder | what |
|---|---|
| `Fleet/` | the simulated fleet: one in-process host per lab service, the MongoDB fixture, the lab model |
| `Corpus/` (namespace `Fixtures`) | the rows, the seeder, and the oracle every expectation is computed with |
| `Harness/` | the verbs a case speaks: `LabClient`, `WireAnswer`, `CorpusFleet`, `ChaosOwner`, `EngineDirect` |
| `Perf/` | opt-in benchmarks (`FirstUseBench`, `PerfBench`, `UnwindCutBench`); skipped unless their variable is set |
| `Spike/` | the fleet model's own checks (`FleetModelTests`): entities, variants, references and build findings per service |
| `Suites/<Area>/` | the cases, one folder per area |

**The fleet.** Each lab service is a small ASP.NET Core application on an in-memory test server
that registers the engine exactly as a service does: the options section, the MongoDB engine over
the service's own database, the controller, a scope provider, an addon definition source and a
remote query client. The seams are test implementations: the organisation comes from the
`OrganizationId` header, addon definitions are read from the service's database on every request,
and a remote reference is answered by the owning host (`InMemoryRemoteClient`). The client calls the
owner's query service through its internal overload (`BatchAsync(batch, internalCall: true)`), in a
request scope of the owner carrying the caller's organisation, user and correlation, exactly as the
base package's internal route does: only that path admits the keyed fetch's `keyedBy`. It answers
the internal explain the same way (`ExplainAsync(request, internalCall: true)`), and keeps each
owner's shallow health (engine version, `maxBatchQueries`) as the base package's client does. A
service served by a mounted handler (the chaos owner, a scripted owner) is posted to over HTTP
(`OxQL/batch`). Each host sees only its own entities, so a reference into another service is remote
exactly as between real services, and a chain across services continues at each owner in process.
Hosts are started on first use and shared by the whole run; a *variant* is the same service and
database under changed configuration (`OxQL:Limits:MaxPageSize`, `OxQL:Explain:Enabled`, …).
Explain is on by default, as on a real host. A fleet's hosts run their time bounds as ceilings the
suites never reach (`FleetHost`: a request's time limit, an owner call, the count beside a page and an
explain), so a count, an owner call or an explain answers the same on a loaded runner as on an idle
one; the cases about a bound set a small one on a variant, and `PagingLimitsTests.U25` and
`NonQueryTests.Y8` hold the published defaults on a host that sets nothing. A fleet's hosts remember nothing of an owner that
failed (`OxQL:Cache:OwnerUnavailableTtlSeconds=0`), since the suites drive one owner through a
failure and back within a case; `Suites/RemoteChaos` holds the memory itself on variants that set
the default (the `M` cases), and `OxQL.Tests` `Execute/OwnerAvailabilityTests` holds the record, the
half-open retry and what a page asks of owners. The fleet's remote client reads an owner's
entities off its model as a schema document lists them, only for a case that switches it on
(`InMemoryRemoteClient.ReadsSchemas`): `NonQueryTests.Y13` checks every remote reference the
fleet declares against its owner that way, and `OxQL.Tests` `AspNetCore/RemoteReferenceValidatorTests`
holds the check itself, its intervals, health and the explain note.

**The lab model.** Synthetic entities under neutral names; the shapes carry the storage hazards
real services have. The member names, nesting, polymorphism and reference declarations of
the report entities mirror the real services (ERP, logistics, HR, vehicle, contact), so a scenario
path on the fleet is the path the real service accepts after its migration; only the namespace
differs. The variants' class maps are registered with the storage conventions
(`FleetClassMaps.Register()`), and the transport service's host-side reference declarations
(`FleetReferences.For("transport")`) type the resource ids. The entities marked — hold no rows in
organisations A and B.

| service | entity | collection | rows A / B | what it is for |
|---|---|---|---:|---|
| `staff` | `staff.employee` | `employee` | 26 / 3 | strings: null, missing, empty, duplicates, case, accents, CJK, an astral code point, the Turkish dotted I; collections; the addon bag; `userId`, which a transaction's `createUserId` names |
| `fleet` | `fleet.vehicle` | `vehicle` | 20 / 2 | numbers: decimals stored as Decimal128 and as strings, zero, negative, 25 places, Int32 max; a storage name the derivation does not give (`QRCode`) |
| | `fleet.equipment` | `equipment` | 5 / 1 | a local reference onto vehicles: hit, duplicate, miss, null source |
| | `fleet.department` | `department` | 3 / 1 | the target of the vehicle and shipment departments |
| | `fleet.status` | `status` | 4 / 1 | a small lookup table with a null name |
| `transport` | `transport.shipment` | `shipment` | 40 / 3 | temporals across DST and the UTC day, ISO weeks across a year, enums including absent and unnamed values, nested collections, tags, the bag, and a remote reference onto `fleet.department`; its `billingLines[]` are the item target of typed references, and `tours[].tourId` references `transport.tour` beside a polymorphic `tours[].resource` |
| | `transport.shipment_template` | `shipment_template` | 6 000 / 40 | volume above the offset ceiling of contract 1 and above one count step (1 000); duplicate, null and missing names at scale; a remote reference onto vehicles |
| | `transport.tour` | `tour` | — | billing lines (the shipment's item type), a polymorphic `resource`, `attachedResources[]`, and `actions`, an interface-typed collection of seven variants |
| | `transport.delivery_attempt` | `deliveryAttempt` | — | `shipmentId` onto the shipment, `dateTime`, `status { displayName }`, `text`: "the latest attempt" |
| | `transport.resource` | `resource` | — | an abstract entity of seven variants; the host-side declaration makes a driver's id an employee and a vehicle-like resource's id a vehicle; a carrier references nothing |
| `ledger` | `ledger.transaction` | `transaction` | 25 / 2 | byte enums, prices as Decimal128 and as strings, a decimal beyond `System.Decimal`, a dotted dictionary key, no bag; `items` of seven variants with nested group items, billing-line items referencing `ledger.billing_line`, `references[].referenceId` typed by `dataType` onto shipment or tour (key as guid), the recipient's `address.id` onto `directory.contact`, `createUserId` onto `staff.employee.userId` |
| | `ledger.billing_line` | `billing_line` | — | `sourceBillingLineReference { type, id }`, typed by `type`, onto the billing lines of a shipment or a tour (item targets, a union) |
| `directory` | `directory.contact` | `contact` | — | the contact-like service: `primaryEmailAddress.email`, `primaryPhoneNumber.number`, `address.companyName`, a GeoJSON location (`unknown`) |
| `conformance` | `conformance.entity` | `conformance` | 3 / 1 | every kind the model has: long above 2^53, date, char, binary, long enum, both dictionary forms, unstored members, local and remote references |
| | `conformance.ref` | `conformance_ref` | 2 / 1 | a local target keyed on `code` |
| | `conformance.child` | `conformance_child` | 3 / 1 | lookup children |
| `owner` | `owner.widget` | — | — | served by the chaos owner, not by a host |

Organisation C (`55555555-…`) holds only the 100 001-row bulk volume, written on demand.

**The report fleet.** Organisation R (`77777777-…`, tag `0077`) holds the rows of the report
scenarios (A1–A5) and of their failure modes, and nothing else; no case over A
or B sees them. They are seeded with the corpus (`ReportSeed`, rows in `Corpus/Rows/ReportRows.cs`)
and read through `ReportSeed.Entities`, `Rows(entity)`, `Row(entity, key)` and the ids it names
(`TransactionId`, `ShipmentId`, `ErpLineIds`, …); every oracle helper that takes a row reads them.
`Lab.ClientAsync(service, Org.R)` asks as organisation R.

| entity | rows | what they carry |
|---|---:|---|
| `ledger.transaction` | 6 | the mixed invoice: every item variant, groups two deep, shipment and tour lines, a tariff-only line; one invoice per failure: a deleted source line, a source id held by a shipment and a tour, a clerk user id two employees share, a user id no employee has, a billing line seven groups deep |
| `ledger.billing_line` | 6 | the ERP lines the invoice's items name: shipment freight and waiting time, the tour line, a deleted source, a duplicate source, a tariff-only line |
| `transport.shipment` | 3 | the scenario shipment (two billing lines, weight notes, its tour, three delivery attempts), one without attempts, one holding a billing-line id a tour holds too |
| `transport.tour` | 2 | a tractor tour (driver, trailer attached, one action per variant, a billing line) and a carrier tour |
| `transport.delivery_attempt` | 4 | three on the scenario shipment, the latest stored in the middle; one on the third shipment |
| `transport.resource` | 7 | one per variant; the car, container and equipment name vehicles the fleet does not hold |
| `staff.employee` | 4 | the clerk, two employees sharing one user id, the driver |
| `fleet.vehicle` | 2 | the tractor and the trailer |
| `directory.contact` | 2 | the invoice recipient, and a contact without an e-mail address |

`Suites/Seed/ReportSeedTests` proves these rows against the engine like the corpus.

## The corpus

The rules the data follows, and a case may rely on:

- **Deterministic ids.** Every id is `TTTTTTTT-OOOO-4000-8000-NNNNNNNNNNNN`: the id space
  (`Spaces`), the organisation tag (`0001` A, `0002` B, `0055` C, `0077` R), the version and variant
  nibbles, and the ordinal. `Ids.Of(Spaces.Shipment, Org.A, 7)` is the same value on every
  machine. `00000000` is the dangling space: ids that name nothing, so a join that answers null is
  observable. A case never hard-codes an id; it asks `Corpus.IdOf(Corpus.Shipment, "items-one")`.
- **Every row has a key and a purpose.** The key (`"matchcode-missing"`) is how a case names a
  row; the purpose says which storage state it carries.
- **Organisation B clones A.** B rows copy A rows on the members a case filters and sorts by, so a
  scope that stops firing shows up as extra rows, not as none. Every count is per organisation.
- **Null, missing and empty are three states.** Rows exist for each on the paths that matter.
  Missing is a member not written at all.
- **Storage forms are the driver's.** Rows are model objects serialized by the driver with the
  conventions a service registers (Guids as binary subtype 4, enums as Int32, decimals as
  Decimal128, a TimeSpan as its string, a char as Int32, a DateOnly as a date, an addon bag's
  decimal and nested dictionary wrapped in `{ _t, _v }`). What the driver cannot produce (a member
  left out, a decimal stored as a string, a decimal beyond `System.Decimal`) is written as an
  explicit raw override on the row, with its reason (`RawStorage`).
- **Addon definitions** are stored per organisation in each service's
  `model_definition.addon_definition`. The three business bags declare eleven live keys and one
  retired key; `transport.shipment` in organisation A also stores a retired `weight` definition
  before the live one, deliberately. `conformance.entity` declares five keys in A and none in B.
  What a defined key is compared by (its value read wrapped or plain and converted to its kind) is
  asserted on rows the addon suite seeds for it: one key per kind in every form a writer leaves in
  a bag (wrapped, plain, another numeric type, text, a value no kind converts).
- **Nothing is soft-deleted.** The engine adds the organisation scope and nothing else; every
  entity has an `isDeleted: true` row that comes back.
- **The shared data is read-only.** It is seeded once per run. A case never writes to it.

**The oracle** (`Corpus`, namespace `OxQL.IntegrationTests.Fixtures`) reads the stored
documents, never the model objects and never the engine:

| helper | answers |
|---|---|
| `Rows`, `Row`, `IdOf`, `IdsOf`, `AllIds`, `Counts` | rows and ids by entity, organisation and key |
| `Where`, `IdsWhere` | the rows a predicate keeps |
| `ValueAt`, `Text`, `Texts`, `Number`, `Decimal`, `Date`, `GuidAt`, `Elements` | a stored member by wire path; `null` is missing, `BsonNull` is null; a path through a collection answers every element |
| `Present`, `Missing`, `Null`, `RowsMissing`, `RowsNull` | the three states |
| `SortedIds`, `Sorted`, `PageOf` | the engine's order: BSON type order, exact numbers, strings under the default collation or byte order, `id` as the tie-breaker |
| `Order.FoldCi`, `Order.CompareCollated`, `Order.CompareUtf8`, `Order.CompareDecimal` | collated equality and order (locale `de`, strength 1), code-point order, exact decimals |
| `Temporal.DateTruncUtc`, `Temporal.IsoWeek`, `Corpus.DateTruncBuckets` | `dateTrunc` buckets in a zone, keys spelled as the engine spells them |
| `ShipmentsWithStatus`, `VehiclesWithMileageBetween`, … | ready-made predicates |

`Suites/Seed` proves the seed and the oracle against the engine on every run: each entity answers
exactly its rows, the raw storage forms are in the database, and `SortedIds` predicts the
engine's order on the hazardous paths in both directions.

## Writing a case

```csharp
[Trait("Category", "Integration")]
public class ShipmentTests
{
    [Fact]
    public async Task SH01_an_eq_on_a_nested_string_returns_exactly_the_rows_the_oracle_picks()
    {
        var expected = Corpus.IdsOf(Corpus.ShipmentsWithStatus("Planned"));
        expected.Should().NotBeEmpty();

        var transport = await Lab.ClientAsync(LabService.Transport);
        var answer = await transport.SendAsync(Corpus.Shipment, """
            [ { "match": { "status.name": { "eq": "Planned" } } },
              { "sort": [ { "id": "asc" } ] },
              { "page": { "limit": 500, "count": true } } ]
            """);

        answer.ShouldHaveIds(expected).ShouldHaveTotal(expected.Count);
    }
}
```

1. Compute the expectation from the oracle. Guard it: an empty expectation, or one that is the
   whole entity, proves little, so assert that it is neither.
2. Send hand-written wire JSON. There is no typed builder: a raw string literal says exactly
   which bytes the engine gets. Any parameter that takes JSON also takes a `JsonNode` or an object.
3. Assert with the answer's verbs. A failure prints the request and the whole answer.

`Suites/Shipment/ShipmentTests.cs` is the worked example.

**The client** (`LabClient`, from `Lab.ClientAsync(service)` or `CorpusFleet.Client`):

| verb | does |
|---|---|
| `SendAsync(entity, pipeline, variables?)` | `POST OxQL/query` |
| `QueryAsync(body)` | the same with a whole request body |
| `BatchAsync(queries, maxTimeMs?)`, `BatchBodyAsync(body)` | `POST OxQL/batch` |
| `ExplainAsync(body)` | `POST OxQL/explain` (a plain query or the envelope); explain is on by default, the explain variant only sets it explicitly |
| `HealthAsync(shallow)`, `GetAsync`, `PostAsync` | health, and raw requests for malformed bodies |
| `As(Org.B)`, `As(guid)`, `Anonymous()`, `Contract(1)`, `Contract(null)`, `WithHeader` | who the request is sent as; contract 2 is the default, `null` sends no contract header |
| `MatchIdsAsync`, `MatchCountAsync`, `PullAsync` | a condition's ids or count (the count through a count-only request); every row as the engine renders it |
| `CountOnlyAsync(entity, stages, budgetMs, upTo?)` | the count-only request over the stages: `page { limit: 0, count: { budgetMs, upTo } }` |
| `WalkAsync` | a cursor walk to the end, every row in arrival order (a contract 2 page has no offset) |
| `HostAsync()` | the host, for its captured log lines (`Logs`) |

**The answer** (`WireAnswer`): `Status`, `Body`, `Text`, `Items`, `Ids()`, `Strings(path)`,
`Values(path)`, `PageInfo`, `HasNextPage`, `NextCursor`, `Count` and `CountState` (contract 2's
`pageInfo.count`), `TotalCount` and `TotalCountCapped` (contract 1's members, or the value and
whether it is a lower bound of a contract 2 count), `ShouldCount(state, value?, stoppedBy?, reason?)`
(the count without its `ms`),
`Diagnostics`, `DiagnosticCodes`, `Errors`, `ErrorCodes`, `Type`, `IsProblemDetails`, `Results`
(batch entries); assertions `ShouldBeOk`, `ShouldRefuse("CODE", status?)`, `ShouldHaveIds`,
`ShouldHaveIdsInAnyOrder`, `ShouldHaveTotal`, `ShouldHaveDiagnostic`, `ShouldHaveNoDiagnostics`.
`Cursors.Payload` and `Cursors.Guid` read a cursor.

**Data of your own.** Never add rows to the corpus for one case. Either:

- create a private fleet, `await using var fleet = await CorpusFleet.CreateAsync("purpose",
  seed: [LabService.Staff], extra: async lab => { … })`: its own databases (dropped on dispose),
  the corpus of the services named, your rows written in `extra` through
  `lab.DatabaseAsync(service)`, and its own chaos owner; or
- for a model the lab model does not have, use `EngineDirect` (bind, compile, run the stages or
  the whole engine) over `MongoFixture.CreateDatabaseAsync("purpose")`, which is dropped when
  disposed. `Suites/Engine` shows both forms.

Configuration that differs (lower limits, a count cap, explain) is a variant:
`fleet.Variant(LabService.Transport, "cap-1000", new Dictionary<string, string?> { ["OxQL:Limits:CountCap"] = "1000" })`.
A key names one configuration for the fleet's lifetime.

**Volume.** `(await CorpusFleet.SharedAsync()).SeedBulkAsync()` writes the 100 001 bulk rows into
organisation C once per run; query them with `Client(LabService.Transport, Org.C)`.

## The chaos owner

`ChaosOwner` is an in-process owner of `owner.widget`, mounted into a fleet in place of a host.
The widget is keyed on `code`; its member `id` holds a different widget's code, so a join on the
wrong member returns the wrong widget instead of nothing. It applies every `match` stage,
projection (`$default` is `code` and `name`), sort and page, and refuses an unknown path or entity
the way an owner does.

| mode | batch answer |
|---|---|
| `Ok` | correct; `Many = n` answers over n synthetic widgets |
| `Slow` | correct after `Delay` |
| `Hang` | never; the caller's budget ends it |
| `Status` | `Status` with a plain-text body |
| `Garbage`, `Empty`, `WrongShape` | 200 with a body that is not JSON, no body, or `{"results":"nope"}` |
| `Short`, `NullEntry`, `ItemsNotArray` | one result too few, a null first result, `items` not an array |
| `MissingField`, `DuplicateKeys` | rows without `code`; two rows keyed `W-1` |
| `Refuse` | every result a refusal carrying `Code` |
| `Reset` | the head arrives, then reading the body fails |
| `Huge` | a single 64 MB row |
| `Closed` | every call, health included, is a refused connection |

`Times = n` makes a mode reset itself after n batch calls. `SetHealth(Down | Hang)` changes the
health probe independently. `BatchCalls`, `HealthCalls`, `Requests`, `Mark()` and
`BatchesSince(mark)` (with `Stage` and `Condition` on each request) show what the engine sent.
The shared fleet's owner is frozen in `Ok`; a case that changes the mode, or counts owner calls,
uses a private fleet's owner.

**The scripted owner** (`Suites/Chain/ScriptedOwner`, mounted by `ScriptedOwnerFleet`) covers the
keyed fetch's failure modes the chaos owner has no mode for. It answers as the chaos owner does,
then hides widgets (`Hidden`), cuts each answer to `Cut` rows and says a next page exists, answers
late (`Delay`) or with an error `Status`, and reports an engine `Version` and a `MaxBatchQueries`
on its shallow health. Every batch it receives is kept (`Batches`, `Since(mark)`), so a case can
assert what a forwarded query carried.

## The contract 2 suites

| suite | what it proves |
|---|---|
| `Rows/RowsVariantsTests` | polymorphic members on rows and in conditions, `is`, `flatten` |
| `Rows/TypeMemberTests` | the model's own type member on a server: the value per variant in the model (an interface, an abstract base, a concrete base stored without a discriminator, a hierarchical discriminator, two variants with one value), a member that is a constant in some classes only (a finding), rows equal to what the REST serializer writes, projection and exclusion, `eq` `neq` `in` `nin` on an object, a collection, an unwound element, in `any` and in the request's `filter`, what is refused (`sort`, `group`, `values`, another operator, a projection of a member no row can carry), contract 1 unchanged, explain's column, flags and `values`, and the fleet's resources over HTTP against their stored discriminators |
| `Joins/JoinsLookupMembersTests`, `JoinsResolveMembersTests` | lookup `sort`, `first`, `on`, `LOOKUP_TRUNCATED`; the resolve members and their refusals |
| `Joins/JoinsKeyedFetchTests`, `JoinsOutcomesTests`, `JoinsRemoteVariablesTests` | the keyed fetch by keys, every outcome with `onMissing` and `strict`, variables substituted before sending |
| `Joins/JoinsContinuationTests` | continued stages across services and in process, `forTarget`, `not_applicable` |
| `Joins/JoinsOutcomeAsTests` | the outcome under a name (`outcomeAs`): every outcome of an inline, a keyed, an element-wise, a remote, a continued and a union join on the row; an inline outcome filtered, grouped and counted; `excluded` told from `not_found`; `ambiguous` onto a field that is not the key; nothing reported or refused by the member itself, and `strict` with `onMissing: "report"`; cursor pages; explain's member, values and rule |
| `Joins/JoinsUnionJoinTests` | the union join (`byTarget`): one alias filled as two `forTarget` stages fill two, a path one branch does not reach dropped for it, one no branch reaches refused, a branch its owner cannot bind, a union join split by the owner of a continued alias, `UNION_CARDINALITY_MISMATCH`, and explain valid exactly when the run is not refused |
| `Refusals/RefusalsRequestMembersTests` | `strict`, unknown top-level members, `keyedBy` refused on the public route |
| `Chain/ChainOwnerFailureTests` | against the scripted owner, each outside strict, under `onMissing: "report"` and under `strict`: unreachable and late owners, a cut answer (`hasNextPage`), the key budget, a negative cache entry a strict request reads past, an owner batch cap below this host's, the chain ceiling, what a forwarded query carries |
| `Dynamic/DynamicEntityTests` | entities a host defines at runtime, per organisation, on a private fleet whose conformance service has a source a case changes (`LabFleet.Dynamic`, `LabDynamicSource`) and rows of its own with their own oracle (`KpiCorpus`): every kind of the subset in a condition (a `date` by its day, and what a day stored at another time of day answers), a sort walked by cursor, a row kept whole and projected digit for digit, counts, a group, an unwind and a list of values; explain with the entity's type and `revision.entities`; a batch beside static entities; two organisations that define one id their own way over one collection; a set that gains a member, moves and goes while the host runs, read once by requests that arrive together; entries the engine leaves out, each with its finding in the log (an entry named without the host's prefix among them, beside the same entry under the prefix and one named with the prefix and 64 characters, which answer); no join; contract 1 on the rewrite and on the legacy pipeline |
| `OxQL.Tests` `Model/DynamicEntityComposerTests`, `AspNetCore/DynamicEntityHostTests` | without a server: every rule of the subset and its finding, the canonical text and its revision, that the host's model is read and never written under parallel compositions; what a set cannot do to the host (a text the JSON reader refuses, a set that cannot be read, a chain of 100,000 types, a densely nested set within a bound of allocation, a storage name of the compiler's own), the two limits together, the work of one composition (ten thousand entities that are each left out for their paths) and the order of the findings; the per-organisation models (one read per cache key, single flight, the bound and a read in flight that keeps its place, a failed read and the requests that waited for it, a source that does not answer in time, a set that changes between the key and the read (read again, kept under the key it was read for, answered once to the requests that waited, not kept when it changes during every read, gone after the read), a set checked when it is saved, the namespace, the prefix), a host that does not start (no prefix, a prefix outside the grammar, an entity of its own named with the prefix, a source registered by hand), the host over the Sample (scope first, wire names, a batch that asks for the key once on the public and the internal route and whose queries are given what is left of its deadline after the source was waited for, explain and the namespaces its revisions are named for, metrics tag, contract 1) and the Sample's own file source |
| `Explain/ExplainNeverExecutesTests` | a command monitor on the engine's client sees no command without `include`, only `listIndexes` with `include: ["indexes"]`, and the `aggregate` when the same query runs |
| `Explain/ExplainIndexAdviceTests` | the index advisory over the wire: the rows of a grid with its filter entries and sort, a list of values, a level of groups and a join each get the definition of their index, what it serves by the caller's paths and filter entry ids, and one `INDEX_ADVICE` note per index |
| `Explain/ExplainNestedColumnsTests` | a projected member below an object is a result column with what the member can, and a run does what the column says |
| `Engine/IndexAdviceServerTests` | on a server, read off its execution statistics: the request does what explain says it does without the advised index (sorts in memory, reads the organisation's or the collection's rows, reads the joined collection per row), and with the index created from explain's definition it no longer does; the collation of a text key decides it; a values and a group index leave no document read |
| `Engine/UnwindIrregularCollectionTests` | on a server (MongoDB 6, 7 and 8), over shipments whose `Items` is an array with a null, an undefined or a scalar beside its elements, nothing but nulls or scalars, an element without members, an empty array, a null, an undefined, not stored, a single object (with members and without) and a scalar: 47 requests (the parents cut first by member and key, ordered by position, `preserveNull`, and the element conditions asked of the collection: one comparison through the path, several conditions of one element, conditions an absent element passes, conditions that do not say what it passes) answer the rows of the stages as written in the same order, the same count as placed and as written, and the same rows in a walk by cursor in pages of 1, 2 and 5; each is cut first wherever its order is the parents', and nothing it asks before the unwind is an expression. An element that is itself an array is a row of its own where no condition is on the element |
| `Engine/UnwindPlanServerTests` | on a server, read off its execution statistics, for a block of unwound rows ordered by the parent with no condition on the element, one an absent element fails and one it passes, over a collection stored as its type says and over one that is not: the stages before the unwind are the organisation, one plain filter, the parents' order and the page's reach; without an index the database keeps the page's reach while it scans and hands the unwind that many parents; with an index on the order it reads the parents up to the last one the page reaches and none after; the count asks the same of the parents, unwinds those with a passing row and no other, a step of ten rows is handed eleven parents and answers what it answers without that bound, and the count alone through the engine is exact; the rows are those of the stages as written |
| `OxQL.Tests` `AspNetCore/Contract1HttpGoldenTests` | what a caller without the contract header receives over HTTP through the Sample host: status, every header, the body bytes of `query` and `batch`, for a request that carries `Accept-Encoding`, `Origin`, `X-OxQL-Timing` and the newer members in kinds contract 2 refuses. Two recorded sets of the same requests: the default (`Fixtures/contract1/http.json`, the legacy pipeline's answers) and the rewrite path under `Compat:Legacy:Always=false` (`Fixtures/contract1/rewrite/http.json`, recorded from the engine before the work on contract 2 answers), and where the two differ. And what health lists for such a caller |
| `Legacy/LegacyGoldenTests` | contract 1 on a host that sets nothing: every request of `Suites/Legacy/Fixtures/requests` without the contract header, over documents written as the driver stores them, each answer equal to the one recorded from a build of the 1.1 query path (`Fixtures/legacy-1.1.json`): status, headers, envelope, page info with the cursor, rows member for member, and the body's bytes wherever the rows have one order. `G02` runs the report requests with `Compat:Legacy:Always=false` and holds which path answers each. What the requests are and how they are recorded again: [`LEGACY.md`](LEGACY.md#how-it-is-held) |
| `Legacy/LegacyPipelineTests` | when the legacy pipeline answers (by default, off by its one switch, never under the contract 2 header or without compatibility, with `Always` off only what the rewrite cannot express, a batch entry by entry, the log line, explain, health) and what it guarantees: the caller's organisation is matched before any stage and in every lookup, a collection whose documents carry no organisation is not read, a path with `$` is refused in a lookup's filter as everywhere, `AllowedLookupSources`; a fault is a 500 that says where its detail is; the host's page sizes |
| `Shape/ShapeRecursiveElementTests` | the members of an element whose type holds its own kind (an item's items) are paths after an unwind at every level, in a condition, and without an unwind; a name the type lacks is still `UNKNOWN_PATH` |
| `Refusals/RefusalsGuidanceTests` | `RESOLVE_NOT_DECLARED` and `LOOKUP_NOT_DECLARED` list the members that declare a reference (`params.joinable`) and where a missing one is declared; `UNKNOWN_PATH` for the stored discriminator says it is no member under contract 2 |
| `OxQL.Tests` `AspNetCore/LegacyIsolationTests` | the legacy support is removable: every legacy file carries the marker and every type in it the prefix, a legacy type is named outside the `Legacy` folders only at the five marked seams, none is declared and no legacy option is read outside them, and `LEGACY.md` lists every legacy file and seam |
| `OxQL.Tests` `AspNetCore/HostTests` (the marked block) | through the Sample host: a host that sets nothing answers every contract 1 request by the legacy pipeline; the organisation match is the first stage sent to the database whatever the request starts with; the pipeline's own time ceiling (`Compat:Legacy:MaxTimeMs`, shared by the page and the count), a timeout as 504 and a request its caller abandons cancelled; a `regex` written as text over `RegexMaxLength` is refused, and a pattern given by `$var` or the `$regex` hint is handed on as written; a row the v1 encoding does not write is a fault in the legacy form; a legacy refusal repeats the status in its body and no other refusal does; a host that names no member for the organisation reads nothing |
| `Rows/TypeMemberConcreteRootTests`, `OxQL.Tests` `Compile/TypeMemberConcreteRootTests` | a condition on the type member where the root class is concrete and its discriminator hierarchical (the root's discriminator stands in every row): `eq` `neq` `in` `nin` on the root class's own value, a derived value, a value a class and its subclass share, a value the root shares with a derived class; under a collection the root's value is refused with the way to ask and is exact inside `any` and after an unwind; rows equal to what the REST serializer writes. On a server and as the compiled filter |
| `Engine/CountCancellationServerTests` | a count the page makes needless is given up with the answer and ended at the database: the count is in flight at the server before the page is sent, nothing but the cancellation can end it within the test (its rows take longer than its time limit, and the limit is a minute), its task ends cancelled, and the server stops running it long before the limit |
| `Explain/ExplainShapeFleetTests` | the fleet's engines explaining for one another in process: every prefix of A1–A5 (what a studio explains while the query is built) binds, is complete and types every root of every stage, the owners' types included; a remote union is one union type; and the reference answers stay within their size budget, at depth 1 too, and a warm one asks no owner; their warm time is printed, not asserted |
| `Explain/ExplainGoldenTests` | the explain answers of the reference set equal their recorded golden answers (`Suites/Explain/Golden`), the engine–studio contract; re-recorded with `OXQL_RECORD_GOLDEN=1`. Beside them, recorded and compared the same way (`Golden/mirror`): the fleet's schema documents (`schema/<service>.json`), the answers of `A1`, `A5` and `EX1-source-chain` with the types written out (`types/<id>.json`), and one answer of hosts that publish revisions, with fixed revisions (`revision/EX1-revisions.json`) |
| `Explain/ExplainRemoteFleetTests` | the remote side of explain over the fleet's hosts: a round asks each owner once whatever it carries, a cold explain stays within eight owner calls, owners answer slim; a warm explain and `remote: "cached"` ask no owner and answer what the check answered; what a target lacks is learned once; the tiers measured (cold check, warm check, cached, 304, the content codings; the times printed, the owner calls asserted); the limits under a flood (opt-in, `OXQL_LOAD`), as far as one process shows it, a flood of valid, oversized and over-long explains of five users is refused at the limits (429, 413, 400), admits no user past its rate, causes no more owner calls and owner checks than the limits allow and leaves what the hosts keep within its bounds, while queries keep answering (`OXQL_LOAD_SECONDS`, `OXQL_LOAD_CLIENTS`); its latency and working-set criteria are printed, not asserted: they need load generators outside the host's process |
| `Explain/ExplainRunDifferentialTests` | explain and the run agree on the reference set and on every route of at most two hops from five source entities along the fleet's declared references (and on routes that do not bind); the entity an owning row names is one explain lists |
| `Report/ReportRequestTests` | the studio's scenario requests (`Fixtures/scenarios/<id>.request.json`) equal the design's JSON, structurally |
| `Report/ReportExplainTests`, `ReportQueryTests` | A1–A5 and every prefix of them through `POST /oxql/explain` (valid, complete, the executor, phase and owner of every join, every alias typed, continued parts checked) and through `POST /oxql/query` under `strict`, over organisation R; the contract-1 hint |
| `Report/ReportFailureModesTests`, `ReportInvalidKeyTests` | duplicate keys in one grouped chunk, ambiguity through a plain non-key remote resolve, the existence probe, a flatten cut at its depth, the key budget over an in-process chain, the 5 000-row report page and `PAGE_INCOMPLETE`, `MAX_CONTINUED_STAGES_EXCEEDED`, `invalid_key` |

## The fixture exporter

`Report/ReportFixtureExport` writes the fixtures the Angular studio's acceptance specs replay: every
report scenario's request sent to the fleet as the studio sends it, and the answers as the wire
JSON the hosts answered. It is opt-in and skipped unless `OXQL_EXPORT_FIXTURES` names the fixtures
directory:

```bash
OXQL_EXPORT_FIXTURES=<absolute path>/oxql-studio/fixtures \
  dotnet test src/OxQL.IntegrationTests --filter "FullyQualifiedName~Suites.Report.ReportFixtureExportTests"
```

It reads the scenario requests from that directory, so a re-export follows the studio's current
requests, and writes per scenario `scenarios/<id>.explain.json` (the request explained and every
prefix of its pipeline explained, one answer per stage a studio adds, each `{ status, answer }`) and
`scenarios/<id>.query.json`; beside them `explain-invalid.json` (`valid: false`),
`strict-missing.json`, `strict-ambiguous.json`, `contract1-hint.json` and `export.json` (the files
and the flagged steps). The request files are input and are not rewritten. The output is indented
with two spaces and LF, and holds nothing that changes between runs of the same engine.

## Conventions for adding cases

- One folder per area under `Suites/`, one class per area file, namespace
  `OxQL.IntegrationTests.Suites.<Area>`, `[Trait("Category", "Integration")]` on every class. Do
  not name a namespace `Corpus`: it would hide the `Corpus` class.
- A method name starts with the case id without punctuation and continues as a sentence:
  `D07_or_takes_an_array_of_condition_objects_and_nests`. A theory carries the id in its first argument.
- The corpus, the oracle, the harness and the lab model are shared and changed only on purpose, in
  their own commit. A suite adds its own files only.
- When a suite replaces older tests, record for each original case whether it was ported (the
  test name), merged into another case, or dropped with a reason.
- Read shared data only; write in a private fleet or an owned database.
- A case that exposes an engine defect is reported with its evidence and never loosened to
  pass; how it is parked until the fix lands is decided with the maintainer.
