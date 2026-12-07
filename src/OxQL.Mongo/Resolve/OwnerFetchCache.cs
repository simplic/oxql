using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using OxQL.Core.Models;

namespace OxQL.Mongo.Resolve;

/// <summary>The two modes of the keyed fetch; the first segment of every <see cref="OwnerFetchCache"/> key.</summary>
internal enum OwnerFetchMode
{
    /// <summary>After the page: the owner's rows for the keys the page references.</summary>
    ByKeys,

    /// <summary>Before the page (the semi-join): the target keys a condition on the owner's rows selects.</summary>
    ByCondition,
}

/// <summary>
/// What an owner answered for one key of a by-keys fetch: its rows (one for
/// an entity keyed by its own key, up to <see cref="KeyedFetch.PerKey"/> for a grouped query), or
/// none. <see cref="Excluded"/> marks a key the target's filter left out while the existence probe
/// found it: present, not missing.
/// </summary>
internal sealed record OwnerAnswer(IReadOnlyList<JsonObject> Rows, bool Excluded = false)
{
    /// <summary>The owner holds no record for the key (<c>not_found</c>): a negative entry, kept for <c>Cache:NegativeResolveTtlSeconds</c>.</summary>
    public bool IsNegative => Rows.Count == 0 && !Excluded;

    /// <summary>
    /// What the owner reported about these rows for the stages it continued (a reference of one of them
    /// that names no record, say): its diagnostics cut to these rows, each entry of <c>params.rows</c>
    /// naming its row by its place in <see cref="Rows"/>. Kept with the rows, so the page a cached
    /// answer serves carries the report the owner's answer carried. Empty for most answers.
    /// </summary>
    public IReadOnlyList<JsonObject> Reported { get; init; } = [];

    /// <summary>
    /// Whether the answer says something is missing (no record for the key, or a report with its rows):
    /// kept for the negative lifetime only, and never read by a strict request, which must not refuse
    /// for a record created a moment ago.
    /// </summary>
    public bool IsProvisional => IsNegative || Reported.Count > 0;
}

/// <summary>
/// The one in-process cache of what owners answered a keyed fetch, per organisation and user. Every key
/// starts with the <see cref="OwnerFetchMode"/>, so the two modes never read each other's entries.
/// <list type="bullet">
/// <item><b>by keys</b>: one <see cref="OwnerAnswer"/> per target entity, item,
///   target field, organisation, user, key and <b>plan hash</b>: the hash of the owner query as sent,
///   keys left out, so the select, the filter with its variables substituted, the owning row's
///   select, the query form and (later) the continued stages all take part. Two requests whose
///   variables differ are two plans and never answer for each other inside the TTL. The target
///   field is part of the key because two references may point at one entity through different
///   members of it. A positive answer lives <c>Cache:ResolveTtlSeconds</c>; a negative one
///   (<c>not_found</c>) <c>Cache:NegativeResolveTtlSeconds</c>, not at all when that is 0, and a
///   strict request never reads one: a record created a moment ago must not be refused as
///   missing.</item>
///   <item><b>by condition</b>: the owner's wire values of the target field, keyed by target entity,
///   organisation, user and the hash of the first-page query the owner is sent. A grid paging a filtered list
///   asks the same question on every block. How a parent stores its reference member is not part of
///   the answer, so each caller encodes the values for its own member.</item>
/// </list>
/// <para>
/// Each mode keeps its own budget of <c>Cache:OwnerFetchCacheMaxEntries</c>: an answer costs one unit per
/// row it holds (at least one), a list of ids one unit per id, and a semi-join answer of several thousand ids never evicts the rows
/// of the resolves beside it. An empty by-condition answer lives as long as a negative by-keys one.
/// </para>
/// <para>
/// Beside the answers, in a store of their own that the answers' budget never evicts, the paths an
/// owner said one target of a union lacks are kept per organisation, service and target
/// (<see cref="DropsKeyOf"/>), so a later request drops them before
/// it asks and reports them from the cache too: the answer does not depend on what is cached.
/// A path is kept for <c>Cache:ResolveTtlSeconds</c> from the moment an owner said it, and no longer:
/// reading it, or a request that asks without it, does not renew it, so within one TTL the owner is
/// asked for the path again and a member it has gained since is found. Where the owner's schema
/// revision is known (<see cref="Revise"/>: an explain answer names it), what was learned of another
/// revision is not read at all; what was learned before any was named counts as learned of the first.
/// </para>
/// <para>
/// Answers are keyed by user, also on a host without an access policy of its own: an owner may
/// answer two users of one organisation differently (<see cref="OxQL.Core.Engine.IEntityAccessPolicy"/>). What a
/// user is no longer allowed to read can still be joined from here for <c>Cache:ResolveTtlSeconds</c>.
/// </para>
/// </summary>
public sealed class OwnerFetchCache : IDisposable
{
    private readonly MemoryCache rows;
    private readonly MemoryCache keys;
    private readonly MemoryCache drops;
    private readonly TimeSpan ttl;
    private readonly TimeSpan negativeTtl;
    private readonly TimeProvider time;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> revisions = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> firstRevisions = new(StringComparer.Ordinal);
    private readonly object dropsGate = new();

    /// <summary>An empty cache sized and timed by <paramref name="options"/>' <c>Cache</c> section; <paramref name="time"/> is the clock by-keys answers expire by.</summary>
    public OwnerFetchCache(OxQLOptions options, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var limit = Math.Max(1, options.Cache.OwnerFetchCacheMaxEntries);

        rows = new MemoryCache(new MemoryCacheOptions { SizeLimit = limit });
        keys = new MemoryCache(new MemoryCacheOptions { SizeLimit = limit });
        drops = new MemoryCache(new MemoryCacheOptions { SizeLimit = limit });
        ttl = TimeSpan.FromSeconds(Math.Max(1, options.Cache.ResolveTtlSeconds));
        negativeTtl = TimeSpan.FromSeconds(Math.Max(0, options.Cache.NegativeResolveTtlSeconds));
        this.time = time ?? TimeProvider.System;
    }

    /// <summary>The key of one by-keys answer; <paramref name="item"/> is the item collection of an item target, null for an entity.</summary>
    internal static string KeyOf(string targetEntity, string? item, string targetField, Guid organisation, string? user, string key, string planHash) =>
        string.Join('|', nameof(OwnerFetchMode.ByKeys), targetEntity, item ?? "", targetField, organisation.ToString("D"), user ?? "", key, planHash);

    /// <summary>
    /// The plan hash of a by-keys owner query: its wire form built for no keys, so
    /// everything but the keys takes part, the variables already substituted by the binder.
    /// <paramref name="probed"/> marks a plan whose empty answers the existence probe told apart
    /// into <c>excluded</c> and <c>not_found</c>; without the probe every empty answer is
    /// <c>not_found</c>, which must not answer for a probed plan.
    /// </summary>
    /// <remarks>
    /// The paths of a projection are a set: they are hashed in ordinal order, so two requests that
    /// name the same paths under an alias in another order share one plan and its cached answers.
    /// </remarks>
    internal static string PlanHashOf(QueryRequest template, bool probed)
    {
        ArgumentNullException.ThrowIfNull(template);

        var ordered = template with
        {
            Pipeline = template.Pipeline.Select(stage => stage.Project is { } project
                ? stage with { Project = project with { Fields = new SortedDictionary<string, int>(project.Fields.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal), StringComparer.Ordinal) } }
                : stage).ToList(),
        };
        var sent = JsonSerializer.Serialize(ordered, OxQLJson.Wire) + (probed ? "|probe" : "");

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sent)))[..32];
    }

    /// <summary>The key of one by-condition answer: the organisation, the user and the first-page query its owner is sent.</summary>
    internal static string KeyOf(Guid organisation, string? user, QueryRequest ownerQuery)
    {
        ArgumentNullException.ThrowIfNull(ownerQuery);

        var sent = JsonSerializer.Serialize(ownerQuery, OxQLJson.Wire);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sent)));

        return string.Join('|', nameof(OwnerFetchMode.ByCondition), ownerQuery.EntityType, organisation.ToString("D"), user ?? "", hash);
    }

    /// <summary>
    /// The cached by-keys answer, or false. A <paramref name="strict"/> read skips a negative
    /// entry. The rows are clones: a node cannot have two parents.
    /// </summary>
    internal bool TryGet(string key, bool strict, out OwnerAnswer? answer)
    {
        if (rows.TryGetValue(key, out Entry? cached) && cached is not null && time.GetUtcNow() < cached.Expires && !(strict && cached.Answer.IsProvisional))
        {
            answer = Clone(cached.Answer);
            return true;
        }

        answer = null;
        return false;
    }

    /// <summary>
    /// Stores one by-keys answer: a positive one for <c>Cache:ResolveTtlSeconds</c>, a negative one
    /// (and one that carries a report) for <c>Cache:NegativeResolveTtlSeconds</c>, and such a one not at all when that is 0.
    /// </summary>
    internal void Set(string key, OwnerAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(answer);

        var lifetime = answer.IsProvisional ? negativeTtl : ttl;

        if (lifetime <= TimeSpan.Zero)
            return;

        rows.Set(key, new Entry(Clone(answer), time.GetUtcNow() + lifetime), new MemoryCacheEntryOptions { Size = Math.Max(1, answer.Rows.Count), AbsoluteExpirationRelativeToNow = lifetime });
    }

    /// <summary>The cached by-condition wire values, or false. The list is shared and read-only; a caller encodes it for its own reference member.</summary>
    internal bool TryGetKeys(string key, out IReadOnlyList<string> values)
    {
        if (keys.TryGetValue(key, out string[]? cached) && cached is not null)
        {
            values = cached;
            return true;
        }

        values = [];
        return false;
    }

    /// <summary>
    /// Stores one by-condition answer at a size of one per id: for the TTL, or an empty one for the
    /// negative TTL (not at all when that is 0), since a row created a moment ago must not stay
    /// unselected for a minute.
    /// </summary>
    internal void SetKeys(string key, IReadOnlyList<string> values)
    {
        var lifetime = values.Count == 0 ? negativeTtl : ttl;

        if (lifetime <= TimeSpan.Zero)
            return;

        keys.Set(key, values.ToArray(), new MemoryCacheEntryOptions { Size = Math.Max(1, values.Count), AbsoluteExpirationRelativeToNow = lifetime });
    }

    /// <summary>
    /// The key of the paths an owner said one union target lacks, per organisation, service and target
    /// (<c>entity</c> or <c>entity#item</c>): what a target lacks is a fact about the target, whatever
    /// query asked it.
    /// </summary>
    internal static string DropsKeyOf(Guid organisation, string service, string target) =>
        string.Join('|', "Drops", organisation.ToString("D"), service, target);

    /// <summary>
    /// The paths under the alias (<c>Select</c>) and under the owning row (<c>Parent</c>) an owner said the
    /// target lacks, or false: those whose time has not run out, learned of the revision of the owner's
    /// schema that is known now.
    /// </summary>
    internal bool TryGetDrops(string key, out IReadOnlyList<string> select, out IReadOnlyList<string> parent)
    {
        if (drops.TryGetValue(key, out Drops? cached) && cached is not null && Current(key, cached))
        {
            var now = time.GetUtcNow();

            select = [.. cached.Select.Where(path => now < path.Value).Select(path => path.Key)];
            parent = [.. cached.Parent.Where(path => now < path.Value).Select(path => path.Key)];

            return select.Count + parent.Count > 0;
        }

        select = [];
        parent = [];
        return false;
    }

    /// <summary>
    /// Keeps the paths an owner said the target lacks for the TTL, in a store of their own: the
    /// answers' size budget must never evict them while rows cached under the same plan live on,
    /// or a page served from the cache would lose its <c>SELECT_PATH_NOT_ON_TARGET</c> note.
    /// </summary>
    /// <remarks>
    /// What earlier requests learned of the target stays: the paths add up. A path already kept keeps
    /// the time it has left: only an owner saying it again after that time starts a new one, so a
    /// caller passes what an owner said to it, not what it read here.
    /// </remarks>
    internal void SetDrops(string key, IEnumerable<string> select, IEnumerable<string> parent)
    {
        ArgumentNullException.ThrowIfNull(select);
        ArgumentNullException.ThrowIfNull(parent);

        lock (dropsGate)
        {
            var now = time.GetUtcNow();
            var known = drops.TryGetValue(key, out Drops? cached) && cached is not null && Current(key, cached) ? cached : null;
            var kept = new Drops(Merged(known?.Select, select, now), Merged(known?.Parent, parent, now), revisions.GetValueOrDefault(ServiceOfDrops(key)));
            var last = kept.Select.Values.Concat(kept.Parent.Values).DefaultIfEmpty(now).Max();

            if (last <= now)
            {
                drops.Remove(key);
                return;
            }

            drops.Set(key, kept, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = last - now });
        }
    }

    /// <summary>
    /// Takes the revision of <paramref name="service"/>'s schema document as an answer of it named it.
    /// What was learned a target of the service lacks under another revision is not read any more: the
    /// next request asks the owner for those paths again. What was learned before any revision of the
    /// service was named (a run names none) is taken to be of the first one named, so that it stays
    /// known when an explain first names the owner's revision, and goes with it when another follows.
    /// </summary>
    internal void Revise(string service, string revision)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(revision);

        firstRevisions.TryAdd(service, revision);
        revisions[service] = revision;
    }

    /// <summary>
    /// Whether what is kept was learned of the revision of its service's schema known now (or none is
    /// known): kept under that revision, or kept before any was named while the first one named still holds.
    /// </summary>
    private bool Current(string key, Drops kept)
    {
        var service = ServiceOfDrops(key);

        if (!revisions.TryGetValue(service, out var known) || known == kept.Revision)
            return true;

        return kept.Revision is null && firstRevisions.TryGetValue(service, out var first) && first == known;
    }

    /// <summary>The service of a drops key (<see cref="DropsKeyOf"/>: its third segment).</summary>
    private static string ServiceOfDrops(string key) => key.Split('|') is { Length: >= 3 } parts ? parts[2] : "";

    /// <summary>The paths known that still have time, and the new ones with a whole TTL.</summary>
    private Dictionary<string, DateTimeOffset> Merged(IReadOnlyDictionary<string, DateTimeOffset>? known, IEnumerable<string> said, DateTimeOffset now)
    {
        var merged = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);

        foreach (var (path, expires) in known ?? new Dictionary<string, DateTimeOffset>())
            if (now < expires)
                merged[path] = expires;

        foreach (var path in said)
            merged.TryAdd(path, now + ttl);

        return merged;
    }

    /// <summary>How many entries the cache holds, both modes together.</summary>
    public int Count => rows.Count + keys.Count + drops.Count;

    /// <inheritdoc/>
    public void Dispose()
    {
        rows.Dispose();
        keys.Dispose();
        drops.Dispose();
    }

    private static OwnerAnswer Clone(OwnerAnswer answer) => answer with
    {
        Rows = answer.Rows.Select(row => (JsonObject)row.DeepClone()).ToList(),
        Reported = answer.Reported.Count == 0 ? [] : answer.Reported.Select(report => (JsonObject)report.DeepClone()).ToList(),
    };

    /// <summary>A stored answer with the instant it expires on this cache's clock.</summary>
    private sealed record Entry(OwnerAnswer Answer, DateTimeOffset Expires);

    /// <summary>The paths an owner said one union target lacks, each with the instant it expires, and the revision of the owner's schema they were learned of (null: none was known).</summary>
    private sealed record Drops(IReadOnlyDictionary<string, DateTimeOffset> Select, IReadOnlyDictionary<string, DateTimeOffset> Parent, string? Revision);
}
