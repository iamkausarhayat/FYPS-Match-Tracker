using System.Text.Json;
using FypTracker.Data;
using FypTracker.Models;
using Microsoft.EntityFrameworkCore;

namespace FypTracker.Services
{
    // Compares an idea against the saved projects of all universities,
    // saves the result to the database, and loads it back.
    public class SimilarityEngine
    {
        private readonly AppDbContext _db;
        private readonly MeaningScorer _scorer;

        public SimilarityEngine(AppDbContext db, MeaningScorer scorer)
        {
            _db = db;
            _scorer = scorer;
        }

        // ---------- 1. Compare ----------
        public async Task<SimilarityResultViewModel> CheckAsync(
            string title, string description, string supervisorName, string fileName)
        {
            // New fingerprint of the student's idea (uses the AI model)
            var student = await _scorer.CreateFingerprintAsync(title, description);
            var studentText = $"{title} {description}";

            var projects = await _db.FypProjects
                .Include(p => p.Department)
                .Include(p => p.University)
                .ToListAsync();

            bool changed = false;

            // The same project appearing twice (e.g. COMSATS 2021 and 2024) is counted only once.
            // Key = ContentHash. If the hash is empty, it is created and saved right away.
            var bestByKey = new Dictionary<string, MatchItemViewModel>();
            var universityIds = new HashSet<int>();

            foreach (var project in projects)
            {
                var fingerprint = FingerprintSerializer.Deserialize(project.EmbeddingJson);

                // If there is no fingerprint (or the model changed), create it now and save it
                if (fingerprint == null || project.EmbeddingModel != SimilarityRules.EmbeddingModelName)
                {
                    fingerprint = await _scorer.CreateFingerprintAsync(project.Title, project.Description);
                    project.EmbeddingJson = FingerprintSerializer.Serialize(fingerprint);
                    project.EmbeddingModel = SimilarityRules.EmbeddingModelName;
                    changed = true;
                }

                if (string.IsNullOrEmpty(project.ContentHash))
                {
                    project.ContentHash = ContentHasher.Create(project.Title, project.Description);
                    changed = true;
                }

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

            if (changed)
            {
                await _db.SaveChangesAsync();
            }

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