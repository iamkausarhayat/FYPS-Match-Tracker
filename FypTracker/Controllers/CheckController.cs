using System.Security.Claims;
using FypTracker.Models;
using FypTracker.Services;
using Microsoft.AspNetCore.Mvc;

namespace FypTracker.Controllers
{
    // Guests can use this too, so there is no [Authorize].
    public class CheckController : Controller
    {
        private static readonly HashSet<string> AllowedExtensions =
            new(StringComparer.OrdinalIgnoreCase) { ".pdf", ".docx", ".txt" };

        private const long MaxFileBytes = 5 * 1024 * 1024;   // 5 MB

        private readonly SimilarityEngine _engine;
        private readonly ILogger<CheckController> _logger;
        private readonly OcrService _ocr;
        private readonly ISuggestionService _suggestions;
        private readonly LiveSearchService _live;

        public CheckController(SimilarityEngine engine, ILogger<CheckController> logger, OcrService ocr, ISuggestionService suggestions, LiveSearchService live)
        {
            _live = live;
            _suggestions = suggestions;
            _engine = engine;
            _logger = logger;
            _ocr = ocr;
        }

        // GET: /Check/Upload
        [HttpGet]
        public IActionResult Upload()
        {
            return View();
        }

        // POST: /Check/ExtractText
        // The page's JavaScript posts the file here as soon as it is chosen. We extract the text and return the title/description.
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ExtractText(IFormFile? document)
        {
            var fileError = ValidateFile(document);
            if (fileError != null)
            {
                return Json(new { ok = false, message = fileError });
            }

            try
            {
                var result = await DocumentTextExtractor.ExtractAsync(
                    document!, _ocr, "Please type the title and description yourself.");

                return result.Ok
                    ? Json(new { ok = true, title = result.Title, description = result.Description, note = result.Message })
                    : Json(new { ok = false, message = result.Message });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read uploaded file {FileName}", document?.FileName);
                return Json(new
                {
                    ok = false,
                    message = "This file could not be read. It may be damaged or password protected. Please type the description yourself."
                });
            }
        }

        // POST: /Check/Upload -> Analyze button
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Upload(CheckIdeaViewModel model)
        {
            // The file is optional. Validate it only if the student provided one
            // (never trust the browser: the file is validated again on the server)
            if (model.Document != null)
            {
                var fileError = ValidateFile(model.Document);
                if (fileError != null)
                {
                    ModelState.AddModelError(nameof(model.Document), fileError);
                }
            }

            if (!ModelState.IsValid)
            {
                return View(model);
            }

            try
            {
                // With no file, the name stays empty (the result page then hides the "File:" line)
                var fileName = model.Document != null ? Path.GetFileName(model.Document.FileName) : string.Empty;
                var title = model.Title.Trim();
                var description = model.Description.Trim();

                // 0. Live search: fetches new candidates from the universities and stores them in the database.
                //    The check continues even if this fails.
                var timer = System.Diagnostics.Stopwatch.StartNew();   // TEMP: timing, remove later

                var live = await _live.TopUpAsync(title, description);
                var tLive = timer.ElapsedMilliseconds;

                // Live search added new projects: make this check include them
                if (live.NewProjects > 0)
                {
                    SimilarityEngine.MarkStale();
                }

                // 1. Compare against the saved FYPs of all universities
                var result = await _engine.CheckAsync(title, description, (model.SupervisorName ?? string.Empty).Trim(), fileName);
                var tCheck = timer.ElapsedMilliseconds;

                // 2. Friendly suggestion (AI if switched on, otherwise our own template)
                result.Suggestion = await _suggestions.CreateAsync(title, description, result);
                var tSuggest = timer.ElapsedMilliseconds;

                var id = await _engine.SaveAsync(result, description, GetCurrentUserId());

                _logger.LogWarning("TIMING live={Live}ms compare={Compare}ms suggestion={Suggest}ms save={Save}ms total={Total}ms",
                    tLive, tCheck - tLive, tSuggest - tCheck, timer.ElapsedMilliseconds - tSuggest, timer.ElapsedMilliseconds);

                // Message for the next page only (shown once, after the redirect)
                if (live.Note != null)
                {
                    TempData["LiveNote"] = live.Note;
                }

                return RedirectToAction(nameof(Result), new { id });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Similarity check failed");
                ModelState.AddModelError(string.Empty, "Something went wrong while analyzing your idea. Please try again.");
                return View(model);
            }
        }

        // GET: /Check/Result/5
        [HttpGet]
        public async Task<IActionResult> Result(int id)
        {
            var loaded = await _engine.LoadAsync(id);
            if (loaded == null)
            {
                return NotFound();
            }

            var (result, ownerId) = loaded.Value;

            // Old checks (before suggestions existed) have no saved suggestion: make the template one
            result.Suggestion ??= _suggestions.CreateTemplate(result);

            // A logged-in student's result can be viewed only by that student (or an Admin).
            // A guest's check belongs to no user, so it opens from the link.
            if (ownerId != null)
            {
                var isOwner = GetCurrentUserId() == ownerId;
                var isAdmin = User.IsInRole("Admin");

                if (!isOwner && !isAdmin)
                {
                    return NotFound();
                }
            }

            return View(result);
        }

        // ---------- helpers ----------

        private static string? ValidateFile(IFormFile? file)
        {
            if (file == null)
            {
                return "Please upload your proposal file.";
            }

            if (!AllowedExtensions.Contains(Path.GetExtension(file.FileName)))
            {
                return "Only PDF, Word (.docx) or text (.txt) files are allowed.";
            }

            if (file.Length == 0)
            {
                return "The file is empty.";
            }

            if (file.Length > MaxFileBytes)
            {
                return "The file is too big. Maximum size is 5 MB.";
            }

            return null;
        }

        private int? GetCurrentUserId()
        {
            var value = User.FindFirstValue(ClaimTypes.NameIdentifier);
            return int.TryParse(value, out var id) ? id : null;
        }
    }
}