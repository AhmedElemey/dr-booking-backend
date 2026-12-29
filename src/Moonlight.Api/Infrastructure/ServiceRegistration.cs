using System.Reflection;
using System.Text.Json.Serialization;

using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.OpenApi.Models;

using Moonlight.Api.Common;
using Moonlight.Api.Console;
using Moonlight.Api.Console.Auth;
using Moonlight.Api.Console.Features.Admins;
using Moonlight.Api.Console.Features.Audit;
using Moonlight.Api.Console.Features.Offers;
using Moonlight.Api.Console.Features.Promotions;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Admin;
using Moonlight.Api.Features.Appointments;
using Moonlight.Api.Features.Auth;
using Moonlight.Api.Features.Calendar;
using Moonlight.Api.Features.Catalog;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Family;
using Moonlight.Api.Features.Favorites;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Holidays;
using Moonlight.Api.Features.Insurance;
using Moonlight.Api.Features.Notifications;
using Moonlight.Api.Features.Payments;
using Moonlight.Api.Features.Places;
using Moonlight.Api.Features.Promotions;
using Moonlight.Api.Features.Recall;
using Moonlight.Api.Features.Records;
using Moonlight.Api.Features.Reports;
using Moonlight.Api.Features.Reviews;
using Moonlight.Api.Features.Templates;
using Moonlight.Api.Features.Video;
using Moonlight.Api.Features.WaitingList;
using Moonlight.Api.Infrastructure.Auth;
using Moonlight.Api.Infrastructure.Fcm;
using Moonlight.Api.Infrastructure.Payments;
using Moonlight.Api.Infrastructure.Sms;
using Moonlight.Api.Infrastructure.Storage;
using Moonlight.Api.Infrastructure.Video;
using Moonlight.Api.Infrastructure.WhatsApp;

using Swashbuckle.AspNetCore.SwaggerGen;

namespace Moonlight.Api.Infrastructure;

public static class ServiceRegistration
{
    public static void AddMoonlight(this WebApplicationBuilder builder)
    {
        var configuration = builder.Configuration;
        var services = builder.Services;
        var environment = builder.Environment;
        services.AddTrustedForwarding(configuration);

        var connectionString = configuration.GetConnectionString("Default")
            ?? throw new InvalidOperationException("ConnectionStrings:Default is not configured.");

        // Clinic identity and default feature switches (fail fast when the file is missing or invalid).
        ClinicConfig clinic;
        try
        {
            clinic = ClinicConfigLoader.LoadFile(ClinicConfigLoader.Locate(configuration["ClinicConfig:Path"], environment.ContentRootPath));
        }
        catch (ClinicConfigException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }

        // The hosted test deployment is the one place the "register your clinic" form is open: it runs in Staging, and it is
        // where the owner tries the form. The shipped clinic.config.json keeps the switch off, so production is unchanged
        // (Ahmed, Dec 28, 2026).
        if (environment.IsStaging())
        {
            var features = clinic.Features.ToDictionary(pair => pair.Key, pair => pair.Value);
            features[FeatureKeys.ClinicSignup] = true;
            clinic = clinic with { Features = features };
        }

        if (configuration.GetValue("Demo:SeedSyntheticData", false))
        {
            // Hosted tests never expose records, uploads, payments or outbound messaging.
            var features = clinic.Features.ToDictionary(pair => pair.Key, pair => pair.Value);
            foreach (var key in new[] { "patientRecords", "onlinePayments", "pushReminders", "smsNotifications", "whatsappReminders", "recallCampaigns", "videoConsultation" })
            {
                features[key] = false;
            }

            clinic = clinic with { Features = features };
        }

        services.AddSingleton(clinic);
        services.AddSingleton<ClinicFeatureOverrides>();
        services.AddHostedService<ClinicFeatureOverridesRefresher>();
        services.AddSingleton<FeatureService>();

        // Options
        services.Configure<BookingOptions>(configuration.GetSection(BookingOptions.Section));
        services.Configure<JwtOptions>(configuration.GetSection(JwtOptions.Section));
        services.Configure<RateLimitOptions>(configuration.GetSection(RateLimitOptions.Section));
        services.Configure<SmsOptions>(configuration.GetSection(SmsOptions.Section));
        services.Configure<FcmOptions>(configuration.GetSection(FcmOptions.Section));
        services.Configure<NotificationsOptions>(configuration.GetSection(NotificationsOptions.Section));
        services.Configure<StorageOptions>(configuration.GetSection(StorageOptions.Section));
        services.Configure<RemindersOptions>(configuration.GetSection(RemindersOptions.Section));
        services.Configure<PaymentsOptions>(configuration.GetSection(PaymentsOptions.Section));
        services.Configure<WhatsAppOptions>(configuration.GetSection(WhatsAppOptions.Section));
        services.Configure<VideoOptions>(configuration.GetSection(VideoOptions.Section));
        services.Configure<BackgroundJobsOptions>(configuration.GetSection(BackgroundJobsOptions.Section));
        services.Configure<ConsoleOptions>(configuration.GetSection(ConsoleOptions.Section));
        services.Configure<CalendarOptions>(configuration.GetSection(CalendarOptions.Section));

        // The console's key is read from Console:Jwt:Key (Console__Jwt__Key), the name the README documents, so the route
        // gate, the token validation and the signing key are one setting. The flat Console:JwtKey is still accepted.
        services.PostConfigure<ConsoleOptions>(options =>
        {
            var key = configuration["Console:Jwt:Key"] ?? configuration["Console:JwtKey"];
            if (!string.IsNullOrWhiteSpace(key))
            {
                options.JwtKey = key;
            }
        });

        var jwt = configuration.GetSection(JwtOptions.Section).Get<JwtOptions>() ?? new JwtOptions();
        if (jwt.Key.Length < 32)
        {
            throw new InvalidOperationException("Jwt:Key must be set (Jwt__Key) and at least 32 characters long.");
        }

        if (!environment.IsDevelopment() &&
            (jwt.Key.Contains("development-only", StringComparison.OrdinalIgnoreCase) ||
             jwt.Key.Contains("change-me", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Jwt:Key must not use a development signing key outside Development.");
        }

        // The auth switches are read through IOptions<AuthOptions> as well as from configuration directly.
        services.Configure<AuthOptions>(configuration.GetSection(AuthOptions.Section));

        // The fixed OTP is a development convenience. Gate it on the hosting environment, not just on a flag.
        var fixedOtp = configuration[$"{AuthOptions.Section}:{nameof(AuthOptions.FixedOtp)}"];
        if (environment.IsProduction() && !string.IsNullOrEmpty(fixedOtp))
        {
            throw new InvalidOperationException("Auth:FixedOtp must not be set in Production.");
        }

        if (!environment.IsProduction() && !string.IsNullOrEmpty(fixedOtp))
        {
            services.AddSingleton(new FixedOtpBypass(fixedOtp));
        }

        // The dev OTP reveal hands the login code back in the response, so it is only ever for a test phone. Refuse to
        // start with it on in Production rather than trusting whoever deploys to remember the flag.
        if (environment.IsProduction() &&
            configuration.GetValue($"{AuthOptions.Section}:{nameof(AuthOptions.ShowOtpInResponse)}", false))
        {
            throw new InvalidOperationException("Auth:ShowOtpInResponse must not be enabled in Production.");
        }

        // Persistence
        services.AddDbContext<MoonlightDbContext>(options => options.UseNpgsql(connectionString).UseSnakeCaseNamingConvention());
        // The clinic every query filter answers for (staff and doctor requests set it; jobs and the console say CrossClinic).
        services.AddScoped<ClinicScope>();
        services.AddHealthChecks().AddNpgSql(connectionString, name: "database");

        // Cross-cutting
        services.AddHttpContextAccessor();
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<CurrentUser>();
        services.AddScoped<Language>();
        services.AddSingleton<TokenService>();
        services.AddProblemDetails();
        services.AddExceptionHandler<ApiExceptionHandler>();
        services.AddMoonlightRateLimiting();

        // Integrations (SMS and push are interfaces; only the stubs / FCM exist until M6)
        var smsProvider = configuration[$"{SmsOptions.Section}:{nameof(SmsOptions.Provider)}"] ?? "Log";
        if (!smsProvider.Equals("Log", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Sms:Provider '{smsProvider}' is not supported yet; use 'Log'.");
        }

        services.AddSingleton<ISmsSender, LoggingSmsSender>();
        var fcmJson = configuration[$"{FcmOptions.Section}:{nameof(FcmOptions.ServiceAccountJson)}"];
        if (string.IsNullOrWhiteSpace(fcmJson))
        {
            services.AddSingleton<IPushSender, LoggingPushSender>();
        }
        else
        {
            services.AddSingleton<IPushSender>(sp => new FcmPushSender(fcmJson, sp.GetRequiredService<ILogger<FcmPushSender>>()));
        }

        // The doctor's Google Calendar: the key that keeps refresh tokens unreadable, and one HTTP client for Google.
        // A test swaps the interface for a fake; nothing here calls Google until a code is exchanged.
        services.AddSingleton<CalendarSecretProtector>();
        services.AddScoped<DoctorCalendarService>();
        services.AddScoped<DoctorCalendarQueue>();
        services.AddHttpClient<IGoogleCalendarClient, GoogleCalendarClient>(client => client.Timeout = TimeSpan.FromSeconds(20));
        // Registered twice on purpose: the hosted service starts the timer, and the concrete type is what a test (or a
        // manual run) resolves to call RunOnceAsync directly.
        services.AddSingleton<DoctorCalendarPusher>();
        services.AddHostedService(sp => sp.GetRequiredService<DoctorCalendarPusher>());
        services.AddSingleton<DoctorCalendarReconciler>();
        services.AddHostedService(sp => sp.GetRequiredService<DoctorCalendarReconciler>());

        AddPhase2Providers(services, configuration, environment);

        services.AddSingleton<IPhotoStorage>(sp =>
            S3PhotoStorage.TryCreate(sp.GetRequiredService<IOptions<StorageOptions>>().Value)
            ?? ActivatorUtilities.CreateInstance<LocalDiskPhotoStorage>(sp));
        // The syndicate cards live in a folder of the patient-files bucket: the same private bucket, one folder deeper,
        // so no second bucket and no second key (Ahmed, Dec 21, 2026).
        services.AddSingleton<Moonlight.Api.Infrastructure.Storage.IVerificationCardStorage>(sp =>
            new Moonlight.Api.Infrastructure.Storage.FolderVerificationCardStorage(
                sp.GetRequiredService<IRecordFileStorage>(),
                sp.GetRequiredService<IOptions<StorageOptions>>().Value.VerificationFolder));
        services.AddSingleton<IRecordFileStorage>(sp =>
            S3RecordFileStorage.TryCreate(sp.GetRequiredService<IOptions<StorageOptions>>().Value)
            ?? ActivatorUtilities.CreateInstance<LocalDiskRecordFileStorage>(sp));
        services.AddScoped<MessageDispatcher>();
        services.AddScoped<Moonlight.Api.Features.Team.StaffService>();
        services.AddScoped<Moonlight.Api.Features.Team.AdvanceService>();
        services.AddScoped<Moonlight.Api.Features.Team.PayslipService>();
        services.AddScoped<Moonlight.Api.Features.Finance.ExpenseService>();
        services.AddScoped<Moonlight.Api.Features.Finance.CashCloseService>();
        services.AddScoped<Moonlight.Api.Features.Procedures.ProcedureService>();
        services.AddScoped<Moonlight.Api.Features.ClinicSettings.ClinicLinkService>();
        services.AddScoped<Moonlight.Api.Features.Attendance.AttendanceService>();
        services.AddScoped<INotificationService, NotificationService>();
        services.AddScoped<ReminderProcessor>();
        services.AddScoped<ReviewPromptProcessor>();
        services.AddScoped<PendingExpiryProcessor>();
        services.AddScoped<MaintenanceProcessor>();
        if (configuration.GetValue("Reminders:Enabled", true))
        {
            services.AddHostedService<ReminderBackgroundService>();
        }

        if (configuration.GetValue("Jobs:Enabled", true))
        {
            services.AddHostedService<MaintenanceBackgroundService>();
            // The daily subscription check (F12.2): it marks the renewals that have come due, and writes nothing else.
            services.AddHostedService<Moonlight.Api.Console.Features.Subscriptions.SubscriptionDueBackgroundService>();
        }

        // Features
        services.AddScoped<AuthService>();
        services.AddScoped<CatalogService>();
        services.AddScoped<AppointmentMapper>();
        services.AddScoped<AppointmentService>();
        services.AddScoped<DashboardScope>();
        services.AddScoped<Moonlight.Api.Features.Permissions.PermissionService>();
        services.AddScoped<DoctorManagementService>();
        services.AddScoped<SlotService>();
        services.AddScoped<ClinicManagementService>();
        services.AddScoped<AdminService>();
        services.AddScoped<PlacesService>();
        services.AddScoped<HolidayService>();
        services.AddScoped<Moonlight.Api.Features.Leaves.DoctorLeaveService>();
        services.AddScoped<TemplateService>();
        services.AddScoped<WaitingListService>();
        services.AddScoped<Moonlight.Api.Features.PatientBlocks.PatientBlockService>();
        services.AddScoped<Moonlight.Api.Features.Records.ClinicRosterService>();
        services.AddScoped<Moonlight.Api.Features.Records.PatientImportService>();
        services.AddScoped<Moonlight.Api.Features.ClinicReports.ClinicReportService>();
        services.AddScoped<Moonlight.Api.Features.DoctorVerification.DoctorVerificationService>();
        services.AddScoped<Moonlight.Api.Console.Features.Verifications.DoctorVerificationConsoleService>();
        services.AddScoped<Moonlight.Api.Features.ClinicSettings.ClinicFeatureService>();
        services.AddScoped<Moonlight.Api.Features.ClinicSettings.NoShowPolicyService>();
        services.AddScoped<Moonlight.Api.Features.LabOrders.LabOrderService>();

        services.AddScoped<Moonlight.Api.Features.Inventory.InventoryService>();
        services.AddScoped<Moonlight.Api.Features.LabOrders.LabOrderService>();
        services.AddScoped<Moonlight.Api.Features.ClinicSettings.ClinicFeatureService>();
        services.AddScoped<FamilyService>();
        services.AddScoped<FavoriteService>();
        services.AddScoped<PaymentService>();
        services.AddScoped<PatientBalanceService>();
        services.AddScoped<PaymentReceiptService>();
        services.AddScoped<PatientPaymentService>();
        services.AddScoped<InsuranceService>();
        services.AddScoped<RecordsService>();
        services.AddScoped<ChartService>();
        services.AddScoped<PrescriptionTemplateService>();
        services.AddScoped<Moonlight.Api.Features.TreatmentPlans.TreatmentPlanService>();
        services.AddScoped<Moonlight.Api.Features.TreatmentPlans.PlanInstallmentService>();
        services.AddScoped<Moonlight.Api.Features.TreatmentPlans.PlanDiscountService>();
        services.AddScoped<Moonlight.Api.Console.Features.Subscriptions.ClinicSubscriptionService>();
        services.AddScoped<Moonlight.Api.Console.Features.Signups.ClinicRequestService>();
        services.AddScoped<Moonlight.Api.Features.ClinicSignup.ClinicSignupService>();
        services.AddScoped<Moonlight.Api.Console.Features.Subscriptions.SubscriptionDueProcessor>();
        services.AddScoped<ReviewService>();
        // The console's routes are minimal APIs, and minimal APIs do not read the MVC JSON settings above. Without this
        // their enums travel as numbers (0/1/2) while every client compares against the names, so the console's own
        // screens read "Pending" as nothing at all. The same three converters keep both surfaces answering alike.
        services.ConfigureHttpJsonOptions(json =>
        {
            json.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
            json.SerializerOptions.Converters.Add(new TimeOnlyJsonConverter());
            json.SerializerOptions.Converters.Add(new FlexibleDateOnlyJsonConverter());
        });

        services.AddScoped<CouponService>();
        services.AddScoped<ClinicOffersService>();
        services.AddScoped<RecallService>();
        services.AddScoped<ReportService>();
        services.AddScoped<VideoService>();

        // Auth
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme).Configure<IOptions<JwtOptions>>((options, jwtOptions) =>
        {
            var o = jwtOptions.Value;
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new Microsoft.IdentityModel.Tokens.TokenValidationParameters
            {
                ValidIssuer = o.Issuer,
                ValidAudience = o.Audience,
                IssuerSigningKey = TokenService.SigningKey(o.Key),
                ValidateIssuerSigningKey = true,
                ValidAlgorithms = [Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256],
                NameClaimType = "sub",
                RoleClaimType = "role",
                ClockSkew = TimeSpan.FromSeconds(30),
            };
            // A deleted patient's access token must stop working now, not when its signed lifetime expires.
            options.Events = new JwtBearerEvents
            {
                OnTokenValidated = async context =>
                {
                    if (context.Principal?.FindFirst("role")?.Value != Roles.Patient)
                    {
                        return;
                    }

                    var db = context.HttpContext.RequestServices.GetRequiredService<MoonlightDbContext>();
                    if (!Guid.TryParse(context.Principal.FindFirst("sub")?.Value, out var id))
                    {
                        context.Fail("This patient session is no longer valid.");
                        return;
                    }

                    // A patient session can belong to an account that also runs a clinic (CS0): the account's own role is
                    // then Doctor, and the session is what makes it a patient. A platform admin never holds one.
                    var patientSession = string.Equals(context.Principal.FindFirst("session")?.Value, "patient", StringComparison.Ordinal);
                    var alive = patientSession
                        ? await db.Users.AnyAsync(u => u.Id == id && u.IsActive && u.Role != UserRole.PlatformAdmin, context.HttpContext.RequestAborted)
                        : await db.Users.AnyAsync(u => u.Id == id && u.IsActive && u.Role == UserRole.Patient, context.HttpContext.RequestAborted);
                    if (!alive)
                    {
                        context.Fail("This patient session is no longer valid.");
                    }
                },
            };
        });
        services.AddAuthorization(options =>
        {
            options.AddPolicy(ConsoleRegistration.AdminPolicy, policy => policy
                .AddAuthenticationSchemes(ConsoleOptions.Scheme)
                .RequireAuthenticatedUser()
                .RequireClaim("role", UserRole.PlatformAdmin.ToString()));
            // A clinic's admin screens: the membership's admin flag, read from the database on every request.
            options.AddPolicy(Moonlight.Api.Features.Auth.ClinicAdminPolicy.Name, policy => policy
                .RequireAuthenticatedUser()
                .AddRequirements(new Moonlight.Api.Features.Auth.ClinicAdminRequirement()));
            // The screens every staff member already had, now open to the doctor who administers the clinic too.
            options.AddPolicy(Moonlight.Api.Features.Auth.ClinicAdminOrStaffPolicy.Name, policy => policy
                .RequireAuthenticatedUser()
                .AddRequirements(new Moonlight.Api.Features.Auth.ClinicAdminOrStaffRequirement()));
            // The two endpoints that also take the console's token keep that scheme and add the doctor-admin to the gate.
            options.AddPolicy(Moonlight.Api.Features.Auth.ClinicStaffOrAdminOrPlatformPolicy.Name, policy => policy
                .RequireAuthenticatedUser()
                .AddRequirements(new Moonlight.Api.Features.Auth.ClinicStaffOrAdminOrPlatformRequirement()));
        });
        services.AddScoped<IAuthorizationHandler, Moonlight.Api.Features.Auth.ClinicAdminHandler>();
        services.AddScoped<IAuthorizationHandler, Moonlight.Api.Features.Auth.ClinicAdminOrStaffHandler>();
        services.AddScoped<IAuthorizationHandler, Moonlight.Api.Features.Auth.ClinicStaffOrAdminOrPlatformHandler>();

        // Console: its own scheme and its own key. Without a key nothing is served and no token is ever accepted, rather
        // than the console quietly signing sessions with the mobile key.
        services.AddSingleton<ConsoleSecretProtector>();
        services.AddSingleton<ConsoleTokenService>();
        services.AddScoped<ConsoleSignInService>();
        services.AddScoped<PlatformAdminService>();
        services.AddScoped<AuditLog>();
        services.AddScoped<HomeOfferAdminService>();
        services.AddScoped<Moonlight.Api.Console.Features.Reports.ClinicReportAdminService>();
        services.AddScoped<HomeOfferBannerService>();
        services.AddScoped<PlatformCouponAdminService>();
        services.AddAuthentication().AddJwtBearer(ConsoleOptions.Scheme);
        services.AddOptions<JwtBearerOptions>(ConsoleOptions.Scheme).Configure<IOptions<ConsoleOptions>, TimeProvider>((options, consoleOptions, clock) =>
        {
            var o = consoleOptions.Value;
            options.MapInboundClaims = false;
            if (!o.IsConfigured)
            {
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        context.Fail("The console is not configured on this environment.");
                        return Task.CompletedTask;
                    },
                };
                return;
            }

            options.TokenValidationParameters = new Microsoft.IdentityModel.Tokens.TokenValidationParameters
            {
                ValidIssuer = o.Issuer,
                ValidAudience = o.Audience,
                IssuerSigningKey = TokenService.SigningKey(o.JwtKey),
                ValidateIssuerSigningKey = true,
                ValidAlgorithms = [Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256],
                NameClaimType = "sub",
                RoleClaimType = "role",
                ClockSkew = ConsoleTokenService.Skew,
                // The window is checked below against the clock that minted the token, not the host's clock.
                ValidateLifetime = false,
            };

            // A sign-in challenge must never act as a session, and a session needs an active administrator who still has
            // the authenticator set up.
            options.Events = new JwtBearerEvents
            {
                OnTokenValidated = async context =>
                {
                    if (context.SecurityToken is not JsonWebToken session || !ConsoleTokenService.IsLive(session, clock.GetUtcNow()))
                    {
                        context.Fail("This console session has expired.");
                        return;
                    }

                    var principal = context.Principal;
                    if (principal?.FindFirst("purpose")?.Value != ConsoleTokenService.SessionPurpose)
                    {
                        context.Fail("This token is not a console session.");
                        return;
                    }

                    if (!Guid.TryParse(principal.FindFirst("sub")?.Value, out var id))
                    {
                        context.Fail("The console session names no account.");
                        return;
                    }

                    var db = context.HttpContext.RequestServices.GetRequiredService<MoonlightDbContext>();
                    var admin = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id);
                    if (admin is null || !admin.IsActive || admin.Role != UserRole.PlatformAdmin || admin.TotpEnabledAt is null)
                    {
                        context.Fail("The console session is no longer valid.");
                    }
                },
            };
        });

        // MVC
        services.AddScoped<ClinicFeatureScopeFilter>();
        services.AddControllers(options => options.Filters.AddService<ClinicFeatureScopeFilter>())
            .AddJsonOptions(json =>
            {
                json.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
                json.JsonSerializerOptions.Converters.Add(new TimeOnlyJsonConverter());
                json.JsonSerializerOptions.Converters.Add(new FlexibleDateOnlyJsonConverter());
            })
            .ConfigureApiBehaviorOptions(options => options.InvalidModelStateResponseFactory = context =>
            {
                // Two keys can map to the same field name: an empty body reports one error under "" and one under
                // "request", and both are named "request". Group them rather than letting ToDictionary throw, which
                // would turn a caller's bad request into a 500.
                var errors = context.ModelState
                    .Where(e => e.Value is { Errors.Count: > 0 })
                    .GroupBy(e => ToFieldName(e.Key))
                    .ToDictionary(
                        g => g.Key,
                        g => g.SelectMany(e => e.Value!.Errors.Select(err => ToMessage(e.Key, err.ErrorMessage)))
                            .Distinct()
                            .ToArray());
                return new ProblemResult(ErrorCodes.ValidationFailed, errors);
            });

        // CORS
        var corsOrigins = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
        services.AddCors(options => options.AddDefaultPolicy(policy =>
            policy.WithOrigins(corsOrigins).AllowAnyHeader().AllowAnyMethod().AllowCredentials().WithExposedHeaders("X-Total-Count", "Retry-After", "X-Leave-Dates")));

        // OpenAPI
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(options =>
        {
            options.SwaggerDoc("v1", new OpenApiInfo
            {
                Title = $"{clinic.Name.En} API",
                Version = "v1",
                Description = $"Doctor booking platform for {clinic.Name.En}. Errors are RFC 7807 problem+json with a stable `code`.",
            });
            options.IncludeXmlComments(Path.Combine(AppContext.BaseDirectory, $"{Assembly.GetExecutingAssembly().GetName().Name}.xml"));
            options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT",
                Description = "Access token from POST /api/v1/auth/otp/verify.",
            });
            options.OperationFilter<BearerOperationFilter>();
        });
    }

    // Payment, WhatsApp and video providers are chosen by configuration (Payments:Provider, WhatsApp:Provider, Video:Provider).
    private static void AddPhase2Providers(IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var payments = configuration.GetSection(PaymentsOptions.Section).Get<PaymentsOptions>() ?? new PaymentsOptions();
        switch (payments.Provider.ToLowerInvariant())
        {
            case "mock":
                if (environment.IsDevelopment() || payments.AllowMock)
                {
                    services.AddScoped<IPaymentProvider, MockPaymentProvider>();
                }
                else
                {
                    // Starts anyway: payments answer PAYMENT_NOT_ALLOWED and the mock endpoints answer 404.
                    services.AddSingleton<IPaymentProvider, UnconfiguredPaymentProvider>();
                }

                break;
            case "paymob":
                var paymob = payments.Paymob;
                var missing = new[]
                {
                    (nameof(PaymobOptions.ApiKey), paymob.ApiKey),
                    (nameof(PaymobOptions.IntegrationId), paymob.IntegrationId),
                    (nameof(PaymobOptions.IframeId), paymob.IframeId),
                    (nameof(PaymobOptions.HmacSecret), paymob.HmacSecret),
                }.Where(x => string.IsNullOrWhiteSpace(x.Item2)).Select(x => $"Payments:Paymob:{x.Item1}").ToList();
                if (missing.Count > 0)
                {
                    throw new InvalidOperationException($"Payments:Provider is Paymob but {string.Join(", ", missing)} {(missing.Count == 1 ? "is" : "are")} not set.");
                }

                services.AddHttpClient<IPaymentProvider, PaymobPaymentProvider>(client => client.Timeout = TimeSpan.FromSeconds(30));
                break;
            default:
                throw new InvalidOperationException($"Payments:Provider '{payments.Provider}' is not supported; use 'Mock' or 'Paymob'.");
        }

        var whatsApp = configuration.GetSection(WhatsAppOptions.Section).Get<WhatsAppOptions>() ?? new WhatsAppOptions();
        switch (whatsApp.Provider.ToLowerInvariant())
        {
            case "mock":
                if (environment.IsDevelopment() || whatsApp.AllowMock)
                {
                    services.AddSingleton<IWhatsAppSender, MockWhatsAppSender>();
                }
                else
                {
                    services.AddSingleton<IWhatsAppSender, UnconfiguredWhatsAppSender>();
                }

                break;
            case "meta":
                if (string.IsNullOrWhiteSpace(whatsApp.PhoneNumberId) || string.IsNullOrWhiteSpace(whatsApp.AccessToken))
                {
                    throw new InvalidOperationException("WhatsApp:Provider is Meta but WhatsApp:PhoneNumberId and WhatsApp:AccessToken are not both set.");
                }

                services.AddHttpClient<IWhatsAppSender, MetaWhatsAppSender>(client => client.Timeout = TimeSpan.FromSeconds(30));
                break;
            default:
                throw new InvalidOperationException($"WhatsApp:Provider '{whatsApp.Provider}' is not supported; use 'Mock' or 'Meta'.");
        }

        var video = configuration.GetSection(VideoOptions.Section).Get<VideoOptions>() ?? new VideoOptions();
        switch (video.Provider.ToLowerInvariant())
        {
            case "jitsi":
                services.AddSingleton<IVideoProvider, JitsiVideoProvider>();
                break;
            case "mock":
                services.AddSingleton<IVideoProvider, MockVideoProvider>();
                break;
            default:
                throw new InvalidOperationException($"Video:Provider '{video.Provider}' is not supported; use 'Jitsi' or 'Mock'.");
        }
    }

    private static string ToFieldName(string key)
    {
        var name = key.StartsWith("$.", StringComparison.Ordinal) ? key[2..] : key;
        name = name.Length == 0 ? "request" : name;
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    private static string ToMessage(string key, string message) =>
        key.StartsWith('$') || message.Contains("JSON", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(message)
            ? "Invalid value."
            : message;
}

public sealed class ProblemResult(string code, IDictionary<string, string[]>? errors = null) : IActionResult
{
    public Task ExecuteResultAsync(ActionContext context) => Problems.WriteAsync(context.HttpContext, code, errors: errors);
}

// Adds the bearer requirement to every endpoint that requires authorization.
public sealed class BearerOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var metadata = context.ApiDescription.ActionDescriptor.EndpointMetadata;
        var requiresAuth = metadata.OfType<IAuthorizeData>().Any() && !metadata.OfType<IAllowAnonymous>().Any();
        if (!requiresAuth)
        {
            return;
        }

        operation.Security =
        [
            new OpenApiSecurityRequirement
            {
                [new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" } }] = [],
            },
        ];
    }
}
