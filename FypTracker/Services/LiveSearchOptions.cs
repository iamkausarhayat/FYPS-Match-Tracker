namespace FypTracker.Services;

// Live search settings. These are defaults: used even when appsettings.json has no "LiveSearch" section.
public class LiveSearchOptions
{
    public bool Enabled { get; set; } = true;               // false = compare only with projects already saved in the database
    public int MaxQueries { get; set; } = 4;                // keyword searches per university (more = better coverage, more requests)
    public int ResultsPerQuery { get; set; } = 20;          // results requested per search
    public int FetchTimeoutSeconds { get; set; } = 10;      // total wait for all universities
    public int MaxNewProjectsPerCheck { get; set; } = 12;   // new fingerprints per check (the AI model is slow)
    public int EmbedBudgetSeconds { get; set; } = 20;       // time limit for making new fingerprints
    public int CacheHours { get; set; } = 6;                // the same search is not repeated for this many hours
}