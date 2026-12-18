using FypTracker.Data;
using FypTracker.Models;
using Microsoft.EntityFrameworkCore;

namespace FypTracker.Services
{
    // Background job: creates the "meaning fingerprints" for projects that do not have one yet
    // (for example the projects added by the daily GitHub bot), a few at a time.
    // It runs only while the app is running. Turn it off with  "EmbeddingWorker": { "Enabled": false }
    public class PendingEmbeddingWorker : BackgroundService
    {
        private const int BatchSize = 3;                                   // projects per round (small = a student's check never waits long)
        private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan BusyDelay = TimeSpan.FromSeconds(5);    // pause between rounds while there is work
        private static readonly TimeSpan IdleDelay = TimeSpan.FromMinutes(10);   // pause when nothing is waiting

        private readonly IServiceScopeFactory _scopes;
        private readonly MeaningScorer _scorer;
        private readonly IConfiguration _config;
        private readonly ILogger<PendingEmbeddingWorker> _logger;

        // Projects that failed once in this run: skipped so one bad project cannot block the others
        private readonly HashSet<int> _failedIds = new();

        public PendingEmbeddingWorker(
            IServiceScopeFactory scopes,
            MeaningScorer scorer,
            IConfiguration config,
            ILogger<PendingEmbeddingWorker> logger)
        {
            _scopes = scopes;
            _scorer = scorer;
            _config = config;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!_config.GetValue("EmbeddingWorker:Enabled", true))
            {
                _logger.LogInformation("Embedding worker is turned off in the settings");
                return;
            }

            // Let the app start and serve the first requests before the heavy work begins
            if (!await DelayAsync(StartupDelay, stoppingToken)) return;

            while (!stoppingToken.IsCancellationRequested)
            {
                bool didWork = false;

                try
                {
                    didWork = await ProcessBatchAsync(stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // e.g. no internet, database unreachable. Try again later.
                    _logger.LogWarning(ex, "Embedding worker round failed");
                }

                if (!await DelayAsync(didWork ? BusyDelay : IdleDelay, stoppingToken)) break;
            }
        }

        private async Task<bool> ProcessBatchAsync(CancellationToken ct)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var failed = _failedIds.ToList();

            // No fingerprint yet, or made by an older model
            var batch = await db.FypProjects
                .Where(p => (p.EmbeddingJson == null || p.EmbeddingModel != SimilarityRules.EmbeddingModelName)
                            && !failed.Contains(p.Id))
                .OrderBy(p => p.Id)
                .Take(BatchSize)
                .ToListAsync(ct);

            if (batch.Count == 0)
            {
                return false;
            }

            int done = 0;

            foreach (var project in batch)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    var fingerprint = await _scorer.CreateFingerprintAsync(project.Title, project.Description);
                    project.EmbeddingJson = FingerprintSerializer.Serialize(fingerprint);
                    project.EmbeddingModel = SimilarityRules.EmbeddingModelName;
                    done++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _failedIds.Add(project.Id);
                    _logger.LogWarning(ex, "Could not create a fingerprint for project {Id}", project.Id);
                }
            }

            if (done > 0)
            {
                await db.SaveChangesAsync(ct);
                _logger.LogInformation("Embedding worker created {Count} fingerprint(s)", done);
            }

            return true;
        }

        // Waits without throwing when the app is shutting down. Returns false if shutdown was requested.
        private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
        {
            try
            {
                await Task.Delay(delay, ct);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
    }
}