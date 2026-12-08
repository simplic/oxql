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

    /// <summary>The most dynamic entities one organisation has; the ones past it, in the order of their ids, are left out.</summary>
    public int MaxEntities { get; init; } = 200;

    /// <summary>The most paths one dynamic entity has; an entity with more is left out.</summary>
    public int MaxPaths { get; init; } = 1000;
}

/// <summary>A host's model and what the engine accepted of one organisation's dynamic entities.</summary>
public sealed class DynamicEntityComposition
{
    internal DynamicEntityComposition(EntityModel model, IReadOnlyList<string> entities, string types, IReadOnlyList<BuildFinding> findings)
    {
        Model = model;
        Entities = entities;
        Types = types;
        Revision = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(types)));
        Findings = findings;
    }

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
    /// What was left out and why: the entries that break a rule of their own, in the order of their
    /// ids, then the entities left out for a type they hold, their storage or a limit, in the order
    /// of theirs. Empty when the whole set was accepted.
    /// </summary>
    public IReadOnlyList<BuildFinding> Findings { get; }
}

/// <summary>
/// Composes a host's model with one organisation's dynamic entities
/// (<see cref="IDynamicEntitySource"/>). An entity that breaks a rule is left out with a
/// finding and the rest of the set stays; a host that calls this when a definition is saved
/// refuses there what a request would leave out.
/// </summary>
/// <remarks>
/// <para>
/// A dynamic entity is described in a subset of the document format, and the subset is closed:
/// a member of the format that is not named here leaves the entry out.
/// </para>
/// <list type="bullet">
///   <item>An entity entry has an id <c>&lt;namespace&gt;.&lt;entity&gt;</c> (each segment <c>[a-z][a-z0-9_]*</c>)
///   that is no id, retired id or pool id of the host's own model, says <c>"entity": true</c> and has a
///   collection in <see cref="DynamicEntitySet.Storage"/>. It may carry <c>displayName</c> and
///   <c>description</c>. What follows from its members (<c>aliases</c>, <c>key</c>, <c>display</c>,
///   <c>extendable</c>, <c>queryable</c>, <c>notFilterable</c>, <c>notSortable</c>, <c>items</c>) it may
///   state as it follows, and the accepted entry carries it either way.</item>
///   <item>A structural entry has an id <c>t_&lt;name&gt;</c> that is not in the host's pool, and may carry
///   <c>description</c>. An entity holds only structural types of its own set, and no type holds itself.</item>
///   <item>A property says <c>name</c> (<c>[a-z][a-zA-Z0-9_]*</c>, once per entry), <c>storageName</c>
///   (once per entry, without <c>.</c>, <c>$</c>, <c>*</c> and <c>#</c>), <c>kind</c> and <c>nullable</c>,
///   and may carry <c>displayName</c>, <c>description</c>, <c>constraints</c> and <c>deprecated</c>.</item>
///   <item>The kinds are <c>string</c>, <c>long</c>, <c>decimal</c>, <c>bool</c>, <c>dateTime</c>,
///   <c>guid</c>, <c>object</c> (with <c>type</c>), <c>array</c> (with <c>of</c>: any of the others)
///   and <c>unknown</c>. The host stores each as the document reader takes it to be stored: a string,
///   an Int64, a Decimal128, a boolean, a BSON date, a binary guid of subtype 4.</item>
///   <item>The key is the member <c>id</c>: a guid, never null, stored under <c>_id</c>. The rows are
///   scoped by the member <c>organizationId</c>: a guid, never null.</item>
/// </list>
/// </remarks>
public static class DynamicEntityComposer
{
    /// <summary>The model of <paramref name="model"/> and what the rules accept of <paramref name="set"/>. <paramref name="model"/> is read, never written.</summary>
    /// <exception cref="ArgumentException">The namespace is no id segment, or a limit is below one.</exception>
    public static DynamicEntityComposition Compose(EntityModel model, DynamicEntitySet set, DynamicEntityOptions options)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(options);

        if (!IsNamespace(options.Namespace))
            throw new ArgumentException($"The namespace '{options.Namespace}' is not the first segment of an entity id: a lower-case letter followed by lower-case letters, digits and '_'.", nameof(options));

        if (options.MaxEntities < 1 || options.MaxPaths < 1)
            throw new ArgumentException("The limits of dynamic entities are at least one.", nameof(options));

        var findings = new List<BuildFinding>();

        if (set.Types.ValueKind != JsonValueKind.Object)
        {
            findings.Add(new BuildFinding(
                BuildCodes.DynamicSetUnreadable,
                options.Namespace,
                "The set is not the 'types' object of a schema document, so none of it is described."));

            return Unchanged(model, findings);
        }

        var entries = new DynamicSubset(model, options, findings).Read(set.Types);
        var sound = new Dictionary<string, bool>(StringComparer.Ordinal);
        var candidates = new List<DynamicEntry>();
        var storage = new Dictionary<string, EntityStorage>(StringComparer.Ordinal);

        foreach (var entry in entries.Values)
        {
            if (!entry.IsEntity || entry.Canonical is null)
                continue;

            if (entry.Pointers.FirstOrDefault(pointer => !Sound(pointer, entries, sound, [])) is { } broken)
            {
                findings.Add(new BuildFinding(
                    BuildCodes.DynamicTypeUnresolved,
                    entry.Id,
                    $"The entity holds the type '{broken}', which is not a structural type of the set, was left out or holds itself, so the entity is left out.",
                    broken));

                continue;
            }

            if (set.Storage is null || !set.Storage.TryGetValue(entry.Id, out var stored) || !IsCollection(stored))
            {
                findings.Add(new BuildFinding(
                    BuildCodes.DynamicEntityStorageMissing,
                    entry.Id,
                    "The set names no collection for the entity, or one MongoDB does not take, so the entity is left out."));

                continue;
            }

            if (candidates.Count == options.MaxEntities)
            {
                findings.Add(new BuildFinding(
                    BuildCodes.DynamicLimitExceeded,
                    entry.Id,
                    $"An organisation has at most {options.MaxEntities} dynamic entities, so this one is left out.",
                    "entities"));

                continue;
            }

            candidates.Add(entry);
            storage[entry.Id] = stored;
        }

        if (candidates.Count == 0)
            return Unchanged(model, findings);

        // The document reader reads the canonical form: what binds is what is published.
        var types = Canonical(candidates, entries);
        DocumentTypes read;

        using (var document = JsonDocument.Parse(types))
            read = DocumentModelBuilder.ReadTypes(document.RootElement, new DocumentModelOptions { Storage = storage });

        if (read.Findings.Count > 0)
        {
            // The subset admits nothing the reader has a finding for; one is this composer's fault, and nothing is taken.
            findings.AddRange(read.Findings);

            return Unchanged(model, findings);
        }

        var accepted = new List<EntityDef>();

        foreach (var entity in read.Entities)
        {
            var indexing = new List<BuildFinding>();

            ModelAssembler.Index(entity, indexing);

            if (indexing.Count > 0 || entity.Paths.Count > options.MaxPaths)
            {
                findings.Add(new BuildFinding(
                    BuildCodes.DynamicLimitExceeded,
                    entity.Id,
                    $"A dynamic entity has at most {options.MaxPaths} paths, none deeper than {EntityDef.MaxPathSegments} segments, so this one is left out.",
                    "paths"));

                continue;
            }

            entity.IsDynamic = true;
            accepted.Add(entity);
        }

        if (accepted.Count == 0)
            return Unchanged(model, findings);

        if (accepted.Count < candidates.Count)
        {
            candidates = [.. candidates.Where(candidate => accepted.Any(entity => entity.Id == candidate.Id))];
            types = Canonical(candidates, entries);
        }

        var pooled = Reached(candidates, entries).Select(id => read.Pool[id]).ToList();

        return new DynamicEntityComposition(
            ModelAssembler.Extend(model, accepted, pooled),
            [.. accepted.Select(entity => entity.Id)],
            Encoding.UTF8.GetString(types),
            findings);
    }

    /// <summary>Whether a text can be the first segment of an entity id: a lower-case letter followed by lower-case letters, digits and <c>_</c>.</summary>
    public static bool IsNamespace(string? text) => text is not null && DynamicSubset.IsSegment(text);

    private static DynamicEntityComposition Unchanged(EntityModel model, List<BuildFinding> findings) =>
        new(model, [], "{}", findings);

    /// <summary>
    /// Whether a structural type can be held: it is an entry of the set that kept to the subset, and
    /// so is every type it holds, none of them the type itself. A type met again on the way down
    /// holds itself.
    /// </summary>
    private static bool Sound(string id, SortedDictionary<string, DynamicEntry> entries, Dictionary<string, bool> sound, HashSet<string> above)
    {
        if (sound.TryGetValue(id, out var known))
            return known;

        if (!entries.TryGetValue(id, out var entry) || entry.IsEntity || entry.Canonical is null || !above.Add(id))
            return sound[id] = false;

        var holds = entry.Pointers.All(pointer => Sound(pointer, entries, sound, above));

        above.Remove(id);

        return sound[id] = holds;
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
