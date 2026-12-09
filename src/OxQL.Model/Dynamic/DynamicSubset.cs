using System.Buffers;
using System.Text.Json;
using OxQL.Model.Build;

namespace OxQL.Model.Dynamic;

/// <summary>One entry of a dynamic set as <see cref="DynamicSubset"/> read it.</summary>
internal sealed class DynamicEntry(string id, bool isEntity)
{
    /// <summary>The pool key.</summary>
    public string Id { get; } = id;

    /// <summary>Whether the entry is an entity; a structural type otherwise.</summary>
    public bool IsEntity { get; } = isEntity;

    /// <summary>The entry in canonical form; null when a rule left it out.</summary>
    public byte[]? Canonical { get; set; }

    /// <summary>The structural types the entry's members hold, in the order they are met.</summary>
    public List<string> Pointers { get; } = [];
}

/// <summary>
/// Reads the entries of a dynamic set against the subset of the document format a dynamic entity
/// may use, each on its own, and writes the ones that keep to it in canonical form. The subset
/// is closed: a member of the format that is not listed here leaves the entry out, so nothing
/// is published and nothing reaches the document reader that this reader has not understood.
/// A name or a text the JSON reader does not hand out (half of a surrogate pair written as an
/// escape) leaves out the entry it stands in, and an id that cannot be read its entry.
/// </summary>
internal sealed class DynamicSubset(EntityModel model, DynamicEntityOptions options, List<BuildFinding> findings)
{
    private const string PointerPrefix = "#/types/";

    private static readonly string[] EntityMembers =
        ["displayName", "description", "entity", "aliases", "key", "display", "extendable", "queryable", "notFilterable", "notSortable", "items", "properties"];

    /// <summary>A structural entry may say that it is no entity; what it may not say is refused where the id is judged.</summary>
    private static readonly string[] StructuralMembers = ["description", "entity", "properties"];

    private static readonly string[] PropertyMembers =
        ["name", "storageName", "kind", "type", "of", "nullable", "displayName", "description", "constraints", "deprecated"];

    private static readonly string[] ElementMembers = ["kind", "type"];

    private static readonly string[] ConstraintMembers = ["maxLength", "min", "max", "pattern"];

    private static readonly string[] DeprecationMembers = ["since", "replacedBy", "note"];

    /// <summary>The members of an entity entry that are lists a dynamic entity has nothing to put in.</summary>
    private static readonly string[] EmptyLists = ["aliases", "notFilterable", "notSortable", "items"];

    /// <summary>What the reader keeps of a member to judge the entry it is a member of.</summary>
    private readonly record struct MemberFact(Kind Kind, string Storage, bool Nullable);

    /// <summary>The members of one entry read so far, by wire name, and the storage names they took.</summary>
    private sealed class Members
    {
        public Dictionary<string, MemberFact> ByName { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Storages { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>Every entry of the set by id, ordinally sorted; one a rule left out has no canonical form.</summary>
    public SortedDictionary<string, DynamicEntry> Read(JsonElement types)
    {
        var entries = new SortedDictionary<string, DynamicEntry>(StringComparer.Ordinal);
        var twice = new HashSet<string>(StringComparer.Ordinal);
        var named = new List<(string Id, JsonElement Entry)>();

        // An id that is no text has no place in the order of the ids: its finding comes first, and it names the set.
        foreach (var property in types.EnumerateObject())
        {
            if (NameOf(property) is { } id)
                named.Add((id, property.Value));
            else
                Find(BuildCodes.DynamicIdInvalid, options.Namespace, "An id of the set cannot be read as text, so its entry is left out.");
        }

        // In the order of the ids, so the findings of one set are the same however it is written.
        foreach (var (id, entry) in named.OrderBy(pair => pair.Id, StringComparer.Ordinal))
        {
            if (entries.ContainsKey(id))
            {
                twice.Add(id);
                continue;
            }

            entries[id] = ReadEntry(id, entry);
        }

        foreach (var id in twice.Order(StringComparer.Ordinal))
        {
            entries[id].Canonical = null;
            Find(BuildCodes.DynamicIdTaken, id, "The set names the id twice, so neither entry is described.");
        }

        return entries;
    }

    /// <summary>One entry on its own: what it cannot be read for leaves it out and no other.</summary>
    private DynamicEntry ReadEntry(string id, JsonElement entry)
    {
        var result = new DynamicEntry(id, isEntity: !IsStructuralId(id));

        try
        {
            result.Canonical = Describe(result, entry);
        }
        catch (InvalidOperationException exception) when (exception is not ObjectDisposedException)
        {
            // The JSON reader hands out no text that is not one (a lone half of a surrogate pair), wherever in the entry it stands.
            Find(BuildCodes.DynamicMemberInvalid, id, "A name or a text of the entry cannot be read as text, so the entry is left out.");
        }

        return result;
    }

    /// <summary>The entry in canonical form, or null when a rule leaves it out.</summary>
    private byte[]? Describe(DynamicEntry result, JsonElement entry)
    {
        var id = result.Id;
        var entityId = IsEntityId(id, options.Namespace);

        if (!entityId && result.IsEntity)
        {
            Find(
                BuildCodes.DynamicIdInvalid,
                id,
                $"The id is neither an entity id of this host ('{options.Namespace}.{options.Prefix}<name>', each segment a lower-case letter followed by lower-case letters, digits and '_') nor a structural id ('t_' and a name), so the entry is left out.");

            return null;
        }

        // Before every other rule: an id without the prefix is no dynamic entity's, whatever else the entry says.
        if (result.IsEntity && !IsPrefixed(id, options.Namespace, options.Prefix))
        {
            Find(
                BuildCodes.DynamicEntityPrefixMissing,
                id,
                $"The name of a dynamic entity of this host starts with '{options.Prefix}' and goes on after it ('{options.Namespace}.{options.Prefix}<name>'), and this one does not, so the entry is left out.",
                options.Prefix);

            return null;
        }

        if (entry.ValueKind != JsonValueKind.Object)
        {
            Find(BuildCodes.DynamicMemberInvalid, id, "The entry is not an object, so it is left out.");
            return null;
        }

        var ok = true;

        var marked = Present(entry, "entity", out var marker);

        if (result.IsEntity ? !marked || marker.ValueKind != JsonValueKind.True : marked && marker.ValueKind != JsonValueKind.False)
        {
            ok = false;
            Find(
                BuildCodes.DynamicIdInvalid,
                id,
                result.IsEntity
                    ? "The id is an entity id and the entry does not say \"entity\": true, so it is left out."
                    : "The id is a structural id and the entry says it is an entity, so it is left out.");
        }

        if (model.TypePool.ContainsKey(id) || (result.IsEntity && (model.Entities.ContainsKey(id) || model.RetiredIds.ContainsKey(id))))
        {
            ok = false;
            Find(BuildCodes.DynamicIdTaken, id, "The id is one of the host's own model, so the entry is left out.");
        }

        ok &= Closed(entry, result.IsEntity ? EntityMembers : StructuralMembers, id);
        ok &= Text(entry, "description", id, out var description);

        var displayName = (string?)null;

        if (result.IsEntity)
            ok &= Text(entry, "displayName", id, out displayName);

        var members = new Members();
        var properties = ReadProperties(id, entry, members, result.Pointers);

        ok &= properties is not null;

        var display = (string?)null;

        if (result.IsEntity && properties is not null)
        {
            display = WireNames.DisplayCandidates.FirstOrDefault(candidate => members.ByName.TryGetValue(candidate, out var fact) && fact.Kind == Kind.String);

            ok &= Key(id, members);
            ok &= Scope(id, members);
            ok &= Stated(id, entry, display);
        }

        if (!ok)
            return null;

        var buffer = new ArrayBufferWriter<byte>();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();

            if (displayName is not null)
                writer.WriteString("displayName", displayName);

            if (description is not null)
                writer.WriteString("description", description);

            if (result.IsEntity)
            {
                // What follows from the members is written by this reader, whether the host stated it or not.
                writer.WriteBoolean("entity", true);
                writer.WriteStartArray("aliases");
                writer.WriteEndArray();
                writer.WriteStartArray("key");
                writer.WriteStringValue(WireNames.IdWire);
                writer.WriteEndArray();

                if (display is not null)
                    writer.WriteString("display", display);

                writer.WriteBoolean("extendable", false);
                writer.WriteBoolean("queryable", true);
                writer.WriteStartArray("notFilterable");
                writer.WriteEndArray();
                writer.WriteStartArray("notSortable");
                writer.WriteEndArray();
                writer.WriteStartArray("items");
                writer.WriteEndArray();
            }

            writer.WritePropertyName("properties");
            writer.WriteRawValue(properties, skipInputValidation: true);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>The property list in canonical form, or null when the entry has none or one of its members breaks a rule.</summary>
    private byte[]? ReadProperties(string id, JsonElement entry, Members members, List<string> pointers)
    {
        if (!Present(entry, "properties", out var properties) || properties.ValueKind != JsonValueKind.Array)
        {
            Find(BuildCodes.DynamicMemberInvalid, id, "The entry has no property list, so it is left out.");
            return null;
        }

        var ok = true;
        var buffer = new ArrayBufferWriter<byte>();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();

            foreach (var descriptor in properties.EnumerateArray())
                ok &= ReadProperty(id, descriptor, writer, members, pointers);

            writer.WriteEndArray();
        }

        return ok ? buffer.WrittenSpan.ToArray() : null;
    }

    private bool ReadProperty(string id, JsonElement descriptor, Utf8JsonWriter writer, Members members, List<string> pointers)
    {
        if (descriptor.ValueKind != JsonValueKind.Object)
            return Find(BuildCodes.DynamicMemberInvalid, id, "A property is not an object, so the entry is left out.");

        if (!Present(descriptor, "name", out var named) || named.ValueKind != JsonValueKind.String || TextOf(named) is not { } name || !IsMemberName(name))
            return Find(
                BuildCodes.DynamicMemberInvalid,
                id,
                "A property has no name that is a wire name (a lower-case letter followed by letters, digits and '_'), so the entry is left out.",
                Present(descriptor, "name", out named) ? named.GetRawText() : null);

        var label = $"{id}#{name}";
        var ok = Closed(descriptor, PropertyMembers, label);

        if (members.ByName.ContainsKey(name))
            return Find(BuildCodes.DynamicMemberInvalid, label, "The entry has two properties of this name, so it is left out.");

        // The name is taken from here on, also when the rest of the property breaks a rule.
        members.ByName[name] = default;

        if (!Text(descriptor, "storageName", label, out var storage))
        {
            ok = false;
        }
        else if (storage is null || storage.Length == 0 || storage.AsSpan().IndexOfAny(".$*#\0") >= 0)
        {
            ok = Find(
                BuildCodes.DynamicMemberInvalid,
                label,
                "The property names no storage name, or one with '.', '$', '*' or '#' in it, so the entry is left out. A dynamic entity says where each member is stored.",
                storage);
        }
        else if (storage.StartsWith(WireNames.CompilerPrefix, StringComparison.Ordinal))
        {
            ok = Find(
                BuildCodes.DynamicMemberInvalid,
                label,
                $"The property is stored under a name that starts with '{WireNames.CompilerPrefix}', which belongs to the fields the engine adds to a row and removes again, so the entry is left out.",
                storage);
        }
        else if (!members.Storages.Add(storage))
        {
            ok = Find(BuildCodes.DynamicMemberInvalid, label, "Another property of the entry is stored under the same name, so the entry is left out.", storage);
        }

        if (!Present(descriptor, "nullable", out var nullability) || nullability.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            ok = Find(BuildCodes.DynamicMemberInvalid, label, "The property does not say whether it can be null, so the entry is left out.");

        ok &= Text(descriptor, "displayName", label, out var displayName);
        ok &= Text(descriptor, "description", label, out var description);
        ok &= ReadShape(descriptor, label, element: false, pointers, out var kind, out var type, out var of);
        ok &= ReadConstraints(descriptor, label, kind, out var constraints);
        ok &= ReadTexts(descriptor, "deprecated", DeprecationMembers, label, out var deprecated);

        if (!ok)
            return false;

        var nullable = nullability.ValueKind == JsonValueKind.True;

        members.ByName[name] = new MemberFact(kind, storage!, nullable);

        writer.WriteStartObject();
        writer.WriteString("name", name);

        // As a document does: the storage name is written where the reader would derive another one.
        if (storage != WireNames.DerivedStorage(name))
            writer.WriteString("storageName", storage);

        WriteShape(writer, kind, type);

        if (of is { } element)
        {
            writer.WriteStartObject("of");
            WriteShape(writer, element.Kind, element.Type);
            writer.WriteEndObject();
        }

        writer.WriteBoolean("nullable", nullable);

        if (displayName is not null)
            writer.WriteString("displayName", displayName);

        if (description is not null)
            writer.WriteString("description", description);

        if (constraints is not null)
        {
            writer.WriteStartObject("constraints");

            if (constraints.MaxLength is { } maxLength)
                writer.WriteNumber("maxLength", maxLength);

            if (constraints.Min is not null)
                writer.WriteString("min", constraints.Min);

            if (constraints.Max is not null)
                writer.WriteString("max", constraints.Max);

            if (constraints.Pattern is not null)
                writer.WriteString("pattern", constraints.Pattern);

            writer.WriteEndObject();
        }

        if (deprecated is not null)
        {
            writer.WriteStartObject("deprecated");

            foreach (var (member, text) in deprecated)
                writer.WriteString(member, text);

            writer.WriteEndObject();
        }

        writer.WriteEndObject();

        return true;
    }

    private static void WriteShape(Utf8JsonWriter writer, Kind kind, string? type)
    {
        writer.WriteString("kind", Kinds.NameOf(kind));

        if (type is not null)
            writer.WriteString("type", PointerPrefix + type);
    }

    /// <summary>
    /// The kind of a property or of an array's element, the structural type an object points at and
    /// the element of an array. An element is a scalar, an object or <c>unknown</c>: an array of arrays
    /// is not in the subset.
    /// </summary>
    private bool ReadShape(JsonElement descriptor, string label, bool element, List<string> pointers, out Kind kind, out string? type, out (Kind Kind, string? Type)? of)
    {
        kind = Kind.Unknown;
        type = null;
        of = null;

        var ok = true;
        var spelled = Present(descriptor, "kind", out var named) && named.ValueKind == JsonValueKind.String ? named.GetString() : null;

        if (Kinds.Parse(spelled) is not { } parsed || !Admitted(parsed) || (element && parsed == Kind.Array))
            return Find(
                BuildCodes.DynamicKindUnsupported,
                label,
                element
                    ? "The elements of the array have no kind a dynamic entity can hold in an array (string, long, decimal, bool, date, dateTime, guid, object, unknown), so the entry is left out."
                    : "The property has no kind a dynamic entity can have (string, long, decimal, bool, date, dateTime, guid, object, array, unknown), so the entry is left out.",
                spelled);

        kind = parsed;

        if (kind == Kind.Object)
        {
            var pointer = Present(descriptor, "type", out var pointed) && pointed.ValueKind == JsonValueKind.String ? pointed.GetString()! : null;
            var target = pointer is null ? null : pointer.StartsWith(PointerPrefix, StringComparison.Ordinal) ? pointer[PointerPrefix.Length..] : pointer;

            if (target is null || !IsStructuralId(target))
            {
                ok = Find(
                    BuildCodes.DynamicTypeUnresolved,
                    label,
                    "An object of a dynamic entity points at a structural type of its set ('#/types/t_...'), and this one does not, so the entry is left out.",
                    pointer);
            }
            else
            {
                type = target;
                pointers.Add(target);
            }
        }
        else if (Present(descriptor, "type", out _))
        {
            ok = Find(BuildCodes.DynamicMemberInvalid, label, $"Only an object points at a type, and this is {Kinds.WithArticle(kind)}, so the entry is left out.");
        }

        if (element)
            return ok;

        if (kind == Kind.Array)
        {
            if (!Present(descriptor, "of", out var inner) || inner.ValueKind != JsonValueKind.Object)
                return Find(BuildCodes.DynamicMemberInvalid, label, "The array does not say what its elements are, so the entry is left out.");

            ok &= Closed(inner, ElementMembers, label);
            ok &= ReadShape(inner, label, element: true, pointers, out var elementKind, out var elementType, out _);
            of = (elementKind, elementType);
        }
        else if (Present(descriptor, "of", out _))
        {
            ok = Find(BuildCodes.DynamicMemberInvalid, label, $"Only an array has elements, and this is {Kinds.WithArticle(kind)}, so the entry is left out.");
        }

        return ok;
    }

    /// <summary>
    /// The kinds a dynamic entity's members have: the ones the document reader stores in one
    /// representation each. A <see cref="Kind.Date"/> is a BSON date at midnight UTC of its day, and
    /// the host owes that: the engine matches a day by that instant and has no tolerant mode for one
    /// written at another time of day.
    /// </summary>
    private static bool Admitted(Kind kind) =>
        kind is Kind.String or Kind.Long or Kind.Decimal or Kind.Bool or Kind.Date or Kind.DateTime or Kind.Guid or Kind.Object or Kind.Array or Kind.Unknown;

    private bool ReadConstraints(JsonElement descriptor, string label, Kind kind, out ConstraintsDef? constraints)
    {
        constraints = null;

        if (!Present(descriptor, "constraints", out var stated))
            return true;

        if (stated.ValueKind != JsonValueKind.Object)
            return Find(BuildCodes.DynamicMemberInvalid, label, "The property's constraints are not an object, so the entry is left out.");

        var ok = Closed(stated, ConstraintMembers, label);
        var maxLength = (int?)null;

        if (Present(stated, "maxLength", out var length))
        {
            if (kind == Kind.String && length.ValueKind == JsonValueKind.Number && length.TryGetInt32(out var number) && number >= 0)
                maxLength = number;
            else
                ok = Find(BuildCodes.DynamicMemberInvalid, label, "A longest length is a whole number on a string, and this one is not, so the entry is left out.");
        }

        ok &= Text(stated, "min", label, out var min);
        ok &= Text(stated, "max", label, out var max);
        ok &= Text(stated, "pattern", label, out var pattern);

        if (ok && (maxLength is not null || min is not null || max is not null || pattern is not null))
            constraints = new ConstraintsDef { MaxLength = maxLength, Min = min, Max = max, Pattern = pattern };

        return ok;
    }

    /// <summary>An object whose members are all texts, in the order the format lists them; null when the property has none.</summary>
    private bool ReadTexts(JsonElement descriptor, string member, string[] members, string label, out List<(string Member, string Text)>? texts)
    {
        texts = null;

        if (!Present(descriptor, member, out var stated))
            return true;

        if (stated.ValueKind != JsonValueKind.Object)
            return Find(BuildCodes.DynamicMemberInvalid, label, $"The property's '{member}' is not an object, so the entry is left out.");

        var ok = Closed(stated, members, label);
        var read = new List<(string, string)>();

        foreach (var name in members)
        {
            ok &= Text(stated, name, label, out var text);

            if (text is not null)
                read.Add((name, text));
        }

        if (ok)
            texts = read;

        return ok;
    }

    private bool Key(string id, Members members)
    {
        return members.ByName.GetValueOrDefault(WireNames.IdWire) is { Kind: Kind.Guid, Storage: WireNames.IdStorage, Nullable: false }
            || Find(
                BuildCodes.DynamicEntityKeyInvalid,
                id,
                "The key of a dynamic entity is its member 'id': a guid that is never null, stored under '_id'. The entity has no such member, so it is left out.");
    }

    private bool Scope(string id, Members members)
    {
        return members.ByName.GetValueOrDefault(ScopeWire) is { Kind: Kind.Guid, Storage: not null, Nullable: false }
            || Find(
                BuildCodes.DynamicEntityScopeInvalid,
                id,
                $"The rows of a dynamic entity are those of the caller's organisation by its member '{ScopeWire}': a guid that is never null. The entity has no such member, so it is left out.");
    }

    /// <summary>The wire name of the member every entry into an entity is scoped by.</summary>
    internal const string ScopeWire = "organizationId";

    /// <summary>
    /// What an entity entry may state of what follows from its members, and only as it follows: a
    /// document's entity entry carries these members, so a host may write them, and this reader
    /// writes them itself either way.
    /// </summary>
    private bool Stated(string id, JsonElement entry, string? display)
    {
        var ok = true;

        foreach (var list in EmptyLists)
            if (Present(entry, list, out var stated) && (stated.ValueKind != JsonValueKind.Array || stated.GetArrayLength() > 0))
                ok = Find(BuildCodes.DynamicFeatureUnsupported, id, $"A dynamic entity has no '{list}', so the entity is left out.", list);

        if (Present(entry, "extendable", out var extendable) && extendable.ValueKind != JsonValueKind.False)
            ok = Find(BuildCodes.DynamicFeatureUnsupported, id, "A dynamic entity takes no addon fields, so the entity is left out.", "extendable");

        if (Present(entry, "queryable", out var queryable) && queryable.ValueKind != JsonValueKind.True)
            ok = Find(BuildCodes.DynamicFeatureUnsupported, id, "An entity of the set is a query's entity, and this one says it is not, so it is left out.", "queryable");

        if (Present(entry, "key", out var key)
            && !(key.ValueKind == JsonValueKind.Array && key.GetArrayLength() == 1 && key[0].ValueKind == JsonValueKind.String && key[0].GetString() == WireNames.IdWire))
            ok = Find(BuildCodes.DynamicEntityKeyInvalid, id, "The key of a dynamic entity is its member 'id', and the entry names another one, so the entity is left out.");

        if (Present(entry, "display", out var stating) && !(stating.ValueKind == JsonValueKind.String && stating.GetString() == display))
            ok = Find(
                BuildCodes.DynamicFeatureUnsupported,
                id,
                display is null
                    ? "The entry names a display member, and the entity has none of 'name', 'matchCode' and 'number' as a string, so the entity is left out."
                    : $"The entry names a display member, and the one the entity's members give is '{display}', so the entity is left out.",
                "display");

        return ok;
    }

    /// <summary>Whether an object has no member but the listed ones, each once. A null member is an absent one.</summary>
    private bool Closed(JsonElement element, string[] members, string label)
    {
        var ok = true;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var property in element.EnumerateObject())
        {
            if (!seen.Add(property.Name))
                ok = Find(BuildCodes.DynamicMemberInvalid, label, $"The member '{property.Name}' is written twice, so the entry is left out.", property.Name);
            else if (property.Value.ValueKind != JsonValueKind.Null && Array.IndexOf(members, property.Name) < 0)
                ok = Find(
                    BuildCodes.DynamicFeatureUnsupported,
                    label,
                    $"'{property.Name}' is not part of what a dynamic entity can say here, so the entry is left out.",
                    property.Name);
        }

        return ok;
    }

    /// <summary>A member that is a text or absent; false, with a finding, when it is something else.</summary>
    private bool Text(JsonElement element, string member, string label, out string? text)
    {
        text = null;

        if (!Present(element, member, out var value))
            return true;

        if (value.ValueKind != JsonValueKind.String)
            return Find(BuildCodes.DynamicMemberInvalid, label, $"'{member}' is not a text, so the entry is left out.", member);

        text = TextOf(value);

        return text is not null
            || Find(BuildCodes.DynamicMemberInvalid, label, $"'{member}' cannot be read as text (half of a surrogate pair stands alone in it), so the entry is left out.", member);
    }

    /// <summary>The text of a JSON string, or null when the JSON reader does not hand it out: an escape that is half of a surrogate pair.</summary>
    private static string? TextOf(JsonElement value)
    {
        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException exception) when (exception is not ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>The name of a member, or null when the JSON reader does not hand it out.</summary>
    private static string? NameOf(JsonProperty property)
    {
        try
        {
            return property.Name;
        }
        catch (InvalidOperationException exception) when (exception is not ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>Whether an object has a member that is not null (the last one, where it is written twice).</summary>
    private static bool Present(JsonElement element, string member, out JsonElement value) =>
        element.TryGetProperty(member, out value) && value.ValueKind != JsonValueKind.Null;

    /// <summary>Records a finding; false, so a rule can answer with it.</summary>
    private bool Find(string code, string target, string message, string? detail = null)
    {
        findings.Add(new BuildFinding(code, target, message, detail));

        return false;
    }

    /// <summary>An entity id of the namespace: <c>namespace.segment</c> with one segment or more, each <c>[a-z][a-z0-9_]*</c>.</summary>
    internal static bool IsEntityId(string id, string @namespace)
    {
        if (!id.StartsWith(@namespace, StringComparison.Ordinal) || id.Length <= @namespace.Length || id[@namespace.Length] != '.')
            return false;

        foreach (var segment in id.AsSpan(@namespace.Length + 1).Split('.'))
            if (!IsSegment(id.AsSpan(@namespace.Length + 1)[segment]))
                return false;

        return true;
    }

    /// <summary>One segment of an entity id: <c>[a-z][a-z0-9_]*</c>.</summary>
    /// <summary>
    /// Whether an entity id under <paramref name="namespace"/> carries <paramref name="prefix"/>: the segment
    /// after the namespace starts with it and is longer than it.
    /// </summary>
    internal static bool IsPrefixed(string id, string @namespace, string prefix)
    {
        var name = id.AsSpan(@namespace.Length + 1);
        var end = name.IndexOf('.');

        if (end >= 0)
            name = name[..end];

        return name.Length > prefix.Length && name.StartsWith(prefix, StringComparison.Ordinal);
    }

    internal static bool IsSegment(ReadOnlySpan<char> segment)
    {
        if (segment.IsEmpty || segment[0] is not (>= 'a' and <= 'z'))
            return false;

        foreach (var character in segment)
            if (character is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_'))
                return false;

        return true;
    }

    /// <summary>A structural id: <c>t_</c> and a wire name.</summary>
    internal static bool IsStructuralId(string id) =>
        id.StartsWith("t_", StringComparison.Ordinal) && IsMemberName(id.AsSpan(2));

    /// <summary>A wire name: <c>[a-z][a-zA-Z0-9_]*</c>.</summary>
    internal static bool IsMemberName(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty || name[0] is not (>= 'a' and <= 'z'))
            return false;

        foreach (var character in name)
            if (character is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_'))
                return false;

        return true;
    }
}
