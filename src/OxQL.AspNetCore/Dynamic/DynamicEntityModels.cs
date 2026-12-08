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
/// A singleton. The source is the host's and lives per request, so it is handed in by the request
/// that asks and never kept.
/// </remarks>
public sealed class DynamicEntityModels
{
    /// <summary>The most findings of one composition that are logged one by one.</summary>
    private const int LoggedFindings = 20;

    private readonly IEntityModelProvider models;
    private readonly DynamicEntityOptions composing;
    private readonly int capacity;
    private readonly ILogger logger;
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, Entry> entries = [];
    private long used;

    /// <summary>The models over the host's own model, for dynamic entities under <paramref name="namespace"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="namespace"/> is not the first segment of an entity id.</exception>
    public DynamicEntityModels(IEntityModelProvider models, OxQLOptions options, string @namespace, ILogger<DynamicEntityModels>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        this.models = models ?? throw new ArgumentNullException(nameof(models));
        this.logger = logger ?? NullLogger<DynamicEntityModels>.Instance;
        Namespace = DynamicEntityComposer.IsNamespace(@namespace)
            ? @namespace
            : throw new ArgumentException(
                $"'{@namespace}' cannot be the namespace of dynamic entities: the first segment of an entity id is a lower-case letter followed by lower-case letters, digits and '_'.",
                nameof(@namespace));
        composing = new DynamicEntityOptions
        {
            Namespace = Namespace,
            MaxEntities = Math.Max(1, options.Dynamic.MaxEntities),
            MaxPaths = Math.Max(1, options.Dynamic.MaxPaths),
        };
        capacity = Math.Max(1, options.Dynamic.CachedOrganisations);
    }

    /// <summary>The first segment of every dynamic entity's id on this host.</summary>
    public string Namespace { get; }

    /// <summary>
    /// The composition of the organisation's set as <paramref name="source"/> has it now, or null
    /// when the organisation has no dynamic entity. What the source throws reaches the caller, and
    /// nothing is kept of it.
    /// </summary>
    public async ValueTask<DynamicEntityComposition?> ForAsync(IDynamicEntitySource source, Guid organisation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);

        var key = await source.CacheKeyAsync(organisation, cancellationToken).ConfigureAwait(false);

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
                return await entry.Composed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (entry.Composed.Task.IsFaulted && !cancellationToken.IsCancellationRequested)
            {
                // The request that read the set failed or was given up; this one reads the set itself.
            }
        }
    }

    private async Task<DynamicEntityComposition> ComposeAsync(IDynamicEntitySource source, Guid organisation, Entry entry, CancellationToken cancellationToken)
    {
        try
        {
            var set = await source.ReadAsync(organisation, cancellationToken).ConfigureAwait(false);
            var composition = DynamicEntityComposer.Compose(models.Model, set, composing);

            Log(organisation, composition);
            entry.Composed.SetResult(composition);

            return composition;
        }
        catch (Exception exception)
        {
            lock (gate)
                if (entries.TryGetValue(organisation, out var kept) && ReferenceEquals(kept, entry))
                    entries.Remove(organisation);

            entry.Composed.SetException(exception);
            // Read here, so a failure nobody waited for is not reported as unobserved.
            _ = entry.Composed.Task.Exception;

            throw;
        }
    }

    /// <summary>Drops the organisations used longest ago while there are more than the host keeps; never the one just added.</summary>
    private void Trim(Guid added)
    {
        while (entries.Count > capacity)
        {
            var oldest = entries.Where(pair => pair.Key != added).MinBy(pair => pair.Value.Used);

            entries.Remove(oldest.Key);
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

    /// <summary>One organisation's composition under the cache key it was read for.</summary>
    private sealed class Entry(string key)
    {
        public string Key { get; } = key;

        public TaskCompletionSource<DynamicEntityComposition> Composed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long Used { get; set; }
    }
}
