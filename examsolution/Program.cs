using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Observability;
using ExamPlatform.BuildingBlocks.Persistence;
using ExamPlatform.HostComposition;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Versioning;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;

var builder = WebApplication.CreateBuilder(args);

// ==========================================
// CORS CONFIGURATION
// ==========================================
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    ?? new[] { "http://localhost:3000","", "https://exam.rnsoft.in", "https://exam-solution-pi.vercel.app" }; // Default allowed origins

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        policy.WithOrigins(allowedOrigins)  // Only allow configured origins
              .AllowAnyMethod()
              .AllowAnyHeader()
              .WithExposedHeaders("Content-Range", "Accept-Ranges", "Content-Disposition", CorrelationIdMiddleware.HeaderName)
              .AllowCredentials();           // Required for SignalR + auth cookies
    });
});

builder.Services.AddApiVersioning(options =>
{
    options.DefaultApiVersion = new ApiVersion(1, 0);   // default v1
    options.AssumeDefaultVersionWhenUnspecified = true; // agar client version na de to default use ho
    options.ReportApiVersions = true;                   // response headers me supported versions show kare
    options.ApiVersionReader = new UrlSegmentApiVersionReader();
});

builder.Services.AddVersionedApiExplorer(options =>
{
    options.GroupNameFormat = "'v'VVV"; // v1, v2, v3
    options.SubstituteApiVersionInUrl = true;
});


// ==========================================
// 1. JWT AUTHENTICATION CONFIGURATION
// ==========================================
var jwtSettings = builder.Configuration.GetSection("Jwt");
var jwtKey = jwtSettings["Key"];
if (string.IsNullOrEmpty(jwtKey) || jwtKey.StartsWith("SET_VIA_ENV"))
    throw new InvalidOperationException("JWT Key is not configured. Set the Jwt__Key environment variable.");
var key = Encoding.UTF8.GetBytes(jwtKey);

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ValidIssuer = jwtSettings["Issuer"],
        ValidAudience = jwtSettings["Audience"],
        IssuerSigningKey = new SymmetricSecurityKey(key)
    };

    // Support SignalR WebSocket/SSE access_token query parameter on /hubs/*
    // and enforce distributed SecurityStamp / account active-lock validation via Redis/MongoDB.
    options.Events = new JwtBearerEvents
    {
        OnMessageReceived = context =>
        {
            var accessToken = context.Request.Query["access_token"];
            var path = context.HttpContext.Request.Path;
            if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs"))
            {
                context.Token = accessToken;
            }
            return Task.CompletedTask;
        },
        OnTokenValidated = async context =>
        {
            var validator = context.HttpContext.RequestServices.GetService<ITokenSecurityValidator>();
            if (validator == null) return;

            var userId = context.Principal?.FindFirst("userId")?.Value
                ?? context.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? context.Principal?.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;
            var stamp = context.Principal?.FindFirst("sst")?.Value;
            var jti = context.Principal?.FindFirst(JwtRegisteredClaimNames.Jti)?.Value;

            if (string.IsNullOrWhiteSpace(userId) ||
                !await validator.IsTokenValidAsync(userId, stamp, jti, context.HttpContext.RequestAborted))
            {
                context.Fail("Token has been revoked or user account is no longer active.");
            }
        }
    };
});

// Shared BuildingBlocks: pooled MongoClient, resilient Redis cache, native CQRS dispatcher, observability, health checks
builder.Services.AddExamPlatformBuildingBlocks(builder.Configuration, builder.Environment);
builder.Services.AddExamPlatformSerilog(builder.Configuration, builder.Environment, "ExamSolution.Api");
builder.Services.AddExamPlatformOpenTelemetry(builder.Configuration, "ExamSolution.Api", exposeAspNetCorePrometheusEndpoint: true);


// ==========================================
// 2. REGISTER CORE SERVICES & CONTROLLERS
// ==========================================
builder.Services.AddHttpLogging();
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = 25 * 1024 * 1024; // Support up to 5,000-row Excel/CSV question bank uploads
});
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.Limits.MaxRequestBodySize = 25 * 1024 * 1024;
});
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    // ==========================================
    // API VERSIONED SWAGGER DOCUMENTS
    // ==========================================

    // Swagger documents are configured using the
    // API version groups generated by ApiExplorer.
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "ExamPlatform API",
        Version = "v1",
        Description = "ExamPlatform Modular Monolith API - Version 1.0"
    });

    // If you add v2 later:
    
    options.SwaggerDoc("v2", new OpenApiInfo
    {
        Title = "Course Service API",
        Version = "v2",
        Description = "Course Service API - Version 2.0"
    });

    // ==========================================
    // SCHEMA ID
    // ==========================================

    options.CustomSchemaIds(type => type.FullName);

    // ==========================================
    // JWT AUTHENTICATION
    // ==========================================

    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Enter your JWT token."
    });

    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });

    // ==========================================
    // API VERSION GROUPING
    // ==========================================

    options.DocInclusionPredicate((documentName, apiDescription) =>
    {
        return apiDescription.GroupName == documentName;
    });
});

var signalRBuilder = builder.Services.AddSignalR(options =>
{
    options.EnableDetailedErrors = builder.Environment.IsDevelopment();
    options.MaximumReceiveMessageSize = 1024 * 1024; // 1 MB bounded hub payload
});

var redisConnection = builder.Configuration["Redis:ConnectionString"]
    ?? builder.Configuration.GetConnectionString("Redis");
if (!string.IsNullOrWhiteSpace(redisConnection) && !redisConnection.StartsWith("SET_VIA_ENV", StringComparison.OrdinalIgnoreCase))
{
    signalRBuilder.AddStackExchangeRedis(redisConnection, options =>
    {
        options.Configuration = StackExchange.Redis.ConfigurationOptions.Parse(redisConnection);
        options.Configuration.AbortOnConnectFail = false;
        options.Configuration.ConnectTimeout = 2000;
        options.Configuration.ChannelPrefix = StackExchange.Redis.RedisChannel.Literal("ExamPlatform");
    });
}
builder.Services.AddRazorPages();
builder.Services.AddHttpClient();


// ==========================================
// 3. REGISTER ALL MODULES & SHARED WORKERS
// ==========================================
builder.Services.AddExamPlatformModules();

if (builder.Configuration.GetValue<bool?>("Worker:RunBackgroundWorkersInApiHost") ?? true)
{
    builder.Services.AddExamPlatformBackgroundWorkers();
}

var app = builder.Build();

app.UseForwardedHeaders();
app.UseMiddleware<CorrelationIdMiddleware>();
app.UseMiddleware<UnifiedExceptionMiddleware>();
app.UseMiddleware<StructuredRequestLoggingMiddleware>();
app.UseExamPlatformSecurityHeaders(app.Environment);

// ==========================================
// 4. HTTP REQUEST PIPELINE (MIDDLEWARES)
// ==========================================
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    
    // FIXED: Configured SwaggerUI to map the dropdown to the API Versions correctly
    app.UseSwaggerUI(options =>
    {
        var provider = app.Services.GetRequiredService<IApiVersionDescriptionProvider>();
        foreach (var description in provider.ApiVersionDescriptions)
        {
            options.SwaggerEndpoint($"/swagger/{description.GroupName}/swagger.json", $"API {description.GroupName.ToUpperInvariant()}");
        }
    });
}

// Enable CORS middleware before Routing, Rate Limiting, Authentication and Authorization
app.UseCors("AllowFrontend");

app.UseRouting();
app.UseMiddleware<TrafficMonitoringMiddleware>();
app.UseMiddleware<DistributedRateLimitingMiddleware>();

app.UseAuthentication();
// Enforce student-only access when requests identify as the native Android Student app.
app.Use(async (context, next) =>
{
    var clientApp = context.Request.Headers["X-Client-App"].ToString()?.Trim();
    if (string.Equals(clientApp, "android-student", StringComparison.OrdinalIgnoreCase) &&
        context.User.Identity?.IsAuthenticated == true &&
        !context.User.IsInRole("Student"))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(new
        {
            message = "This Android app is for students only. Teachers and Admins must sign in on the web portal.",
            code = "STUDENT_ONLY_CLIENT"
        });
        return;
    }
    await next();
});
app.UseAuthorization();

app.MapControllers();
app.MapRazorPages();


// ==========================================
// 5. MAP SIGNALR HUBS
// ==========================================
app.MapHub<ProctoringService.Hubs.ProctoringHub>("/hubs/proctoring");
app.MapHub<NotificationService.Hubs.NotificationHub>("/hubs/notifications");
app.MapHub<VideoClassesService.Hubs.LiveClassHub>("/hubs/liveclass");
app.MapHub<PlatformEngagementService.Hubs.PresenceHub>("/hubs/presence");

// Health check endpoints (/health & /health/live for fast liveness; /health/ready verifies MongoDB & index readiness)
app.MapHealthChecks("/health", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("live")
});
app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("live")
});
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready")
});
app.MapExamPlatformPrometheusMetrics("/metrics");

app.Run();

public partial class Program { }