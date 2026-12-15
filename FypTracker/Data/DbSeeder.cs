using System.Text.Json;
using System.Text.Json.Serialization;
using FypTracker.Entities;
using Microsoft.EntityFrameworkCore;

namespace FypTracker.Data
{
    // Exports projects to a JSON file, and imports them into an empty database.
    public static class DbSeeder
    {
        private const string RelativePath = "SeedData/fyp-projects.json";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            ReferenceHandler = ReferenceHandler.IgnoreCycles
        };

        // Run once on YOUR PC:  dotnet run -- export-seed
        public static async Task ExportAsync(AppDbContext db, string contentRoot)
        {
            var projects = await db.FypProjects.AsNoTracking().ToListAsync();
            foreach (var p in projects) p.Id = 0;   // ids are re-created on import

            var path = Path.Combine(contentRoot, RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(projects, JsonOptions));

            Console.WriteLine($"Exported {projects.Count} projects to {path}");
        }

        // Runs on every start. Adds only projects that are not in the database yet.
        public static async Task ImportAsync(AppDbContext db, string contentRoot, ILogger logger)
        {
            var path = Path.Combine(contentRoot, RelativePath);
            if (!File.Exists(path)) return;

            var projects = JsonSerializer.Deserialize<List<FypProject>>(
                await File.ReadAllTextAsync(path), JsonOptions) ?? new();

            var existingKeys = (await db.FypProjects
                .Where(p => p.ExternalId != null)
                .Select(p => new { p.UniversityId, p.ExternalId })
                .ToListAsync())
                .Select(x => $"{x.UniversityId}|{x.ExternalId}")
                .ToHashSet();

            var existingHashes = (await db.FypProjects
                .Where(p => p.ContentHash != null)
                .Select(p => p.ContentHash!)
                .ToListAsync())
                .ToHashSet();
            var existingTitles = (await db.FypProjects
    .Select(p => new { p.UniversityId, p.Title })
    .ToListAsync())
    .Select(x => $"{x.UniversityId}|{x.Title}")
    .ToHashSet();
            int added = 0;
            foreach (var p in projects)
            {
                bool sameSource = p.ExternalId != null && existingKeys.Contains($"{p.UniversityId}|{p.ExternalId}");
                bool sameContent = p.ContentHash != null && existingHashes.Contains(p.ContentHash);
                bool sameTitle = existingTitles.Contains($"{p.UniversityId}|{p.Title}");
                if (sameSource || sameContent || sameTitle) continue;

                existingTitles.Add($"{p.UniversityId}|{p.Title}");
                if (p.ExternalId != null) existingKeys.Add($"{p.UniversityId}|{p.ExternalId}");
                if (p.ContentHash != null) existingHashes.Add(p.ContentHash);
                p.Id = 0;
                db.FypProjects.Add(p);
                added++;

                if (added % 200 == 0) await db.SaveChangesAsync();   // save in small batches
            }

            await db.SaveChangesAsync();
            if (added > 0) logger.LogInformation("Seed import added {Count} projects", added);
        }
    }
}