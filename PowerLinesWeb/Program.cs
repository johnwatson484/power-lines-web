using PowerLinesWeb.Configuration;
using Microsoft.EntityFrameworkCore;
using PowerLinesWeb.Accuracy;
using PowerLinesWeb.Analysis;
using PowerLinesWeb.Analysis.Ratings;
using PowerLinesWeb.Data;
using PowerLinesWeb.Fixtures;
using PowerLinesWeb.Messaging;

LocalEnvironment.Load();

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOptions<MessageOptions>().BindConfiguration("Message")
    .Validate(x => x.MaxProcessingAttempts > 0, "MaxProcessingAttempts must be positive.")
    .Validate(x => x.RetryDelaySeconds is > 0 and <= 86400, "RetryDelaySeconds must be between 1 and 86400.")
    .ValidateOnStart();
builder.Services.Configure<ThresholdOptions>(builder.Configuration.GetSection(key: "Threshold"));
builder.Services.Configure<ModelOptions>(builder.Configuration.GetSection(key: "Model"));
builder.Services.Configure<FeedOptions>(builder.Configuration.GetSection("Feed"));
builder.Services.Configure<BettingOptions>(builder.Configuration.GetSection(key: "Betting"));

builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("PowerLinesWeb"), options =>
        options.EnableRetryOnFailure(5, TimeSpan.FromSeconds(5), null)));

builder.Services.AddMemoryCache(options => options.SizeLimit = 256);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<IngestionService>();
builder.Services.AddScoped<PowerLinesWeb.Forecasts.FixtureProjectionJob>();
builder.Services.AddScoped<IFixtureService, FixtureService>();
builder.Services.AddScoped<IAccuracyService, AccuracyService>();
builder.Services.AddScoped<IRatingsProvider, RatingsProvider>();
builder.Services.AddScoped<ICalibrationProvider, CalibrationProvider>();
builder.Services.AddScoped<IAnalysisService, AnalysisService>();

if (builder.Configuration.GetValue("Workers:Enabled", true))
{
    builder.Services.AddHostedService<MessageService>();
    builder.Services.AddHostedService<FixtureAnalysisBackgroundService>();
}
// Historical experiments run only through the fixed-manifest evaluator. Legacy workers overwrite
// historical projections and cannot publish reproducible completed runs.

builder.Services.AddControllersWithViews();

builder.Services.AddHsts(options =>
{
    options.Preload = true;
    options.IncludeSubDomains = true;
    options.MaxAge = TimeSpan.FromDays(360);
});

var app = builder.Build();

if (builder.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.Use(async (context, next) =>
{
    context.Response.Headers.Append("Content-Security-Policy", string.Join(" ",
        "font-src 'self' fonts.gstatic.com *.cloudflare.com *.fontawesome.com;",
        "img-src 'self' *.google.com https://www.googletagmanager.com;",
        "script-src 'self' 'unsafe-inline' code.jquery.com cdnjs.cloudflare.com *.bootstrapcdn.com *.fontawesome.com *.googletagmanager.com *.google.com;",
        "style-src 'self' 'unsafe-inline' fonts.googleapis.com *.bootstrapcdn.com cdnjs.cloudflare.com code.jquery.com;",
        "connect-src 'self' *.fontawesome.com https://*.google-analytics.com https://stackpath.bootstrapcdn.com;",
        "frame-ancestors 'self';",
        "form-action 'self';"
    ));
    context.Response.Headers.Append("X-Content-Type-Options", "nosniff");
    context.Response.Headers.Append("X-Frame-Options", "DENY");
    context.Response.Headers.Append("X-XSS-Protection", "1; mode=block");
    context.Response.Headers.Append("Cache-Control", "no-cache");
    context.Response.Headers.Append("Cross-Origin-Opener-Policy", "same-origin");
    context.Response.Headers.Append("Cross-Origin-Resource-Policy", "same-site");
    context.Response.Headers.Append("Referrer-Policy", "no-referrer");
    context.Response.Headers.Append("Strict-Transport-Security", "max-age=31536000; includeSubDomains; preload");
    context.Response.Headers.Append("Permissions-Policy", "camera=(), geolocation=(), magnetometer=(), microphone=(), payment=(), usb=()");
    await next();
});

app.UseHttpsRedirection();
app.MapControllers();
app.UseStaticFiles();

await ApplyMigrations(app.Services);

await app.RunAsync();

static async Task ApplyMigrations(IServiceProvider serviceProvider)
{
    using var scope = serviceProvider.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    try
    {
        Console.WriteLine("Applying database migrations...");
        await db.Database.MigrateAsync();
        Console.WriteLine("Database migrations complete.");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Database migration failed: {ex}");
        throw;
    }
}
