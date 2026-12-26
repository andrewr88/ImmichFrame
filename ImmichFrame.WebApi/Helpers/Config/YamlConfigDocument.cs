using System.Text.Json.Nodes;
using ImmichFrame.Core.Exceptions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;

namespace ImmichFrame.WebApi.Helpers.Config;

/// <inheritdoc cref="IConfigDocument"/>
internal sealed class YamlConfigDocument(string _yaml) : IConfigDocument
{
    /// <summary>
    /// Binds a YAML settings file, whichever schema it is written in. The v1 readers share it, because
    /// the import converts a v1 file only once the loader has read it: a file the conversion alone
    /// refused would stop startup.
    /// </summary>
    internal static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .IgnoreUnmatchedProperties()
        .WithTypeConverter(new RequiredGuidConverter())
        .Build();

    public IReadOnlyCollection<string> ProfileNames =>
        ProfilesOf(Parse())?.Children.Keys.OfType<YamlScalarNode>().Select(key => key.Value ?? string.Empty).ToList() ?? [];

    public bool HasKey(string name) => TryFindChild(Parse(), name, StringComparison.Ordinal, out _, out _);

    public IReadOnlyCollection<string> Keys =>
        Parse().Children.Keys.OfType<YamlScalarNode>().Select(key => key.Value ?? string.Empty).ToList();

    public T Bind<T>(string? profileName) where T : IConfigSettable, new()
    {
        // Re-parsed on every call so each profile is merged into a pristine copy of the base
        // document and profiles can never see one another's overrides.
        var root = Parse();

        YamlNode? overrides = null;
        if (!string.IsNullOrEmpty(profileName))
        {
            if (!TryFindProfile(root, profileName, out overrides))
            {
                throw ConfigCatalog.ProfileNotFound(profileName);
            }
        }

        if (TryFindChild(root, ConfigKeys.Profiles, StringComparison.Ordinal, out var profilesKey, out _))
        {
            root.Children.Remove(profilesKey!);
        }

        if (overrides is YamlMappingNode overrideMapping)
        {
            Merge(root, overrideMapping);
        }

        try
        {
            return Deserializer.Deserialize<T>(Serialize(root))
                   ?? throw new SettingsNotValidException("The settings file contained no settings.");
        }
        catch (YamlException ex)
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
            if (TryFindChild(root, ConfigKeys.Profiles, StringComparison.Ordinal, out var profilesKey, out _))
            {
                root.Children.Remove(profilesKey!);
            }

            return ToJson(root);
        }

        if (!TryFindProfile(root, profileName, out var overrides))
        {
            throw ConfigCatalog.ProfileNotFound(profileName);
        }

        // 'empty:' is a declared profile that overrides nothing, not a missing one.
        return overrides is YamlMappingNode mapping ? ToJson(mapping) : [];
    }

    /// <summary>
    /// Projects a YAML node onto the JSON node model, so that one caller can inspect either format.
    /// <para>
    /// Every scalar becomes a JSON string, including numbers and booleans: YAML's representation
    /// model carries no resolved type, and guessing one here would turn a deliberately quoted
    /// '10' into a number. <see cref="IConfigDocument.DeclaredOverrides"/> documents that
    /// consequence - this projection answers which keys are declared, not what they bind to.
    /// </para>
    /// </summary>
    private static JsonObject ToJson(YamlMappingNode mapping)
    {
        RefuseAnchors(mapping);

        var result = new JsonObject();

        foreach (var (key, value) in mapping.Children)
        {
            if (key is not YamlScalarNode { Value: { } name }) continue;

            result[name] = ToJson(value);
        }

        return result;
    }

    private static JsonNode? ToJson(YamlNode node)
    {
        RefuseAnchors(node);

        return node switch
        {
            YamlMappingNode mapping => ToJson(mapping),
            YamlSequenceNode sequence => new JsonArray(sequence.Children.Select(ToJson).ToArray()),
            _ when IsNull(node) => null,
            YamlScalarNode { Value: { } value } => JsonValue.Create(value),
            _ => null
        };
    }

    /// <summary>
    /// Whether a node is YAML's null: a plain empty, <c>~</c>, <c>null</c>, <c>Null</c> or
    /// <c>NULL</c> scalar. Quoted, the same characters are a string the user meant to write.
    /// <para>
    /// The binder's definition, spelling for spelling - YamlDotNet reads exactly these as null - and
    /// the one definition everything here uses. Two copies is how <c>Profiles: ~</c> came to be
    /// refused while <c>Profiles:</c> was not, and a projection that took <c>NULL</c> for a string
    /// the binder took for null would hand a save that string to write back, quoted, as a value.
    /// </para>
    /// </summary>
    private static bool IsNull(YamlNode? node) =>
        node is null or YamlScalarNode { Style: ScalarStyle.Plain, Value: null or "" or "~" or "null" or "Null" or "NULL" };

    /// <summary>
    /// Refuses a document that uses YAML anchors, rather than quietly flattening one.
    /// <para>
    /// <see cref="YamlStream"/> resolves an alias to the very node the anchor named, so an aliased
    /// mapping is indistinguishable here from one written out longhand. Projecting it would report
    /// every inherited value as a key the profile declares, and saving would then write them all
    /// literally: the anchor vanishes and the profile silently becomes an explicit override of
    /// settings it used to share. That is the same drift the declared-key machinery exists to
    /// prevent, so the editor says it cannot edit this file instead of mangling it. Losing comments
    /// was an accepted trade; losing the structure of the configuration is not.
    /// </para>
    /// <para>
    /// Checked on the aliased node rather than on the document, because the node an alias resolves to
    /// carries the anchor name wherever it appears - so both the definition and every use are caught,
    /// whichever subtree is being projected.
    /// </para>
    /// </summary>
    private static void RefuseAnchors(YamlNode node)
    {
        if (node.Anchor.IsEmpty) return;

        throw new SettingsNotValidException(
            $"The settings file uses the YAML anchor '&{node.Anchor}'. The configuration editor cannot " +
            "read or write a file that shares nodes between sections, because it cannot tell an aliased " +
            "value from one the section declares itself. Write the anchored values out in full to edit " +
            "this file here.");
    }

    /// <summary>
    /// Writes the merged node tree back out so the ordinary deserializer, with its aliases and
    /// converters, can bind it - the representation model has no binding of its own.
    /// </summary>
    private static string Serialize(YamlMappingNode root)
    {
        using var writer = new StringWriter();
        new YamlStream(new YamlDocument(root)).Save(writer);
        return writer.ToString();
    }

    private YamlMappingNode Parse()
    {
        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(_yaml));
        }
        catch (Exception ex) when (ex is YamlException or InvalidOperationException)
        {
            // InvalidOperationException is how YamlDotNet refuses a document nested too deeply.
            throw new SettingsNotValidException($"Problem with parsing the settings: {ex.Message}", ex);
        }

        if (stream.Documents.Count == 0)
        {
            throw new SettingsNotValidException("The settings file is empty.");
        }

        return stream.Documents[0].RootNode as YamlMappingNode
               ?? throw new SettingsNotValidException("The settings file must contain a mapping at its root.");
    }

    private static YamlMappingNode? ProfilesOf(YamlMappingNode root)
    {
        if (!TryFindChild(root, ConfigKeys.Profiles, StringComparison.Ordinal, out _, out var profiles)) return null;

        // Null, however it is spelled, declares no profiles - and so does a quoted empty string,
        // which was always read that way and names none either. Refusing any of them is worse than
        // unhelpful: it refuses a perfectly good file, which the loader's v1 fallback once took in
        // its place and bound to a single account with no server and no key.
        if (IsNull(profiles) || profiles is YamlScalarNode { Value: "" }) return null;

        return profiles as YamlMappingNode
               ?? throw new SettingsNotValidException($"'{ConfigKeys.Profiles}' must be a mapping of profile names to their settings.");
    }

    private static bool TryFindProfile(YamlMappingNode root, string profileName, out YamlNode? overrides)
    {
        overrides = null;

        var profiles = ProfilesOf(root);
        return profiles is not null
               && TryFindChild(profiles, profileName, StringComparison.OrdinalIgnoreCase, out _, out overrides);
    }

    private static void Merge(YamlMappingNode target, YamlMappingNode overrides)
    {
        foreach (var (key, value) in overrides.Children.ToList())
        {
            if (key is not YamlScalarNode { Value: { } name }) continue;

            var found = TryFindChild(target, name, StringComparison.Ordinal, out var existingKey, out var existing);

            if (found && existing is YamlMappingNode existingMapping)
            {
                // Both sides are mappings - 'General', say - so merge key by key and let the profile
                // name only the settings it actually changes.
                if (value is YamlMappingNode overrideMapping)
                {
                    Merge(existingMapping, overrideMapping);
                    continue;
                }

                // A null over a mapping names none of its settings, so it changes none of them. This
                // is what 'General:' is left as once the only setting under it is commented out, and
                // replacing the base section with it dropped every value the profile inherited, the
                // frame's AuthenticationSecret among them, so the profile served without one; an
                // explicit 'AuthenticationSecret: null' inside the section is how a profile asks for
                // that, and that is a value, merged as one.
                if (IsNull(value)) continue;
            }

            // Everything else replaces the base value outright, sequences such as 'Accounts'
            // included: there is no unambiguous way to merge two sequences, so a null over a
            // sequence is a profile declaring an empty one.
            if (found) target.Children.Remove(existingKey!);
            target.Children.Add(key, value);
        }
    }

    private static bool TryFindChild(YamlMappingNode mapping, string name, StringComparison comparison,
        out YamlNode? key, out YamlNode? value)
    {
        // Matched by scalar value rather than by node equality, which also takes tags and anchors
        // into account and would make an explicitly tagged key silently miss.
        foreach (var child in mapping.Children)
        {
            if (child.Key is not YamlScalarNode scalar || !string.Equals(scalar.Value, name, comparison)) continue;

            key = child.Key;
            value = child.Value;
            return true;
        }

        key = null;
        value = null;
        return false;
    }

    /// <summary>
    /// Refuses an empty id, as the JSON binder does. YamlDotNet's own converter reads one as null,
    /// which a list of ids then holds as the all-zero id.
    /// </summary>
    private sealed class RequiredGuidConverter : IYamlTypeConverter
    {
        public bool Accepts(Type type) => type == typeof(Guid);

        public object ReadYaml(IParser parser, Type type, ObjectDeserializer rootDeserializer) =>
            new Guid(parser.Consume<Scalar>().Value);

        public void WriteYaml(IEmitter emitter, object? value, Type type, ObjectSerializer serializer) =>
            throw new NotSupportedException();
    }
}
