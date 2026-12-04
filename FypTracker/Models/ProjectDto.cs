namespace FypTracker.Models
{
    // The small data object the API sends to the browser.
    public class ProjectDto
    {
        public int Id { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Department { get; set; } = string.Empty;
        public string SupervisorName { get; set; } = string.Empty;
        public int Year { get; set; }
        public string University { get; set; } = string.Empty;
        public string? SourceUrl { get; set; }
        public bool IsTitleOnly { get; set; }
    }
}