using FypTracker.Models;

namespace FypTracker.Services
{
    // The "promise": any class with these methods can supply project data.
    // Before: DummyProjectService (memory). Now: DbProjectService (database).
    public interface IProjectService
    {
        Task<List<FypProject>> GetAllAsync();
        Task<int> CountAsync();                       // count only; does not load the full data
        Task<List<string>> GetUniversityNamesAsync(); // for the admin form dropdown (short name)
        Task<bool> TitleExistsAsync(string title, string university, int ignoreId); // is there a project with this title in this university?
        Task<FypProject?> GetByIdAsync(int id);
        Task<bool> AddAsync(FypProject project);      // false = department not found
        Task<bool> UpdateAsync(FypProject project);   // false = project not found
        Task<bool> DeleteAsync(int id);               // false = project not found
    }
}