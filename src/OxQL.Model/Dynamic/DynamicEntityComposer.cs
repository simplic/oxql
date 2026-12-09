using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OxQL.Model.Build;

namespace OxQL.Model.Dynamic;

/// <summary>What a host says once about every organisation's dynamic entities.</summary>
public sealed record DynamicEntityOptions
{
    /// <summary>The first segment of every dynamic entity's id: the host's OxQL namespace (<c>[a-z][a-z0-9_]*</c>).</summary>
    public required string Namespace { get; init; }

    /// <summary>
    /// What the name of every dynamic entity starts with, so that none can be taken for an entity the
    /// host declares in code: <c>[a-z][a-z0-9_]*</c>, at most <see cref="DynamicEntityComposer.MaxPrefixLength"/>
    /// characters. A dynamic entity's id is <c>&lt;namespace&gt;.&lt;prefix&gt;&lt;rest&gt;</c> with a rest that is not empty.
    /// </summary>
    public required string Prefix { get; init; }

    /// <summary>
    /// The most dynamic entities one organisation has. The entities are taken in the order of their
    /// ids, and one that is left out for another reason takes no place; the ones past the limit are
    /// left out.
    /// </summary>
    public int MaxEntities { get; init; } = 200;

    /// <summary>
    /// The most paths one dynamic entity has; an entity with more is left out, and reading it stops there.
    /// With <see cref="MaxEntities"/> it also bounds the work of one composition: the paths read for
    /// every entity, accepted or left out, count against <c>2 x MaxEntities x MaxPaths</c>
    /// (<see cref="DynamicEntityComposer.WorkOf"/>), and once that many are read the entities that follow
    /// in the order of the ids are left out unread. A set within the two limits is never cut by it.
    /// </summary>
    public int MaxPaths { get; init; } = 1000;
}

/// <summary>A host's model and what the engine accepted of one organisation's dynamic entities.</summary>
public sealed class DynamicEntityComposition
{
    internal DynamicEntityComposition(string @namespace, string prefix, EntityModel model, IReadOnlyList<string> entities, string types, IReadOnlyList<BuildFinding> findings)
    {
        Namespace = @namespace;
        Prefix = prefix;
        Model = model;
        Entities = entities;
        Types = types;
        Revision = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(types)));
        Findings = findings;
    }

    /// <summary>The namespace the set was composed under: the first segment of every accepted entity's id.</summary>
    public string Namespace { get; }

    /// <summary>
    /// The prefix the set was composed under: what the name of every accepted entity starts with, after
    /// <see cref="Namespace"/> and the dot. No entity of the host's own model that a host registers this
    /// prefix for has it.
    /// </summary>
    public string Prefix { get; }

    /// <summary>
    /// The model the organisation's requests bind against: the host's entities, by reference, and
    /// the accepted dynamic ones. The host's own model when none was accepted.
    /// </summary>
    public EntityModel Model { get; }

    /// <summary>The ids of the accepted entities, ordinally sorted.</summary>
    public IReadOnlyList<string> Entities { get; }

    /// <summary>
    /// The accepted entities and the structural types they hold as the <c>types</c> object of a
    /// schema document, in canonical form: ids ordinally sorted, the members of an entry in the
    /// format's order, no whitespace, ASCII. What the host publishes of the set; <c>{}</c> when
    /// nothing was accepted.
    /// </summary>
    public string Types { get; }

    /// <summary><c>sha256:</c> and the digest of <see cref="Types"/>: the same for the same accepted set, whatever the host's cache key.</summary>
    public string Revision { get; }

    /// <summary>
    /// What was left out and why, the same for the same set however it is written: an id that cannot
    /// be read, then the entries that break a rule of their own, in the order of their ids, then the
    /// entities left out for a type they hold, their storage or a limit, in the order of theirs (one
    /// finding each). A set that is refused whole has that one finding. Empty when the whole set was
    /// accepted.
    /// </summary>
    public IReadOnlyList<BuildFinding> Findings { get; }
}

/// <summary>
/// Composes a host's model with one organisation's dynamic entities
/// (<see cref="IDynamicEntitySource"/>). An entity that breaks a rule is left out with a
/// finding and the rest of the set stays; a host that calls this when a definition is saved
/// refuses there what a request would leave out. Nothing a set contains makes this throw or
/// costs more than the limits allow: a set that cannot be read at all is refused whole, with a
/// finding, and the host's own model stays in use.
/// </summary>
/// <remarks>
/// <para>
/// A dynamic entity is described in a subset of the document format, and the subset is closed:
/// a member of the format that is not named here leaves the entry out.
/// </para>
/// <list type="bullet">
///   <item>An entity entry has an id <c>&lt;namespace&gt;.&lt;prefix&gt;&lt;rest&gt;</c> (each segment <c>[a-z][a-z0-9_]*</c>,
///   the rest not empty: <see cref="DynamicEntityOptions.Prefix"/>) that is no id, retired id or pool id of
///   the host's own model, says <c>"entity": true</c> and has a
///   collection in <see cref="DynamicEntitySet.Storage"/>. It may carry <c>displayName</c> and
///   <c>description</c>. What follows from its members (<c>aliases</c>, <c>key</c>, <c>display</c>,
///   <c>extendable</c>, <c>queryable</c>, <c>notFilterable</c>, <c>notSortable</c>, <c>items</c>) it may
///   state as it follows, and the accepted entry carries it either way.</item>
///   <item>A structural entry has an id <c>t_&lt;name&gt;</c> that is not in the host's pool, and may carry
///   <c>description</c>. An entity holds only structural types of its own set, and no type holds itself.</item>
///   <item>A property says <c>name</c> (<c>[a-z][a-zA-Z0-9_]*</c>, once per entry), <c>storageName</c>
///   (once per entry, without <c>.</c>, <c>$</c>, <c>*</c> and <c>#</c>, and not starting with <c>__</c>,
///   which the engine's own fields on a row start with), <c>kind</c> and <c>nullable</c>,
///   and may carry <c>displayName</c>, <c>description</c>, <c>constraints</c> and <c>deprecated</c>.</item>
///   <item>The kinds are <c>string</c>, <c>long</c>, <c>decimal</c>, <c>bool</c>, <c>date</c>,
///   <c>dateTime</c>, <c>guid</c>, <c>object</c> (with <c>type</c>), <c>array</c> (with <c>of</c>: any of
///   the others) and <c>unknown</c>. The host stores each as the document reader takes it to be stored: a
///   string, an Int64, a Decimal128, a boolean, a BSON date, a binary guid of subtype 4. A <c>date</c> is
///   a BSON date at 00:00:00.000 UTC of its calendar day; one stored at another time of day is read as
///   the UTC day it falls on and is not matched by its day.</item>
///   <item>The key is the member <c>id</c>: a guid, never null, stored under <c>_id</c>. The rows are
///   scoped by the member <c>organizationId</c>: a guid, never null.</item>
/// </list>
/// </remarks>
public static class DynamicEntityComposer
{
    /// <summary>
    /// The model of <paramref name="model"/> and what the rules accept of <paramref name="set"/>.
    /// <paramref name="model"/> is read, never written. What the set contains never makes this throw:
    /// a set that cannot be read or composed is refused whole with <see cref="BuildCodes.DynamicSetUnreadable"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The namespace is no id segment, the prefix is none (<see cref="IsPrefix"/>), or a limit is below one.</exception>
    public static DynamicEntityComposition Compose(EntityModel model, DynamicEntitySet set, DynamicEntityOptions options)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(options);

        if (!IsNamespace(options.Namespace))
            throw new ArgumentException($"The namespace '{options.Namespace}' is not the first segment of an entity id: a lower-case letter followed by lower-case letters, digits and '_'.", nameof(options));

        if (!IsPrefix(options.Prefix))
            throw new ArgumentException(
                $"The prefix '{options.Prefix}' is not what the name of a dynamic entity starts with: a lower-case letter followed by lower-case letters, digits and '_', at most {MaxPrefixLength} characters.",
                nameof(options));

        if (options.MaxEntities < 1 || options.MaxPaths < 1)
            throw new ArgumentException("The limits of dynamic entities are at least one.", nameof(options));

        try
        {
            return Read(model, set, options);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The exception's type says what kind of fault it was; its text may quote the set, which belongs in no finding.
            return Unchanged(model, options,
            [
                new BuildFinding(
                    BuildCodes.DynamicSetUnreadable,
                    options.Namespace,
                    $"The set could not be read ({exception.GetType().Name}), so none of it is described."),
            ]);
        }
    }

    private static DynamicEntityComposition Read(EntityModel model, DynamicEntitySet set, DynamicEntityOptions options)
    {
        var findings = new List<BuildFinding>();

        if (set.Types.ValueKind != JsonValueKind.Object)
        {
            findings.Add(new BuildFinding(
                BuildCodes.DynamicSetUnreadable,
                options.Namespace,
                "The set is not the 'types' object of a schema document, so none of it is described."));

            return Unchanged(model, options, findings);
        }

        var entries = new DynamicSubset(model, options, findings).Read(set.Types);
        var sound = Sound(entries);
        var candidates = new List<DynamicEntry>();
        var storage = new Dictionary<string, EntityStorage>(StringComparer.Ordinal);

        // What leaves a whole entity out, one finding an entity, in the order of the ids whichever rule it was.
        var left = new List<BuildFinding>();

        foreach (var entry in entries.Values)
        {
            if (!entry.IsEntity || entry.Canonical is null)
                continue;

            if (entry.Pointers.FirstOrDefault(pointer => !sound.Contains(pointer)) is { } broken)
            {
                left.Add(new BuildFinding(
                    BuildCodes.DynamicTypeUnresolved,
                    entry.Id,
                    $"The entity holds the type '{broken}', which is not a structural type of the set, was left out or holds itself, so the entity is left out.",
                    broken));

                continue;
            }

            if (set.Storage is null || !set.Storage.TryGetValue(entry.Id, out var stored) || !IsCollection(stored))
            {
                left.Add(new BuildFinding(
                    BuildCodes.DynamicEntityStorageMissing,
                    entry.Id,
                    "The set names no collection for the entity, or one MongoDB does not take, so the entity is left out."));

                continue;
            }

            candidates.Add(entry);
            storage[entry.Id] = stored;
        }

        if (candidates.Count == 0)
            return Unchanged(model, options, Ordered(findings, left));

        // The document reader reads the canonical form: what binds is what is published.
        DocumentTypes read;

        using (var document = JsonDocument.Parse(Canonical(candidates, entries)))
            read = DocumentModelBuilder.ReadTypes(document.RootElement, new DocumentModelOptions { Storage = storage });

        if (read.Findings.Count > 0)
        {
            // The subset admits nothing the reader has a finding for; one is this composer's fault, and nothing is taken.
            findings = Ordered(findings, left);
            findings.AddRange(read.Findings);

            return Unchanged(model, options, findings);
        }

        var accepted = new List<EntityDef>();
        var budget = WorkOf(options);
        var spent = 0L;

        // In the order of the ids. The limit of entities counts the accepted ones, so an entity left out for its
        // paths takes no place; and an entity past the limit is not indexed, so it costs nothing.
        foreach (var entity in read.Entities.OrderBy(entity => entity.Id, StringComparer.Ordinal))
        {
            if (accepted.Count == options.MaxEntities)
            {
                left.Add(new BuildFinding(
                    BuildCodes.DynamicLimitExceeded,
                    entity.Id,
                    $"An organisation has at most {options.MaxEntities} dynamic entities, so this one is left out.",
                    "entities"));

                continue;
            }

            // An entity left out for its paths takes no place, so the limit of entities does not bound how many of
            // them a set has indexed: the budget does. Past it nothing is indexed, whatever the entity is.
            if (spent >= budget)
            {
                left.Add(new BuildFinding(
                    BuildCodes.DynamicLimitExceeded,
                    entity.Id,
                    $"Reading the entities before this one took the {budget} paths one composition reads at most (twice {options.MaxEntities} entities of {options.MaxPaths} paths), "
                    + "most of them for entities that were left out, so this one is left out unread.",
                    "work"));

                continue;
            }

            var indexing = new List<BuildFinding>();

            // The walk ends at the limit: an entity that is left out for its paths has cost no more than the limit allows.
            ModelAssembler.Index(entity, indexing, options.MaxPaths);
            spent += Math.Max(1, entity.Paths.Count);

            if (indexing.Count > 0 || entity.Paths.Count > options.MaxPaths)
            {
                left.Add(new BuildFinding(
                    BuildCodes.DynamicLimitExceeded,
                    entity.Id,
                    $"A dynamic entity has at most {options.MaxPaths} paths, none deeper than {EntityDef.MaxPathSegments} segments, so this one is left out.",
                    "paths"));

                continue;
            }

            entity.IsDynamic = true;
            accepted.Add(entity);
        }

        findings = Ordered(findings, left);

        if (accepted.Count == 0)
            return Unchanged(model, options, findings);

        if (accepted.Count < candidates.Count)
        {
            var ids = accepted.Select(entity => entity.Id).ToHashSet(StringComparer.Ordinal);

            candidates = [.. candidates.Where(candidate => ids.Contains(candidate.Id))];
        }

        var pooled = Reached(candidates, entries).Select(id => read.Pool[id]).ToList();

        return new DynamicEntityComposition(
            options.Namespace,
            options.Prefix,
            ModelAssembler.Extend(model, accepted, pooled),
            [.. accepted.Select(entity => entity.Id)],
            Encoding.UTF8.GetString(Canonical(candidates, entries)),
            findings);
    }

    /// <summary>Whether a text can be the first segment of an entity id: a lower-case letter followed by lower-case letters, digits and <c>_</c>.</summary>
    public static bool IsNamespace(string? text) => text is not null && DynamicSubset.IsSegment(text);

    /// <summary>The most characters the prefix of a host's dynamic entities has.</summary>
    public const int MaxPrefixLength = 16;

    /// <summary>
    /// The paths one composition reads at most, over all the entities of a set: twice what a set at both
    /// limits has (<c>2 x MaxEntities x MaxPaths</c>). The paths read for an entity count whether it is
    /// accepted or left out, an entity that is left out for its paths counts with the limit it was read
    /// to, and once the sum has reached this the entities that follow in the order of the ids are left
    /// out unread (<see cref="BuildCodes.DynamicLimitExceeded"/>, detail <c>work</c>). The accepted
    /// entities of a set take at most half of it, so a set is cut only when it also holds entities that
    /// are left out, and at least <c>MaxEntities</c> of those have been read by then.
    /// </summary>
    public static long WorkOf(DynamicEntityOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        return 2L * Math.Max(1, options.MaxEntities) * Math.Max(1, options.MaxPaths);
    }

    /// <summary>
    /// Whether a text can be the prefix of a host's dynamic entities (<see cref="DynamicEntityOptions.Prefix"/>):
    /// a lower-case letter followed by lower-case letters, digits and <c>_</c>, at most
    /// <see cref="MaxPrefixLength"/> characters. Null and the empty text are none: a host has to name one.
    /// </summary>
    public static bool IsPrefix(string? text) => text is { Length: > 0 and <= MaxPrefixLength } && DynamicSubset.IsSegment(text);

    private static DynamicEntityComposition Unchanged(EntityModel model, DynamicEntityOptions options, List<BuildFinding> findings) =>
        new(options.Namespace, options.Prefix, model, [], "{}", findings);

    /// <summary>The findings of the entries, then the ones that leave a whole entity out in the order of the entities' ids.</summary>
    private static List<BuildFinding> Ordered(List<BuildFinding> findings, List<BuildFinding> left)
    {
        findings.AddRange(left.OrderBy(finding => finding.Target, StringComparer.Ordinal));
        left.Clear();

        return findings;
    }

    /// <summary>
    /// The structural types that can be held: an entry of the set that kept to the subset, and so
    /// does every type it holds, none of them the type itself. Found from the types that hold none
    /// upwards, so a type that is on a circle, or holds one that is missing, left out or an entity,
    /// is never reached, and neither is one that holds such a type. No chain of types is followed
    /// by a call inside a call: its length is the set's to choose.
    /// </summary>
    private static HashSet<string> Sound(SortedDictionary<string, DynamicEntry> entries)
    {
        var sound = new HashSet<string>(StringComparer.Ordinal);
        var waiting = new Dictionary<string, int>(StringComparer.Ordinal);
        var holders = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var ready = new Queue<string>();

        foreach (var entry in entries.Values)
        {
            if (entry.IsEntity || entry.Canonical is null)
                continue;

            var held = entry.Pointers.ToHashSet(StringComparer.Ordinal);

            if (held.Count == 0)
            {
                ready.Enqueue(entry.Id);
                continue;
            }

            waiting[entry.Id] = held.Count;

            foreach (var pointer in held)
            {
                if (!holders.TryGetValue(pointer, out var above))
                    holders[pointer] = above = [];

                above.Add(entry.Id);
            }
        }

        while (ready.TryDequeue(out var id))
        {
            sound.Add(id);

            if (!holders.TryGetValue(id, out var above))
                continue;

            foreach (var holder in above)
                if (--waiting[holder] == 0)
                    ready.Enqueue(holder);
        }

        return sound;
    }

    /// <summary>The ids of the entities and of every structural type one of them reaches, ordinally sorted.</summary>
    private static SortedSet<string> Reached(List<DynamicEntry> entities, SortedDictionary<string, DynamicEntry> entries)
    {
        var reached = new SortedSet<string>(StringComparer.Ordinal);
        var pending = new Stack<DynamicEntry>(entities);

        while (pending.TryPop(out var entry))
            if (reached.Add(entry.Id))
                foreach (var pointer in entry.Pointers)
                    pending.Push(entries[pointer]);

        return reached;
    }

    /// <summary>The <c>types</c> object of the entities and the types they reach, in canonical form.</summary>
    private static byte[] Canonical(List<DynamicEntry> entities, SortedDictionary<string, DynamicEntry> entries)
    {
        var buffer = new ArrayBufferWriter<byte>();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();

            foreach (var id in Reached(entities, entries))
            {
                writer.WritePropertyName(id);
                writer.WriteRawValue(entries[id].Canonical, skipInputValidation: true);
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Whether MongoDB takes the names: a collection that is not empty, not a system one and has no <c>$</c>; a database, where one is named, that is not empty.</summary>
    private static bool IsCollection(EntityStorage? storage) =>
        storage is { Collection: { Length: > 0 } collection }
        && !string.IsNullOrWhiteSpace(collection)
        && collection.AsSpan().IndexOfAny("$\0") < 0
        && !collection.StartsWith("system.", StringComparison.Ordinal)
        && storage.Database is not { Length: 0 }
        && (storage.Database is null || (!string.IsNullOrWhiteSpace(storage.Database) && storage.Database.AsSpan().IndexOfAny("/\\. \"$\0") < 0));
}
