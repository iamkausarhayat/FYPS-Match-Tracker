namespace FypTracker.Models
{
    // The data one project card needs (used on both the browse page and the home page)
    public class BrowseItem
    {
        public int Id { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string University { get; set; } = string.Empty;       // short name, e.g. "UMT"
        public string UniversityName { get; set; } = string.Empty;   // full name
        public int Year { get; set; }
        public string? Area { get; set; }
        public string Supervisor { get; set; } = string.Empty;
        public string? Authors { get; set; }
        public string? SourceUrl { get; set; }
        public bool IsAward { get; set; }
        public string? AwardText { get; set; }
        public bool IsTitleOnly { get; set; }

        public bool HasSourceUrl => !string.IsNullOrWhiteSpace(SourceUrl);

        // Short excerpt shown on the card (previously 220 characters)
        public string Snippet => Description.Length <= 220 ? Description : Description.Substring(0, 220).TrimEnd() + "...";
        public bool HasMore => Description.Length > 220;
    }

    // One option in the filter box: its name and the number of projects
    public record BrowseFacet(string Name, int Count);

    public class BrowseViewModel
    {
        public const int PageSize = 12;

        // Filters the student applied
        public string? Query { get; set; }
        public string? University { get; set; }
        public int? Year { get; set; }
        public string? Area { get; set; }
        public bool AwardsOnly { get; set; }
        public int Page { get; set; } = 1;

        // Result
        public List<BrowseItem> Items { get; set; } = new();
        public int Total { get; set; }
        public int TotalPages { get; set; } = 1;

        // Options for the filter boxes
        public List<BrowseFacet> Universities { get; set; } = new();
        public List<int> Years { get; set; } = new();
        public List<BrowseFacet> Areas { get; set; } = new();

        public string? Error { get; set; }

        public bool HasFilter =>
            !string.IsNullOrWhiteSpace(Query) || !string.IsNullOrWhiteSpace(University) ||
            Year.HasValue || !string.IsNullOrWhiteSpace(Area) || AwardsOnly;
    }
}