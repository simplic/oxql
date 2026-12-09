using System.Text.Json;
using OxQL.Model.Build;
using OxQL.Model.Dynamic;

namespace OxQL.IntegrationTests.Fleet;

/// <summary>
/// The dynamic entities of one lab service, as a case writes them: per organisation the pool
/// entries and where each entity's rows are stored. Every change gives the organisation a new
/// cache key, as a host does that keeps a version beside what its users define.
/// </summary>
public sealed class LabDynamicSource : IDynamicEntitySource
{
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, (long Version, DynamicEntitySet Set)> sets = [];
    private readonly Dictionary<Guid, int> reads = [];
    private long version;

    /// <summary>How often the organisation's set was read.</summary>
    public int ReadsOf(Guid organisation)
    {
        lock (gate)
            return reads.GetValueOrDefault(organisation);
    }

    /// <summary>
    /// Gives the organisation a set: <paramref name="types"/> is the pool as JSON text (entity entries
    /// by id, structural types by <c>t_</c> name), <paramref name="storage"/> the collection of each entity.
    /// </summary>
    public void Define(Guid organisation, string types, IReadOnlyDictionary<string, string> storage)
    {
        var set = new DynamicEntitySet(
            JsonSerializer.Deserialize<JsonElement>(types),
            storage.ToDictionary(pair => pair.Key, pair => new EntityStorage(pair.Value), StringComparer.Ordinal));

        lock (gate)
            sets[organisation] = (++version, set);
    }

    /// <summary>Takes the organisation's set away: it has no dynamic entity from then on.</summary>
    public void Remove(Guid organisation)
    {
        lock (gate)
            sets.Remove(organisation);
    }

    public ValueTask<string?> CacheKeyAsync(Guid organisation, CancellationToken cancellationToken)
    {
        lock (gate)
            return ValueTask.FromResult(sets.TryGetValue(organisation, out var defined)
                ? defined.Version.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : null);
    }

    public ValueTask<DynamicEntitySet> ReadAsync(Guid organisation, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            reads[organisation] = reads.GetValueOrDefault(organisation) + 1;

            return ValueTask.FromResult(sets.TryGetValue(organisation, out var defined)
                ? defined.Set
                : new DynamicEntitySet(JsonSerializer.Deserialize<JsonElement>("{}"), new Dictionary<string, EntityStorage>()));
        }
    }
}
