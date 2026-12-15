using FypTracker.Data;   // Allows using classes from other namespaces and packages (using directive)
using FypTracker.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args); // Creates the app "builder". Settings (appsettings, secrets) are loaded here

// Add services to the container.
builder.Services.AddControllersWithViews();     // MVC essentials: controllers, views and routing tools
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("DefaultConnection"))); // Configure the database connection; the address comes from DefaultConnection
builder.Services.AddScoped<IProjectService, DbProjectService>();   // When something asks for IProjectService, provide DbProjectService
builder.Services.AddSingleton<IEmbedder, LocalEmbedderService>();  // AI model helper: a single instance for the whole app
builder.Services.AddSingleton<MeaningScorer>();    // Meaning scorer: a single instance
builder.Services.AddSingleton<OcrService>();       // Scanned-PDF reader (OCR): a single instance
builder.Services.AddScoped<SimilarityEngine>(); // Runs the full comparison: a new instance per request
builder.Services.AddScoped<BrowseService>();    // Top FYPs for the browse and home pages: a new instance per request

// Live search: public search API of the universities (DSpace). Settings come from the "LiveSearch" section; defaults are used if it is missing.
builder.Services.Configure<LiveSearchOptions>(builder.Configuration.GetSection("LiveSearch"));
builder.Services.AddMemoryCache();                  // Caches a search result for a few hours
builder.Services.AddHttpClient<DSpaceClient>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(8);       // Wait at most 8 seconds for a single request
    client.DefaultRequestHeaders.UserAgent.ParseAdd("FypTracker/1.0 (student project)");   // Lets sites know who is calling
    client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
});
builder.Services.AddScoped<LiveSearchService>();    // New instance per request

// Suggestion box: template (offline) + optional AI. 10-second timeout, after which the template is used.
builder.Services.AddHttpClient<ISuggestionService, SuggestionService>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
});

// Login: a cookie that holds the user's name and role
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/Account/AdminLogin";          // Users who are not logged in are redirected here
        options.AccessDeniedPath = "/Account/AccessDenied"; // Users with the wrong role are redirected here
        options.Cookie.Name = "FypTracker.Auth";
        options.Cookie.HttpOnly = true;                     // JavaScript cannot read the cookie
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
    });

var app = builder.Build(); // Everything has been registered so far; now the app is actually built

// Command for your own PC:  dotnet run -- export-seed
// Writes every project in your local database to SeedData/fyp-projects.json (commit that file to GitHub).
if (args.Contains("export-seed"))
{
    using var exportScope = app.Services.CreateScope();
    var exportDb = exportScope.ServiceProvider.GetRequiredService<AppDbContext>();
    await DbSeeder.ExportAsync(exportDb, app.Environment.ContentRootPath);
    return;
}

// On every start: create/update the database tables, then import the projects from SeedData/fyp-projects.json.
// Projects that already exist are skipped, so it is safe to run many times. This is why a fresh clone from GitHub
// (or a new empty database) shows all the FYPs on the Home and Browse pages.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var startupLogger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        await db.Database.MigrateAsync();
        await DbSeeder.ImportAsync(db, app.Environment.ContentRootPath, startupLogger);
    }
    catch (Exception ex)
    {
        // The site still starts; the error is written to the console so you can see what went wrong
        startupLogger.LogError(ex, "Database migration or seed import failed");
    }
}

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/Home/Status", "?code={0}"); // Redirect status codes such as 404/403 to our custom /Home/Status page

app.UseHttpsRedirection(); // Redirect http:// to https://
app.UseRouting();  // Inspect the URL and decide which controller handles it

app.UseAuthentication();   // First: "Who are you?" (read the cookie)
app.UseAuthorization();    // Then: "Are you allowed?" (check the role)

app.MapStaticAssets();  // Serve CSS, JS and images from wwwroot

app.MapControllerRoute( // URL pattern (example below)
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}")
    .WithStaticAssets();

app.Run(); // Start listening: let requests come in