using System.Text.Json;
using FypTracker.Data;
using FypTracker.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace FypTracker.Services
{
    // Compares an idea against the saved projects of all universities,
    // saves the result to the database, and loads it back.
    public class SimilarityEngine
    {
        private readonly AppDbContext _db;
        private readonly MeaningScorer _scorer;
        private readonly ILogger<SimilarityEngine> _logger;

        // All saved projects (with their fingerprints) are kept in memory, shared by every request.
        // The big download (~30 MB) happens ONCE (ProjectCacheWarmer does it right after the app starts).
        // After that a check only asks the database for a tiny list (ids + hashes) every minute and
        // downloads just the projects that are new or changed.
        private static List<CachedProject>? _projects;
        private static DateTime _syncedAt = DateTime.MinValue;
        private static readonly SemaphoreSlim _loadLock = new(1, 1);   // only one request downloads at a time
        private static readonly TimeSpan SyncEvery = TimeSpan.FromSeconds(60);

        private record CachedProject(Entities.FypProject Project, TextFingerprint Fingerprint);

        public SimilarityEngine(AppDbContext db, MeaningScorer scorer, ILogger<SimilarityEngine> logger)
        {
            _db = db;
            _scorer = scorer;
            _logger = logger;
        }

        // Live search saved new projects: the next check must look for them right away (not after a minute)
        public static void MarkStale() => _syncedAt = DateTime.MinValue;

        // Called by ProjectCacheWarmer at startup, so the first student does not wait for the download
        public async Task WarmUpAsync() => await LoadProjectsAsync();

        // ---------- 1. Compare ----------
        public async Task<SimilarityResultViewModel> CheckAsync(
            string title, string description, string supervisorName, string fileName)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();   // TEMP: timing, remove later

            // New fingerprint of the student's idea (uses the AI model)
            var student = await _scorer.CreateFingerprintAsync(title, description);
            var studentText = $"{title} {description}";
            var tEmbed = timer.ElapsedMilliseconds;

            var projects = await LoadProjectsAsync();
            var tLoad = timer.ElapsedMilliseconds;

            // The same project appearing twice (e.g. COMSATS 2021 and 2024) is counted only once.
            // Key = ContentHash.
            var bestByKey = new Dictionary<string, MatchItemViewModel>();
            var universityIds = new HashSet<int>();

            foreach (var (project, fingerprint) in projects)
            {
                var meaning = MeaningScorer.Compare(student, fingerprint);
                var words = WordSimilarity.Compare(studentText, $"{project.Title} {project.Description}");

                var match = ToMatch(project);
                match.MeaningScore = meaning.Score;
                match.WordScore = words.Score;
                match.CommonKeywords = words.CommonKeywords;
                match.BestPassage = meaning.BestPassage;

                universityIds.Add(project.UniversityId);

                // On duplicates, keep the one with the higher score
                if (!bestByKey.TryGetValue(project.ContentHash!, out var existing)
                    || match.FinalScore > existing.FinalScore)
                {
                    bestByKey[project.ContentHash!] = match;
                }
            }

            _logger.LogWarning("TIMING-ENGINE embedIdea={Embed}ms (chunks={Chunks}) loadProjects={Load}ms loop={Loop}ms",
                tEmbed, student.ChunkVectors.Count, tLoad - tEmbed, timer.ElapsedMilliseconds - tLoad);

            return new SimilarityResultViewModel
            {
                Title = title,
                SupervisorName = supervisorName,
                FileName = fileName,
                ProjectMatches = bestByKey.Values
                    .OrderByDescending(m => m.FinalScore)
                    .Take(SimilarityRules.MaxStoredMatches)
                    .ToList(),
                ComparedProjectCount = bestByKey.Count,
                ComparedUniversityCount = universityIds.Count
            };
        }

        // ---------- 2. Save ----------
        // Writes the check and its matches to the database. Returns the Id of the new check.
        public async Task<int> SaveAsync(SimilarityResultViewModel result, string description, int? userId)
        {
            // If the cookie belongs to a user who no longer exists in the database, treat as a guest
            if (userId != null && !await _db.Users.AnyAsync(u => u.Id == userId))
            {
                userId = null;
            }

            var check = new Entities.SimilarityCheck
            {
                Title = Cut(result.Title, 150),
                Description = Cut(description, 3000),
                SupervisorName = Cut(result.SupervisorName, 60),
                FileName = Cut(result.FileName, 260),
                OverallScore = result.OverallScore,
                Verdict = result.Verdict,
                CheckedAt = DateTime.UtcNow,
                ComparedProjectCount = result.ComparedProjectCount,
                ComparedUniversityCount = result.ComparedUniversityCount,
                SuggestionJson = result.Suggestion == null ? null : JsonSerializer.Serialize(result.Suggestion),
                UserId = userId
            };

            foreach (var match in result.ProjectMatches.Where(m => m.ProjectId != null))
            {
                check.Matches.Add(new Entities.SimilarityMatch
                {
                    Source = Entities.MatchSource.DepartmentProject,
                    MeaningScore = match.MeaningScore,
                    WordScore = match.WordScore,
                    FinalScore = match.FinalScore,
                    CommonKeywords = Cut(string.Join(", ", match.CommonKeywords), 500),
                    BestPassage = Cut(match.BestPassage, 1000),
                    FypProjectId = match.ProjectId
                });
            }

            _db.SimilarityChecks.Add(check);
            await _db.SaveChangesAsync();
            return check.Id;
        }

        // ---------- 3. Load ----------
        // Loads a saved check back in the Result page format. Returns null if not found.
        public async Task<(SimilarityResultViewModel Result, int? OwnerId)?> LoadAsync(int id)
        {
            var check = await _db.SimilarityChecks
                .AsNoTracking()
                .Include(c => c.Matches)
                    .ThenInclude(m => m.FypProject)
                        .ThenInclude(p => p!.Department)
                .Include(c => c.Matches)
                    .ThenInclude(m => m.FypProject)
                        .ThenInclude(p => p!.University)
                .FirstOrDefaultAsync(c => c.Id == id);

            if (check == null)
            {
                return null;
            }

            var result = new SimilarityResultViewModel
            {
                Title = check.Title,
                SupervisorName = check.SupervisorName,
                FileName = check.FileName ?? string.Empty,
                ComparedProjectCount = check.ComparedProjectCount,
                ComparedUniversityCount = check.ComparedUniversityCount,
                Suggestion = ReadSuggestion(check.SuggestionJson),
                ProjectMatches = check.Matches
                    .Where(m => m.FypProject != null)
                    .Select(m =>
                    {
                        var item = ToMatch(m.FypProject!);
                        item.MeaningScore = m.MeaningScore;
                        item.WordScore = m.WordScore;
                        item.CommonKeywords = m.CommonKeywords
                            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .ToList();
                        item.BestPassage = m.BestPassage;
                        return item;
                    })
                    .OrderByDescending(m => m.FinalScore)
                    .ToList()
            };

            return (result, check.UserId);
        }

        // ---------- cache ----------

        private async Task<List<CachedProject>> LoadProjectsAsync()
        {
            // Fast path: already loaded and checked for news in the last minute
            var current = _projects;
            if (current != null && DateTime.UtcNow - _syncedAt < SyncEvery)
            {
                return current;
            }

            await _loadLock.WaitAsync();
            try
            {
                // Another request may have done the work while this one was waiting
                if (_projects != null && DateTime.UtcNow - _syncedAt < SyncEvery)
                {
                    return _projects;
                }

                if (_projects == null)
                {
                    _projects = await LoadAllAsync();   // slow, but only once after the app starts
                }
                else
                {
                    try
                    {
                        _projects = await SyncAsync(_projects);   // fast: ids + only the new / changed projects
                    }
                    catch (Exception ex)
                    {
                        // Database busy or unreachable: keep working with what we already have
                        _logger.LogWarning(ex, "Could not refresh the project list, using the saved one");
                    }
                }

                _syncedAt = DateTime.UtcNow;
                return _projects;
            }
            finally
            {
                _loadLock.Release();
            }
        }

        // Downloads everything (big). Projects without a fingerprint (or made by an older model) are skipped:
        // PendingEmbeddingWorker creates it later and the next sync picks the project up.
        private async Task<List<CachedProject>> LoadAllAsync()
        {
            _db.Database.SetCommandTimeout(600);   // an online database can take minutes for 30 MB

            var rows = await _db.FypProjects
                .AsNoTracking()
                .Include(p => p.Department)
                .Include(p => p.University)
                .ToListAsync();

            return await BuildCachedAsync(rows);
        }

        // Cheap refresh: which projects (with fingerprint) exist now, and which of them are new or changed?
        private async Task<List<CachedProject>> SyncAsync(List<CachedProject> current)
        {
            var live = await _db.FypProjects
                .AsNoTracking()
                .Where(p => p.EmbeddingJson != null && p.EmbeddingModel == SimilarityRules.EmbeddingModelName)
                .Select(p => new { p.Id, p.ContentHash })
                .ToListAsync();

            var liveIds = live.Select(x => x.Id).ToHashSet();

            // Keep what still exists (deleted projects drop out here)
            var kept = current.Where(c => liveIds.Contains(c.Project.Id)).ToList();
            var keptHash = kept.ToDictionary(c => c.Project.Id, c => c.Project.ContentHash);

            // New projects, or projects whose text changed (the hash is different)
            var toLoad = live
                .Where(x => !keptHash.TryGetValue(x.Id, out var hash) || hash != x.ContentHash)
                .Select(x => x.Id)
                .ToList();

            if (toLoad.Count == 0 && kept.Count == current.Count)
            {
                return current;
            }

            if (toLoad.Count > 0)
            {
                var rows = await _db.FypProjects
                    .AsNoTracking()
                    .Include(p => p.Department)
                    .Include(p => p.University)
                    .Where(p => toLoad.Contains(p.Id))
                    .ToListAsync();

                var fresh = await BuildCachedAsync(rows);
                var freshIds = fresh.Select(c => c.Project.Id).ToHashSet();

                kept = kept.Where(c => !freshIds.Contains(c.Project.Id)).ToList();
                kept.AddRange(fresh);

                _logger.LogInformation("Project list refreshed: {Count} new or changed project(s)", fresh.Count);
            }

            return kept;
        }

        // Database rows -> memory list (fingerprint read once, the big JSON text is dropped)
        private async Task<List<CachedProject>> BuildCachedAsync(List<Entities.FypProject> rows)
        {
            var list = new List<CachedProject>();
            var missingHash = new List<(int Id, string Hash)>();

            foreach (var project in rows)
            {
                var fingerprint = FingerprintSerializer.Deserialize(project.EmbeddingJson);

                if (fingerprint == null || project.EmbeddingModel != SimilarityRules.EmbeddingModelName)
                {
                    continue;
                }

                project.EmbeddingJson = null;   // the fingerprint is kept separately; free the big text

                if (string.IsNullOrEmpty(project.ContentHash))
                {
                    project.ContentHash = ContentHasher.Create(project.Title, project.Description);
                    missingHash.Add((project.Id, project.ContentHash));
                }

                list.Add(new CachedProject(project, fingerprint));
            }

            // Save the hashes that were missing (rare: the bot and the seeder already set them)
            foreach (var (id, hash) in missingHash)
            {
                await _db.FypProjects
                    .Where(p => p.Id == id)
                    .ExecuteUpdateAsync(set => set.SetProperty(p => p.ContentHash, hash));
            }

            return list;
        }

        // ---------- helpers ----------

        // Saved JSON -> SuggestionViewModel. Empty or broken text = null (the controller then makes a template one).
        private static SuggestionViewModel? ReadSuggestion(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            try
            {
                return JsonSerializer.Deserialize<SuggestionViewModel>(json);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        // Database project -> result page card (scores are filled in later).
        // The project must be loaded together with its Department and University.
        private static MatchItemViewModel ToMatch(Entities.FypProject p)
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(p.University?.ShortName)) parts.Add(p.University.ShortName);
            if (!string.IsNullOrWhiteSpace(p.Department?.Name)) parts.Add(p.Department.Name);
            parts.Add(p.Year.ToString());
            if (!string.IsNullOrWhiteSpace(p.SupervisorName)) parts.Add("Supervisor: " + p.SupervisorName);

            return new MatchItemViewModel
            {
                ProjectId = p.Id,
                Title = p.Title,
                Detail = string.Join(" • ", parts),
                UniversityName = p.University?.Name ?? string.Empty,
                UniversityShort = p.University?.ShortName ?? string.Empty,
                Year = p.Year,
                Area = p.Area ?? p.Department?.Name ?? string.Empty,
                Supervisor = p.SupervisorName ?? string.Empty,
                Authors = p.AuthorsText ?? string.Empty,
                SourceUrl = SafeUrl(p.SourceUrl),
                IsLowConfidence = p.DataQuality == Entities.DataQuality.TitleOnly
            };
        }

        // Only http / https links pass through (no dangerous links such as javascript:)
        private static string? SafeUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return null;
            }

            bool ok = Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
                      && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

            return ok ? uri!.AbsoluteUri : null;
        }

        private static string Cut(string? value, int maxLength)
        {
            value ??= string.Empty;
            return value.Length <= maxLength ? value : value[..maxLength];
        }
    }
}