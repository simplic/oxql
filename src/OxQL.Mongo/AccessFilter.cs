using MongoDB.Bson;
using OxQL.Core.Engine;
using OxQL.Model;

namespace OxQL.Mongo;

/// <summary>
/// Puts what the caller may read (<see cref="IEntityAccessPolicy"/>) into an aggregate: a leading
/// <c>$match</c> for the queried entity, and one at the head of the sub-pipeline of every
/// <c>$lookup</c>, by the collection it reads. It works on the finished stages, right before they
/// are sent, so no path to the database goes around it. A stage that reads another collection in a
/// way it does not know is refused rather than sent unfiltered.
/// </summary>
internal static class AccessFilter
{
    /// <summary>The stages with the caller's access applied; the given stages are not changed.</summary>
    public static async ValueTask<IReadOnlyList<BsonDocument>> ApplyAsync(IEntityAccessPolicy policy, EntityModel model, EntityDef entity, IReadOnlyList<BsonDocument> stages, CancellationToken cancellationToken)
    {
        var applied = new List<BsonDocument>(stages.Count + 1);

        if (Match(await policy.EntityAsync(entity.Id, cancellationToken).ConfigureAwait(false)) is { } match)
            applied.Add(match);

        foreach (var stage in stages)
            applied.Add(await StageAsync(policy, model, entity, stage, cancellationToken).ConfigureAwait(false));

        return applied;
    }

    private static async ValueTask<BsonDocument> StageAsync(IEntityAccessPolicy policy, EntityModel model, EntityDef root, BsonDocument stage, CancellationToken cancellationToken)
    {
        switch (stage.GetElement(0).Name)
        {
            case "$lookup":
            {
                var lookup = new BsonDocument(stage["$lookup"].AsBsonDocument);
                var pipeline = new BsonArray();

                foreach (var access in await JoinedAsync(policy, model, root, lookup["from"].AsString, cancellationToken).ConfigureAwait(false))
                    if (Match(access) is { } match)
                        pipeline.Add(match);

                if (lookup.TryGetValue("pipeline", out var inner))
                    foreach (var nested in inner.AsBsonArray)
                        pipeline.Add(await StageAsync(policy, model, root, nested.AsBsonDocument, cancellationToken).ConfigureAwait(false));

                lookup["pipeline"] = pipeline;

                return new BsonDocument("$lookup", lookup);
            }

            case "$facet":
            {
                var facet = new BsonDocument();

                foreach (var branch in stage["$facet"].AsBsonDocument)
                {
                    var pipeline = new BsonArray();

                    foreach (var nested in branch.Value.AsBsonArray)
                        pipeline.Add(await StageAsync(policy, model, root, nested.AsBsonDocument, cancellationToken).ConfigureAwait(false));

                    facet[branch.Name] = pipeline;
                }

                return new BsonDocument("$facet", facet);
            }

            case "$graphLookup" or "$unionWith" or "$out" or "$merge":
                throw new NotSupportedException($"The caller's access cannot be applied to a '{stage.GetElement(0).Name}' stage.");

            default:
                return stage;
        }
    }

    /// <summary>The access to a joined collection: that of every entity stored in it, all of which apply.</summary>
    private static async ValueTask<IReadOnlyList<EntityAccess>> JoinedAsync(IEntityAccessPolicy policy, EntityModel model, EntityDef root, string collection, CancellationToken cancellationToken)
    {
        // A join reads the queried entity's database.
        var stored = model.Entities.Values.Where(entity => entity.Collection == collection && entity.Database == root.Database).ToList();

        if (stored.Count == 0)
            return [await policy.CollectionAsync(collection, cancellationToken).ConfigureAwait(false)];

        var access = new List<EntityAccess>(stored.Count);

        foreach (var entity in stored)
            access.Add(await policy.EntityAsync(entity.Id, cancellationToken).ConfigureAwait(false));

        return access;
    }

    private static BsonDocument? Match(EntityAccess access)
    {
        if (!access.Allowed)
            return new BsonDocument("$match", new BsonDocument("_id", new BsonDocument("$in", new BsonArray())));

        return string.IsNullOrWhiteSpace(access.Filter) ? null : new BsonDocument("$match", BsonDocument.Parse(access.Filter));
    }
}
