using System.Text.Json;

namespace FypTracker.Services;

// One item (project or thesis) from a DSpace repository, as the website sent it
public record DSpaceItem(
    string Uuid,
    string Title,
    string Abstract,
    List<string> Authors,
    string DateIssued,
    List<string> Descriptions,   // dc.description: UMT writes "Supervised by: ..." here
    List<string> Subjects);

// Talks to the public search API of DSpace 7/8 (UMT, COMSATS Lahore and Superior all look the same).
// Read-only: no login or key needed.
public class DSpaceClient(HttpClient http)
{
    // apiBaseUrl example: "https://escholar.umt.edu.pk/server"
    public async Task<List<DSpaceItem>> SearchAsync(string apiBaseUrl, string query, int size, CancellationToken ct)
    {
        var url = $"{apiBaseUrl.TrimEnd('/')}/api/discover/search/objects?query={Uri.EscapeDataString(query)}&size={size}";

        using var response = await http.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

        return Parse(document.RootElement);
    }

    // JSON path: _embedded -> searchResult -> _embedded -> objects[] -> _embedded -> indexableObject
    private static List<DSpaceItem> Parse(JsonElement root)
    {
        var items = new List<DSpaceItem>();

        if (!TryPath(root, out var objects, "_embedded", "searchResult", "_embedded", "objects")
            || objects.ValueKind != JsonValueKind.Array)
            return items;

        foreach (var entry in objects.EnumerateArray())
        {
            if (!TryPath(entry, out var item, "_embedded", "indexableObject")) continue;

            // Items only (not collections or communities)
            var type = Text(item, "type");
            if (type != null && !type.Equals("item", StringComparison.OrdinalIgnoreCase)) continue;

            var uuid = Text(item, "uuid") ?? Text(item, "id");
            if (string.IsNullOrWhiteSpace(uuid)) continue;

            List<string> Values(string key) =>
                TryPath(item, out var array, "metadata", key) && array.ValueKind == JsonValueKind.Array
                    ? array.EnumerateArray().Select(e => Text(e, "value")?.Trim()).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!).ToList()
                    : new List<string>();

            items.Add(new DSpaceItem(
                uuid,
                Values("dc.title").FirstOrDefault() ?? Text(item, "name") ?? string.Empty,
                Values("dc.description.abstract").FirstOrDefault() ?? string.Empty,
                Values("dc.contributor.author"),
                Values("dc.date.issued").FirstOrDefault() ?? string.Empty,
                Values("dc.description"),
                Values("dc.subject")));
        }

        return items;
    }

    // Go several levels deep by name. False if the path breaks.
    private static bool TryPath(JsonElement start, out JsonElement result, params string[] names)
    {
        result = start;

        foreach (var name in names)
        {
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty(name, out var next)) return false;
            result = next;
        }

        return true;
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}