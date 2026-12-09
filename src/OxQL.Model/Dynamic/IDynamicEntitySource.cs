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
    /// any change to it; null when the organisation has no dynamic entity. It keys the composed
    /// model and is never published.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Equal keys mean equal sets.</b> The engine keeps what it composed under the key and uses it
    /// again whenever the source names that key, also after it named others in between. A key may
    /// come back (the hash of the set's content does when a change is undone) only with the set it
    /// named before: a version or a time of last change that is never reused, or a digest of
    /// everything <see cref="ReadAsync"/> answers, the storage included. A count, a time of coarse
    /// resolution or a hash of a part of the set is no key.
    /// </para>
    /// <para>
    /// Read once on every request (a batch is one), so it has to be cheap, and once more after every
    /// read of the set: the key and the set are two answers, the set may change between them, and the
    /// engine keeps a set only under a key the source named before the read and after it. Where the
    /// key is another one after the read, the engine reads the set again under that one, a few times
    /// at most; a set that changes during every read is answered as it was read last and is not kept.
    /// A null after a read says the organisation has no dynamic entity any more.
    /// </para>
    /// <para>
    /// The token ends when the caller gives up or the host's deadline for its source has passed
    /// (<c>OxQL:Dynamic:ReadTimeoutMs</c>, for every call on its own); what this throws fails the
    /// request, and after a read the requests that waited for that read with it.
    /// </para>
    /// </remarks>
    ValueTask<string?> CacheKeyAsync(Guid organisation, CancellationToken cancellationToken);

    /// <summary>
    /// The organisation's set as it is when this is called, whatever key was named before. Read once
    /// per value of <see cref="CacheKeyAsync"/>, by one request however many arrive together, and
    /// again by that request when the key is another one after the read than before it. The token ends when that request's caller gives up or the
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
