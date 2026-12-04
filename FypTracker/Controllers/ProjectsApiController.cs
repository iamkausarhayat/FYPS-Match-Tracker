using FypTracker.Models;
using FypTracker.Services;
using Microsoft.AspNetCore.Mvc;

namespace FypTracker.Controllers
{
    // JSON API used by the "view details" pop-up on the result page.
    [ApiController]
    [Route("api/projects")]
    public class ProjectsApiController(IProjectService projects) : ControllerBase
    {
        // GET /api/projects/3
        [HttpGet("{id:int}")]
        public async Task<ActionResult<ProjectDto>> GetById(int id)
        {
            try
            {
                var p = await projects.GetByIdAsync(id);

                if (p == null)
                {
                    return NotFound(new { message = $"No project found with id {id}." });
                }

                return Ok(new ProjectDto
                {
                    Id = p.Id,
                    Title = p.Title,
                    Description = p.Description,
                    Department = p.Department,
                    SupervisorName = p.SupervisorName,
                    Year = p.Year,
                    University = p.University,
                    SourceUrl = p.SourceUrl,
                    IsTitleOnly = p.IsTitleOnly
                });
            }
            catch (Exception)
            {
                return StatusCode(503, new { message = "The service is temporarily unavailable. Please try again later." });
            }
        }
    }
}