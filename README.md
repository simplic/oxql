# OxQL

A typed query engine over MongoDB for Simplic OxS services. A client posts a JSON pipeline
naming an entity; the engine binds every path and operand against the host's entity model,
applies the caller's organisation scope at every entry into an entity, compiles one
aggregate, executes it under guard rails, and answers rows in the same wire encoding the
service's REST responses use. This is **contract 2**. A request without the contract header is
contract 1 and keeps the answers it got, for as long as compatibility is on (see *Contract header
and compatibility mode*). What a host and a caller meet when they take the package is in
*Upgrading*.

Contract 2 has what reports need: polymorphic members and the `is`
operator, flattened item trees, typed, item and key-converting references, `lookup` with `sort`,
`first` and `on`, the outcome of every join with `onMissing` and `strict` and on the row under a
name (`outcomeAs`), chains across services by remote continuation, one alias across the targets of
a union (`byTarget`), and `POST /oxql/explain` as the one "all information about this query"
endpoint, on by default and never executing.

The full request syntax, the operand rules per kind, and the closed lists of error and
diagnostic codes are in [`src/docs/oxql-query-syntax.md`](src/docs/oxql-query-syntax.md).
What a request means (null and absent values, storage representations, case and accent
folding, default order and cursors, projections, group typing) is in
[`src/docs/oxql-semantics.md`](src/docs/oxql-semantics.md); the HTTP status of every code,
every limit with its cross-service reach, the health and explain answers and a smoke checklist
are in [`src/docs/oxql-operations.md`](src/docs/oxql-operations.md).

## Packages

| package | contents |
|---|---|
| `OxQL.Model` | The entity model: every queryable entity with its wire view (what the schema publishes), its storage view (what the driver stores, read from the MongoDB serializer registry), declared references and the pooled type structure. Built by `ClrModelBuilder` from `[OxQLType]` assemblies or by `DocumentModelBuilder` from an Ox Schema document. Also the addon definition contract (`AddonDefinition`, `IAddonDefinitionSource`). |
| `OxQL.Core` | The request models, the binder (paths, operands, conditions, the shape fold through the pipeline), the signed cursor codec, the options (`OxQLOptions`), the engine and host contracts (`IQueryEngine`, `IEntityModelProvider`, `IRemoteQueryClient`). |
| `OxQL.Mongo` | The MongoDB engine: compiler, executor, wire encoder, the keyed fetch (remote owners and this host in process, with the owner-fetch cache) that runs every join outside the aggregate and continues chains at their owners, explain with its static index advisory. |
| `OxQL.AspNetCore` | The controller (`POST /oxql/query`, `POST /oxql/batch`, `GET /oxql/health`, `POST /oxql/explain`), the query service with its internal-call overloads for a host's internal routes, contract detection and the contract 1 compatibility binder, the request-size cap, the scope-provider contract (`IOxQLScopeProvider`) and the startup checks. |
| `OxQL.Studio` | A slim developer console for one service, served at `/oxql` under the host's path base: one scratch query, Run, Explain, the health panel. The full studio is the Angular OxQL Studio. |

Dependency order: `OxQL.Model` ← `OxQL.Core` ← `OxQL.Mongo` ← `OxQL.AspNetCore`; `OxQL.Studio`
stands beside them and reads the engine options by name only.

## Registration

```csharp
// Every option of the engine, bound from the host's "OxQL" section (see the table below).
builder.Services.AddOxQLCore(builder.Configuration.GetSection("OxQL"));

// The MongoDB engine. The model is built from the scanned assemblies on the first request
// unless the host registers an IEntityModelProvider of its own (the Simplic base package does,
// from its schema build, so the engine binds against exactly the model /schema publishes).
builder.Services.AddOxQLMongo(options =>
{
    options.ConnectionString = builder.Configuration.GetConnectionString("MongoDB");
    options.DatabaseName = "my_service";
    options.IncludeErrorDetails = builder.Environment.IsDevelopment();
    options.ScanAssemblies(typeof(MyEntity).Assembly);
});

// The controller. RequireAuthorization decorates every action but the health probe.
builder.Services.AddOxQLAspNetCore(options => options.RequireAuthorization = true);

// The organisation scope: mandatory. The engine refuses to start without a provider and
// answers 403 ACCESS_DENIED to any request whose organisation is null.
builder.Services.AddOxQLScope<MyScopeProvider>();          // an IOxQLScopeProvider
// or: builder.Services.AddOxQLScope(httpContext => ...);   // from a delegate

// Optional: entities the host defines at runtime, per organisation (see "Dynamic entities").
builder.Services.AddOxQLDynamicEntities<MyDynamicEntitySource>("my_service", "ds_");   // namespace, name prefix

// Optional: the developer console. EnableExplain defaults to true, like OxQL:Explain:Enabled.
builder.Services.AddOxQLStudio(options => options.StudioAppUrl = "/admin/dev/oxql-studio");

var app = builder.Build();
app.MapControllers();
app.MapOxQLStudio();
```

### Host contracts

| contract | who implements it | what it does |
|---|---|---|
| `IOxQLScopeProvider` (`OxQL.AspNetCore.Scope`) | the host, always | `OrganisationAsync(HttpContext?)` is the caller's organisation, applied as `organizationId eq <value>` at every entry into an entity; `UserId` and `CorrelationId` feed the log line and the remote forwarding. |
| `IEntityModelProvider` (`OxQL.Core.Engine`) | the host, optionally | The model the engine binds against. Default: `LazyEntityModelProvider` over the scanned assemblies, built on the first request. `ClrModelBuilder` must run after every serializer and class-map registration, never during `ConfigureServices`: the driver freezes a type's serializer on first lookup. A provider may say what its build left (`Degraded`: `true` after a failed build, `false` for the model the host meant to build, also one without entities); health publishes it as `model.degraded`, and a provider that does not say is not degraded, with or without entities. |
| `IRemoteQueryClient` (`OxQL.Core.Engine`) | the host, when entities reference entities of other services | `BatchAsync(serviceKey, BatchRequest, budget, ct)` sends a batch to the owner's internal batch route, `IsConfigured` says whether the host knows the service, `IsReachableAsync` feeds `/health`. `ExplainBatchAsync(serviceKey, ExplainBatchRequest, budget, ct)` sends what one round of an explain asks one owner (its checks, with the time and owner calls left) as one call to the owner's internal explain, for explain's remote check and its catalog entries of the owner's entities; its default asks check by check through `ExplainAsync(serviceKey, ExplainRequest, budget, ct)`, whose default answers `null` (the parts are noted `REMOTE_UNCHECKED`). A client that also implements `IRemoteOwnerInfo` reports what each owner's shallow health said (engine version and contract, `maxBatchQueries`), from which the engine splits batches, health says whether the owner is usable, and explain judges a join whose owner no check asked: with facts that name contract 2 the owner is taken to answer, and while the client has no facts of that owner (its health was not read within the slice of time the read has) the join is noted `REMOTE_UNCHECKED` (`reason: "unknown"`) and `executable` is `unknown`. A client that does not implement it keeps no facts: health leaves `usable` out, batches are split at this host's own cap, and explain answers such a join without a note, `executable` being what the rest of the request makes it. A client that also implements `IRemoteSchemaSource` (`SchemaEntitiesAsync(serviceKey, knownRevision, ct)`: one conditional `GET` of the owner's schema document, answering the ids the owner publishes and the document's revision) lets the host check the targets of its declared remote references against their owners in the background; without it they stay not validated. Without a client every remote resolve is refused with 422 `RESOLVE_UNAVAILABLE`. The service key is the target entity's namespace (`vehicle` of `vehicle.vehicle`). |
| `IOxQLQueryService` (`OxQL.AspNetCore`) | the engine; called by the host's internal routes | `BatchAsync(batch, internalCall: true, ct)` and `ExplainBatchAsync(batch, ct)` run a batch or the checks of one explain round as an owner call: only they (and `ExplainAsync(request, internalCall: true, ct)`, one check) admit the keyed fetch's `keyedBy`. A host that serves other services' remote resolves routes its internal batch and explain routes through them; implementers and fakes of the interface add the overloads they are called with. |
| `IDynamicEntitySource` (`OxQL.Model.Dynamic`) | the host, when it has entities its users define at runtime | The organisation's dynamic entities: a cheap cache key once on every contract 2 request, the set when the key changes. Registered with `AddOxQLDynamicEntities`; see [Dynamic entities](#dynamic-entities). Without one the host has the entities of its model and no other. |
| `IAddonDefinitionSource` (`OxQL.Model.Addon`) | the host, when entities are extendable | An organisation's addon definitions per entity, read per request. Default: `EmptyAddonDefinitionSource` (every addon key is `unknown`: projectable, never filterable). A source that reads a database implements `IReportingAddonDefinitionSource` and says each wait to the call's `AddonReadReport`, so a request's timing counts it as database time (`db.list[]`, `kind: "addon"`) and not as the host's own. |

## The entity model

One immutable model per host, built once from every class carrying `[OxQLType("<service>.<entity>", "<collection>", Extendable = ...)]`:

- **Entity ids** are matched exactly and case-sensitively (`UNKNOWN_ENTITY` otherwise). A retired id declared by the host (`ClrModelBuilder.Build(assemblies, retiredIds)`) is answered as the current entity with an `ENTITY_ID_RETIRED` diagnostic carrying `params.currentId`.
- **Two views.** The wire view is every public readable property, camelCase, `id` at every depth. The storage view comes from the MongoDB driver's serializer registry, so `[BsonElement]`, `[BsonId]`, `[BsonIgnore]`, `[BsonRepresentation]` and the `Id → _id` convention are observed, not inferred. A member the driver does not store is refused with `NOT_STORED`; a member whose serializer is not a document serializer (a GeoJSON point, an interface) is `unknown`: projectable, not filterable or sortable.
- **Kinds:** `string int long double decimal bool guid date dateTime timeSpan enum binary object array dictionary unknown`.
- **Polymorphic members.** A member typed as a base class or interface whose subtypes are registered class maps publishes the base's members plus every member of its variants, each marked `onlyFor` its variants; rows render the stored variant's members, and `is` filters by variant. A polymorphic entity keeps its declared class as the root. See [`oxql-semantics.md`](src/docs/oxql-semantics.md#polymorphic-values).
- **Descriptions** come from `[OxQLDescription]`, then `[Description]`, then the XML `<summary>` of the documentation file beside the assembly (`<inheritdoc/>` resolved; the service sets `GenerateDocumentationFile`). They are normalised: a leading "Gets or sets", "Gets" or "Represents" is dropped and the rest kept as written (the article stays: "Gets or sets the billing line" becomes "The billing line"), the first letter capitalised, `<see cref>` rendered as the simple name, paragraphs separated by a blank line, whitespace collapsed, at most 500 characters cut at a word boundary. `[Obsolete]` publishes `deprecated`, `[MaxLength]`/`[StringLength]`, `[Range]` and `[RegularExpression]` publish `constraints`. None of this enters the model fingerprint.
- **References** are declarations only, never name inference: `[OxQLReference("<entity id>", field?)]` (`OxQL.Model.Attributes`) on the id member, or the base package's `[ReferenceId("<idProperty>")]` on the navigation property, at any depth (a nested object or a collection element counts as much as a root member). `[OxQLReference]` takes `Item` (the key names an element of a keyed item collection) and `KeyAs = OxQLKeyAs.Guid` (a string member holding a guid); the repeatable `[OxQLReferenceWhen(path, equals, targets…)]` declares a typed reference whose target depends on a sibling's stored value or, with `OxQLReferenceWhenAttribute.Variant`, on the holding object's variant; and `ReferenceDeclarations` declares references the host cannot annotate, passed to `ClrModelBuilder.Build(assemblies, retiredIds, references)`. See [`oxql-semantics.md`](src/docs/oxql-semantics.md#references). A target on another host is a remote reference: its id carries the owning service's prefix (`vehicle.vehicle`); an id without a prefix that is no entity of this host is the build finding `reference-target-unprefixed` and emits no reference. The model marks a remote reference and the host must know the owner (`IRemoteQueryClient.IsConfigured`), otherwise the host logs one error per missing service, with the configuration keys to add (`InternalHosts:<service>`, and `InternalApiVersions:<service>` for an owner that does not answer on `v1`), and refuses to start in `Development`, `Local` and under continuous integration (the `CI` or `TF_BUILD` variable, read once at registration into `OxQLEndpointOptions.ContinuousIntegration`). `Startup:StrictRemoteReferences` (or `OxQLEndpointOptions.StrictRemoteReferences` in code, which wins) states it for the host instead: `true` refuses in every environment, `false` in none.
- **Addon bags.** An extendable entity carries an `addon` dictionary. A key the organisation has defined binds with the definition's kind and is compared by its value, read wrapped or plain and converted to that kind; an undefined, retired or `object` key is `unknown`.

## A request in one look

```jsonc
POST /oxql/query
X-OxQL-Contract: 2

{
  "entityType": "logistics.shipment",
  "variables": { "from": "2026-01-01T00:00:00Z" },
  "pipeline": [
    { "match": { "isDeleted": { "eq": false }, "createdAt": { "gte": { "$var": "from" } } } },
    { "resolve": { "path": "vehicleId", "as": "vehicle" } },
    { "project": { "id": 1, "number": 1, "vehicle.id": 1, "vehicle.matchCode": 1 } },
    { "sort": [{ "number": "asc" }] },
    { "page": { "limit": 50, "count": true } }
  ]
}
```

```jsonc
{
  "items": [ { "id": "…", "number": "S-1", "vehicle": { "id": "…", "matchCode": "V-1" } } ],
  "pageInfo": { "hasNextPage": true, "nextCursor": "…", "count": { "state": "exact", "value": 734 } }
}
```

Stages run as written, in the order `match lookup resolve unwind group project sort page`, and
every path is checked against the shape the previous stages produced. A refusal is a
`validation_error`, `access_denied`, `not_executable`, `timeout`, `rate_limited` or `internal_error` envelope
with a closed list of codes; every binding error is reported at once. Details, every stage
and every code: [`src/docs/oxql-query-syntax.md`](src/docs/oxql-query-syntax.md).

## Endpoints

| route | what |
|---|---|
| `POST /oxql/query` | One request; 200 with rows, or the refusal envelope with its status (400, 403, 413, 422, 504, 500). |
| `POST /oxql/batch` | `{ "queries": [ <request>, … ], "maxTimeMs"? }`; 200 with `{ "results": [ … ] }` in order, each entry a full success body or a refusal envelope. The batch itself is refused with 400: more than `Limits:MaxBatchQueries` queries (`BATCH_TOO_LARGE`), a member it does not have, a body without `queries`. Queries run sequentially on one host. |
| `GET /oxql/health` | Anonymous. `{ "status", "service": "oxql", "engine": { "version", "contract": 2 }, "capabilities": [ … ], "limits": { … }, "remote": [ { "service", "configured", "reachable", "contract"?, "engineVersion"?, "usable"?, "reason"?, "references"? } ], "model": { "entities", "degraded", "reason"? } }`. `engine.contract` 2 is the marker of this package: every contract 2 construct and the explain answer. Capabilities, only what depends on the host: with a remote client `resolve.remote`, `semiJoin`, `resolve.chain`, `lookup.remote`; `explain` and `compat.v1` when enabled. The two lists are read per caller: a contract 1 caller reads what the legacy pipeline honours (`batch`, `compat.v1` and ten limits), and on a host that answers contract 1 by the rewrite first (`Compat:Legacy:Always=false`) `batch`, `group.page`, `page.offset`, `any` ahead of the host's own. `status` is `degraded` when a referenced service is not configured or did not answer when last measured. For a contract 2 caller it is also `degraded` when a service answered without speaking contract 2 (`usable: false` with `reason` `notConfigured`, `unreachable` or `engine`; a contract 2 caller reads these and the owner's `contract` and `engineVersion`, a caller without the header the first three members), when an owner does not publish an entity this host declares a reference to (`references.unknownTargets`, checked in the background against the owner's schema document where the remote client can read it), and when the host's entity model is what a failed build left or the provider has none (`model.degraded`; a model without entities is not degraded unless its provider says so). The answer never waits for another service: `reachable` is the last measurement, refreshed in the background at most once per `Cache:HealthProbeTtlSeconds`, and absent until the first one has finished. `?shallow=true` leaves `remote` out and starts no measurement; it is the form one host asks of another. |
| `POST /oxql/explain` | On by default; 404 while `Explain:Enabled` is false. Takes a query or the envelope `{ query, include?, shape?, remote?, catalog? }` and never executes it. Answers 200 with `valid`, every error, each stage with its placement and the shape of the row after it, the aliases, the types of the row's roots by reference to the services' schema documents (entity, service, revision) with a rule per root and stage that says where the members stand (`include: ["types"]` writes the member rows and their flags out for a caller without schema documents), the result columns, the owners asked, engine-behaviour notes, and on request the plan (`include: ["plan"]`: the canonical bound form, the emitted page and count stages, the collation, the owner queries) and the index advisory (`include: ["indexes"]`, which reads only `listIndexes`). Rate-limited per user (429 with `Retry-After`) and bounded in what one explain may ask of other services. See [`oxql-operations.md`](src/docs/oxql-operations.md#post-oxqlexplain). |

Every request body is capped at `Limits:MaxRequestBytes` (413 `REQUEST_TOO_LARGE`).

## Contract header and compatibility mode

Clients send `X-OxQL-Contract: 2`. While `Compat:Enabled` is true (the default) the header
decides the contract: absent or empty is contract 1, `1` and `2` are themselves, and any other
value is 400 `UNKNOWN_REQUEST_MEMBER` with `params.reason: "contract"`, on `query`, `batch` and
`explain`. With `Compat:Enabled` false the header is not read and every request is contract 2.

Two things can answer a contract 1 request:

- **The legacy pipeline (the default).** Contract 1 requests are answered by a pipeline ported
  from the 1.1 query path, so that existing callers get the answers they got: the stored
  documents under their stored names, the contract 1 envelope, cursors, count and refusals. The
  caller's organisation is matched before any stage of the request and in the filter of every
  `lookup`, and every database call carries a time limit. It is temporary:
  [`src/docs/LEGACY.md`](src/docs/LEGACY.md) says what it answers and guarantees, what a host can
  set and how it is removed. Every request it answers is logged under `OxQL.Compat.Legacy`, so a
  host can see who still calls without the header.
- **The compatibility rewrite** (`Compat:Legacy:Always=false`, the published 2.0 behaviour of
  contract 1): the request is rewritten into contract 2 spelling and run on the contract 2 engine
  (entity ids without regard to case, storage-spelled paths resolved against the model, the v1
  type-hint operands, rows in the v1 encoding); the legacy pipeline then answers only what the
  rewrite cannot express. Each request the rewrite handles is logged under `OxQL.Compat`. With
  `Compat:Legacy:Enabled=false` the rewrite answers alone and refuses what it cannot express
  (`LEGACY_STAGE_UNSUPPORTED`, `UNKNOWN_PATH`).

A missing header is the likeliest mistake when a contract 2 query is pasted into a report data
source. On the rewrite path every refusal a contract 1 request receives for a contract 2 construct
ends its message with "This request was read as contract 1 because it carries no
'X-OxQL-Contract: 2' header."; on the legacy pipeline such a request is read as contract 1
(members it does not know are ignored, paths in the model's spelling match nothing).

## Dynamic entities

A host may have entities it does not declare in code: ones its users define at runtime, per
organisation (a data structure someone designs, the result a job writes). A contract 2 request
queries such an entity like any other: `match`, `sort`, cursor paging, `project`, counts, `group`,
`unwind`, `values`, explain and batch behave as on an entity of the host's own model, and the rows
are scoped to the caller's organisation the same way.

```csharp
// "analytics" is the host's namespace: the first segment of every entity id it has.
// "ds_" is the prefix: what the name of every dynamic entity starts with ("analytics.ds_trip_cost").
builder.Services.AddOxQLDynamicEntities<MyDynamicEntitySource>("analytics", "ds_");     // resolved per request
// or: builder.Services.AddOxQLDynamicEntities("analytics", "ds_", services => new MyDynamicEntitySource(…));
```

**Namespace and prefix.** A dynamic entity's id is `<namespace>.<prefix><rest>` with a rest that is
not empty, so it is never the id of an entity the host declares in code. Both are named where the
source is registered, and both are required:

- The **namespace** is the one the host's own entities are under. A host that has entities of its
  own and none under the namespace it registers here does not start; a host without entities of
  its own names the namespace itself.
- The **prefix** is `[a-z][a-z0-9_]*`, at most 16 characters (`DynamicEntityComposer.IsPrefix`,
  `MaxPrefixLength`). A registration without one (`null`, empty) or with one outside that grammar
  throws an `ArgumentException` that says so, and the host does not start. Nothing else bounds an
  id: a name of the prefix and 64 further characters is an entity like any other.
- **No entity the host declares in code is named with the prefix.** A host that declares an entity
  under the namespace of its dynamic entities whose name starts with the prefix (`analytics.ds_x`,
  also as a retired id) does not start, and the message names the entities. A host with entities
  under several namespaces is checked in the namespace of its dynamic entities only: the same
  name under another namespace is no dynamic entity's.
- A host that registers an `IDynamicEntitySource` by hand, without `AddOxQLDynamicEntities`, has
  neither and does not start.

Where a host's model is built only after the start, the checks against the model run before the
first set is composed: its contract 2 requests are answered 500 `INTERNAL_ERROR` instead and the
log says why. `DynamicEntityModels.Namespace` and `Prefix` (the singleton the registration adds)
and `DynamicEntityComposition.Namespace` and `Prefix` say what the host registered, for a host that
announces them (the wire name of the prefix is `prefix`).

The host implements `IDynamicEntitySource` (`OxQL.Model.Dynamic`):

| member | when it is called | what it answers |
|---|---|---|
| `CacheKeyAsync(organisation, ct)` | once on every contract 2 request of an organisation (a batch is one request), and once more after every read of the set | a text that changes whenever the organisation's set does, or `null` when the organisation defines nothing. **Equal keys mean equal sets** (below). It is asked every time, so it must be cheap |
| `ReadAsync(organisation, ct)` | when the key is not the one the host last composed for that organisation | `DynamicEntitySet(Types, Storage)` as the set is when it is read: the entries as the `types` object of a schema document, and per entity id where its rows are stored (`EntityStorage(collection, database?)`) |

**What a key has to be.** The engine keeps what it composed under the key and uses it again
whenever the source names that key, also after it named others in between. So a key names one set:
a version or a time of last change that is never reused, or a digest of everything `ReadAsync`
answers (the storage included), which comes back when a change is undone and then names the set it
named before. A count of definitions, a time of coarse resolution or a hash of a part of the set is
no key: two sets would share it.

The key and the set are two answers, and the set may change between them. The engine therefore
asks for the key again after a read and keeps the composition only under a key the source named
before the read and after it. Where the key is another one after the read, the set is read again
under that one, three times at most; a set that changed during every read is answered as it was
read last, to the request and to the ones that waited for it, and is not kept, so the next request
reads again. A key that is `null` after a read answers them that the organisation has no dynamic
entity. That is one more question for the key per composition, not per request. (What the engine
cannot tell apart is a set that changed and changed back while one read ran and whose read answered
the state in between; a source whose `ReadAsync` reads the set in one consistent view does not
have that case.)

**The model of a request.** The engine composes the host's own model with what it accepts of the
organisation's set (`DynamicEntityComposer.Compose`) and binds the request against the result. The
host's entities are shared by reference and never written; an organisation sees its own dynamic
entities and nobody else's, also where two organisations use the same id. A request asks for the
cache key once: the queries of a batch all bind against the set as the batch found it, whatever
the source says in between. A composition is kept per organisation for as long as the cache key
stays (`Dynamic:CachedOrganisations` organisations, the ones used last; one whose set is being read
is never dropped, so a host is above that number for as long as more reads run at once than it
keeps), and requests that arrive together read a set once.

What the source throws is answered as 500 `INTERNAL_ERROR`, and so is a source that does not
answer within `Dynamic:ReadTimeoutMs`, for every question for the key and every read of the set on
its own (the token it is handed ends then, and a source that does not honour it is left behind all
the same). A batch's `maxTimeMs` does not cut a read short: the read serves every request of the
organisation and has this deadline of its own, and a query of the batch runs under what is left of
the batch's time once the source has answered. The requests that
waited for a read that failed fail with it, at once: nobody reads again for them. Nothing is kept
of a failure, so the next request reads again. Only a read whose own caller gave up is taken over
by a request that waited for it.

**The subset.** A dynamic entity is described in a subset of the schema document's pool format, and
the subset is closed: a member of the format that is not named here leaves the entry out.

```jsonc
{
  "analytics.ds_kpi_daily": {                               // <namespace>.<prefix><rest>, each segment [a-z][a-z0-9_]*
    "displayName": "Daily KPI", "description": "…",         // optional
    "entity": true,
    "properties": [
      { "name": "id", "storageName": "_id", "kind": "guid", "nullable": false },                    // the key
      { "name": "organizationId", "storageName": "OrganizationId", "kind": "guid", "nullable": false },   // the scope
      { "name": "trips", "storageName": "trip_count", "kind": "long", "nullable": true },
      { "name": "route", "storageName": "route", "kind": "object", "type": "#/types/t_kpiRoute", "nullable": true },
      { "name": "tags", "storageName": "tags", "kind": "array", "of": { "kind": "string" }, "nullable": true }
    ]
  },
  "t_kpiRoute": { "properties": [ { "name": "from", "storageName": "origin", "kind": "string", "nullable": true } ] }
}
```

- **Ids.** An entity id is under the host's namespace, its name (the segment after the namespace)
  starts with the host's prefix and goes on after it, and it is no id, retired id or pool id of the
  host's own model. An entry named without the prefix is left out (`dynamic-entity-prefix-missing`)
  whatever else it says, and the entries beside it stay. A structural type is `t_<name>`, carries
  no prefix and is not in the host's pool; an entity holds structural types of its own set only,
  and no type holds itself.
- **Members.** `name` (`[a-z][a-zA-Z0-9_]*`, once per entry), `storageName` (once per entry, without
  `.`, `$`, `*` and `#`, and not starting with `__`: the engine keeps fields of its own under such
  names on a row while a pipeline runs, and removes them), `kind` and `nullable` are required;
  `displayName`, `description`, `constraints` (`maxLength` on a string, `min`, `max`, `pattern`)
  and `deprecated` (`since`, `replacedBy`, `note`) are optional. A name and a text are text: an
  escape that is half of a surrogate pair (`"\ud800"` on its own) leaves out the entry it stands in.
- **Kinds.** `string`, `long`, `decimal`, `bool`, `date`, `dateTime`, `guid`, `object` (with
  `type`), `array` (with `of`: any of the others, no array of arrays) and `unknown`. The host stores
  each as the engine reads a member of that kind: a string, an Int64, a Decimal128, a boolean, a
  BSON date, a binary guid of subtype 4. An `unknown` member is projectable and takes `exists`,
  nothing else.
- **A `date`** is a day of the calendar (`YYYY-MM-DD` as an operand and in a row) and is stored as
  a BSON date at 00:00:00.000 UTC of that day. That is the host's to keep: a row stored at another
  time of day (a local midnight written as its UTC instant, a timestamp) is read as the UTC day it
  falls on, `eq` and `in` do not match it, and `group` and `values` keep it apart from the rows of
  that day. There is no tolerant mode and no diagnostic, so the host conforms what it writes. A
  member that holds an instant is a `dateTime`.
- **Key and scope.** The key is the member `id`: a guid, never null, stored under `_id`. The rows
  are scoped by the member `organizationId`: a guid, never null, under any storage name. An entity
  without either is left out: the engine never reads a collection it cannot scope.
- **Storage.** A collection name is not empty, holds no `$` or NUL and does not start with
  `system.`; a database name is optional. Two organisations may share a collection: the scope keeps
  their rows apart.
- **Limits.** `Dynamic:MaxEntities` entities per organisation: the entities are taken in the order
  of their ids, one that is left out for another reason takes no place, and the ones past the limit
  are left out. `Dynamic:MaxPaths` paths per entity, none deeper than 32 segments: reading an entity
  stops at the limit, so one that is left out for its paths has cost the host no more than that.
  The two also bound the work of one composition, since an entity that is left out takes no place
  and a set may hold any number of them: the paths read for every entity, accepted or left out,
  count against `2 × MaxEntities × MaxPaths` (400 000 by default, `DynamicEntityComposer.WorkOf`),
  and once that many are read the entities that follow in the order of the ids are left out unread
  (`dynamic-limit-exceeded`, detail `work`), whatever they are. A set within the two limits never
  reaches it: its accepted entities take at most half, which leaves room for `MaxEntities` entities
  that are each read to the limit and left out.
- **Not in this version.** References (so no `lookup` and no `resolve` reaches or leaves a dynamic
  entity: `LOOKUP_NOT_DECLARED`, `RESOLVE_NOT_DECLARED`), aliases and retired ids, addon bags, item
  collections, enums, dictionaries, variants, and the kinds `int`, `double`, `timeSpan` and
  `binary`. Contract 1 does not see a dynamic entity at all (`UNKNOWN_ENTITY`, on the rewrite and
  on the legacy pipeline).

**What is left out.** An entry that breaks a rule is left out with a build finding, and the rest of
the set answers. Nothing a set contains fails a request or the host: a set that cannot be read at
all (it is not an object of entries, or reading it throws) is refused whole with one finding, and
the organisation's requests bind against the host's own model. The findings come in one order
however the set is written: an id that cannot be read, the entries that break a rule of their own
in the order of their ids, then the entities left out for a type they hold, their storage or a
limit, in the order of theirs. The host logs each composition once
(`OxQL.AspNetCore.Dynamic.DynamicEntityModels`): a warning with the organisation, how many entities
were accepted and how many findings there are, then one line per finding (the first twenty); a set
accepted whole is a debug line.

A host that checks a definition when it is saved refuses there what a request would leave out.
`DynamicEntityModels.Compose(set)`, on the singleton the registration adds, composes a set exactly
as a request of this host would: with the host's own model, under its namespace and prefix and
with its configured limits. It reads nothing from the source and keeps nothing, and the
composition it returns carries the findings. (`DynamicEntityComposer.Compose` is the same for a
model, a namespace, a prefix and limits handed in: `DynamicEntityOptions`, where `Namespace` and
`Prefix` are required.) The codes (`BuildCodes`):

| code | what it says |
|---|---|
| `dynamic-set-unreadable` | the set is not an object of entries, or reading it failed (the message names the kind of failure, not its text); none of it is described |
| `dynamic-id-invalid` | an id is neither an entity id under the host's namespace nor `t_<name>`, the entry's `entity` marker does not fit its id, or the id cannot be read as text (the finding then names the namespace) |
| `dynamic-entity-prefix-missing` | an entity id is under the host's namespace and its name does not start with the host's prefix, or is the prefix and nothing more (detail: the prefix). It is the entry's only finding: an id without the prefix is judged no further |
| `dynamic-id-taken` | an id is one of the host's own model (an entity, a retired id, a pool type), or the set names it twice. With the prefix no entity id of a host that started is one of its own; the rule stays for a pool type, for a set that names an id twice, and for a model handed to the composer directly |
| `dynamic-limit-exceeded` | more accepted entities than `MaxEntities` (detail `entities`), an entity with more paths than `MaxPaths` or a path deeper than 32 segments (detail `paths`), or an entity that follows, in the order of the ids, entities for which `2 × MaxEntities × MaxPaths` paths were read already (detail `work`; it is left out unread) |
| `dynamic-entity-storage-missing` | no collection for the entity, or a name MongoDB does not take |
| `dynamic-entity-key-invalid` | the key is not `id`, a guid that is never null, stored under `_id` |
| `dynamic-entity-scope-invalid` | no `organizationId` that is a guid and never null |
| `dynamic-member-invalid` | a member is not described as the subset asks (name, storage name, `nullable`, a constraint), is stored under a name starting with `__`, or the entry holds a name or text that cannot be read as text |
| `dynamic-kind-unsupported` | a member has a kind a dynamic entity cannot have, or none |
| `dynamic-feature-unsupported` | an entry uses a part of the format that is not in the subset, or states something other than what follows from its members |
| `dynamic-type-unresolved` | an entry points at a type that is no structural type of the same set, was itself left out, or holds itself |

**What a reader is told.** The engine writes the accepted set in canonical form
(`DynamicEntityComposition.Types`: ids ordinally sorted, the members of an entry in the format's
order, what follows from the members written out, a `storageName` where it is not the one a reader
of a schema document derives from the name, no whitespace) and names it by the hash of that text
(`Revision`, `sha256:…`). Explain carries it as `revision.entities[<namespace>]`, under the
namespace the dynamic entities are registered for, whenever the asking organisation has an
accepted dynamic entity, and a type reference of a dynamic entity names it as `entitiesRevision`
where a static one names `schemaRevision`. An organisation of which no entity is accepted (it has
no set, an empty one, or one the engine left out whole) has no `revision.entities`: a reader that
holds a set that is not empty reads the absence as a change and loads the text again. The engine
has no endpoint for the text itself: a host publishes it (the Simplic base package does, as
`GET /schema/entities`), and a caller whose copy has another revision loads it again. Where rows
are stored is no part of it.
The meter counts every dynamic entity under one `entity` tag, `(dynamic)`. `GET /oxql/health` and
the check of remote references speak of the host's own model.

## Configuration (`OxQL` section)

Every `Limits` value is published on `GET /oxql/health`; the Simplic base package also puts the
fifteen a caller checks a request against before sending it into the schema document's `limits`.
Where each limit is enforced, and how it reaches calls between services, is in
[`src/docs/oxql-operations.md`](src/docs/oxql-operations.md#limits).

| key | default | notes |
|---|---|---|
| `Compat:Enabled` | `true` | contract 1 for requests without the header |
| `Compat:Legacy:Enabled` / `Always` / `OrganisationPath` / `AllowedLookupSources` / `MaxTimeMs` | `true` / `true` / `OrganizationId` / empty / 600 000 | the legacy pipeline of contract 1; see [`LEGACY.md`](src/docs/LEGACY.md#what-a-host-can-set) |
| `Explain:Enabled` | `true` | `POST /oxql/explain` answers |
| `Explain:RemoteTimeoutMs` / `TimeoutMs` | 1 500 / 2 000 | explain's wait for owners in all / the wall time of one explain |
| `Explain:DefaultShapeDepth` / `MaxTypeMembers` / `MaxAnswerBytes` | 2 / 300 / 262 144 | with `include: ["types"]`, levels of member rows listed / member rows per type; the size an answer is trimmed to |
| `Explain:MaxOwnerServices` / `MaxOwnerCalls` | 4 / 8 | owner services one explain asks / owner calls it causes in all |
| `Explain:RatePerMinute` / `RateBurst` / `MaxConcurrentPerUser` / `MaxConcurrentPerHost` / `MaxConcurrentPerCaller` | 120 / 30 / 2 / 8 / 4 | the rate and concurrency of explain, per user, per host and per calling service; more is 429 |
| `Explain:MaxRequestBytes` / `MaxStages` / `MaxCatalogEntries` / `MaxShapeDepth` / `MaxBatchChecks` | 65 536 / 30 / 10 / 3 / 64 | the largest explain body (413 before it is read) / the stages an explained query may carry / the `catalog` entries and the `shape.depth` one explain may ask for (400 `EXPLAIN_LIMIT`) / the checks one internal explain carries |
| `Explain:OwnerRatePerMinute` / `OwnerRateBurst` | 20 / 5 | the explains of one user that may call owners, charged at the first owner call; over it an explain is answered from what is kept (`cache.complete: false`, note `EXPLAIN_LIMIT` `ownerRate`), never 429 |
| `Limits:MaxPageSize` / `DefaultPageSize` | 500 / 100 | the page a request may ask for / gets without a limit (`DefaultPageSize` is clamped to `MaxPageSize`) |
| `Limits:MaxPipelineStages` | 20 | caller stages; the engine's scope stage does not count |
| `Limits:MaxLookupStages` / `MaxUnwindStages` / `MaxResolveStages` | 5 / 5 / 8 | resolve stages bound on this host; continued stages count at their owner |
| `Limits:MaxContinuedStages` | 8 | stages continued under one keyed or remote alias; clamped to `MaxPipelineStages` |
| `Limits:MaxFlattenDepth` | 5 | levels an `unwind` with `flatten` descends; clamped to 1–12 |
| `Limits:MaxReportPageSize` / `MaxReportedRows` | 5 000 / 50 | the page of a `strict` request without cursor or offset / rows one outcome diagnostic lists |
| `Limits:MaxGroupFields` / `MaxProjectionFields` | 40 / 500 | keys and aggregates of one `group` together / paths of one projection |
| `Limits:MaxValuesLimit` / `Values:DefaultLimit` / `Values:ScanRows` | 500 / 100 / 50 000 | of a `values` stage (the distinct values of a path, a set filter's list): the most values answered / those answered without a `limit` / the most rows read for them, after which the answer says `VALUES_SCAN_CAPPED` |
| `Limits:MaxConditions` / `MaxVariables` | 200 / 64 | leaf conditions, lookup and resolve filters included |
| `Limits:MaxFilterEntries` | 64 | entries the `filter` of one contract 2 request carries (`MAX_FILTER_ENTRIES_EXCEEDED`) |
| `Count:StepRows` / `BudgetMs` / `MaxBudgetMs` | 1 000 / 500 / 5 000 | the count step beside a contract 2 page: the rows it counts before it stops (above them the count is a lower bound) / the time it has / the longest a request may ask for with `page.count.budgetMs` |
| `Limits:MaxOffset` | 5 000 | the largest `offset` (contract 1 on the rewrite path and internal calls; a contract 2 page has a cursor only) |
| `Limits:CountCap` | 100 000 | above it `totalCount` is the cap and `totalCountCapped` true (contract 1 on the rewrite path and internal calls); the ceiling of a contract 2 count |
| `Limits:MaxSemiJoinIds` | 5 000 | a larger semi-join is refused, never truncated; never above `MaxOffset`, which clamps it (the ids are read from the owner by offset), and at least 1 |
| `Limits:ResolveKeyChunk` / `MaxResolveKeys` | 500 / 10 000 | keys per owner query (never above `MaxPageSize`, which clamps it) / keys asked of owners per request, over every keyed stage |
| `Limits:MaxRequestBytes` / `MaxBatchQueries` / `RegexMaxLength` | 262 144 / 10 / 200 | |
| `Limits:MaxLookupLimit` | 100 | rows one lookup returns per parent |
| `Execution:MaxTimeMs` | 10 000 | `maxTimeMS` on every aggregate, clamped to 60 000; a timeout is 504 `QUERY_TIMEOUT` |
| `Execution:ClientDeadlineMarginMs` | 5 000 | how long after an aggregate's `maxTimeMS` the host waits for the database's answer before it gives the aggregate up and answers 504 `QUERY_TIMEOUT` itself. The deadline is wall-clock on the host, so server selection, the wait for a pooled connection and the transfer of the rows count against it; below 0 switches it off, and the database keeps to its `maxTimeMS` either way |
| `Execution:ResolveTimeoutMs` | 2 000 | budget of one plain remote resolve call, clamped to the effective `MaxTimeMs` |
| `Execution:ChainTimeoutMs` | 6 000 | budget of one owner call carrying continued stages or a typed, item, converted or element-wise resolve (the time left less 50 ms, at most this), clamped to the effective `MaxTimeMs` |
| `Execution:BatchConcurrency` | 4 | queries of one internal batch that run at once (1 to 16); a public batch runs one after another |
| `Execution:AllowDiskUse` | `true` | a sort or group over the server's memory limit spills to disk and finishes slowly; when `false`, it is 422 `QUERY_TOO_EXPENSIVE`; unset in code (`null`) leaves the server's default |
| `Execution:TimingDetail` | `true` | whether a contract 2 caller may ask for the breakdown of a request's time (the `timing` member: entities read, documents and bytes per command, owners asked, build); `false` answers none, whoever asks; `Server-Timing` is sent either way |
| `Execution:SlowQueryMs` | 1 000 | a request whose whole time (binding, aggregates, count, remote resolves) exceeds it is logged at warning level with the entity, the stage kinds, whether a regex, an unbounded sort, a count or a remote resolve was involved, the duration and the row count — never an operand; `0` turns the line off |
| `Representation:GuidTolerant` | `false` | also match legacy subtype 3 and string guids |
| `Representation:DecimalMode` | `tolerant` | match Decimal128 and string decimals; `typed` after a migration |
| `Representation:Collation:Locale` / `Strength` | `de` / `1` | the collation a contract 2 string comparison, sort and group key folds under; strength 1 folds case and accents, 2 case only, 3 and above tell both apart (clamped to 1–5; an empty locale falls back to `de`) |
| `Cache:ResolveTtlSeconds` / `OwnerFetchCacheMaxEntries` | 60 / 50 000 | resolved rows of the keyed fetch and, apart, semi-join ids |
| `Cache:NegativeResolveTtlSeconds` | 10 | how long a key an owner answered as not found is cached; a `strict` request reads past it; `0` caches none |
| `Cache:AddonDefinitionTtlSeconds` | 30 | a host's addon definition cache |
| `Cache:HealthProbeTtlSeconds` | 10 | how long `/oxql/health` reuses the last reachability measurement |
| `Cache:OwnerUnavailableTtlSeconds` | 5 | how long an owner that did not answer (no connection, no answer within its call budget, HTTP 404 on the internal query route) is not called again: its aliases are `null` at once instead of after the call budget, with the code and `params.reason` of the call that failed (`RESOLVE_UNREACHABLE`, or `RESOLVE_TIMEOUT` after a timeout) and `params.remembered`; `0` remembers nothing |
| `Dynamic:MaxEntities` / `MaxPaths` / `CachedOrganisations` | 200 / 1 000 / 256 | on a host with dynamic entities: the entities of one organisation that are accepted / the paths one of them may have (what is past either is left out with a build finding; one composition reads at most `2 × MaxEntities × MaxPaths` paths over all the entities of a set, the ones it leaves out included) / the organisations whose composed model the host keeps, the ones used last (one whose set is being read is never dropped) |
| `Dynamic:ReadTimeoutMs` | 10 000 | how long the host's `IDynamicEntitySource` may take to answer, for every question for the cache key and every read of the set on its own (one composition asks for the key again after each read and reads at most three times); past it the request, and every request waiting for the same read, is 500 `INTERNAL_ERROR`. 0 or less: no deadline |
| `Cursor:SigningKey` | — | required; the host does not start without it; cursors are HMAC-signed with a key derived from it |
| `Startup:StrictRemoteReferences` | unset | whether a declared remote reference into a service the host has no `InternalHosts` entry for stops the host from starting: `true` in every environment, `false` in none (the error line per service and health's `configured: false` stay); unset, it stops in `Development`, `Local` and under continuous integration |

The flat 1.x key names `MaxPageSize`, `DefaultPageSize`, `MaxPipelineStages`, `MaxLookupStages`,
`MaxUnwindStages`, `MaxGroupFields`, `MaxProjectionFields` and `RegexMaxLength` are still bound,
directly under `OxQL`, onto the same `Limits` values. A limit set above the one it depends on is
clamped at registration, and the adjustment is logged as a warning when the engine is built.

The Mongo connection (`ConnectionString`, `DatabaseName`, `IncludeErrorDetails`,
`ScanAssemblies`) is configured on `AddOxQLMongo`, not in the section.

## Guard rails

Every aggregate runs with `maxTimeMS`; every cap above has a code; no JavaScript ever reaches
Mongo; a `regex` operand passes a static check (no nested quantifiers, no backreferences) and
the length cap, and an unanchored pattern is diagnosed as `REGEX_UNANCHORED`. The
organisation scope is one typed equality on one indexed field on every query and inside every
`lookup` and local `resolve` sub-pipeline; a keyed fetch's owner query, and every stage continued
in it, is executed by the owning service (or this host in process) under its own scope for the
forwarded organisation. Driver errors map to 504 `QUERY_TIMEOUT` (code 50), 422
`QUERY_TOO_EXPENSIVE` (code 292) and 500 `INTERNAL_ERROR` (details only with
`IncludeErrorDetails`).

Under contract 2 a string comparison, sort or group key folds case and accents under the
`Representation:Collation`. The aggregate carries the collation only when something folds; a
request over other kinds is emitted exactly as before. A comparison that opts out with
`caseSensitive` inside such an aggregate is an anchored pattern, which the collation does not
reach; `startsWith` under the collation is a range, `contains` and `endsWith` stay patterns
with the `i` flag and fold case only; the engine never inspects indexes, so every form is
correct on a collection with no index but `_id`. A join on a string key compares the key byte
for byte again inside the join, so ids never fold; a guid or binary key is untouched.

## Joins across services

`resolve` follows a declared reference. A simple reference onto a local entity compiles to an
indexed `$lookup` in the aggregate. Every other resolve runs as a **keyed fetch** after the page is
fixed: the engine collects the page's keys, asks each target's owner for them in ordinary OxQL
queries (per owning service one call to the owner's internal batch route through
`IRemoteQueryClient`, keys chunked by `Limits:ResolveKeyChunk`; a local target in process), and
assigns the answers per row. Answers are cached per target, organisation, key and the substituted
owner query for `Cache:ResolveTtlSeconds`. A `match` on a member of a plain remote alias is a
semi-join: the owner is asked for the matching ids first, and binds the condition under its own
default; `caseSensitive` travels to it as the caller wrote it (a contract 1 caller's `ignoreCase: true` as `caseSensitive: false`). Explain has the
owner bind that same query (never run it), so a condition the owner refuses is refused by explain
as by a run, with the owner's code where the caller wrote the condition.

A `resolve` or `lookup` on an alias another service returned is **continued**: it rides in the
query sent to that owner, which binds it with its own model and answers enriched rows, and so on
through a third service. The internal call gains no header: a forwarded query always carries fewer
join stages than the one that produced it, the time rides on the batch's `maxTimeMs`, `strict` is in
the body. The only new wire member is `keyedBy`, which groups an owner's answer per key (two
records at most, the second meaning `ambiguous`) and is accepted only on the internal route. Every
owner an origin reaches runs this package and is listed in `InternalHosts`: an owner needs the
internal routes (`internal/oxql/batch`, `internal/oxql/explain`). Any other service's entities
stay unknown or unavailable to origins (`UNKNOWN_ENTITY`, `RESOLVE_UNAVAILABLE`).

An owner refusal becomes the caller's 422 `RESOLVE_REFUSED` with the owner's errors mapped to the
caller's stages, paths and `filter` entries, as explain says them; a timeout or an unreachable owner yields `null` under the alias and a
`RESOLVE_TIMEOUT` / `RESOLVE_UNREACHABLE` diagnostic (the message says whether the owner answered
with an HTTP error or was not reached at all); a semi-join whose owner does not answer is 422
`RESOLVE_UNAVAILABLE`. Each join's outcome (`resolved`, `ambiguous`, `reference_null`, `excluded`,
`not_applicable`, `not_found`, `invalid_key`, `owner_unanswered`) is reported by `onMissing` and
refused under `strict`; a resolve that names it (`outcomeAs`) carries it on every row. The details: [`oxql-semantics.md`](src/docs/oxql-semantics.md#chains-across-services)
and [`oxql-operations.md`](src/docs/oxql-operations.md#keyed-fetch-and-remote-continuation).

## Addon definitions

An extendable entity's `addon` bag is untyped storage; an organisation declares what its keys
hold through the host's addon definition API (the base package's `AddonDefinition` controller
and `GET /schema/addons`). The engine reads the definitions per request through
`IAddonDefinitionSource`: a defined key of kind `string int long double decimal bool date
dateTime guid` is filterable and sortable (sorting is diagnosed with `SORT_ON_ADDON`). It is read
wrapped (`{ _t, _v }`, as the driver writes a decimal or a dictionary) or plain and converted to
its kind with MongoDB's `$convert`, by its rules (text holding a number is that number; any number
but zero and any text is `true`); a value that does not convert counts as empty. A `guid` key is
compared as binary or as its text, and a `date` key is a `dateTime`, published so: it holds the
instant its writer stored. Filters, sorts and aggregates read the same converted value; a
condition on a defined key is an expression read per row, which no index serves. A definition
with a closed `values` list admits only its values on `eq`, `neq`, `in` and `nin`
(`UNKNOWN_ENUM_MEMBER` otherwise). A key of kind `object`, a retired key and an undefined key are
`unknown`.

## Studio console

`AddOxQLStudio` plus `app.MapOxQLStudio()` serves a slim developer console for one service: a
Monaco editor on one scratch query, **Run** (`/query`, or `/batch` for a body of
`{ "queries": [ … ] }`), **Explain** and **Indexes** (explain without and with
`include: ["indexes"]`: markers from `errors`, `valid: false` shown as an answer, stages, notes,
owners, result columns, diagnostics, the bound form and the emitted stages), the health panel, and
a credential field. It always sends `X-OxQL-Contract: 2`. The full studio (catalog, builder,
workbench) is the Angular OxQL Studio; `StudioAppUrl` links to it.

- **Route.** `OxQLStudioOptions.RoutePath` (default `/oxql`) is relative to the request's path
  base (`UsePathBase`): the shell is served at `{pathBase}{RoutePath}` and the assets at
  `{pathBase}{RoutePath}/{asset}`, both anonymous. It may equal the API's path: the asset route
  matches only names of word characters and dashes ending in `.js`, `.css` or `.svg`, and never
  `health`, `query`, `batch` or `explain`. The Simplic base package sets `RoutePath = "/oxql"`, so
  the console sits at `{pathBase}/oxql`.
- `ApiBasePath` (default `/OxQL`) is the API the console calls and `SchemaBasePath` (default
  `/schema`) the schema it reads the entity ids from, for completion only; both are prefixed with
  the path base in the page. `Title` and `MonacoCdnBase` (jsDelivr by default; self-host it where
  the CDN is not reachable) complete the options.
- **Explain.** `EnableExplain` (default `true`) shows the Explain and Indexes buttons; they are also
  hidden when `/health` does not list the `explain` capability. It should match
  `OxQL:Explain:Enabled`, and the host logs a warning when the console is mapped and the two differ.
- **Credential.** A bearer pasted in the page is kept in `sessionStorage` per service, shown with
  its decoded claims and a warning before it expires, sent only to this service's API and never
  logged. The scratch query is kept per service in `localStorage`; the tabbed studio's stored query
  is taken over once and its stored bearer deleted.

## Sample host and tests

`src/OxQL.Sample` is a minimal host (`dotnet run --project src/OxQL.Sample`, path base
`/vehicle-api/v2`, organisation from an `OrganizationId` header for demonstration, the console
at `/vehicle-api/v2/oxql`). It has no `/schema` endpoint, so the console offers no entity
completion there. With `Sample:DynamicEntities:File` set to a JSON file (`dynamic-entities.sample.json`
beside the project is one) it also has dynamic entities, read from that file again whenever it
changes: `vehicle.ds_kpi_daily` then answers like `vehicle.vehicle` (the Sample's prefix is `ds_`).

```bash
dotnet test src/oxql.slnx
```

The tests cover the model builders (CLR against document equivalence over the vendored
schema documents in `src/OxQL.Tests/Fixtures/schemas`), generated binding cases over every
entity, path, kind and operator, golden compiled pipelines, the executor and remote resolver
against fakes, and the host surface over `WebApplicationFactory`.

`src/OxQL.IntegrationTests` runs the engine against a real MongoDB, which the tests start
themselves (no Docker, no installation). It uses a simulated fleet of in-process services over
a designed fixture corpus; the report entities mirror the real services' shapes, and the report
scenarios A1–A5 run through explain and query on them. How it works, how to run parts of it, how to
add a case and how to export the Angular studio's fixtures is in
[`src/docs/oxql-conformance.md`](src/docs/oxql-conformance.md).

## Upgrading

From the published 2.0 package (2.0.126.924) or from the 1.1 packages to 2.1. Coming from 1.1, a
host also meets the changes of the package surface that 2.0 made:
[`src/docs/UPGRADING-1.x.md`](src/docs/UPGRADING-1.x.md).

In short:

1. Raise the five packages together with the base package, on every service that calls or is
   called. Nothing negotiates between two versions of the engine (see *One build in a fleet*).
2. There is nothing to configure. Callers without the contract header keep their answers: the
   legacy pipeline is on by default.
3. Contract 2 callers change what *Contract 2 callers* lists: numbers, `NOT_STORED`, the removed
   members, stricter kinds.
4. Every service's schema revision changes once.
5. To turn the legacy pipeline off: `OxQL:Compat:Legacy:Enabled=false` (the rewrite alone answers
   contract 1) or `OxQL:Compat:Enabled=false` (every request is contract 2).
6. `GET /OxQL/types` is not a route of this package: the host's `GET /schema` document describes
   the entities, their members and what each can be filtered, sorted and joined by.
7. A caller that moves to contract 2 sends `X-OxQL-Contract: 2` with its first contract 2 body.
   Without the header the body is read as contract 1 (see *What a caller meets when it moves to
   contract 2* in [`src/docs/UPGRADING-1.x.md`](src/docs/UPGRADING-1.x.md)).

### What changes with no configuration change

A host that set a key keeps its value. Defaults that differ from 2.0:

| key | 2.0 | 2.1 | |
|---|---|---|---|
| `Compat:Legacy:Enabled`, `Compat:Legacy:Always` | (new) | `true` | contract 1 is answered by the legacy pipeline, not by the rewrite |
| `Explain:Enabled`, the console's `EnableExplain` | `false` | `true` | `POST /oxql/explain` answers; it never executes a query and is rate-limited per user. Set `false` to keep the route off |
| `Execution:TimingDetail` | (new) | `true` | a contract 2 caller may ask for the `timing` breakdown |
| `Execution:BatchConcurrency` | (new) | 4 | queries of one internal batch run four at once; a public batch runs one after another |
| `Limits:MaxResolveStages` | 2 | 8 | |
| `Limits:MaxResolveKeys` | 2 000 | 10 000 | counted per request over every keyed stage |
| `Limits:MaxGroupFields` | 20 | 40 | on both contracts |
| `Cache:ResolveCacheMaxEntries` | 50 000 | no longer read | renamed `Cache:OwnerFetchCacheMaxEntries`; a host that still sets the old key is warned when the engine is built and runs at the default |

Every other new key and its default is in the table of *Configuration*. Also:

- The console's shell and assets are served anonymously at `RoutePath` under the path base; a
  host that spelled its path base into `RoutePath` sets it to `/oxql`.
- `AddOxQLAspNetCore` raises the JSON depth the host reads to `OxQLJson.MaxDepth` (256), on every
  JSON body the host reads.
- New log lines: `OxQL.Compat.Legacy` (one per legacy answer), `OxQL owner call refused` /
  `failed` (warning), `OxQL keyed fetch on this host failed` (error); `OxQL engine fault` names the
  organisation and the correlation id.

### Contract 2 callers

Contract 2 was published with 2.0 and is complete with 2.1. What a caller written against 2.0
changes:

- **A `long` and a `decimal` are JSON numbers** with every digit, as the services' REST API
  writes them: in rows, group keys and outputs, pushed arrays, `values` rows and addon values, an
  enum backed by a long included. They were strings. A reader that parses JSON numbers into
  doubles keeps 15 to 17 significant digits. Operands are unchanged; durations stay ISO 8601;
  there is no option for text.
- **Removed members**, each refused with `params.reason: "removed"` and what to use instead:
  `select` on a `lookup` or `resolve` (`project` the paths under the alias), `page.offset` (a
  `cursor`), `page.includeTotalCount` (`page.count`, answered under `pageInfo.count`),
  `unwind.keepPath`, `options.ignoreCase` (`caseSensitive`). An `unwind` names its alias (`as`).
- **A top-level member the request does not have** is `UNKNOWN_REQUEST_MEMBER` (it was ignored),
  and so is a contract header that names neither contract (`params.reason: "contract"`).
- **A projection** that names a member nothing stores is `NOT_STORED`, also under a keyed alias.
  `true` and `false` read as `1` and `0`; any other value that is no number (`null`, a string, an
  array) is `MIXED_PROJECTION`. A path an earlier projection removed is `UNKNOWN_PATH` when read
  after a second projection.
- **Stage members of the wrong JSON kind are refused** where they were read as absent: a `page`
  that is no object and a `limit` that is no number (`INVALID_PAGE_LIMIT`), a `cursor` that is no
  string (`CURSOR_INVALID`), a `group` that is no object, a group key with both `path` and
  `dateTrunc`, an `unwind.preserveNull` that is no boolean and a `lookup.limit` that is no number
  (`UNKNOWN_STAGE_MEMBER`), an aggregate with two functions or arithmetic nested deeper than 32
  (`INVALID_AGGREGATE_ARGUMENT`). `null` is still "not written".
- **Defined addon keys** are compared, sorted and aggregated by their value converted to the
  defined kind (*Addon definitions*); a value that does not convert counts as empty, where it used
  to be matched in one of a few spellings or not at all. A `date` key is a `dateTime`: **a bare
  `YYYY-MM-DD` operand on it is `INVALID_OPERAND`**, and a caller that means a day of its calendar
  sends the day's instants (`gte` its start, `lt` the next day's, with its offset). A row shows such
  a key as the instant stored, no longer as `YYYY-MM-DD`, and `/schema/addons` publishes it as
  `dateTime`. `DECIMAL_TEXT_EXCLUDED` no longer comes with a range on a defined `decimal` key. This
  holds for contract 1 on the rewrite path too: an addon `date` key is a timestamp in both contracts
  (the legacy pipeline reads no addon definitions).
- **Operands.** A decimal written as text takes a leading sign, a decimal point and an exponent
  only (`"12,50"`, `" 7 "` are `INVALID_OPERAND`); an operand of a single-character member is
  exactly one character.
- **The model's own type member** of a polymorphic type (`type`: `"driver"`, …) is answered from
  the stored discriminator and compared with `eq`, `neq`, `in`, `nin`.
- **Strict requests** refuse a `lookup` or `flatten` cut that a later match hides, also over the
  rows a condition on another service's alias selects (422 `LOOKUP_TRUNCATED` /
  `UNWIND_DEPTH_TRUNCATED`, `filtered: true`).
- **Rows.** A stored `NaN` or infinity under an `int`, `long` or `decimal` member is `null`. A
  condition on another service's alias over a reference stored as text selects the owner's keys
  exactly, also in a request that folds case.
- **Cursors.** A cursor of a query whose joins only fill the row is bound to the fingerprint of
  the query without them; a cursor such a query got from an earlier build is `CURSOR_INVALID`
  once.
- **Health.** A contract 2 caller gates on `engine.contract` and reads 48 limits. The capability
  names `batch`, `group.page`, `page.offset` and `any` are listed only for a contract 1 caller on
  the rewrite path.

What it gains: `onMissing` at the top of a request as the default of every `resolve`; members
below a member that holds its own kind as paths at every level; `RESOLVE_NOT_DECLARED` and
`LOOKUP_NOT_DECLARED` listing the members that do declare a reference (`params.joinable`); the
request's `filter`, `values`, `page.count`, `timing`, `maxTimeMs`, `outcomeAs`, the union join
and joins across services by remote `lookup` (see the query syntax).

### Every service's schema revision changes once

The base package publishes fifteen of the engine's limits in the schema document (`limits`), and
the document's `revision` is the hash of its bytes. At the defaults:

| published in `/schema` → `limits` | 2.0 | 2.1 |
|---|---|---|
| `maxGroupFields` | 20 | **40** |
| `maxResolveStages` | 2 | **8** |
| `maxContinuedStages`, `maxFlattenDepth`, `maxReportPageSize` | not in the document | 8, 5, 5 000 |
| the other ten | as now | as now |

So the schema revision of every service changes when it takes the package, without any change to
its model: for the document's format (1.1), these limits, and `byVariant`, `values` and
`notSortable` on the type member of a polymorphic type. A client that holds a document reloads
it, and an origin's kept explain answers of that owner are dropped with the revision they were
keyed by. The other limits 2.1 adds are published on health only.

### One build in a fleet

**The engine and the base package are deployed together, on every service that calls or is
called.** Health and explain publish the package version and `engine.contract: 2`; nothing
negotiates between two versions of the engine, and a fleet of mixed versions is not held by any
test. Known to fail between a 2.0 service and a 2.1 service: a 2.0 origin sends a folding
condition on an owner's member as `options: { ignoreCase: true }`, which a 2.1 owner refuses (the
origin answers 422 `RESOLVE_REFUSED`); a 2.1 origin sends a 2.0 owner what 2.0 does not know (a
continued stage, a typed or item reference, `timing`); and each side reads members of the other's
internal explain answer that the other does not write the same way. Under a join's alias the rows
are the owner's, so a `long` or `decimal` member of another service is a string while that
service runs 2.0 and a number once it runs 2.1.

An owner that is sent a top-level member it does not know on the internal route refuses it with
`UNKNOWN_REQUEST_MEMBER` and `params { reason: "engineBuild", members }`; the origin's
`RESOLVE_REFUSED` carries that error.

### Public API against 2.0.126.924

For code outside the packages (the Simplic base package is adapted with its pin):

- **Changed.** `IOxQLQueryService.ExplainAsync` and `IQueryEngine.ExplainAsync` take an
  `ExplainRequest` (a `QueryRequest` converts to one). The `MongoQueryEngine` constructor takes an
  `OwnerFetchCache` and an `ExplainForwardCache` (and an optional `TimeProvider`); the
  `OxQLQueryService` constructor takes the `LegacyRoute`. `ReferenceDef.Targets` is required;
  `TargetEntity`, `TargetField` and `IsRemote` derive from it. `WireNames.DisplayCandidates` is an
  `IReadOnlyList<string>`. `OxQL.Model` references `MongoDB.Bson`, no longer `MongoDB.Driver`.
- **Removed.** `RemoteResolver`; `ResolveCache` and `SemiJoinCache` (one `OwnerFetchCache` holds
  the resolved rows and, apart, the semi-join ids; a host that registered or constructed either
  registers `OwnerFetchCache`, which `AddOxQLMongo` does itself) and with them
  `CacheOptions.ResolveCacheMaxEntries` (now `OwnerFetchCacheMaxEntries`); `IndexAdvice`;
  `IIndexSource.ExplainAsync` with `MongoIndexSource.ExplainAsync` and `ExplainCommand`;
  `ExplainResult.Bound`, `Count` and `Collation` (the record holds the explain model of
  [`oxql-operations.md`](src/docs/oxql-operations.md)); `EntityModel.BuiltAt`;
  `ReferenceDef.Direction` and `ReferenceDirection`; `WireNames.PublishedStorageName`.
- **No longer public.** The compiler and the helpers behind the engine: `MongoCompiler` with
  `CompiledQuery`, `CompileOptions` and `SemiJoinSlot`, `WireEncoder`, `IndexAdvisor`,
  `CompatBinder` with `CompatRewrite`, `CompatRows`, `BsonDocumentJsonConverter`, `ResolveResult`,
  and the members `MongoQueryEngine.NextCursor`, `ClrModelBuilder.ReferenceIdAttributeName`,
  `ClrModelBuilder.PublishedProperties` and `DocumentModelBuilder.DefaultRepresentation`. The
  positional records of `OxQL.Core.Binding` stay public and are engine internals: their shape
  changes without notice.
- **Added, with defaults** so existing implementers compile: `IRemoteQueryClient.ExplainAsync` and
  `ExplainBatchAsync`; `IOxQLQueryService.BatchAsync(batch, internalCall, …)`,
  `ExplainAsync(request, internalCall, …)` and `ExplainBatchAsync` (the defaults throw
  `NotSupportedException` for an internal call); `IEntityModelProvider.SchemaRevision`;
  `IRemoteOwnerInfo`; `IReportingAddonDefinitionSource`; `OxQLQueryService.ContractRefusal`.

### Added since 2.1.126.1012

Everything here is additive for a host: one built against 2.1.126.1012 compiles and runs
unchanged, and a caller reads the new members by name. Where an answer is another than
2.1.126.1012 gave to the same request, it is one of the following; the entries further down say
the rest.

A host that has switched the legacy pipeline off answers contract 1 through the compatibility
rewrite, which keeps the cursor predicate and the pattern anchor contract 1 published:
[LEGACY.md](src/docs/LEGACY.md), *A host that switches the legacy pipeline off*, lists which of
the guarantees below hold for contract 2 only.

What a contract 2 caller reads differently:

- **A body the host cannot bind**, on `query`, `batch` and `explain`: the refusal envelope (400
  `validation_error`, `INVALID_REQUEST_BODY` or the stage's own code, with `params`) in place of
  the host's own 400. A batch answers an entry that does not read in its place and runs the
  others.
- **No request at all**: the literal `null` as a body, a batch without `queries`, an explain
  without `query`, and a `null` entry of a batch are `INVALID_REQUEST_BODY` (`params.reason` is
  `"missing"` for a member that is not there and `"kind"` for a `null`).
- **`OPTION_NOT_APPLICABLE`** is one error per option of a condition that is no option, each with
  `params.option`.
- **Message texts.** `OPTION_NOT_APPLICABLE` says which of three mistakes was made (a name that
  is no option, an option that is no boolean, an `options` that is no object); a `dateTrunc` key
  says whether its path is no date (`INVALID_AGGREGATE_ARGUMENT`) or lies under a collection
  (`GROUP_ON_COLLECTION`); a request that is not there says the place that is missing;
  `RESOLVE_UNREACHABLE` for an owner that answered 404 says that the owner did not answer on its
  query route; `RESOLVE_REFUSED` for a refusal that lies at none of the request's stages says
  that the owner refused the query as a whole, or that it has no such entity. A client goes by
  `code` and `params`; no text is part of the contract.
- **Grouping.** A `dateTrunc` key is a date in every answer: a bucket whose local start lies
  outside the calendar a date on the wire can name is keyed with the first or the last instant.
- **Values under a collection.** The `null` of a `values` list counts what a comparison with
  `null` selects, and a row whose collection is empty is counted under no value.
- **Joins into an owner that just failed.** For `Cache:OwnerUnavailableTtlSeconds` (5) after a
  call that got no answer the owner is not called: the alias is `null` at once, with the
  diagnostic of the call that failed and `params.remembered`, and a semi-join is refused at once.
  `0` calls the owner for every request.
- **`RESOLVE_REFUSED` for a target the owner does not have** lies at the `resolve` stage.
- **Health.** `status` is also `degraded` for an owner that answers and does not speak contract 2,
  for a declared target its owner does not publish, and for a model its provider calls degraded
  or cannot hand out.
  The first health request of a process that carries the contract header waits for the first
  measurement of the referenced services (once, for no longer than one measurement may take:
  the probe's timeout per service and a quarter of a second to record it, and no longer than
  the caller waits), so its `status` says what was
  measured; `?shallow=true` and a request without the header are answered at once.
- **Explain.** `executable` is `unknown`, with a `REMOTE_UNCHECKED` note and `cache.complete:
  false`, for a join whose owner no check asked and that the host cannot take to answer: its
  remote client keeps owner facts (`IRemoteOwnerInfo`) and has none of that owner, or the facts
  name another contract, or the host remembers the owner as not answering. A join into a target
  the host's check found its owner not to publish is noted `REFERENCE_TARGET_UNKNOWN` and is not
  `yes` either. An owner's `reason` has the values `budget` (a part nothing was sent for),
  `unknown`, `engine` and `route` beside the ones it had.
- **504 by the host's own deadline.** A request whose aggregate the database has said nothing of
  by its `maxTimeMS` and `Execution:ClientDeadlineMarginMs` is answered 504 `QUERY_TIMEOUT`.
- **A duration stored as text.** `gt`, `gte`, `lt` and `lte` on it have one answer, by the
  characters' bytes, alone and in a request that folds case elsewhere and so runs
  under the collation. Explain notes such a comparison and a sort on such a member with
  `DURATION_ORDERS_AS_TEXT`, a new note code a client that lists the codes adds.
- **A body sent without a declared length** (`Transfer-Encoding: chunked`), and a body a
  middleware of the host has buffered ahead of MVC (`EnableBuffering`), is answered like one
  with a `Content-Length` that MVC reads from the wire: text that is no Unicode text names its
  place, and in a batch refuses its entry while the others run. A buffer is read from its start
  and left where it stood, holding the body as it was written. A byte order mark ahead of a body
  is passed over. A request handed to the engine itself (`IQueryEngine`) is refused with the same
  code and `reason`, without a place.
- **`dateTrunc.timezone`** also takes an offset from UTC (`+02:00`) and the fixed zones of the
  `Etc` area (`Etc/GMT-2` to `Etc/GMT+12`), on every host platform. A zone id the
  host's zone table has and the database's does not is `INVALID_TIMEZONE` (400) too.
- **`first`, `last` and `push` after a sort with ties.** A sort followed by a `group` that has
  one of them is completed by the entity's key and the positions of the elements unwound before
  it, so the rows that tie in it reach the group in one order: the values are the same on every
  page and for every page size. A sort before a `group` of other aggregates is sent as written.
- **`params` on every refusal of a stage and of an option.** `UNKNOWN_STAGE` carries `reason`
  and `keys`; `UNKNOWN_STAGE_MEMBER` always `stage` and `reason` (and `member`, `members` where
  they are known); `OPTION_NOT_APPLICABLE` always `option` and `reason`. A code that carried
  `params` keeps what it carried.
- **Duration operands.** A year in a duration counts as 365 days and a month as 30 (`P1Y`,
  `P1M`), and a duration is kept to 100 nanoseconds, the precision a stored one has.
- **An error inside `any`** names the member as the row has it, under its collection
  (`tours.id`), in `path`, `params.path` and the message.
- **Text that is no Unicode text.** Half of a surrogate pair written as an escape (`"\ud800"`)
  or bytes that are no UTF-8, in a member name or a text anywhere in a body, is 400
  `INVALID_REQUEST_BODY` with `params { reason: "encoding", path, in: "name" | "value" }` (a new
  `reason`), on `query`, `batch` and `explain`; an entry of a batch is answered in its place.
- **Arithmetic in an aggregate's argument.** A quotient by zero or by `null` is `null`, which an
  aggregate skips, whatever rows the request meets. A quotient of whole numbers is a `double`
  under `sum`, `min` and `max`, so they carry its fraction; under `avg` it counts as the whole
  numbers it is taken from, and the mean is a `decimal`, as a mean over whole numbers is. A
  duration its member stores as a number (ticks, or a `double` in the member's unit) is an
  operand, as that number (`sum(divide(duration, 600000000))`). An operand that is no number
  (text, a boolean, a duration stored as text, a guid, two dates in an `add`) and a `subtract`
  or `divide` without exactly two operands are 400 `INVALID_AGGREGATE_ARGUMENT` with
  `params { operator, kinds }`, in a run and in explain; a row that holds text where the kinds
  allow a number is 422 with the same code.
- **A NUL character in an operand.** A text operand that holds one (`"\u0000"`) is matched as
  the character it is by every operator; a `regex` that holds one is 400 `INVALID_REGEX` (the
  pattern writes it `\x00`).
- **Text that ends in a line feed.** `endsWith`, and an exact `eq`, `neq`, `in` or `nin` in a
  request that folds case elsewhere, read the end of the text as the end of the value: `"1"` is
  not found at the end of `"1\n"`, and the exact comparison answers what it answers alone.
- **`startsWith` through a collection.** A folding `startsWith` on a path through a collection
  that is not unwound (`items.text`, a collection of text) answers the rows in which one element
  starts with the text, in a `match`, the request's `filter`, a join's `filter` and under `not`;
  it reads every candidate row there, as `contains` does.
- **Under the alias of an unwind** a row shows the members its projection names there. A
  reference a join read from the element (`item.billingLineId` beside a projected `item.id`) is
  not in the row: what a join reads is read, and the projection decides what is shown.
- **A walk by cursor.** The pages are the order of the sort, split, also where rows hold a NaN
  or a value of another stored type than the member declares (a decimal as text beside the
  migrated rows, an addon value of any type, text under an `int`, a number under a `string`):
  each row is served once. A cursor issued before is continued as it was issued.
  The page after a cursor is sent as the alternatives of its position, each within the
  organisation's scope and the conditions beside it, so with an index on the scope and the sort
  it reads the keys of its rows, also where many rows share the position's leading value.
- **Joins on a text key.** In a request that folds case, a join over a reference stored as text
  joins a row whose reference is null, not stored or no text as it joins it in a request that
  folds nothing; the rows beside it join byte for byte.
- **Joins over a member that is not the target's key.** A reference that is null or not stored
  resolves to no record (`reference_null`), and a record that holds nothing in the member it is
  referenced by has no children in a `lookup`, also where records and references both hold
  nothing there. A record that holds nothing in that member is joined by no reference, whatever
  a row stores under it (an array with a null element, an empty array), and an element of an
  `elements` join whose reference is null names no record.
- **The API description.** The schemas of the OxQL routes in a document generated from the API
  explorer are the documentation models (`OxQLQueryBody`, `OxQLQueryAnswer`, `OxQLBatchBody`,
  `OxQLBatchAnswer`, `OxQLExplainBody`, `OxQLExplainAnswer`, `OxQLHealthAnswer`, `OxQLError`) in
  place of the engine's request and result types, so a client regenerated from the document has
  other type names. The wire is the same.

What a caller without the contract header reads differently:

- On either path: a body with a member name or a text that is no Unicode text (half of a
  surrogate pair, bytes that are no UTF-8) is the host's 400 in its problem form.
- Where the legacy pipeline answers it (the default): 504 `QUERY_TIMEOUT`, in the words that
  pipeline has for its limit's expiry, when the database has said nothing by
  `Compat:Legacy:MaxTimeMs` and `Execution:ClientDeadlineMarginMs`. Nothing else: every status,
  header and body is the one it read, a body the host cannot bind is the host's answer, and
  health has its members and its `status` by the rule it had.
- Where the rewrite answers it (`Compat:Legacy:Enabled=false`, or `Compat:Legacy:Always=false`
  for what the rewrite can express), the request is bound and run by this release's engine: it
  reads the binder's message texts named above and `OPTION_NOT_APPLICABLE` once per option (a
  binder's error carries no `params` for this caller), a `dateTrunc` key that is always a date,
  and the 504 by the host's deadline, whose `QUERY_TIMEOUT` carries `params.maxTimeMs` as that of
  the database's own expiry now does.

- **Health (contract 2).** Per remote service `contract`, `engineVersion`, `usable`, `reason` and
  `references { declared, validated, revision, unknownTargets, reason }`; `model { entities,
  degraded, reason }`; the limits `ownerUnavailableTtlSeconds`, `countStepRows`, `countBudgetMs`
  and `countMaxBudgetMs` (where the count beside a page ends and the time a count has). The
  `status` a contract 2 caller reads is also `degraded` for an owner that is not usable, a
  declared target its owner does not publish, and a degraded model. A caller without the contract
  header reads the members it always read and the `status` by the rule it always had.
- **Diagnostics.** `RESOLVE_TIMEOUT` and `RESOLVE_UNREACHABLE` carry `params.reason` (`timeout`,
  `unreachable`, `route`, `status`), `status` when the owner answered, and `remembered` with
  `retryAfterMs` when the owner was not called; an answer given from memory has the code, the
  reason and the status of the call that failed. A refusal for a target the owner does not have
  says so at the `resolve` stage, in a run and in explain.
- **Explain.** On a host whose remote client keeps owner facts (`IRemoteOwnerInfo`), an owner no
  check asked carries `engine` and a `reason` (`unknown`, `engine`, `unreachable`, `timeout`,
  `route`) and is noted `REMOTE_UNCHECKED` unless it is known to speak contract 2; a host whose
  client keeps none answers such a join without a note. The owner reason `budget`; the note
  `REFERENCE_TARGET_UNKNOWN`.
- **A body that does not read (contract 2).** A request whose body the host cannot bind is
  answered in the refusal envelope: 400 `validation_error` with the new code
  `INVALID_REQUEST_BODY` and `params { reason, path, expected, actual, line, position }`
  (`reason`: `json`, `empty`, `depth`, `kind`, `missing`), or with `INVALID_PAGE_LIMIT`,
  `LOOKUP_LIMIT_EXCEEDED` or `UNKNOWN_REQUEST_MEMBER` where one of them names the mistake. A batch
  answers an entry that does not read in its place (`params.entry`) and runs the others; a `null`
  entry is such an entry. A caller without the contract header gets the host's answer, as before.
  The filter is public (`OxQLRequestBodyAttribute`, `OxQL.AspNetCore.Binding`) for a host's own
  controller over an OxQL body. See *A body that does not read* in
  [`oxql-operations.md`](src/docs/oxql-operations.md).
- **Refusals a client can render (contract 2).** `params` on the codes whose message alone named
  the values: `INVALID_OPERAND` (`path`, `operator`, `expected`, `actual`, or `reason` and `kind`),
  `UNKNOWN_ENUM_MEMBER` (`path`, `operator`, `value`, `values`), `UNKNOWN_VARIANT` (`path`,
  `variant`, `variants`), every limit code (`limit`, `max`, `count`; the table is in
  [`oxql-operations.md`](src/docs/oxql-operations.md)), `UNKNOWN_REQUEST_MEMBER` (`members`,
  `member`, `reason`), `CURSOR_INVALID` (`reason`: `query`, `signature`, `malformed`),
  `OPTION_NOT_APPLICABLE` (`option`, `reason`), `QUERY_TIMEOUT` (`maxTimeMs`) and
  `RESOLVE_UNAVAILABLE` (`service`, `reason`, `status`). Nothing a code carried before is renamed
  or removed, and a caller without the contract header reads the codes as before. A `null` entry
  of a batch is `INVALID_REQUEST_BODY` under contract 2 (it was `UNKNOWN_STAGE`, which a caller
  without the header still reads).
- **Values under a collection.** The `null` of a `values` list over a path through a collection
  is what `{ "<path>": { "in": [null] } }` selects: the elements without a value and the rows
  whose collection is not there. A row whose collection is there and empty holds no value and is
  counted under none; it is asked for with `exists: false` on a member of the element (see
  *Distinct values* in [`oxql-semantics.md`](src/docs/oxql-semantics.md)).
- **Grouping.** A `dateTrunc` key is a date for every stored date, unit and zone: a bucket that
  starts before `0001-01-01T00:00:00Z` is keyed with that instant, one past year 9999 with the last
  (see *Grouping* in [`oxql-semantics.md`](src/docs/oxql-semantics.md)).
- **The routes describe themselves.** Each of `POST /OxQL/query`, `batch`, `explain` and
  `GET /OxQL/health` carries a summary and a description that points to the documentation, the
  header `X-OxQL-Contract` as a parameter, the contract 2 body and answers as models of the wire
  (`OxQL.AspNetCore.OpenApi`) and every status with its body, for a generator that reads the
  API explorer. See *The API description of the routes* in
  [`oxql-operations.md`](src/docs/oxql-operations.md).
- **What a host measures.** The meter `OxQL` (`OxQLMetrics`) with the counter `oxql.requests` and
  the histogram `oxql.request.duration` (seconds), tagged `contract`, `route`, `entity` and
  `outcome`, for both contracts. The line of the log category `OxQL.Compat.Legacy` also carries
  `route`, `status`, `rows`, `elapsedMs`, `dbMs` and `dbCommands`, and a contract 1 request whose
  body the host could not bind writes a line there too (`reason=unbound`). See *Who still sends
  contract 1* in [`LEGACY.md`](src/docs/LEGACY.md).
- **A deadline on the host's side.** Every aggregate, the legacy pipeline's included, is given up
  on when the database has said nothing by its `maxTimeMS` and `Execution:ClientDeadlineMarginMs`
  (5 000) after it, and the request is answered 504 `QUERY_TIMEOUT` as the limit's own expiry is.
  The deadline runs on the host's clock from when the aggregate is handed to the driver, so the
  selection of a server, the wait for a pooled connection and the transfer of the rows are in it;
  a margin below 0 switches it off, and the database's own limit holds either way.
- **Health and explain name a missing query route.** A remote entry of health has the `reason`
  values `route` (the owner answers and has no internal query route under the API version it is
  called with; `RemoteServiceState.Route`) and `pending` (nothing measured yet;
  `RemoteServiceState.Pending`, on the entries that carried no `reason`); an explain's owner
  entry says `route` for an owner whose explain route answered 404.
- **`RESOLVE_TIMEOUT` and `RESOLVE_UNREACHABLE` beside kept records.** Where some records of the
  page were kept from an earlier answer, the message says for how many keys the alias is null, and
  `params` carries `keys` and `cached`.
- **Timing.** `timing.resolve.localCalls` counts the owner queries a host ran in process for join
  targets of its own (`calls` counts those to other services), and `Server-Timing` says
  `… / n local` beside them.
- **The strict start.** The exception that stops a host whose declared remote references have no
  configured service says how many there are, that the log lines before it name them, and the
  switch; the services and the keys to set are in those lines (`OxQL.Startup`), once.
  `RemoteReferenceCheck.Refusal` is its text.
- **Options.** `Cache:OwnerUnavailableTtlSeconds` (5), `Startup:StrictRemoteReferences` (unset),
  `OxQLEndpointOptions.StrictRemoteReferences`, `Execution:ClientDeadlineMarginMs` (5 000).
- **Dynamic entities.** Entities a host defines at runtime, per organisation
  ([Dynamic entities](#dynamic-entities)): `IDynamicEntitySource`, `DynamicEntitySet`,
  `DynamicEntityComposer`, `DynamicEntityComposition`, `DynamicEntityOptions`, `EntityDef.IsDynamic`
  and the `dynamic-*` build findings (`OxQL.Model`); `AddOxQLDynamicEntities`,
  `DynamicEntityModels`, two optional constructor parameters of `OxQLQueryService`
  (`OxQL.AspNetCore`); `RequestContext.Dynamic`, `ExplainRevision.Entities`,
  `OxQLMetrics.DynamicEntity` and the options `Dynamic:MaxEntities`, `MaxPaths`,
  `CachedOrganisations` and `ReadTimeoutMs` (`OxQL.Core`). A dynamic entity's name starts with a
  prefix the host registers beside the namespace (`AddOxQLDynamicEntities(namespace, prefix, …)`,
  `DynamicEntityOptions.Prefix`, `DynamicEntityComposition.Prefix`, `DynamicEntityModels.Prefix`,
  `DynamicEntityComposer.IsPrefix` and `MaxPrefixLength`, the finding
  `dynamic-entity-prefix-missing`). A host that registers no source answers
  every request as before: explain's `revision` has no `entities` member and no type reference an
  `entitiesRevision`.
- **Model build.** The finding `reference-target-unprefixed`: a target id without a service prefix
  that is no entity of the host names no owning service and emits no reference.
- **API.** `OwnerAvailability` and `OwnerOutage`; `RemoteReferenceValidator`,
  `RemoteReferenceValidation`, `IRemoteSchemaSource` and `RemoteSchemaEntities` (a remote client
  may implement the source; without it the references stay not validated);
  `IEntityModelProvider.Degraded` (default: not said); `RemoteServiceState.Contract`,
  `EngineVersion`, `Usable`, `Reason`, `References`, `Degrades`; `MongoQueryEngine.Availability`
  and `ReferenceValidator`; `RemoteHealthProbe.Availability`;
  `OxQLRequestBodyAttribute` (`OxQL.AspNetCore.Binding`); `Codes.InvalidRequestBody`;
  `OxQLMetrics` (`OxQL.Core.Engine`); `ExecutionOptions.ClientDeadlineMarginMs`;
  `OxQLDocumentation`, `OxQLOperationAttribute`, `OxQLHeaders`, `OxQLRequestHeaders`,
  `OxQLApiDescriptionProvider` and the documentation models (`OxQL.AspNetCore.OpenApi`), which
  `AddOxQLAspNetCore` registers the provider for;
  `CursorCodec.Decode(cursor, fingerprint, out reason)` with `CursorCodec.Malformed`, `Signature`
  and `OtherQuery`; `Refusal.Timeout(message, maxTimeMs)` and `Refusal.RequestTooLarge(bytes, max, limit)`;
  `RemoteReferenceCheck.DescribeByService` and `IsStrict(endpoint, configured, environment, ci)`;
  `StartupOptions`; `Notes.ReferenceTargetUnknown`; `BuildCodes.ReferenceTargetUnprefixed`;
  `KeysetField.SeveralTypes` and `KeysetField.NeverNull`,
  `KeysetPredicate.After(legs, inclusive, everyType)` and
  `KeysetPredicate.LeadingRange(legs, everyType)`.
  `AddOxQLCore` registers `OwnerAvailability` and `RemoteReferenceValidator` as singletons.

### Turning the legacy pipeline off

Count the lines of the log category `OxQL.Compat.Legacy` per service, or read `oxql.requests`
with `contract="1"` on its metrics: each is a caller without the header. When it is quiet, `OxQL:Compat:Legacy:Enabled=false` leaves contract 1 to the rewrite
(what it cannot express is refused), and `OxQL:Compat:Enabled=false` ends contract 1 on the host.
Removing the code is described in [`src/docs/LEGACY.md`](src/docs/LEGACY.md#removing-it) and is a
breaking change of the packages' public API.

## Requirements

.NET 10, MongoDB.Driver 3.9, MongoDB 6.0 or later (tested on 8.0).
