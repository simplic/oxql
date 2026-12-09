using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OxQL.Core.Engine;
using OxQL.Core.Models;
using OxQL.Model.Dynamic;

namespace OxQL.AspNetCore.Dynamic;

/// <summary>
/// The models of a host with dynamic entities: per organisation, the host's own model composed
/// with what the engine accepted of the organisation's set (<see cref="DynamicEntityComposer"/>).
/// A composition is kept for as long as the organisation's source names the same cache key, and is
/// built once however many requests ask for it at the same time. The host's own model is read and
/// never written, so every organisation's model shares it.
/// </summary>
/// <remarks>
/// <para>
/// A singleton. The source is the host's and lives per request, so it is handed in by the request
/// that asks and never kept.
/// </para>
/// <para>
/// The key and the set are two answers of the source, and the set may change between them. So the
/// key is asked again after every read, and a composition is kept only under a key the source named
/// before the read and after it: the set that was read is then that key's (a source's keys are equal
/// only for equal sets). Where the key is another one after the read, the set is read again under
/// that one, <see cref="ReadAttempts"/> times at most; a set that changed during every one of them
/// is answered as it was read last, to the request and the ones that waited, and nothing is kept, so
/// the next request reads again. A key that is gone after a read answers them that the organisation
/// has no dynamic entity.
/// </para>
/// <para>
/// A read that fails, or that the source does not answer within <c>OxQL:Dynamic:ReadTimeoutMs</c>,
/// fails the request that made it and every request that waited for it, and nothing is kept of it:
/// the next request reads again. Only a read whose request was given up by its caller is taken over
/// by one that waited.
/// </para>
/// <para>
/// A host's dynamic entities are under the namespace of its own entities, and their names start with
/// <see cref="Prefix"/>, which no name of the host's own entities under that namespace does. A host
/// that has entities of its own and none under <see cref="Namespace"/>, or one there whose name starts
/// with the prefix, is refused: when it starts, or, where its model is not built by then, before the
/// first set is composed.
/// </para>
/// </remarks>
public sealed class DynamicEntityModels
{
    /// <summary>The most findings of one composition that are logged one by one.</summary>
    private const int LoggedFindings = 20;

    /// <summary>How often one composition reads the set at most, while the source names another cache key after a read than before it.</summary>
    internal const int ReadAttempts = 3;

    private readonly IEntityModelProvider models;
    private readonly DynamicEntityOptions composing;
    private readonly int capacity;
    private readonly TimeSpan? deadline;
    private readonly ILogger logger;
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, Entry> entries = [];
    private long used;

    /// <summary>The host's own model the namespace was last checked against.</summary>
    private volatile Model.EntityModel? own;

    /// <summary>
    /// The models over the host's own model, for dynamic entities under <paramref name="namespace"/>
    /// whose names start with <paramref name="prefix"/>.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// <paramref name="namespace"/> is not the first segment of an entity id, or <paramref name="prefix"/>
    /// is missing or no prefix (<see cref="DynamicEntityComposer.IsPrefix"/>).
    /// </exception>
    public DynamicEntityModels(IEntityModelProvider models, OxQLOptions options, string @namespace, string prefix, ILogger<DynamicEntityModels>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        this.models = models ?? throw new ArgumentNullException(nameof(models));
        this.logger = logger ?? NullLogger<DynamicEntityModels>.Instance;

        Check(@namespace, prefix);

        Namespace = @namespace;
        Prefix = prefix;
        composing = new DynamicEntityOptions
        {
            Namespace = Namespace,
            Prefix = Prefix,
            MaxEntities = Math.Max(1, options.Dynamic.MaxEntities),
            MaxPaths = Math.Max(1, options.Dynamic.MaxPaths),
        };
        capacity = Math.Max(1, options.Dynamic.CachedOrganisations);
        deadline = options.Dynamic.ReadTimeoutMs > 0 ? TimeSpan.FromMilliseconds(options.Dynamic.ReadTimeoutMs) : null;
    }

    /// <summary>The first segment of every dynamic entity's id on this host.</summary>
    public string Namespace { get; }

    /// <summary>
    /// What the name of every dynamic entity of this host starts with: an id is
    /// <c>&lt;namespace&gt;.&lt;prefix&gt;&lt;rest&gt;</c>, and no entity the host declares in code is named so.
    /// </summary>
    public string Prefix { get; }

    /// <summary>Refuses a namespace or a prefix a host cannot register its dynamic entities under, in the words a host reads when it does not start.</summary>
    /// <exception cref="ArgumentException">The namespace is no first segment of an entity id, or the prefix is missing or none.</exception>
    internal static void Check(string? @namespace, string? prefix)
    {
        if (!DynamicEntityComposer.IsNamespace(@namespace))
            throw new ArgumentException(
                $"'{@namespace}' cannot be the namespace of dynamic entities: the first segment of an entity id is a lower-case letter followed by lower-case letters, digits and '_'.",
                nameof(@namespace));

        if (string.IsNullOrEmpty(prefix))
            throw new ArgumentException(
                "OxQL dynamic entities need a name prefix, and none is given (AddOxQLDynamicEntities): a lower-case letter followed by lower-case letters, digits and '_', "
                + $"at most {DynamicEntityComposer.MaxPrefixLength} characters. With the prefix 'ds_' a dynamic entity is '{@namespace}.ds_<name>', and no entity the host declares in code is named so.",
                nameof(prefix));

        if (!DynamicEntityComposer.IsPrefix(prefix))
            throw new ArgumentException(
                $"'{LogText.Of(prefix, 40)}' cannot be the name prefix of OxQL dynamic entities (AddOxQLDynamicEntities): a prefix is a lower-case letter followed by lower-case letters, "
                + $"digits and '_', at most {DynamicEntityComposer.MaxPrefixLength} characters, like 'ds_'.",
                nameof(prefix));
    }

    /// <summary>
    /// What a request of this host would accept of <paramref name="set"/>: composed with the host's
    /// own model under its namespace, its prefix and its configured limits, as <see cref="ForAsync"/> composes the
    /// set its source reads. Nothing is read from a source and nothing is kept, so a host calls this
    /// when a definition is saved and refuses there what a request would leave out.
    /// </summary>
    /// <exception cref="InvalidOperationException">The host's own entities are under another namespace, or one of them is named with the prefix.</exception>
    public DynamicEntityComposition Compose(DynamicEntitySet set)
    {
        ArgumentNullException.ThrowIfNull(set);

        return DynamicEntityComposer.Compose(Own(), set, composing);
    }

    /// <summary>
    /// Refuses a host whose own entities are all under another namespace than its dynamic ones
    /// (explain names one service a host, and the entities of both are that service's), and one that
    /// declares an entity under <see cref="Namespace"/> whose name starts with <see cref="Prefix"/>:
    /// the prefix is what keeps a dynamic id from ever being one of the host's own.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The host has entities of its own and none under <see cref="Namespace"/>, or an entity or a retired
    /// id of its own under <see cref="Namespace"/> is named with <see cref="Prefix"/>.
    /// </exception>
    public void Verify() => Own();

    /// <summary>The host's own model, checked once against the namespace and the prefix of its dynamic entities.</summary>
    private Model.EntityModel Own()
    {
        var model = models.Model;

        if (ReferenceEquals(model, own))
            return model;

        // The names of the host's own entities in the dynamic namespace, current and retired: none is where a dynamic one is named.
        var reserved = $"{Namespace}.{Prefix}";
        var named = model.Entities.Keys.Concat(model.RetiredIds.Keys)
            .Where(id => id.StartsWith(reserved, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        if (named.Count > 0)
            throw new InvalidOperationException(
                $"OxQL dynamic entities are registered under the namespace '{Namespace}' with the name prefix '{Prefix}', but this host declares "
                + $"{string.Join(", ", named.Take(5).Select(id => $"'{id}'"))}{(named.Count > 5 ? $" and {named.Count - 5} more" : "")} in code. "
                + $"A name that starts with '{Prefix}' is a dynamic entity's: rename the host's own, or register another prefix (AddOxQLDynamicEntities).");

        if (model.Entities.Count > 0 && !model.Entities.Values.Any(entity => entity.Namespace == Namespace))
            throw new InvalidOperationException(
                $"OxQL dynamic entities are registered under the namespace '{Namespace}', but this host's own entities are under "
                + $"{string.Join(", ", model.Entities.Values.Select(entity => $"'{entity.Namespace}'").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))}. "
                + "A host's dynamic entities are under the namespace of its own entities: register them under that one (AddOxQLDynamicEntities).");

        own = model;

        return model;
    }

    /// <summary>
    /// The composition of the organisation's set as <paramref name="source"/> has it now, or null
    /// when the organisation has no dynamic entity. The source is asked for the cache key once; a
    /// request that finds another key than the one kept reads the set and asks for the key once more
    /// after each read, to keep the set under a key that is its own. What the source throws reaches
    /// the caller, and so does a <see cref="TimeoutException"/> when it does not answer in time;
    /// nothing is kept of either.
    /// </summary>
    /// <exception cref="InvalidOperationException">The host's own entities are under another namespace, or one of them is named with the prefix.</exception>
    public async ValueTask<DynamicEntityComposition?> ForAsync(IDynamicEntitySource source, Guid organisation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);

        Own();

        var key = await AnsweredAsync(token => source.CacheKeyAsync(organisation, token), "for the cache key", cancellationToken).ConfigureAwait(false);

        if (key is null)
        {
            lock (gate)
                entries.Remove(organisation);

            return null;
        }

        while (true)
        {
            Entry? entry;
            var reads = false;

            lock (gate)
            {
                if (!entries.TryGetValue(organisation, out entry) || entry.Key != key)
                {
                    entries[organisation] = entry = new Entry(key);
                    reads = true;
                    Trim(organisation);
                }

                entry.Used = ++used;
            }

            if (reads)
                return await ComposeAsync(source, organisation, entry, cancellationToken).ConfigureAwait(false);

            try
            {
                // A read that failed fails the ones that waited for it the same way: nobody reads again for them.
                return await entry.Composed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (entry.Composed.Task.IsCanceled && !cancellationToken.IsCancellationRequested)
            {
                // The request that read the set was given up by its caller; this one reads the set itself.
            }
        }
    }

    private async Task<DynamicEntityComposition?> ComposeAsync(IDynamicEntitySource source, Guid organisation, Entry entry, CancellationToken cancellationToken)
    {
        try
        {
            // The key the set is read under: the one the request found, then the one the source named after a read.
            var under = entry.Key;
            var reads = 0;
            DynamicEntitySet set;
            string? after;

            while (true)
            {
                set = await AnsweredAsync(token => source.ReadAsync(organisation, token), "with the set", cancellationToken).ConfigureAwait(false);

                // The set may have changed between the question for the key and the read: what was read is the
                // set of the key only if the source still names that key.
                after = await AnsweredAsync(token => source.CacheKeyAsync(organisation, token), "for the cache key", cancellationToken).ConfigureAwait(false);

                if (after is null || after == under || ++reads == ReadAttempts)
                    break;

                under = after;

                // A request that finds the new key waits for this read instead of starting one beside it.
                lock (gate)
                    if (entries.TryGetValue(organisation, out var held) && ReferenceEquals(held, entry))
                        entry.Key = after;
            }

            if (after is null)
            {
                // The organisation's set went while it was read: it has no dynamic entity, and neither have the requests that waited.
                Drop(organisation, entry);
                entry.Composed.SetResult(null);

                return null;
            }

            var composition = DynamicEntityComposer.Compose(Own(), set, composing);

            Log(organisation, composition);

            if (after != under)
            {
                // The set changed during every read. The requests are answered with it as it was read last, and it is
                // kept under no key: it is the set of none the source named, and the next request reads again.
                Drop(organisation, entry);
                logger.LogInformation(
                    "OxQL dynamic entities of organisation {OrganisationId}: the set changed during each of {Reads} reads, so it is answered as read last and not kept",
                    organisation,
                    ReadAttempts);
            }

            entry.Composed.SetResult(composition);

            // The reads that were in flight kept their places; now that this one has ended, the cache is brought back to its size.
            lock (gate)
                Trim(organisation);

            return composition;
        }
        catch (Exception exception)
        {
            Drop(organisation, entry);

            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                // Given up by its caller, which says nothing about the set: one that waited reads it.
                entry.Composed.TrySetCanceled(cancellationToken);
            }
            else
            {
                entry.Composed.SetException(exception);
                // Read here, so a failure nobody waited for is not reported as unobserved.
                _ = entry.Composed.Task.Exception;
            }

            throw;
        }
    }

    /// <summary>Takes the entry out of the cache where it is still the organisation's: nothing of its read is kept.</summary>
    private void Drop(Guid organisation, Entry entry)
    {
        lock (gate)
            if (entries.TryGetValue(organisation, out var kept) && ReferenceEquals(kept, entry))
                entries.Remove(organisation);
    }

    /// <summary>
    /// What the source answers, or a <see cref="TimeoutException"/> once <c>OxQL:Dynamic:ReadTimeoutMs</c>
    /// have passed. The source is handed a token that ends then, and one that does not honour it is left
    /// behind all the same. The caller's own cancellation travels as itself.
    /// </summary>
    private async Task<T> AnsweredAsync<T>(Func<CancellationToken, ValueTask<T>> ask, string asked, CancellationToken cancellationToken)
    {
        if (deadline is not { } within)
            return await ask(cancellationToken).ConfigureAwait(false);

        using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        limited.CancelAfter(within);

        var answer = ask(limited.Token).AsTask();

        try
        {
            return await answer.WaitAsync(limited.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (limited.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            Abandon(answer);

            throw new TimeoutException($"The host's dynamic entity source did not answer {asked} within {within.TotalMilliseconds:0} ms (OxQL:Dynamic:ReadTimeoutMs).");
        }
        catch (OperationCanceledException) when (!answer.IsCompleted)
        {
            // The caller gave up, and the source has not ended yet.
            Abandon(answer);

            throw;
        }
    }

    /// <summary>What a call that was left behind ends with belongs to nobody: it is read, so it is not reported as unobserved.</summary>
    private static void Abandon(Task answer) =>
        _ = answer.ContinueWith(static late => _ = late.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    /// <summary>
    /// Drops the organisations used longest ago while there are more than the host keeps; never the
    /// one named, and never one whose set is being read: the requests waiting for that read hold it,
    /// and dropping it would have the organisation's next request read the set a second time. So
    /// the cache is above its size for as long as more reads run than it keeps.
    /// </summary>
    private void Trim(Guid kept)
    {
        while (entries.Count > capacity)
        {
            var idle = entries.Where(pair => pair.Key != kept && pair.Value.Composed.Task.IsCompleted).ToList();

            if (idle.Count == 0)
                return;

            entries.Remove(idle.MinBy(pair => pair.Value.Used).Key);
        }
    }

    private void Log(Guid organisation, DynamicEntityComposition composition)
    {
        if (composition.Findings.Count == 0)
        {
            logger.LogDebug("OxQL dynamic entities of organisation {OrganisationId}: {Accepted} accepted, revision {Revision}", organisation, composition.Entities.Count, composition.Revision);
            return;
        }

        logger.LogWarning(
            "OxQL dynamic entities of organisation {OrganisationId}: {Accepted} accepted, {Findings} findings about what was left out, revision {Revision}",
            organisation,
            composition.Entities.Count,
            composition.Findings.Count,
            composition.Revision);

        // An id and a name are the organisation's text.
        foreach (var finding in composition.Findings.Take(LoggedFindings))
            logger.LogWarning(
                "OxQL dynamic entity finding for organisation {OrganisationId}: {Code} {Target}: {Message}",
                organisation,
                finding.Code,
                LogText.Of(finding.Target),
                LogText.Of(finding.Message, 600));
    }

    /// <summary>
    /// One organisation's composition under the cache key it was read for. The key is read and written
    /// under the gate: the request that reads the set moves it on when the source names another one after a read.
    /// The composition is null when the set was gone after the read.
    /// </summary>
    private sealed class Entry(string key)
    {
        public string Key { get; set; } = key;

        public TaskCompletionSource<DynamicEntityComposition?> Composed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long Used { get; set; }
    }
}
