using System.Text.Json;
using OxQL.Model.Build;

namespace OxQL.Model.Dynamic;

/// <summary>
/// The entities a host defines at runtime, per organisation: the engine's per-request view of
/// them. The host implements it over wherever it keeps the definitions; the engine composes
/// what it accepts of the set into the model the request binds against
/// (<see cref="DynamicEntityComposer"/>).
/// </summary>
public interface IDynamicEntitySource
{
    /// <summary>
    /// A value that is the same for as long as the organisation's set is, and another one after
    /// any change to it; null when the organisation has no dynamic entity. Read once on every
    /// request (a batch is one), so it has to be cheap. It keys the composed model and is never
    /// published. The token ends when the caller gives up or the host's deadline for its source
    /// has passed (<c>OxQL:Dynamic:ReadTimeoutMs</c>); what this throws fails the request.
    /// </summary>
    ValueTask<string?> CacheKeyAsync(Guid organisation, CancellationToken cancellationToken);

    /// <summary>
    /// The organisation's set. Read once per value of <see cref="CacheKeyAsync"/>, by one request
    /// however many arrive together. The token ends when that request's caller gives up or the
    /// host's deadline for its source has passed; what this throws fails that request and the ones
    /// that waited for it, and the next request reads again.
    /// </summary>
    ValueTask<DynamicEntitySet> ReadAsync(Guid organisation, CancellationToken cancellationToken);
}

/// <summary>One organisation's dynamic entities as its host describes them.</summary>
/// <param name="Types">
/// The entities and the structural types they hold, as the <c>types</c> object of an Ox Schema
/// document, in the subset <see cref="DynamicEntityComposer"/> states. The element has to stay
/// readable for as long as the set is held (a <see cref="JsonElement"/> of a disposed document is not).
/// </param>
/// <param name="Storage">Where each entity is stored, by entity id. An entity without an entry is left out. Never published.</param>
public sealed record DynamicEntitySet(JsonElement Types, IReadOnlyDictionary<string, EntityStorage> Storage);
