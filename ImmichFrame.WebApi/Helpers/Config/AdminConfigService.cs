using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ImmichFrame.Core.Exceptions;
using ImmichFrame.WebApi.Models;
using YamlDotNet.Serialization;

namespace ImmichFrame.WebApi.Helpers.Config;

/// <summary>
/// Reads and rewrites the stored settings document on behalf of the admin editor.
/// <para>
/// A save goes bind, validate, write, swap, in that order and never another: the rewritten document
/// is parsed and validated in memory first, so a configuration that would not load is refused
/// before the stored settings are touched, and there is no state in which the editor leaves a
/// broken settings document behind. Only once the new document is stored is
/// <see cref="SwappableConfigCatalog.Swap"/> called, so a failed write cannot leave the running
/// process serving a configuration that is not what is stored.
/// </para>
/// <para>
/// Serialised on one lock. Saves are rare, the document is small, and the alternative - two
/// administrators reading, editing and writing concurrently - is exactly the interleaving the
/// version token exists to catch. Holding the lock across the read that produces a version token is
/// what makes that token meaningful.
/// </para>
/// </summary>
public sealed class AdminConfigService(
    Services.SettingsService _store,
    SwappableConfigCatalog _catalog,
    ILogger<AdminConfigService> _logger)
{
    /// <summary>The settings each of the two settings classes accepts, keyed the way a file spells them.</summary>
    private static readonly IReadOnlyDictionary<string, PropertyInfo> GeneralProperties =
        WritableProperties(typeof(GeneralSettings));

    private static readonly IReadOnlyDictionary<string, PropertyInfo> AccountProperties =
        WritableProperties(typeof(ServerAccountSettings));

    /// <summary>
    /// The values that are masked on a read and only written when the administrator actually typed
    /// one. Named here rather than at each use so that adding a secret to the settings cannot mask
    /// it in one direction and leak it in the other.
    /// </summary>
    private static readonly HashSet<string> GeneralSecrets = new(StringComparer.Ordinal)
    {
        nameof(GeneralSettings.WeatherApiKey),
        nameof(GeneralSettings.Webhook),
        nameof(GeneralSettings.AuthenticationSecret)
    };

    private readonly object _saveLock = new();

    public AdminConfigDto Read()
    {
        lock (_saveLock)
        {
            return ReadCurrent();
        }
    }

    /// <summary>
    /// Writes <paramref name="request"/> to the settings file and applies it without a restart.
    /// </summary>
    /// <exception cref="ConfigSaveRefusedException">
    /// Nothing was written: the version token is stale, because another save landed after the editor
    /// read the configuration - in this process, or in another one sharing the database.
    /// </exception>
    /// <exception cref="SettingsNotValidException">
    /// Nothing was written: the configuration in the request does not load.
    /// </exception>
    public AdminConfigDto Save(AdminConfigUpdateDto request)
    {
        lock (_saveLock)
        {
            var settings = _store.Read();

            // Checked here as well as inside the store: this lock is what makes the token meaningful
            // within the process, and refusing before anything is rendered keeps the message about
            // the edit rather than about the write.
            if (!string.Equals(VersionOf(settings), request.Version, StringComparison.Ordinal))
            {
                throw new ConfigSaveRefusedException(
                    "The settings have changed since they were loaded into the editor. Reload the configuration and apply your changes again.");
            }

            var stored = StoredSecrets(settings.Format, settings.Text, request.Version);
            var rewritten = Render(settings.Format, BuildDocument(request, stored));

            // Bind and validate before the file is touched. Validation is local - it reads ApiKeyFile
            // from disk and checks that each account has a key - so a broken configuration is refused
            // here, with the file on disk still the one that was loaded.
            //
            // Validating after rendering also keeps ValidateAndInitialize's side effect out of the
            // file: it copies ApiKeyFile's contents into ApiKey, and serialising the settings objects
            // instead of the text above would write the key itself into a file that only ever named
            // the path to it.
            var catalog = Validated(settings.Format, rewritten);

            _store.Save(rewritten, settings.Format, settings.Version);

            // Last, and only on a completed write: everything reading IConfigCatalog now sees the
            // stored configuration, and the per-profile services built from the old one are dropped
            // so the next request rebuilds them.
            _catalog.Swap(catalog);

            _logger.LogInformation("Configuration saved and applied without a restart");

            return ReadCurrent();
        }
    }

    /// <summary>
    /// Binds and validates a rewritten file, with every way it can be wrong reported as one
    /// exception. Validation's own refusals - a missing API key, the likeliest mistake there is,
    /// among them - are <see cref="SettingsNotValidException"/>s already and pass straight through.
    /// The catch-all after them is the defensive half: whatever else binding or validating can throw,
    /// an exception from the framework rather than from ImmichFrame, still reaches the client as a
    /// refusal carrying its message rather than as a 500.
    /// <para>
    /// The one failure not passed on in its own words is an API key file that cannot be read. The
    /// operating system's message says whether the path is missing, a directory or merely unreadable
    /// - a fact about the server's file system rather than about the configuration - so the operator
    /// gets it in the log, and the editor a sentence that names no path.
    /// </para>
    /// </summary>
    private ConfigCatalog Validated(ConfigFormat format, string text)
    {
        try
        {
            var catalog = ConfigLoader.BuildCatalog(ConfigLoader.CreateDocument(format, text));
            catalog.Validate();

            return catalog;
        }
        catch (Exception ex) when (UnreadableFiles(ex) is { Count: > 0 } failures)
        {
            foreach (var failure in failures)
            {
                _logger.LogWarning("An API key file could not be read while validating a configuration save: {reason}",
                    failure.Message);
            }

            throw new SettingsNotValidException(
                "An API key file in this configuration could not be read. Check that the file still exists on the " +
                "server and that ImmichFrame can read it, or enter the account's API key instead.",
                ex);
        }
        catch (SettingsNotValidException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new SettingsNotValidException(ex.Message, ex);
        }
    }

    /// <summary>
    /// The file-system failures behind <paramref name="exception"/>, if there are any. Reading an
    /// ApiKeyFile is the only thing validation does on disk, and its failure arrives wrapped - in the
    /// name of the configuration it belongs to, and alongside every other failure validation met, in
    /// an <see cref="AggregateSettingsNotValidException"/>. So the whole chain is searched, and every
    /// failure an aggregate on it holds: its inner exception is only the first of them, and a key file
    /// that was the second thing wrong would otherwise pass its message, path and all, to the editor.
    /// </summary>
    private static List<Exception> UnreadableFiles(Exception exception)
    {
        var found = new List<Exception>();

        Search(exception);

        return found;

        void Search(Exception? current)
        {
            for (; current is not null; current = current.InnerException)
            {
                if (current is IOException or UnauthorizedAccessException)
                {
                    found.Add(current);
                    return;
                }

                if (current is AggregateSettingsNotValidException aggregate)
                {
                    // Its inner exception is its first failure, so this covers the rest of the chain.
                    foreach (var failure in aggregate.Failures) Search(failure);
                    return;
                }
            }
        }
    }

    /// <summary>
    /// One stored account, remembered along with the name of the configuration that declared it.
    /// <para>
    /// The owner is kept because a handle answers two questions with different scopes. <em>Which
    /// stored API key is this?</em> any entry in the document may answer, which is what lets a
    /// profile be given an account it never declared without the key being retyped. <em>What did
    /// this entry already spell out?</em> only the entry's own stored account may answer - an
    /// adopted account is new here, and answering that one across entries would make the adopting
    /// profile write out every setting the entry it came from spelled out, sparse no longer.
    /// </para>
    /// </summary>
    private readonly record struct StoredAccount(string Owner, JsonObject Account);

    /// <summary>
    /// The configuration as it stands on disk, in the two shapes a save reads secrets back out of.
    /// </summary>
    /// <param name="DeclaredByName">
    /// What each configuration <em>declares</em> itself, under the name a handle spells it with -
    /// <see cref="ConfigCatalog.DefaultProfileName"/> for the default configuration. A profile the
    /// request is creating is simply absent.
    /// </param>
    /// <param name="AccountsById">
    /// Every stored account in the document, the default configuration's and every profile's, under
    /// the handle the read issued for it. Built once per save and shared by every entry: the handle
    /// names the account it was read from, not the entry being written.
    /// </param>
    private sealed record StoredConfiguration(
        IReadOnlyDictionary<string, JsonObject> DeclaredByName,
        IReadOnlyDictionary<string, StoredAccount> AccountsById)
    {
        /// <summary>
        /// What one configuration declares - the default one for a null <paramref name="profileName"/>,
        /// otherwise that profile - or null where it declares nothing yet.
        /// </summary>
        public JsonObject? Declared(string? profileName) =>
            DeclaredByName.GetValueOrDefault(profileName ?? ConfigCatalog.DefaultProfileName);
    }

    /// <summary>
    /// Where a secret the browser was never given is read back from.
    /// <para>
    /// For everything but an account's API key that is the file itself, and deliberately only the
    /// part of it the configuration in question <em>declares</em>: falling back to the merged value
    /// would write a secret a profile inherits into that profile as an override of its own.
    /// </para>
    /// <para>
    /// API keys are gathered from every entry at once instead, because an account handle names the
    /// entry and position it was read from - so resolving one against the whole document still
    /// cannot land on an account the editor did not point at, and an administrator can hand a
    /// profile an account the default configuration declares without retyping its credentials.
    /// Entries the request is about to delete or rename are in there too: an account of theirs may
    /// be the one moving elsewhere in this very save.
    /// </para>
    /// </summary>
    private static StoredConfiguration StoredSecrets(ConfigFormat format, string current, string version)
    {
        var declaredByName = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);

        var document = ConfigLoader.CreateDocument(format, current, stored: true);

        declaredByName[ConfigCatalog.DefaultProfileName] = document.DeclaredOverrides(null);

        foreach (var name in document.ProfileNames)
        {
            // One name, one entry: a handle's key lookup and an entry's own declared subtree are
            // both resolved out of this dictionary by entry name, so a second entry answering to a
            // name already in it would quietly source the first one's secrets - the default
            // configuration's three general secrets and its accounts' stored keys among them - from
            // somewhere else in the file. No document that reaches here can do that today: the
            // loader refuses both collisions, and a file that trips either is not imported at all.
            // The refusal is repeated here because that guarantee lives two files away, and nothing
            // on this side would notice it being relaxed.
            if (!declaredByName.TryAdd(name, document.DeclaredOverrides(name)))
            {
                throw new SettingsNotValidException(
                    ConfigCatalog.DefaultProfileName.Equals(name, StringComparison.OrdinalIgnoreCase)
                        ? $"'{name}' is a reserved name and cannot be used for a configuration profile. " +
                          "It is how the default configuration itself is spelled, and a profile of that name would shadow it."
                        : $"There is more than one configuration profile named '{name}'. Profile names are case-insensitive.");
            }
        }

        return new StoredConfiguration(declaredByName, AccountsById(version, declaredByName));
    }

    /// <summary>
    /// Indexes every stored account in the document by the handle the read issued for it.
    /// <para>
    /// Keyed exactly as <see cref="Entry"/> keys it, entry name included, so a handle the editor
    /// echoes back lands on the account it was read from and on no other. Two entries therefore
    /// cannot collide, and nothing here is reached by guessing - an entry the handle does not name
    /// is not a candidate for it.
    /// </para>
    /// </summary>
    private static Dictionary<string, StoredAccount> AccountsById(
        string version, IReadOnlyDictionary<string, JsonObject> declaredByName)
    {
        var byId = new Dictionary<string, StoredAccount>(StringComparer.Ordinal);

        foreach (var (name, declared) in declaredByName)
        {
            // An entry declaring no account list of its own contributes none: the accounts it shows
            // are another entry's, and they are already indexed under that entry's handles.
            if (declared[ConfigKeys.Accounts] is not JsonArray stored) continue;

            // Positions are counted over the accounts alone, as Entry counts them. An empty entry
            // binds to no account, so the read shows every account after it one place earlier than
            // the document stores it. Counted over the whole list, each of those accounts would
            // answer to the stored slot before its own: the empty entry's, which has no key to keep,
            // or the previous account's - whose key it would then be saved with, under its own
            // server URL.
            var position = 0;

            foreach (var node in stored)
            {
                if (node is JsonObject account)
                {
                    byId[AccountId(version, name, position++)] = new StoredAccount(name, account);
                }
            }
        }

        return byId;
    }

    private AdminConfigDto ReadCurrent()
    {
        var settings = _store.Read();
        var version = VersionOf(settings);

        // Nothing has ever configured this instance, so there is no document to project. The editor
        // gets the empty default configuration to fill in rather than an error.
        if (_store.IsUnconfigured)
        {
            return NotFromAFile(settings.Format, version);
        }

        var document = ConfigLoader.CreateDocument(settings.Format, settings.Text, stored: true);

        var profiles = document.ProfileNames
            .Select(name => Entry(version, name, document.Bind<ServerSettings>(name), document.DeclaredOverrides(name)))
            .ToList();

        return new AdminConfigDto(
            version,
            new AdminConfigSourceDto(Services.SettingsService.FormatName(settings.Format), null, false, true, null),
            Entry(version, ConfigCatalog.DefaultProfileName,
                document.Bind<ServerSettings>(null), document.DeclaredOverrides(null)),
            profiles);
    }

    /// <summary>
    /// The view for an instance nothing has configured yet, which has no stored document behind it.
    /// The values come from the running catalog, and every key counts as declared, since there is
    /// nothing to inherit from. Always editable: configuring such an instance is what the editor is
    /// for.
    /// </summary>
    private AdminConfigDto NotFromAFile(ConfigFormat format, string version)
    {
        var settings = _catalog.Default;

        // Every account is declared here, so every one has a stored key the save can put back.
        //
        // The label has to be read off the concrete settings, because it is not on IAccountSettings
        // and must not be put there - and this branch only has the interface.
        var accounts = settings.Accounts
            .Select((account, index) => new AdminAccountSettingsDto(account)
            {
                Id = AccountId(version, ConfigCatalog.DefaultProfileName, index),
                Label = account is ServerAccountSettings stored ? NormalizedLabel(stored.Label) : null
            })
            .ToList();

        var entry = new AdminConfigEntryDto(
            ConfigCatalog.DefaultProfileName,
            [.. GeneralProperties.Values.Select(property => $"{ConfigKeys.General}.{property.Name}"), ConfigKeys.Accounts],
            new AdminGeneralSettingsDto(settings.GeneralSettings),
            accounts);

        return new AdminConfigDto(
            version,
            new AdminConfigSourceDto(Services.SettingsService.FormatName(format), null, false, true, null),
            entry,
            []);
    }

    private static AdminConfigEntryDto Entry(string version, string name, ServerSettings settings, JsonObject declared)
    {
        // A declared Accounts list replaces the inherited one outright, so where the list is declared
        // the bound accounts are exactly the declared ones, in order - less any empty entry, which
        // binds to no account, so only the entries that are accounts are counted. Where it is not, the
        // accounts shown are inherited and get no handle: there is no stored key of this
        // configuration's own for a later save to put back.
        var declaredAccounts = (declared[ConfigKeys.Accounts] as JsonArray)?.Count(node => node is JsonObject) ?? 0;

        // AccountsImpl rather than Accounts: the label is not on IAccountSettings and must not be
        // put there, and this is the one path that already knows the concrete type.
        var accounts = settings.AccountsImpl
            .Select((account, index) => new AdminAccountSettingsDto(account)
            {
                Id = index < declaredAccounts ? AccountId(version, name, index) : null,
                Label = NormalizedLabel(account.Label)
            })
            .ToList();

        return new AdminConfigEntryDto(name, DeclaredKeys(declared),
            new AdminGeneralSettingsDto(settings.GeneralSettings), accounts);
    }

    /// <summary>
    /// The handle that ties an account in the editor back to the account it was read from.
    /// <para>
    /// Derived rather than stored, so it costs nothing in the settings file: the version token
    /// already guarantees the file has not changed between the read that issued a handle and the save
    /// that presents it, so the stored account's position is a stable identity for exactly that long -
    /// and a handle from an older read fails the version check before it is ever looked up.
    /// </para>
    /// <para>
    /// It is not an integrity control, and must not be read as one. Every input is public - the
    /// version travels in the same response and the index is the account's position in it - so any
    /// caller can compute any handle. Nor would unforgeable handles buy anything: an administrator
    /// who echoes a legitimately issued handle against a server URL of their choosing gets that
    /// account's stored key written there, and is anyway free to type the key out. What the handle
    /// prevents is <em>accidental</em> misattribution - a delete or a reorder silently moving one
    /// server's credential onto another - which is the mistake an editor actually makes. The hash is
    /// there to keep the wire format opaque enough that nobody reimplements positional matching by
    /// reading an index off it.
    /// </para>
    /// </summary>
    private static string AccountId(string version, string profileName, int index) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{version}\n{profileName.ToLowerInvariant()}\n{index}")))[..16]
            .ToLowerInvariant();

    /// <summary>
    /// Flattens a declared subtree into the dotted keys the editor works in. Keys the current schema
    /// does not model are left out, and are therefore dropped when the file is written - the same
    /// accepted loss as the comments this editor does not preserve.
    /// </summary>
    private static List<string> DeclaredKeys(JsonObject declared)
    {
        var keys = new List<string>();

        foreach (var (key, value) in declared)
        {
            // A General that is null - YAML's 'General:' with everything under it commented out -
            // declares nothing, as the merge reads it too: the configuration inherits every general
            // setting, and a save writes no General for it.
            if (string.Equals(key, ConfigKeys.General, StringComparison.OrdinalIgnoreCase) && value is JsonObject general)
            {
                keys.AddRange(general
                    .Where(setting => GeneralProperties.ContainsKey(setting.Key))
                    // Spelled as the settings class spells it, so a differently-cased file still
                    // hands the editor keys it can send back.
                    .Select(setting => $"{ConfigKeys.General}.{GeneralProperties[setting.Key].Name}"));
            }
            else if (string.Equals(key, ConfigKeys.Accounts, StringComparison.OrdinalIgnoreCase))
            {
                keys.Add(ConfigKeys.Accounts);
            }
        }

        return keys;
    }

    private static Dictionary<string, object?> BuildDocument(
        AdminConfigUpdateDto request, StoredConfiguration stored)
    {
        var root = BuildEntry(request.Default, stored.Declared(null), stored.AccountsById, null);

        // The default configuration is the one thing with nothing above it to inherit from, so an
        // absent or empty account list here is not a sparse override - it is an ImmichFrame that
        // cannot show a single photo. Refused by name here because nothing later refuses it: no
        // accounts is a state ImmichFrame can run in - an instance nothing has configured yet starts
        // in it - so the settings bind and validate without one, and this save would go through.
        if (root.GetValueOrDefault(ConfigKeys.Accounts) is not List<Dictionary<string, object?>> { Count: > 0 })
        {
            throw new SettingsNotValidException(
                "The default configuration must declare at least one Immich account. It is what every " +
                "configuration profile inherits, and ImmichFrame cannot serve an image without one.");
        }

        var profiles = new Dictionary<string, object?>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var position = 0;

        foreach (var profile in request.Profiles ?? [])
        {
            position++;

            // Refused in words, as an empty account entry is: model binding accepts a null entry, the
            // editor never sends one, and the null used to be dereferenced below, answering 500.
            if (profile is null)
            {
                throw new SettingsNotValidException(
                    $"Profiles entry {position} is empty: every entry in the profile list has to be a " +
                    "configuration profile. Remove the empty entry and save again.");
            }

            var name = profile.Name ?? string.Empty;

            // The loader's own rules, so a name the editor accepts is one the next restart accepts.
            ConfigCatalog.ValidateProfileName(name);

            if (!seen.Add(name))
            {
                throw new SettingsNotValidException(
                    $"There is more than one configuration profile named '{name}'. Profile names are case-insensitive.");
            }

            profiles[name] = BuildEntry(profile, stored.Declared(name), stored.AccountsById, name);
        }

        if (profiles.Count > 0)
        {
            root[ConfigKeys.Profiles] = profiles;
        }

        return root;
    }

    /// <summary>
    /// Turns one configuration into the subtree the file should declare for it: exactly the keys the
    /// request names, and nothing else. This is where a profile stays sparse.
    /// </summary>
    private static Dictionary<string, object?> BuildEntry(
        AdminConfigEntryDto entry, JsonObject? declared,
        IReadOnlyDictionary<string, StoredAccount> storedById, string? profileName)
    {
        var storedGeneral = declared?[ConfigKeys.General] as JsonObject;

        Dictionary<string, object?>? general = null;
        List<Dictionary<string, object?>>? accounts = null;

        foreach (var key in entry.DeclaredKeys ?? [])
        {
            // Refused for the same reason as an empty profile entry: binding accepts it, and the
            // null used to be dereferenced just below, answering 500.
            if (key is null)
            {
                throw new SettingsNotValidException(
                    $"DeclaredKeys in {ConfigurationNamed(profileName)} has an empty entry: every declared " +
                    "key has to name a setting. Remove the empty entry and save again.");
            }

            if (key.StartsWith($"{ConfigKeys.General}.", StringComparison.OrdinalIgnoreCase))
            {
                var name = key[(ConfigKeys.General.Length + 1)..];

                if (!GeneralProperties.TryGetValue(name, out var property))
                {
                    throw new SettingsNotValidException($"'{key}' is not a setting ImmichFrame knows about.");
                }

                var value = GeneralValue(property.Name, entry.General, storedGeneral, profileName);

                if (GeneralSecrets.Contains(property.Name) && string.IsNullOrWhiteSpace(value as string))
                {
                    // "No secret here", however the request spelled it. The empty string is never
                    // what gets written: it is not "unset" to anything that reads it back, and for
                    // AuthenticationSecret it is an outright lockout, since the only bearer token
                    // equal to "" is the one no client sends.
                    //
                    // Where it is written differs by one level. On the default configuration null
                    // and absent say the same thing, so the key is simply left out. A profile has a
                    // third state the default does not - an explicit null overrides an inherited
                    // secret with none, which is a documented capability and how a frame on a
                    // trusted network skips the prompt - so dropping the key there would silently
                    // hand the profile the default's secret back instead.
                    if (profileName is null) continue;

                    value = null;
                }

                general ??= [];
                general[property.Name] = value;
            }
            else if (string.Equals(key, ConfigKeys.Accounts, StringComparison.OrdinalIgnoreCase))
            {
                accounts = Accounts(entry.Accounts, storedById, profileName);
            }
            else
            {
                throw new SettingsNotValidException($"'{key}' is not a setting ImmichFrame knows about.");
            }
        }

        // Assembled in the order the settings files use rather than the order the keys arrived in,
        // so a save cannot shuffle the file about.
        var result = new Dictionary<string, object?>();
        if (general is not null) result[ConfigKeys.General] = general;
        if (accounts is not null) result[ConfigKeys.Accounts] = accounts;

        return result;
    }

    private static object? GeneralValue(
        string name, AdminGeneralSettingsDto? general, JsonObject? stored, string? profileName)
    {
        var value = ReadProperty(general, name);

        if (!GeneralSecrets.Contains(name) || !AdminSecret.KeepsStored(value as string)) return value;

        // Kept only when this configuration already declares it. Falling back to the merged value
        // would write an inherited secret into a profile as an override of its own.
        //
        // And refused on a profile that declares nothing under that key, because there is nothing
        // to keep. Read back as null instead, the keep was written as the explicit null that
        // overrides an inherited secret with none - so a request asking to keep a profile's
        // authentication secret turned that profile's authentication off. Only an absent key is
        // refused: one stored as null is the profile's own "no secret here", and keeping it keeps
        // that. Looked up exactly as the value below is, so a key the file spells in another case -
        // which the binder ignores, and the declared view does not - is refused too, rather than
        // read as a null nobody wrote.
        //
        // The default configuration is deliberately left out of the refusal. The same null is
        // written there as no key at all, which is exactly what it had, since nothing is above it to
        // inherit from - and an instance nothing has configured depends on it: its read declares
        // every key, the three secrets included, with nothing stored behind any of them.
        if (profileName is not null && (stored is null || !stored.ContainsKey(name)))
        {
            throw new SettingsNotValidException(
                $"Nothing is stored for {name} in configuration profile '{profileName}' to keep: the profile " +
                $"does not set one of its own. Send an empty value for no {name} on this profile, or a new value.");
        }

        return stored?[name]?.GetValue<string>();
    }

    /// <summary>
    /// Builds the account list a configuration declares, putting each masked API key back on the
    /// account it was read from - or refusing the save when it cannot say which account that is.
    /// <para>
    /// A handle resolves against every entry in the document, not just this one, so an administrator
    /// can give a profile an account the default configuration - or another profile - declares
    /// without retyping its credentials. Two entries naming the same stored account is not an
    /// ambiguity: each writes its own copy of that key into its own list, which is the point. Two
    /// accounts <em>within one list</em> naming it still is, and is still refused.
    /// </para>
    /// <para>
    /// There is deliberately no positional fallback. Deleting the first of two accounts shifts every
    /// account after it, so matching by position would write the deleted account's key under the
    /// surviving account's server URL and start sending one Immich server another server's
    /// credential - silently, since the result validates, swaps in and refreshes the version token
    /// like any successful save. Refusing and asking for the key again is the only safe answer.
    /// </para>
    /// <para>
    /// Two accounts <em>in this list</em> carrying one label are refused for the same reason. A label
    /// is what says "these two entries mean one account", so a list holding it twice would show two
    /// sets of credentials as a single account, and editing that one row would write one account's
    /// server URL or key over the other's. Across entries the opposite holds - a shared label is how
    /// a profile says it means the default configuration's account - so there is no check there.
    /// </para>
    /// </summary>
    private static List<Dictionary<string, object?>> Accounts(
        IReadOnlyList<AdminAccountSettingsDto>? accounts,
        IReadOnlyDictionary<string, StoredAccount> storedById,
        string? profileName)
    {
        var entryName = profileName ?? ConfigCatalog.DefaultProfileName;
        var where = ConfigurationNamed(profileName);
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        var labelled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var defaults = new ServerAccountSettings();
        var result = new List<Dictionary<string, object?>>();
        var position = 0;

        foreach (var account in accounts ?? [])
        {
            position++;

            // Refused, where the same entry in the stored settings is dropped: binding a stored
            // document has to keep the frame running on whatever it holds, but a save is a request,
            // and the editor never sends an empty entry. Said in words rather than dereferenced below.
            if (account is null)
            {
                throw new SettingsNotValidException(
                    $"Accounts entry {position} in {where} is empty: every entry in an account list has to be " +
                    "an account. Remove the empty entry and save again.");
            }

            var label = NormalizedLabel(account.Label);

            // Case-insensitively and after trimming, because "Mum" and "mum " would read as one
            // account to anyone looking at the editor, whatever the file says.
            if (label is not null && !labelled.Add(label))
            {
                throw new SettingsNotValidException(
                    $"Two accounts in {where} are labelled '{label}'. A label is what tells one account " +
                    "from another here, so two accounts sharing one would be edited as if they were a " +
                    "single account - writing one account's server URL or API key over the other's. " +
                    "Labels are compared without regard to case or surrounding spaces; rename one of them.");
            }

            var ambiguous = false;

            // Two questions, deliberately two variables: which stored key this account is, and what
            // this entry had already spelled out about it. Only the first may be answered from
            // another entry's account.
            JsonObject? stored = null;
            JsonObject? declared = null;

            if (!string.IsNullOrEmpty(account.Id) && storedById.TryGetValue(account.Id, out var match))
            {
                // One handle, one account in this list: a second account naming it is the ambiguity
                // that must not be resolved by guessing.
                if (claimed.Add(account.Id))
                {
                    stored = match.Account;

                    // Matched by name rather than by reference: the request may spell this entry's
                    // name with different casing than the file does, which is exactly the difference
                    // AccountId already folds away.
                    if (string.Equals(match.Owner, entryName, StringComparison.OrdinalIgnoreCase))
                    {
                        declared = match.Account;
                    }
                }
                else
                {
                    ambiguous = true;
                }
            }

            // A key file is kept only where it is exactly the one already stored on the account the
            // handle names, so it is always a path the operator wrote. Validating the save reads the
            // file into the account's API key, and the account then sends it to its server as
            // X-API-KEY: a path taken from the editor would let an administrator - an allowlisted
            // identity, not someone with access to this machine - read any file ImmichFrame can and
            // post it to a server of their choosing. So a new path, a changed one, and one on an
            // account no handle resolves are all refused, before anything opens them.
            //
            // The server URL beside a kept path stays editable. That sends the operator's own key
            // wherever the administrator points it, which is no more than moving any stored key to a
            // new URL - the exposure AccountId already accepts.
            if (!string.IsNullOrWhiteSpace(account.ApiKeyFile) &&
                !string.Equals(account.ApiKeyFile,
                    stored?[nameof(ServerAccountSettings.ApiKeyFile)]?.GetValue<string>(), StringComparison.Ordinal))
            {
                throw new SettingsNotValidException(
                    $"'{Describe(account)}' in {where} names an API key file the stored settings do not give that " +
                    "account. An API key file can only be set in the settings on the server, since ImmichFrame reads " +
                    "whatever file it names - enter the API key instead.");
            }

            var apiKey = account.ApiKey;

            if (AdminSecret.KeepsStored(apiKey))
            {
                if (!string.IsNullOrWhiteSpace(account.ApiKeyFile))
                {
                    // An account naming an ApiKeyFile has no ApiKey of its own: the key is read from
                    // that path at load time. Normalised to null rather than left alone, because the
                    // editor sends the masking placeholder back in the field like any other form
                    // value - writing it verbatim would put both an ApiKey and an ApiKeyFile in the
                    // file, which the loader refuses outright, and every ApiKeyFile installation
                    // would find its configuration unsaveable.
                    apiKey = null;
                }
                else if (ambiguous)
                {
                    throw new SettingsNotValidException(
                        $"Two accounts in {where} name the same stored account, so ImmichFrame cannot tell " +
                        $"which of them keeps its API key. Enter the API key for '{Describe(account)}' and save again.");
                }
                else if (stored is null)
                {
                    throw new SettingsNotValidException(
                        $"The API key for '{Describe(account)}' in {where} could not be matched to an account " +
                        "stored anywhere in the settings file, so there is no key to keep: either the account " +
                        "is new, or the stored account it came from is gone. Enter its API key and save again; " +
                        "ImmichFrame will not guess which stored key belongs to it.");
                }
                else
                {
                    apiKey = stored[nameof(ServerAccountSettings.ApiKey)]?.GetValue<string>();
                }
            }

            result.Add(Account(account, declared, apiKey, label, defaults));
        }

        return result;
    }

    /// <summary>
    /// One account, written as sparsely as the rest of the file.
    /// <para>
    /// A setting is written when the account differs from the built-in defaults or when the file
    /// already spelled it out, and left out otherwise. Materialising all sixteen would freeze today's
    /// defaults into the file, so a later change to one of them would stop reaching any installation
    /// that had ever used the editor - the same silent drift that keeping profiles sparse exists to
    /// prevent, one level further down.
    /// </para>
    /// </summary>
    private static Dictionary<string, object?> Account(
        AdminAccountSettingsDto account, JsonObject? declared, string? apiKey, string? label,
        ServerAccountSettings defaults)
    {
        var entry = new Dictionary<string, object?>();

        foreach (var property in AccountProperties.Values)
        {
            // Two settings the request does not supply verbatim: the API key has already been
            // resolved against what is stored, and the label has been normalised, so that a label of
            // spaces leaves no key behind rather than writing one the next read would report as
            // absent.
            var value = property.Name switch
            {
                nameof(ServerAccountSettings.ApiKey) => apiKey,
                nameof(ServerAccountSettings.Label) => label,
                _ => ReadProperty(account, property.Name)
            };

            // A setting the request left out is left out of the file too, rather than written as a
            // null the loader would have to interpret.
            if (value is null) continue;

            if (!Declares(declared, property.Name) && IsDefault(defaults, property, value)) continue;

            entry[property.Name] = value;
        }

        return entry;
    }

    /// <summary>
    /// How a refusal names the account it is about. The server URL rather than
    /// <see cref="AdminAccountSettingsDto.Label"/>, because an account can be saved without a label
    /// and one of these messages is what an administrator gets when something is already wrong.
    /// </summary>
    private static string Describe(AdminAccountSettingsDto account) =>
        string.IsNullOrWhiteSpace(account.ImmichServerUrl) ? "(no server URL)" : account.ImmichServerUrl;

    /// <summary>
    /// How a refusal names the configuration it is about: the default one for a null
    /// <paramref name="profileName"/>, otherwise that profile.
    /// </summary>
    private static string ConfigurationNamed(string? profileName) =>
        profileName is null ? "the default configuration" : $"configuration profile '{profileName}'";

    /// <summary>
    /// A label as everything here compares and stores it. Absent, empty and whitespace-only are one
    /// state - this account has no label - so they all normalise to null, and a stray space either
    /// side of a typed name is not a second account.
    /// </summary>
    private static string? NormalizedLabel(string? label) =>
        string.IsNullOrWhiteSpace(label) ? null : label.Trim();

    /// <summary>Whether the stored account spelled this setting out, however it cased it.</summary>
    private static bool Declares(JsonObject? declared, string name) =>
        declared is not null &&
        declared.Any(setting => string.Equals(setting.Key, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether <paramref name="value"/> is what <paramref name="property"/> holds on
    /// <paramref name="defaults"/>. Shared with the conversion of a v1 file on import, so that a save
    /// and an import agree on which settings are left to their built-in defaults.
    /// </summary>
    internal static bool IsDefault(object defaults, PropertyInfo property, object value)
    {
        var fallback = property.GetValue(defaults);

        // Lists compare by contents: an empty Albums list is the default however it was constructed,
        // and reference equality would call every one of them a deliberate override.
        if (value is System.Collections.IEnumerable left and not string &&
            fallback is System.Collections.IEnumerable right and not string)
        {
            return left.Cast<object?>().SequenceEqual(right.Cast<object?>());
        }

        return Equals(value, fallback);
    }

    private static object? ReadProperty(object? source, string name) =>
        source is null ? null : source.GetType().GetProperty(name)?.GetValue(source);

    /// <summary>
    /// Renders the document in the format it was stored in - a configuration imported from YAML
    /// stays YAML and one imported from JSON stays JSON. Not a cosmetic choice: YAML's
    /// representation model carries no resolved scalar type, so rewriting a YAML document as JSON
    /// would have to guess whether a quoted '10' was a number or a string.
    /// <para>
    /// The same fact is why YAML strings are quoted wherever plain would read as something else. The
    /// serializer writes a string bare by default, so a secret of "null" or a tag of "~" reloaded as
    /// null - and an <c>AuthenticationSecret</c> that reloads as null turns the frame's
    /// authentication off. Real booleans and numbers are unaffected: they reach here typed, and are
    /// still written plain.
    /// </para>
    /// </summary>
    private static string Render(ConfigFormat format, Dictionary<string, object?> root) => format switch
    {
        ConfigFormat.Json => JsonSerializer.Serialize(root, Services.SettingsService.JsonOutput),
        ConfigFormat.Yaml => new SerializerBuilder().WithQuotingNecessaryStrings().Build().Serialize(root),
        _ => throw new ConfigSaveRefusedException($"There is no settings document to write for {format}.")
    };


    /// <summary>
    /// The token that decides whether an edit is still current: the stored row's version, which the
    /// store increments on every save and enforces again as an EF concurrency token. Rendered as a
    /// string because it travels through the DTOs and into the account handles below, which are
    /// text.
    /// <para>
    /// This replaced a hash of the settings file's contents when the database became the source of
    /// truth. A counter is the better token here for the reason the hash was chosen there: a hash
    /// answers "are these the same bytes", which was the question while a human could edit the file
    /// underneath the editor, and the row can only change by being saved.
    /// </para>
    /// </summary>
    private static string VersionOf(Services.StoredSettings settings) =>
        settings.Version.ToString(CultureInfo.InvariantCulture);

    private static Dictionary<string, PropertyInfo> WritableProperties(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.CanWrite)
            .ToDictionary(property => property.Name, StringComparer.OrdinalIgnoreCase);
}
