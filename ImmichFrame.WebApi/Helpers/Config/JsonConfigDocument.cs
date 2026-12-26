using System.Text.Json;
using System.Text.Json.Nodes;
using ImmichFrame.Core.Exceptions;

namespace ImmichFrame.WebApi.Helpers.Config;

/// <inheritdoc cref="IConfigDocument"/>
/// <param name="_json">The document's text.</param>
/// <param name="_stored">
/// Whether this is the document the settings database already holds. A key given twice then takes its
/// last value; anywhere else it is refused. <see cref="ToNode"/> says why.
/// </param>
internal sealed class JsonConfigDocument(string _json, bool _stored = false) : IConfigDocument
{
    public IReadOnlyCollection<string> ProfileNames =>
        ProfilesOf(Parse())?.Select(profile => profile.Key).ToList() ?? [];

    public bool HasKey(string name) => Parse().ContainsKey(name);

    public IReadOnlyCollection<string> Keys => Parse().Select(property => property.Key).ToList();

    public T Bind<T>(string? profileName) where T : IConfigSettable, new()
    {
        // Re-parsed on every call so each profile is merged into a pristine copy of the base
        // document and profiles can never see one another's overrides.
        var root = Parse();

        JsonNode? overrides = null;
        if (!string.IsNullOrEmpty(profileName))
        {
            if (!TryFindProfile(root, profileName, out var declared))
            {
                throw ConfigCatalog.ProfileNotFound(profileName);
            }

            // Detached from the 'Profiles' node, which is about to be dropped - a JsonNode may only
            // ever have one parent.
            overrides = declared?.DeepClone();
        }

        root.Remove(ConfigKeys.Profiles);

        if (overrides is JsonObject overrideObject)
        {
            Merge(root, overrideObject);
        }

        try
        {
            return root.Deserialize<T>() ?? throw new SettingsNotValidException("The settings file contained no settings.");
        }
        catch (JsonException ex)
        {
            throw new SettingsNotValidException($"Problem with parsing the settings: {ex.Message}", ex);
        }
    }

    public JsonObject DeclaredOverrides(string? profileName)
    {
        // Freshly parsed, like Bind, so the caller is handed a detached tree it may keep or mutate
        // without the document seeing it.
        var root = Parse();

        if (string.IsNullOrEmpty(profileName))
        {
            root.Remove(ConfigKeys.Profiles);
            return root;
        }

        if (!TryFindProfile(root, profileName, out var declared))
        {
            throw ConfigCatalog.ProfileNotFound(profileName);
        }

        // 'empty: null' is a declared profile that overrides nothing, not a missing one.
        return declared?.DeepClone() as JsonObject ?? [];
    }

    private JsonObject Parse()
    {
        JsonNode? root;
        try
        {
            root = ToNode(JsonElement.Parse(_json), null);
        }
        catch (JsonException ex)
        {
            throw new SettingsNotValidException($"Problem with parsing the settings: {ex.Message}", ex);
        }

        return root as JsonObject
               ?? throw new SettingsNotValidException("The settings file must contain a JSON object at its root.");
    }

    /// <summary>
    /// Builds the tree everything here reads, and settles a key given twice in one object, anywhere in
    /// the document, before anything reads it.
    /// <para>
    /// In a file to import, or a configuration to save, it is refused, named by where it is: there is
    /// no telling which value is meant. The stored document takes the last value instead. An import
    /// used to store a file declaring one as it was, and the frame has run on the last value since,
    /// which is the one the binder takes. Refused, that document would be served as no configuration
    /// at all, with no secret to guard the frame, and the admin editor could not open it to put it
    /// right. The editor's next save writes each key once.
    /// </para>
    /// <para>
    /// <c>JsonNode.Parse</c> does neither, on .NET 10 as before it. It accepts the file, and each
    /// object it returns builds its properties only when it is first read - which is when the second
    /// of the two keys throws, as an <see cref="ArgumentException"/> nothing here catches. So where
    /// that first read happened decided what became of the file: the loader's v1 fallback took it, the
    /// admin editor's read failed with a 500, and a binder that never looked inside the object took
    /// the second value without a word. A <see cref="JsonElement"/> keeps every property as it was
    /// written, duplicates included, so walking one finds each of them.
    /// </para>
    /// <para>
    /// Names are compared as <see cref="JsonObject"/> compares them - ordinally, once unescaped - so
    /// 'interval' beside 'Interval' is still two keys.
    /// </para>
    /// </summary>
    private JsonNode? ToNode(JsonElement element, string? path)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            var array = new JsonArray();
            foreach (var item in element.EnumerateArray())
            {
                array.Add(ToNode(item, $"{path}[{array.Count}]"));
            }

            return array;
        }

        if (element.ValueKind != JsonValueKind.Object) return JsonValue.Create(element);

        var result = new JsonObject();
        foreach (var property in element.EnumerateObject())
        {
            var name = path is null ? property.Name : $"{path}.{property.Name}";

            if (!_stored && result.ContainsKey(property.Name))
            {
                throw new SettingsNotValidException(
                    $"The settings file has a duplicate key: '{name}' is declared more than once, so there " +
                    "is no telling which value is meant. Declare each key only once.");
            }

            result[property.Name] = ToNode(property.Value, name);
        }

        return result;
    }

    private static JsonObject? ProfilesOf(JsonObject root)
    {
        if (!root.TryGetPropertyValue(ConfigKeys.Profiles, out var profiles) || profiles is null) return null;

        // The empty string names no profiles either - YAML's 'Profiles: ''' has always been read that
        // way. Refusing it sent the whole file down the loader's v1 fallback, which binds a
        // current-schema file to a single account with no server and no key.
        if (profiles is JsonValue value && value.TryGetValue<string>(out var text) && text.Length == 0) return null;

        return profiles as JsonObject
               ?? throw new SettingsNotValidException($"'{ConfigKeys.Profiles}' must be an object mapping profile names to their settings.");
    }

    private static bool TryFindProfile(JsonObject root, string profileName, out JsonNode? overrides)
    {
        overrides = null;

        var profiles = ProfilesOf(root);
        if (profiles is null) return false;

        foreach (var (name, declared) in profiles)
        {
            if (!string.Equals(name, profileName, StringComparison.OrdinalIgnoreCase)) continue;

            overrides = declared;
            return true;
        }

        return false;
    }

    private static void Merge(JsonObject target, JsonObject overrides)
    {
        foreach (var (key, value) in overrides)
        {
            if (target.TryGetPropertyValue(key, out var existing) && existing is JsonObject existingObject)
            {
                // Both sides are objects - 'General', say - so merge key by key and let the profile
                // name only the settings it actually changes.
                if (value is JsonObject overrideObject)
                {
                    Merge(existingObject, overrideObject);
                    continue;
                }

                // A null over an object names none of its settings, so it changes none of them -
                // '"General": null' is the profile saying nothing about General, not a General with
                // nothing in it. Replacing the base section with it dropped every value the profile
                // inherited, the frame's AuthenticationSecret among them, so the profile served
                // without one; an explicit '"AuthenticationSecret": null' inside the section is how a
                // profile asks for that, and that is a value, merged as one.
                if (value is null) continue;
            }

            // Everything else replaces the base value outright, lists such as 'Accounts' included:
            // there is no unambiguous way to merge two lists, so a null over a list is a profile
            // declaring an empty one.
            target[key] = value?.DeepClone();
        }
    }
}
