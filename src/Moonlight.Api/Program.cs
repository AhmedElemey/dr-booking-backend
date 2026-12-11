using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;

using Moonlight.Api.Common;
using Moonlight.Api.Console;
using Moonlight.Api.Console.Auth;
using Moonlight.Api.Infrastructure;
using Moonlight.Api.Infrastructure.Storage;

var builder = WebApplication.CreateBuilder(args);
if (builder.Configuration.GetValue("Demo:SeedSyntheticData", false))
{
    if (!builder.Environment.IsStaging())
    {
        throw new InvalidOperationException("Hosted synthetic demo mode requires Staging.");
    }

    var otp = builder.Configuration["Auth:FixedOtp"];
    if (otp is not { Length: 6 } || !otp.All(char.IsAsciiDigit) || otp == "123456")
    {
        throw new InvalidOperationException("Hosted demo requires a private six-digit test OTP, not the public development default.");
    }

    if (!string.IsNullOrEmpty(builder.Configuration["Fcm:ServiceAccountJson"]) ||
        !string.IsNullOrEmpty(builder.Configuration["Console:ApiKey"]) ||
        !string.Equals(builder.Configuration["Payments:Provider"] ?? "Mock", "Mock", StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(builder.Configuration["WhatsApp:Provider"] ?? "Mock", "Mock", StringComparison.OrdinalIgnoreCase))
    {
        throw new InvalidOperationException("Hosted demo must not have live provider credentials or console provisioning enabled.");
    }

    // Demo website requests may share a server-side proxy bucket. Phone limits stay unchanged.
    if (builder.Configuration.GetValue("RateLimits:OtpPerIpPerHour", 20) < 60)
    {
        builder.Configuration["RateLimits:OtpPerIpPerHour"] = "60";
    }
    builder.Configuration["Jobs:Enabled"] = "false";
    builder.Configuration["Reminders:Enabled"] = "false";
    builder.Configuration["Sms:NotificationsEnabled"] = "false";
    builder.Configuration["Payments:AllowMock"] = "false";
    builder.Configuration["WhatsApp:AllowMock"] = "false";
}
builder.AddMoonlight();

// One counter per host: /health reads it and the error-counting middleware writes to it.
builder.Services.AddSingleton<RequestErrors>();
builder.Services.AddSingleton<OtpSendBudget>();

var app = builder.Build();

// Resolve the patient-file and doctor-photo storages now so incomplete S3 settings stop the host at startup instead of
// failing the first upload or the first photo request.
_ = app.Services.GetRequiredService<IRecordFileStorage>();
_ = app.Services.GetRequiredService<IPhotoStorage>();

app.WarnIfForwardingUntrusted();

app.UseForwardedHeaders();
// The counter sits outside the exception handler so it sees the status the handler finally writes: a booking that loses
// the slot race is a 409 SLOT_TAKEN, not a server error, and must not reach the counter. Inside the handler the counter
// would catch the exception first and count every business 4xx as an error.
app.UseRequestErrorCounting();
app.UseExceptionHandler();
app.UseStatusCodePages(context => Problems.WriteAsync(context.HttpContext, ErrorCodes.FromStatus(context.HttpContext.Response.StatusCode)));

// The schema is brought up to date here when Database:MigrateOnStartup is on, before anything reads a table. The
// switch is independent of the environment and of demo seeding: a deployed instance can migrate without synthetic
// data. Off by default, so a local run and the tests keep the database they were handed. Instances that start together
// queue on an advisory lock inside the runner, and the ones that lose the race find nothing left to apply.
if (builder.Configuration.GetValue(StartupMigration.FlagKey, false))
{
    using var migrationScope = app.Services.CreateScope();
    await StartupMigration.RunAsync(
        migrationScope.ServiceProvider.GetRequiredService<MoonlightDbContext>(),
        app.Logger);
}

var clinicName = app.Services.GetRequiredService<ClinicConfig>().Name.En;
if (app.Environment.IsDevelopment() || builder.Configuration.GetValue("Demo:SeedSyntheticData", false))
{
    if (!app.Environment.IsDevelopment() && !app.Environment.IsStaging())
    {
        throw new InvalidOperationException("Synthetic demo seeding is restricted to Development or Staging.");
    }

    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
    await db.Database.MigrateAsync();
    var superAdminEmail = builder.Configuration["SuperAdmin:Email"];
    var superAdminPassword = builder.Configuration["SuperAdmin:Password"];
    await DevSeeder.SeedAsync(
        db,
        scope.ServiceProvider.GetRequiredService<ClinicConfig>(),
        scope.ServiceProvider.GetRequiredService<TimeProvider>(),
        app.Logger,
        default,
        app.Configuration.GetValue<bool>("Seed:SecondClinic"),
        string.IsNullOrWhiteSpace(superAdminEmail) || string.IsNullOrWhiteSpace(superAdminPassword)
            ? null
            : new SuperAdminSeed(superAdminEmail, superAdminPassword));
}

// The console's first account is checked in every environment, not only where demo data is seeded: a production
// console with no account has no door at all. It only fills an account that has no password yet.
try
{
    using var consoleScope = app.Services.CreateScope();
    await ConsoleBootstrap.EnsureAsync(
        consoleScope.ServiceProvider.GetRequiredService<MoonlightDbContext>(),
        app.Configuration,
        consoleScope.ServiceProvider.GetRequiredService<TimeProvider>(),
        app.Logger);
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "The console's first account could not be checked; the console may have no account that can sign in.");
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(options => options.SwaggerEndpoint("/swagger/v1/swagger.json", $"{clinicName} API v1"));
}

var storage = app.Services.GetRequiredService<IOptions<StorageOptions>>().Value;
var uploadsRoot = LocalDiskPhotoStorage.Root(storage, app.Environment);
Directory.CreateDirectory(uploadsRoot);
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(uploadsRoot),
    RequestPath = storage.RequestPath,
});

app.UseCors();
if (builder.Configuration.GetValue("Demo:SeedSyntheticData", false))
{
    app.Use(async (context, next) =>
    {
        context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow, noarchive";
        if (context.Request.HasFormContentType)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { code = "DEMO_UPLOADS_DISABLED" });
            return;
        }

        await next(context);
    });
}
app.UseOtpPhoneCapture();
app.UseOtpHourWindow();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

// The console is served only where both of its keys are real keys. Half a configuration is no configuration: the routes
// do not exist, and the reason is said out loud once at startup instead of being left to a 404.
var consoleOptions = app.Services.GetRequiredService<IOptions<ConsoleOptions>>().Value;
if (consoleOptions.IsConfigured)
{
    app.MapConsoleApi();
}
else
{
    app.Logger.LogWarning(
        "The console is not served: Console:Jwt:Key and Console:SecretKey must both be set, each at least {Length} characters (Console__Jwt__Key, Console__SecretKey). The platform admin routes stay closed until they are.",
        ConsoleOptions.MinimumKeyLength);
}
app.MapHealthEndpoint();
app.MapGet($"{storage.RequestPath.TrimEnd('/')}/{{folder}}/{{file}}", async (string folder, string file, IPhotoStorage photos, HttpContext http, CancellationToken ct) =>
{
    // Only /uploads/doctors/<name> and /uploads/clinics/<name> are served; a private folder, a path or an encoded
    // traversal is a 404 before storage.
    if (!PhotoRequest.TryResolve(folder, file, out var fileName))
    {
        return Results.NotFound();
    }

    var stream = await photos.OpenAsync(folder, fileName, ct);
    if (stream is null)
    {
        return Results.NotFound();
    }

    // A doctor photo never changes under the same name: the upload writes a new file name and the row is updated.
    http.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
    http.Response.Headers.XContentTypeOptions = "nosniff";
    var contentType = Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".webp" => "image/webp",
        _ => "image/jpeg",
    };
    return Results.File(stream, contentType);
}).AllowAnonymous().ExcludeFromDescription();
app.MapControllers();

app.Run();

public partial class Program;
