using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Launcher.Core;

/// <summary>One published server mod. RepositoryId and Listing.Id together identify the listing.
/// A feed entry never confers official status or authorizes an install.</summary>
public sealed record CommunityMod(ModSource Source, long RepositoryId, long OwnerId, ModListing Listing,
    long ReleaseId, long AssetId, string Sha256)
{
    public string Tag => $"{Listing.Id}-v{Listing.Version}";
    public string ZipName => $"{Listing.Id}-{Listing.Version}.zip";
}

/// <summary>Offline reader for the v1 community snapshot. Reject the entire snapshot on any error
/// so a caller can keep its previous copy. The existing official repository index is separate.</summary>
public sealed record CommunityCatalogue(DateTimeOffset GeneratedUtc, IReadOnlyList<CommunityMod> Mods)
{
    static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false };

    public static CommunityCatalogue Parse(string json)
    {
        // Duplicate-key checks decode property names during Parse. String values
        // (including extension metadata) may defer decoding until GetString.
        try
        {
            using var document = JsonDocument.Parse(json, Options);
            var root = document.RootElement;
            if (json.Contains(@"\ud", StringComparison.OrdinalIgnoreCase)) CheckUnicode(root);
            return Read(root);
        }
        catch (InvalidOperationException error)
        {
            throw new JsonException("Invalid catalogue JSON.", error);
        }
    }

    static CommunityCatalogue Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var version)
            || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int format) || format != 1
            || Text(root, "generatedUtc").Length != 20
            || !DateTimeOffset.TryParseExact(Text(root, "generatedUtc"), "yyyy-MM-dd'T'HH:mm:ss'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var generated)
            || !root.TryGetProperty("mods", out var mods) || mods.ValueKind != JsonValueKind.Array || mods.GetArrayLength() > 10000)
            throw new JsonException("Invalid community catalogue header.");

        var entries = new List<CommunityMod>();
        var sources = new Dictionary<long, (string Name, long Owner, string Layout)>();
        var names = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var owners = new Dictionary<long, string>();
        var logins = new Dictionary<string, long>();
        var releases = new HashSet<long>();
        var assets = new HashSet<long>();
        var seen = new HashSet<(long, string)>();
        foreach (var row in mods.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || row.TryGetProperty("nativeClient", out _)
                || row.TryGetProperty("official", out _) || row.TryGetProperty("path", out _) || row.TryGetProperty("url", out _))
                throw new JsonException("Invalid community listing.");
            string repository = Text(row, "repository"), id = Text(row, "id"), layout = Text(row, "layout");
            var source = ModSource.Parse(repository);
            long repo = Number(row, "repositoryId"), owner = Number(row, "ownerId");
            if (source is null || source.Key != repository || source.IsOfficial || repository.EndsWith(".git", StringComparison.OrdinalIgnoreCase)
                || id.EndsWith('.') || Regex.IsMatch(id, @"\A(con|prn|aux|nul|com[1-9]|lpt[1-9])(\.|\z)")
                || id == "mod-state.txt" || id.Contains("..", StringComparison.Ordinal)
                || !ModCatalog.ValidId(id) || id != id.ToLowerInvariant() || layout is not ("single" or "collection"))
                throw new JsonException("Invalid community source or mod ID.");

            long releaseId = Number(row, "releaseId"), assetId = Number(row, "assetId");
            string login = source.Owner.ToLowerInvariant();
            if (!releases.Add(releaseId) || !assets.Add(assetId)
                || owners.TryGetValue(owner, out var oldLogin) && oldLogin != login
                || logins.TryGetValue(login, out var oldOwner) && oldOwner != owner)
                throw new JsonException("Conflicting publisher, release or asset identity.");
            owners[owner] = login;
            logins[login] = owner;

            var identity = (repository.ToLowerInvariant(), owner, layout);
            if (!seen.Add((repo, id)) || sources.TryGetValue(repo, out var previous) && (layout == "single" || previous != identity)
                || names.TryGetValue(repository, out long previousId) && previousId != repo)
                throw new JsonException($"Conflicting community listing for {repository}/{id}.");
            sources[repo] = identity;
            names[repository] = repo;

            string release = Text(row, "version"), digest = Text(row, "sha256");
            string type = Text(row, "type"), leagues = Text(row, "leagues");
            string kind = Text(row, "kind");
            if (kind is not ("feature" or "script")
                || !Regex.IsMatch(release, @"\A[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}\z")
                || !Regex.IsMatch(digest, @"\A[0-9a-f]{64}\z") || type is not ("script" or "project")
                || leagues is not ("all" or "listed") || !row.TryGetProperty("settings", out var settings)
                || settings.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new JsonException($"Invalid release metadata for {repository}/{id}.");

            string[] clients = Strings(row, ClientCompatibility.Field, 64);
            string[] depends = Strings(row, "depends", 128);
            if (clients.Length == 0 || depends.Contains(id) || clients.Any(v => v.Length > 128 ||
                !Regex.IsMatch(v, @"\A[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}(-[A-Za-z0-9.-]+)?\z")) || !depends.All(ModCatalog.ValidId))
                throw new JsonException($"Invalid compatibility or dependencies for {repository}/{id}.");

            var listing = new ModListing(id, Text(row, "name"), Text(row, "description"), Text(row, "author"),
                release, kind, type == "project", layout == "single" ? "" : "mods/" + id,
                depends, settings.GetBoolean(), clients) { Listed = leagues == "listed" };
            entries.Add(new(source, repo, owner, listing, releaseId, assetId, digest));
        }
        return new(generated, entries);
    }

    static void CheckUnicode(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String) _ = value.GetString();
        if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) CheckUnicode(item);
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var property in value.EnumerateObject())
            {
                _ = property.Name;
                CheckUnicode(property.Value);
            }
    }

    static long Number(JsonElement row, string field) =>
        row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long n) && n > 0
            ? n : throw new JsonException($"Expected a positive integer for {field}.");

    static string Text(JsonElement row, string field)
    {
        if (!row.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.String)
            throw new JsonException($"Missing or invalid {field}.");
        string text = value.GetString()!;
        if (text.EnumerateRunes().Count() > (field == "description" ? 4096 : 256)
            || field != "description" && (string.IsNullOrWhiteSpace(text) || text.Any(char.IsControl)))
            throw new JsonException($"Invalid {field}.");
        return text;
    }

    static string[] Strings(JsonElement row, string field, int limit)
    {
        if (!row.TryGetProperty(field, out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > limit)
            throw new JsonException($"Invalid {field}.");
        var values = items.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String
            ? item.GetString()! : throw new JsonException($"Invalid {field} entry.")).ToArray();
        if (values.Distinct().Count() != values.Length) throw new JsonException($"Duplicate {field} entry.");
        return values;
    }
}
