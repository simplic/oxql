namespace OxQL.Core.Engine;

/// <summary>
/// What the caller may read of one entity: nothing, everything of the organisation, or the rows a
/// filter keeps.
/// </summary>
/// <param name="Allowed">Whether the caller may read the entity at all.</param>
/// <param name="Filter">
/// The rows the caller may read, as a filter of the storage the host runs on (for MongoDB a filter
/// document as JSON, on stored names); null or blank for all of them. Read only where <paramref name="Allowed"/>.
/// </param>
public sealed record EntityAccess(bool Allowed, string? Filter = null)
{
    /// <summary>The caller may read every row of the organisation.</summary>
    public static EntityAccess All { get; } = new(true);

    /// <summary>The caller may read nothing.</summary>
    public static EntityAccess None { get; } = new(false);
}

/// <summary>
/// Where a host says what the caller of the current request may read, beside the organisation
/// scope. The engine asks for the queried entity and for every collection an aggregate joins, and
/// applies the answer in front of each.
/// <para>
/// A queried entity the caller may not read is refused with 403. On an internal call (another
/// service's join, or a keyed fetch of this host) it answers no rows instead, and so does a joined
/// one: the row stays, what is joined to it is missing.
/// </para>
/// <para>
/// Registered per request scope; a host that registers none restricts nothing. Asked several times
/// per request and from the queries of a batch side by side, so an implementation keeps its answers
/// and is safe for concurrent calls. One that throws fails the query.
/// </para>
/// </summary>
public interface IEntityAccessPolicy
{
    /// <summary>What the caller may read of an entity of this host, named by its id (<c>logistics.tour</c>).</summary>
    ValueTask<EntityAccess> EntityAsync(string entityId, CancellationToken cancellationToken);

    /// <summary>
    /// What the caller may read of a collection no entity of the model is stored in: only a contract 1
    /// <c>lookup</c> names one. Nothing, unless the host says otherwise.
    /// </summary>
    ValueTask<EntityAccess> CollectionAsync(string collection, CancellationToken cancellationToken) => ValueTask.FromResult(EntityAccess.None);
}
