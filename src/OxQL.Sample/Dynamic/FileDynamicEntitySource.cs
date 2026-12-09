using System.Globalization;
using System.Text.Json;
using OxQL.Model.Build;
using OxQL.Model.Dynamic;

namespace OxQL.Sample.Dynamic;

/// <summary>
/// The Sample host's dynamic entities, read from a JSON file: per organisation the pool entries
/// (<c>types</c>) and the collection of each entity (<c>storage</c>). The key <c>*</c> stands for
/// every organisation the file does not name.
/// <code>
/// { "*": { "types": { "vehicle.ds_kpi_daily": { "entity": true, "properties": [ … ] } },
///          "storage": { "vehicle.ds_kpi_daily": "kpi_daily" } } }
/// </code>
/// The cache key is the file's time of last change, so the engine reads the file again after an
/// edit and not before. A real host keeps what its users define in its database and a version
/// beside it; the contract is the same: a cheap key on every request, the set when the key changes.
/// </summary>
public sealed class FileDynamicEntitySource(string path) : IDynamicEntitySource
{
    /// <summary>The configuration key that names the file; without it the Sample host has no dynamic entities.</summary>
    public const string FileKey = "Sample:DynamicEntities:File";

    /// <inheritdoc/>
    public ValueTask<string?> CacheKeyAsync(Guid organisation, CancellationToken cancellationToken) =>
        ValueTask.FromResult(File.Exists(path)
            ? File.GetLastWriteTimeUtc(path).Ticks.ToString(CultureInfo.InvariantCulture)
            : null);

    /// <inheritdoc/>
    public async ValueTask<DynamicEntitySet> ReadAsync(Guid organisation, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        var root = document.RootElement;

        if (root.ValueKind != JsonValueKind.Object
            || !(root.TryGetProperty(organisation.ToString("D"), out var set) || root.TryGetProperty("*", out set))
            || set.ValueKind != JsonValueKind.Object)
            return new DynamicEntitySet(Empty, new Dictionary<string, EntityStorage>());

        var storage = new Dictionary<string, EntityStorage>(StringComparer.Ordinal);

        if (set.TryGetProperty("storage", out var collections) && collections.ValueKind == JsonValueKind.Object)
            foreach (var entry in collections.EnumerateObject())
                if (entry.Value.ValueKind == JsonValueKind.String)
                    storage[entry.Name] = new EntityStorage(entry.Value.GetString()!);

        // The document is disposed with this call; the set outlives it.
        return new DynamicEntitySet(set.TryGetProperty("types", out var types) ? types.Clone() : Empty, storage);
    }

    private static JsonElement Empty => JsonSerializer.Deserialize<JsonElement>("{}");
}
