using System.Diagnostics;

namespace FypTracker.Services
{
    // Loads all project fingerprints into memory right after the app starts, in the background.
    // With an online database this download takes minutes, so a student should never have to wait for it.
    public class ProjectCacheWarmer : BackgroundService
    {
        private readonly IServiceScopeFactory _scopes;
        private readonly ILogger<ProjectCacheWarmer> _logger;

        public ProjectCacheWarmer(IServiceScopeFactory scopes, ILogger<ProjectCacheWarmer> logger)
        {
            _scopes = scopes;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);   // let the app finish starting

                using var scope = _scopes.CreateScope();
                var engine = scope.ServiceProvider.GetRequiredService<SimilarityEngine>();

                var timer = Stopwatch.StartNew();
                _logger.LogInformation("Loading the project list into memory (this can take a few minutes with an online database)...");
                await engine.WarmUpAsync();
                _logger.LogInformation("Project list is ready after {Seconds} seconds", timer.Elapsed.TotalSeconds.ToString("F0"));
            }
            catch (OperationCanceledException)
            {
                // the app is shutting down
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not load the project list at startup; the first check will load it instead");
            }
        }
    }
}