using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using cd_newsfeed.Data;
using cd_newsfeed.Models;
using cd_newsfeed.Services;

var builder = WebApplication.CreateBuilder(args.Where(argument => argument != "--telegram-auth").ToArray());
if (args.Contains("--telegram-auth", StringComparer.Ordinal))
{
    Environment.ExitCode = await TelegramSession.AuthenticateAsync(builder.Configuration.GetSection("Telegram").Get<TelegramOptions>() ?? new(), builder.Environment);
    return;
}
var isNonProductionEnvironment = builder.Environment.IsDevelopment() || builder.Environment.IsEnvironment("Testing");
var requireSecureCookies = builder.Configuration.GetValue<bool?>("Authentication:RequireSecureCookies")
    ?? !isNonProductionEnvironment;
var enableHttpsRedirection = builder.Configuration.GetValue<bool?>("HttpsRedirection:Enabled")
    ?? !isNonProductionEnvironment;

// 1. Configure a test-only in-memory database or the normal MSSQL database.
builder.Services.AddDbContext<AppDbContext>((provider, options) =>
{
    // Resolve after the host is built so WebApplicationFactory/CI configuration is applied before choosing persistence.
    var configuration = provider.GetRequiredService<IConfiguration>();
    var environment = provider.GetRequiredService<IHostEnvironment>();
    var useInMemoryDb = configuration.GetValue<bool>("USE_INMEMORY_DB");
    if (useInMemoryDb)
    {
        options.UseInMemoryDatabase(configuration["INMEMORY_DB_NAME"] ?? "CdNewsfeed");
    }
    else
    {
        var configuredConnectionString = configuration.GetConnectionString("DefaultConnection");
        if (environment.IsProduction() && string.IsNullOrWhiteSpace(configuredConnectionString))
            throw new InvalidOperationException("ConnectionStrings:DefaultConnection must be configured in production.");
        var connectionString = configuredConnectionString ?? "Server=(localdb)\\MSSQLLocalDB;Database=CdNewsfeedDb;Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=true;";
        options.UseSqlServer(connectionString);
    }
});

// 2. HTTP Clients & Background Services
builder.Services.AddHttpClient();
builder.Services.AddHttpClient("RssClient", client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36 (compatible; CDNewsfeed/1.0)");
    client.Timeout = TimeSpan.FromSeconds(30);
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient<GeminiTranslatorService>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(60);
});
builder.Services.AddHttpClient<GeminiImageGenerator>(client =>
{
    client.Timeout = TimeSpan.FromMinutes(2);
});
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = 6 * 1024 * 1024);
builder.Services.AddSingleton<NewsUpdaterService>();
builder.Services.AddHostedService<NewsUpdaterService>(provider => provider.GetRequiredService<NewsUpdaterService>());
builder.Services.AddOptions<TelegramOptions>().BindConfiguration("Telegram")
    .Validate(o => !o.Enabled || (o.RequestTimeoutSeconds is >= 10 and <= 600 && o.MaxImageSizeMB is >= 1 and <= 50 &&
        o.DefaultSyncIntervalSeconds is >= 30 and <= 86400 && o.InitialFetchLimit is >= 1 and <= 100 &&
        o.MaxPostsPerSync is >= 1 and <= 500 && o.RetentionDays is >= 1 and <= 365),
        "Telegram synchronization settings are out of range.");
builder.Services.AddSingleton<ITelegramGateway, WTelegramGateway>();
builder.Services.AddSingleton<ITelegramMediaStorage, LocalTelegramMediaStorage>();
builder.Services.AddSingleton<TelegramNewsUpdaterService>();
if (!builder.Environment.IsEnvironment("Testing"))
    builder.Services.AddHostedService<TelegramNewsUpdaterService>(provider => provider.GetRequiredService<TelegramNewsUpdaterService>());

// 3. Password Hasher
builder.Services.AddScoped<IPasswordHasher<User>, PasswordHasher<User>>();

// 4. Cookie Authentication & Authorization
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "CDNewsfeed.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = requireSecureCookies
            ? CookieSecurePolicy.Always
            : CookieSecurePolicy.SameAsRequest;
        options.ExpireTimeSpan = TimeSpan.FromDays(7);
        options.SlidingExpiration = true;

        // Ensure API responses return 401/403 instead of 302 redirects
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
        options.Events.OnValidatePrincipal = async context =>
        {
            if (context.Principal?.IsInRole("Admin") != true) return;
            var configuredVersion = builder.Configuration["AdminAuth:SessionVersion"] ?? "1";
            var cookieVersion = context.Principal?.FindFirst("AdminSessionVersion")?.Value;
            if (!string.Equals(configuredVersion, cookieVersion, StringComparison.Ordinal))
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            }
        };
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("AdminOnly", policy => policy.RequireRole("Admin"));
});
builder.Services.AddSignalR();

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;
});
builder.Services.AddHttpsRedirection(options => options.HttpsPort = 443);

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("telegram-admin", context => RateLimitPartition.GetFixedWindowLimiter(
        GetClientRateLimitKey(context), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true
        }));
    options.AddPolicy("auth-login", context => RateLimitPartition.GetFixedWindowLimiter(
        GetClientRateLimitKey(context), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true
        }));
    options.AddPolicy("auth-register", context => RateLimitPartition.GetFixedWindowLimiter(
        GetClientRateLimitKey(context), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 5,
            Window = TimeSpan.FromHours(1),
            QueueLimit = 0,
            AutoReplenishment = true
        }));
    options.AddPolicy("admin-login", context => RateLimitPartition.GetFixedWindowLimiter(
        GetClientRateLimitKey(context), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 5,
            Window = TimeSpan.FromMinutes(15),
            QueueLimit = 0,
            AutoReplenishment = true
        }));
    options.AddPolicy("password-recovery", context => RateLimitPartition.GetFixedWindowLimiter(
        GetClientRateLimitKey(context), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 3,
            Window = TimeSpan.FromHours(1),
            QueueLimit = 0,
            AutoReplenishment = true
        }));
});

// Same-origin browser traffic needs no CORS. Enable cross-origin clients only through an explicit HTTPS allowlist.
var corsOrigins = Enumerable.Range(0, 32)
    .Select(index => builder.Configuration[$"Cors:AllowedOrigins:{index}"])
    .Where(origin => !string.IsNullOrWhiteSpace(origin))
    .Select(origin => origin!)
    .ToArray();
if (corsOrigins.Any(origin => !Uri.TryCreate(origin, UriKind.Absolute, out var parsedOrigin) ||
                              parsedOrigin.Scheme != Uri.UriSchemeHttps ||
                              parsedOrigin.GetLeftPart(UriPartial.Authority) != origin.TrimEnd('/')) &&
    !builder.Environment.IsDevelopment())
{
    throw new InvalidOperationException("Cors:AllowedOrigins must contain HTTPS origins without paths or trailing slashes.");
}
var app = builder.Build();

// Initialize the configured database. Fail startup if persistence is unavailable so
// the app never appears healthy while writes are being lost.
await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var useInMemoryDb = db.Database.IsInMemory();
    var hasInitialMigration = false;
    if (useInMemoryDb)
    {
        await db.Database.EnsureCreatedAsync();
    }
    else
    {
        if (!await db.Database.CanConnectAsync())
        {
            await db.Database.MigrateAsync();
        }
        var hasUsersTable = await db.Database.CanConnectAsync() && await db.Database.SqlQueryRaw<int>(
            "SELECT CASE WHEN OBJECT_ID(N'dbo.Users', N'U') IS NULL THEN 0 ELSE 1 END AS [Value]").SingleAsync() == 1;
        var hasMigrationHistoryTable = await db.Database.SqlQueryRaw<int>(
            "SELECT CASE WHEN OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') IS NULL THEN 0 ELSE 1 END AS [Value]").SingleAsync() == 1;
        hasInitialMigration = hasMigrationHistoryTable && await db.Database.SqlQueryRaw<int>(
            "SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory WHERE MigrationId = N'20261114100200_InitialCreate') THEN 1 ELSE 0 END AS [Value]").SingleAsync() == 1;
        if (!hasUsersTable || hasInitialMigration)
        {
            await db.Database.MigrateAsync();
            hasInitialMigration = true;
        }
    }
    if (!useInMemoryDb && !hasInitialMigration)
    {
        await db.Database.ExecuteSqlRawAsync(@"
            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Posts') AND name = 'ImageUrl')
                ALTER TABLE [Posts] ADD [ImageUrl] nvarchar(1000) NULL;
            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Posts') AND name = 'SinhalaContent')
                ALTER TABLE [Posts] ADD [SinhalaContent] nvarchar(max) NULL;
            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Users') AND name = 'ProfileImageUrl')
                ALTER TABLE [Users] ADD [ProfileImageUrl] nvarchar(1000) NULL;
            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Users') AND name = 'Bio')
                ALTER TABLE [Users] ADD [Bio] nvarchar(500) NULL;
            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Users') AND name = 'Location')
                ALTER TABLE [Users] ADD [Location] nvarchar(100) NULL;
            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Users') AND name = 'WebsiteUrl')
                ALTER TABLE [Users] ADD [WebsiteUrl] nvarchar(300) NULL;
            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Users') AND name = 'Email')
                ALTER TABLE [Users] ADD [Email] nvarchar(254) NULL;
            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Users') AND name = 'PasswordResetTokenHash')
                ALTER TABLE [Users] ADD [PasswordResetTokenHash] nvarchar(128) NULL;
            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Users') AND name = 'PasswordResetExpiresAt')
                ALTER TABLE [Users] ADD [PasswordResetExpiresAt] datetime2 NULL;
            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Users') AND name = 'EmailVerifiedAt')
                ALTER TABLE [Users] ADD [EmailVerifiedAt] datetime2 NULL;
            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Users') AND name = 'PendingEmail')
                ALTER TABLE [Users] ADD [PendingEmail] nvarchar(254) NULL;
            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Users') AND name = 'EmailVerificationTokenHash')
                ALTER TABLE [Users] ADD [EmailVerificationTokenHash] nvarchar(128) NULL;
            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Users') AND name = 'EmailVerificationExpiresAt')
                ALTER TABLE [Users] ADD [EmailVerificationExpiresAt] datetime2 NULL;
            IF OBJECT_ID('Notifications', 'U') IS NULL
            BEGIN
                CREATE TABLE [Notifications] (
                    [Id] int IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [RecipientUserId] int NOT NULL,
                    [ActorUserId] int NOT NULL,
                    [PostId] int NULL,
                    [Type] nvarchar(30) NOT NULL,
                    [Preview] nvarchar(300) NULL,
                    [IsRead] bit NOT NULL CONSTRAINT [DF_Notifications_IsRead] DEFAULT 0,
                    [CreatedAt] datetime2 NOT NULL CONSTRAINT [DF_Notifications_CreatedAt] DEFAULT GETUTCDATE()
                );
                CREATE INDEX [IX_Notifications_RecipientUserId_IsRead_CreatedAt] ON [Notifications] ([RecipientUserId], [IsRead], [CreatedAt]);
            END;
            IF OBJECT_ID('PostLikes', 'U') IS NULL
            BEGIN
                CREATE TABLE [PostLikes] (
                    [Id] int IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [PostId] int NOT NULL,
                    [UserId] int NOT NULL,
                    [CreatedAt] datetime2 NOT NULL CONSTRAINT [DF_PostLikes_CreatedAt] DEFAULT GETUTCDATE(),
                    CONSTRAINT [FK_PostLikes_Posts_PostId] FOREIGN KEY ([PostId]) REFERENCES [Posts]([Id]) ON DELETE CASCADE,
                    CONSTRAINT [FK_PostLikes_Users_UserId] FOREIGN KEY ([UserId]) REFERENCES [Users]([Id])
                );
                CREATE UNIQUE INDEX [IX_PostLikes_PostId_UserId] ON [PostLikes] ([PostId], [UserId]);
            END;
            IF OBJECT_ID('PostBookmarks', 'U') IS NULL
            BEGIN
                CREATE TABLE [PostBookmarks] (
                    [Id] int IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [PostId] int NOT NULL,
                    [UserId] int NOT NULL,
                    [CreatedAt] datetime2 NOT NULL CONSTRAINT [DF_PostBookmarks_CreatedAt] DEFAULT GETUTCDATE(),
                    CONSTRAINT [FK_PostBookmarks_Posts_PostId] FOREIGN KEY ([PostId]) REFERENCES [Posts]([Id]) ON DELETE CASCADE,
                    CONSTRAINT [FK_PostBookmarks_Users_UserId] FOREIGN KEY ([UserId]) REFERENCES [Users]([Id])
                );
                CREATE UNIQUE INDEX [IX_PostBookmarks_UserId_PostId] ON [PostBookmarks] ([UserId], [PostId]);
            END;
            IF OBJECT_ID('PostReports', 'U') IS NULL
            BEGIN
                CREATE TABLE [PostReports] ([Id] int IDENTITY(1,1) NOT NULL PRIMARY KEY, [ReporterUserId] int NOT NULL, [PostId] int NULL, [CommentId] int NULL, [Reason] nvarchar(500) NOT NULL, [Status] nvarchar(20) NOT NULL CONSTRAINT [DF_PostReports_Status] DEFAULT 'Open', [CreatedAt] datetime2 NOT NULL CONSTRAINT [DF_PostReports_CreatedAt] DEFAULT GETUTCDATE(), [ResolvedAt] datetime2 NULL);
                CREATE INDEX [IX_PostReports_Status_CreatedAt] ON [PostReports] ([Status], [CreatedAt]);
            END;
            IF OBJECT_ID('UserFollows', 'U') IS NULL
            BEGIN
                CREATE TABLE [UserFollows] ([Id] int IDENTITY(1,1) NOT NULL PRIMARY KEY, [FollowerUserId] int NOT NULL, [FollowedUserId] int NULL, [Topic] nvarchar(50) NULL, [CreatedAt] datetime2 NOT NULL CONSTRAINT [DF_UserFollows_CreatedAt] DEFAULT GETUTCDATE());
                CREATE UNIQUE INDEX [IX_UserFollows_FollowerUserId_FollowedUserId_Topic] ON [UserFollows] ([FollowerUserId], [FollowedUserId], [Topic]);
            END;
            IF OBJECT_ID('NotificationPreferences', 'U') IS NULL
                CREATE TABLE [NotificationPreferences] ([UserId] int NOT NULL PRIMARY KEY, [LikesEnabled] bit NOT NULL CONSTRAINT [DF_NotificationPreferences_LikesEnabled] DEFAULT 1, [CommentsEnabled] bit NOT NULL CONSTRAINT [DF_NotificationPreferences_CommentsEnabled] DEFAULT 1, [UpdatedAt] datetime2 NOT NULL CONSTRAINT [DF_NotificationPreferences_UpdatedAt] DEFAULT GETUTCDATE());
            IF OBJECT_ID('NewsSources', 'U') IS NULL
            BEGIN
                CREATE TABLE [NewsSources] (
                    [Id] int IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [Name] nvarchar(120) NOT NULL,
                    [FeedUrl] nvarchar(1000) NOT NULL,
                    [Tag] nvarchar(50) NOT NULL CONSTRAINT [DF_NewsSources_Tag] DEFAULT '#Tech',
                    [IsEnabled] bit NOT NULL CONSTRAINT [DF_NewsSources_IsEnabled] DEFAULT 1,
                    [CreatedAt] datetime2 NOT NULL CONSTRAINT [DF_NewsSources_CreatedAt] DEFAULT GETUTCDATE(),
                    [LastCheckedAt] datetime2 NULL,
                    [LastItemCount] int NULL,
                    [LastError] nvarchar(500) NULL
                );
                CREATE UNIQUE INDEX [IX_NewsSources_FeedUrl] ON [NewsSources] ([FeedUrl]);
            END;
            IF OBJECT_ID('NewsFetcherStates', 'U') IS NULL
                CREATE TABLE [NewsFetcherStates] (
                    [Id] int NOT NULL PRIMARY KEY,
                    [IsEnabled] bit NOT NULL CONSTRAINT [DF_NewsFetcherStates_IsEnabled] DEFAULT 1,
                    [DefaultSourcesSeeded] bit NOT NULL CONSTRAINT [DF_NewsFetcherStates_DefaultSourcesSeeded] DEFAULT 0
                );
        ");
        await db.Database.ExecuteSqlRawAsync(@"
            IF OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') IS NULL
                CREATE TABLE [dbo].[__EFMigrationsHistory] (
                [MigrationId] nvarchar(150) NOT NULL CONSTRAINT [PK___EFMigrationsHistory] PRIMARY KEY,
                [ProductVersion] nvarchar(32) NOT NULL
            );
            IF NOT EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory WHERE MigrationId = N'20261114100200_InitialCreate')
                INSERT INTO [dbo].[__EFMigrationsHistory] ([MigrationId], [ProductVersion]) VALUES (N'20261114100200_InitialCreate', N'10.0.15');
        ");
        await db.Database.MigrateAsync();
    }

    var fetcherState = await db.NewsFetcherStates.FindAsync(1);
    if (fetcherState == null)
    {
        fetcherState = new NewsFetcherState();
        db.NewsFetcherStates.Add(fetcherState);
    }

    if (!fetcherState.DefaultSourcesSeeded)
    {
        if (!await db.NewsSources.AnyAsync())
        {
            db.NewsSources.AddRange(NewsUpdaterService.DefaultSources.Select(source => new NewsSource
            {
                Name = source.Name,
                FeedUrl = source.FeedUrl,
                Tag = source.Tag,
                IsEnabled = true,
                CreatedAt = DateTime.UtcNow
            }));
        }
        fetcherState.DefaultSourcesSeeded = true;
        await db.SaveChangesAsync();
    }

    if (!await db.TelegramSyncStates.AnyAsync()) db.TelegramSyncStates.Add(new TelegramSyncState());
    if (!await db.NewsCategories.AnyAsync())
    {
        var categories = builder.Configuration.GetSection("Telegram").Get<TelegramOptions>()?.Categories ?? new TelegramOptions().Categories;
        db.NewsCategories.AddRange(categories.Where(name => !string.IsNullOrWhiteSpace(name) && name.Length <= 80)
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(name => new NewsCategory { Name = name }));
    }
    await db.SaveChangesAsync();

    // Hide legacy canned seed articles. Keep any associated user discussions intact.
    var legacySeedPosts = await db.Posts
        .Where(p => p.IsAutoNews && (p.Link == "https://techcrunch.com/category/artificial-intelligence/" || p.Link == "https://www.theverge.com/tech"))
        .ToListAsync();
    foreach (var post in legacySeedPosts)
    {
        post.Status = "Archived";
    }
    if (legacySeedPosts.Count > 0)
    {
        await db.SaveChangesAsync();
    }
}

app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment() && !app.Environment.IsEnvironment("Testing"))
{
    app.UseHsts();
    if (enableHttpsRedirection)
    {
        app.UseHttpsRedirection();
    }
}
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        var path = ctx.Context.Request.Path.Value ?? "";
        if (path.EndsWith(".html") || path == "/" || path.EndsWith("sw.js") || path.EndsWith("manifest.json"))
        {
            ctx.Context.Response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
            ctx.Context.Response.Headers["Pragma"] = "no-cache";
            ctx.Context.Response.Headers["Expires"] = "0";
        }
    }
});
app.UseRouting();
app.Use(async (context, next) =>
{
    var origin = context.Request.Headers.Origin.ToString();
    var runtimeCorsOrigins = context.RequestServices.GetRequiredService<IConfiguration>()
        .GetSection("Cors:AllowedOrigins").GetChildren()
        .Select(section => section.Value)
        .Where(configuredOrigin => !string.IsNullOrWhiteSpace(configuredOrigin))
        .ToArray();
    var isAllowedOrigin = runtimeCorsOrigins.Contains(origin, StringComparer.Ordinal);
    if (isAllowedOrigin)
    {
        context.Response.Headers.AccessControlAllowOrigin = origin;
        context.Response.Headers.AccessControlAllowCredentials = "true";
        context.Response.Headers.Append("Vary", "Origin");
    }
    if (HttpMethods.IsOptions(context.Request.Method) && context.Request.Headers.ContainsKey("Access-Control-Request-Method"))
    {
        if (!isAllowedOrigin)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        context.Response.Headers.AccessControlAllowMethods = "GET, POST, PUT, PATCH, DELETE, OPTIONS";
        context.Response.Headers.AccessControlAllowHeaders = context.Request.Headers["Access-Control-Request-Headers"].ToString();
        context.Response.StatusCode = StatusCodes.Status204NoContent;
        return;
    }
    await next();
});
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

// Keep administrator sign-in off the public homepage; serve it only at /admin.
app.MapGet("/admin", (IWebHostEnvironment environment) =>
    Results.File(Path.Combine(environment.WebRootPath, "admin", "index.html"), "text/html"));
app.MapHub<FeedHub>("/hubs/feed").RequireAuthorization();
app.MapTelegramNews();

// ==========================================
// Authentication & User Endpoints
// ==========================================

// POST /api/auth/register
app.MapPost("/api/auth/register", async (RegisterRequest req, AppDbContext db, IPasswordHasher<User> passwordHasher, HttpContext httpContext) =>
{
    if (string.IsNullOrWhiteSpace(req.DisplayName) ||
        string.IsNullOrWhiteSpace(req.Username) ||
        string.IsNullOrWhiteSpace(req.Password))
    {
        return Results.BadRequest(new { message = "DisplayName, Username, and Password are required." });
    }

    if (req.DisplayName.Trim().Length > 100 || req.Username.Trim().Length > 50 || req.Password.Length < 8)
    {
        return Results.BadRequest(new { message = "Display name must be 100 characters or fewer, username 50 characters or fewer, and password at least 8 characters." });
    }
    if (!string.IsNullOrWhiteSpace(req.Email) && !System.Net.Mail.MailAddress.TryCreate(req.Email.Trim(), out _))
        return Results.BadRequest(new { message = "Enter a valid email address." });

    var cleanUsername = req.Username.Trim();
    var usernameLower = cleanUsername.ToLower();

    var adminUsername = app.Configuration["AdminAuth:Username"]?.Trim();
    var adminPassword = app.Configuration["AdminAuth:Password"];
    if ((!string.IsNullOrWhiteSpace(adminUsername) && string.Equals(cleanUsername, adminUsername, StringComparison.OrdinalIgnoreCase)) ||
        (!string.IsNullOrEmpty(adminPassword) && FixedTimeEquals(adminPassword, req.Password)))
    {
        return Results.BadRequest(new { message = "Choose credentials different from the administrator sign-in." });
    }

    var exists = await db.Users.AnyAsync(u => u.Username.ToLower() == usernameLower);
    if (exists)
    {
        return Results.Conflict(new { message = "Username is already taken." });
    }

    var user = new User
    {
        DisplayName = req.DisplayName.Trim(),
        Username = cleanUsername,
        PendingEmail = string.IsNullOrWhiteSpace(req.Email) ? null : req.Email.Trim().ToLowerInvariant(),
        Role = "User",
        IsActive = true,
        CreatedAt = DateTime.UtcNow
    };

    user.PasswordHash = passwordHasher.HashPassword(user, req.Password);
    db.Users.Add(user);
    await db.SaveChangesAsync();

    // Sign the user in
    var claims = new List<Claim>
    {
        new(ClaimTypes.NameIdentifier, user.Id.ToString()),
        new(ClaimTypes.Name, user.Username),
        new("DisplayName", user.DisplayName),
        new(ClaimTypes.Role, user.Role)
    };
    var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
    await httpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity), new AuthenticationProperties
    {
        IsPersistent = true,
        ExpiresUtc = DateTimeOffset.UtcNow.AddDays(7)
    });

    return Results.Created($"/api/users/{user.Id}", new
    {
        id = user.Id,
        displayName = user.DisplayName,
        username = user.Username,
        email = user.Email,
        pendingEmail = user.PendingEmail,
        emailVerified = user.EmailVerifiedAt != null,
        profileImageUrl = user.ProfileImageUrl,
        bio = user.Bio,
        location = user.Location,
        websiteUrl = user.WebsiteUrl,
        role = user.Role
    });
}).RequireRateLimiting("auth-register");

// POST /api/admin/auth/login: Dedicated administrator credentials, separate from user accounts.
app.MapPost("/api/admin/auth/login", async (LoginRequest req, AppDbContext db, IPasswordHasher<User> passwordHasher, HttpContext httpContext) =>
{
    var configuredUsername = app.Configuration["AdminAuth:Username"]?.Trim();
    var configuredPassword = app.Configuration["AdminAuth:Password"];
    if (string.IsNullOrWhiteSpace(configuredUsername) || string.IsNullOrEmpty(configuredPassword))
    {
        return Results.Json(new { message = "Administrator sign-in is not configured on this server." }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    if (!IsStrongAdminPassword(configuredPassword))
    {
        return Results.Json(new { message = "The configured administrator password is too weak. Set a 16-character password with upper and lower case letters, a number, and a symbol." }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrEmpty(req.Password) ||
        !FixedTimeEquals(configuredUsername, req.Username.Trim()) || !FixedTimeEquals(configuredPassword, req.Password))
    {
        return Results.Json(new { message = "Invalid administrator username or password." }, statusCode: StatusCodes.Status401Unauthorized);
    }

    if (await db.Users.AnyAsync(u => u.Role != "Admin" && u.Username.ToLower() == configuredUsername.ToLower()))
    {
        return Results.Conflict(new { message = "The configured administrator username is already in use by a regular account." });
    }

    var adminUser = await db.Users.OrderBy(u => u.Id).FirstOrDefaultAsync(u => u.Role == "Admin");
    if (adminUser is { IsActive: false })
    {
        return Results.Json(new { message = "The administrator account is deactivated." }, statusCode: StatusCodes.Status403Forbidden);
    }

    if (adminUser == null)
    {
        if (await db.Users.AnyAsync(u => u.Username.ToLower() == configuredUsername.ToLower()))
        {
            return Results.Conflict(new { message = "The configured administrator username is already in use by a regular account." });
        }

        adminUser = new User
        {
            DisplayName = "Administrator",
            Username = configuredUsername,
            Role = "Admin",
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };
        adminUser.PasswordHash = passwordHasher.HashPassword(adminUser, configuredPassword);
        db.Users.Add(adminUser);
        await db.SaveChangesAsync();
    }
    else
    {
        if (await db.Users.AnyAsync(u => u.Id != adminUser.Id && u.Username.ToLower() == configuredUsername.ToLower()))
            return Results.Conflict(new { message = "The configured administrator username is already in use." });

        var changed = !string.Equals(adminUser.Username, configuredUsername, StringComparison.Ordinal);
        adminUser.Username = configuredUsername;
        if (passwordHasher.VerifyHashedPassword(adminUser, adminUser.PasswordHash, configuredPassword) != PasswordVerificationResult.Success)
        {
            adminUser.PasswordHash = passwordHasher.HashPassword(adminUser, configuredPassword);
            changed = true;
        }
        if (changed) await db.SaveChangesAsync();
    }

    var claims = new List<Claim>
    {
        new(ClaimTypes.NameIdentifier, adminUser.Id.ToString()),
        new(ClaimTypes.Name, adminUser.Username),
        new("DisplayName", adminUser.DisplayName),
        new(ClaimTypes.Role, adminUser.Role),
        new("AdminSessionVersion", app.Configuration["AdminAuth:SessionVersion"] ?? "1")
    };
    var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
    await httpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity), new AuthenticationProperties
    {
        IsPersistent = true,
        ExpiresUtc = DateTimeOffset.UtcNow.AddDays(7)
    });

    return Results.Ok(new
    {
        id = adminUser.Id,
        displayName = adminUser.DisplayName,
        username = adminUser.Username,
        profileImageUrl = adminUser.ProfileImageUrl,
        bio = adminUser.Bio,
        location = adminUser.Location,
        websiteUrl = adminUser.WebsiteUrl,
        role = adminUser.Role
    });
}).RequireRateLimiting("admin-login");

// POST /api/auth/login
app.MapPost("/api/auth/login", async (LoginRequest req, AppDbContext db, IPasswordHasher<User> passwordHasher, HttpContext httpContext) =>
{
    if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password))
    {
        return Results.BadRequest(new { message = "Username and Password are required." });
    }

    var usernameLower = req.Username.Trim().ToLower();
    var user = await db.Users.FirstOrDefaultAsync(u => u.Username.ToLower() == usernameLower);

    var adminUsername = app.Configuration["AdminAuth:Username"]?.Trim();
    var adminPassword = app.Configuration["AdminAuth:Password"];
    if (user?.Role == "Admin" ||
        (!string.IsNullOrWhiteSpace(adminUsername) && string.Equals(req.Username.Trim(), adminUsername, StringComparison.OrdinalIgnoreCase)) ||
        (!string.IsNullOrEmpty(adminPassword) && FixedTimeEquals(adminPassword, req.Password)))
    {
        return Results.Json(new { message = "Invalid username or password." }, statusCode: StatusCodes.Status401Unauthorized);
    }

    if (user == null)
    {
        return Results.Json(new { message = "Invalid username or password." }, statusCode: StatusCodes.Status401Unauthorized);
    }

    var verifyResult = passwordHasher.VerifyHashedPassword(user, user.PasswordHash, req.Password);
    if (verifyResult == PasswordVerificationResult.Failed)
    {
        return Results.Json(new { message = "Invalid username or password." }, statusCode: StatusCodes.Status401Unauthorized);
    }

    // Block login if IsActive == false with a clear deactivated message
    if (!user.IsActive)
    {
        return Results.Json(new { message = "Your account has been deactivated. Please contact an administrator." }, statusCode: StatusCodes.Status403Forbidden);
    }

    if (verifyResult == PasswordVerificationResult.SuccessRehashNeeded)
    {
        user.PasswordHash = passwordHasher.HashPassword(user, req.Password);
        await db.SaveChangesAsync();
    }

    var claims = new List<Claim>
    {
        new(ClaimTypes.NameIdentifier, user.Id.ToString()),
        new(ClaimTypes.Name, user.Username),
        new("DisplayName", user.DisplayName),
        new(ClaimTypes.Role, user.Role)
    };
    var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
    await httpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity), new AuthenticationProperties
    {
        IsPersistent = true,
        ExpiresUtc = DateTimeOffset.UtcNow.AddDays(7)
    });

    return Results.Ok(new
    {
        id = user.Id,
        displayName = user.DisplayName,
        username = user.Username,
        profileImageUrl = user.ProfileImageUrl,
        bio = user.Bio,
        location = user.Location,
        websiteUrl = user.WebsiteUrl,
        role = user.Role
    });
}).RequireRateLimiting("auth-login");

// Password recovery uses short-lived, single-use tokens delivered through configured SMTP.
app.MapPost("/api/auth/password-reset/request", async (PasswordResetRequest req, AppDbContext db, IConfiguration configuration, HttpContext context) =>
{
    var smtpHost = configuration["Smtp:Host"];
    var sender = configuration["Smtp:From"];
    if (string.IsNullOrWhiteSpace(smtpHost) || string.IsNullOrWhiteSpace(sender))
        return Results.Json(new { message = "Password recovery is not configured yet. Please contact the administrator." }, statusCode: StatusCodes.Status503ServiceUnavailable);

    if (!string.IsNullOrWhiteSpace(req.Email))
    {
        var normalizedEmail = req.Email.Trim().ToLowerInvariant();
        var account = await db.Users.FirstOrDefaultAsync(u => u.Email == normalizedEmail && u.EmailVerifiedAt != null && u.Role != "Admin" && u.IsActive);
        if (account != null)
        {
            var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            account.PasswordResetTokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
            account.PasswordResetExpiresAt = DateTime.UtcNow.AddMinutes(30);
            await db.SaveChangesAsync();

            var publicBaseUrl = configuration["PublicBaseUrl"]?.TrimEnd('/') ?? $"{context.Request.Scheme}://{context.Request.Host}";
            var resetUrl = $"{publicBaseUrl}/?resetToken={Uri.EscapeDataString(token)}";
            using var message = new System.Net.Mail.MailMessage(sender, account.Email!, "Reset your TechPulse password", $"Use this link within 30 minutes to reset your password:\n\n{resetUrl}\n\nIf you did not request this, ignore this email.");
            using var client = new System.Net.Mail.SmtpClient(smtpHost, int.TryParse(configuration["Smtp:Port"], out var port) ? port : 587)
            {
                EnableSsl = !string.Equals(configuration["Smtp:EnableSsl"], "false", StringComparison.OrdinalIgnoreCase),
                Credentials = string.IsNullOrWhiteSpace(configuration["Smtp:Username"]) ? null : new System.Net.NetworkCredential(configuration["Smtp:Username"], configuration["Smtp:Password"])
            };
            try { await client.SendMailAsync(message, context.RequestAborted); }
            catch (Exception ex) when (ex is System.Net.Mail.SmtpException or InvalidOperationException)
            {
                account.PasswordResetTokenHash = null;
                account.PasswordResetExpiresAt = null;
                await db.SaveChangesAsync();
                return Results.Json(new { message = "We could not send the recovery email right now. Please try again later." }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }
    }
    return Results.Ok(new { message = "If an active account uses that email, a recovery link will arrive shortly." });
}).RequireRateLimiting("password-recovery");

app.MapPost("/api/auth/password-reset/confirm", async (PasswordResetConfirmRequest req, AppDbContext db, IPasswordHasher<User> passwordHasher) =>
{
    if (string.IsNullOrWhiteSpace(req.Token) || string.IsNullOrWhiteSpace(req.NewPassword) || req.NewPassword.Length < 8)
        return Results.BadRequest(new { message = "Enter a valid recovery link and a password of at least 8 characters." });
    var tokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(req.Token)));
    var account = await db.Users.FirstOrDefaultAsync(u => u.PasswordResetTokenHash == tokenHash && u.PasswordResetExpiresAt > DateTime.UtcNow && u.IsActive && u.Role != "Admin");
    if (account == null) return Results.BadRequest(new { message = "This recovery link is invalid or expired. Request a new one." });
    account.PasswordHash = passwordHasher.HashPassword(account, req.NewPassword);
    account.PasswordResetTokenHash = null;
    account.PasswordResetExpiresAt = null;
    await db.SaveChangesAsync();
    return Results.Ok(new { message = "Your password has been reset. You can now sign in." });
});

app.MapPost("/api/auth/password/change", async (ChangePasswordRequest request, HttpContext httpContext, AppDbContext db, IPasswordHasher<User> passwordHasher) =>
{
    var user = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (user == null) return Results.Unauthorized();
    if (string.IsNullOrWhiteSpace(request.CurrentPassword) || string.IsNullOrWhiteSpace(request.NewPassword) || request.NewPassword.Length < 8)
        return Results.BadRequest(new { message = "Enter your current password and a new password of at least 8 characters." });
    if (passwordHasher.VerifyHashedPassword(user, user.PasswordHash, request.CurrentPassword) == PasswordVerificationResult.Failed)
        return Results.BadRequest(new { message = "Your current password is incorrect." });
    user.PasswordHash = passwordHasher.HashPassword(user, request.NewPassword);
    user.PasswordResetTokenHash = null;
    user.PasswordResetExpiresAt = null;
    await db.SaveChangesAsync();
    return Results.Ok(new { message = "Your password has been changed." });
});

// POST /api/auth/logout
app.MapPost("/api/auth/logout", async (HttpContext httpContext) =>
{
    await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Ok(new { message = "Logged out successfully." });
});

// GET /api/auth/me
app.MapGet("/api/auth/me", async (HttpContext httpContext, AppDbContext db) =>
{
    if (httpContext.User.Identity?.IsAuthenticated != true)
    {
        return Results.Unauthorized();
    }

    var userIdClaim = httpContext.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if (!int.TryParse(userIdClaim, out var userId))
    {
        return Results.Unauthorized();
    }

    var user = await db.Users.FindAsync(userId);
    if (user == null || !user.IsActive)
    {
        await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.Unauthorized();
    }

    return Results.Ok(new
    {
        id = user.Id,
        displayName = user.DisplayName,
        username = user.Username,
        email = user.Email,
        pendingEmail = user.PendingEmail,
        emailVerified = user.EmailVerifiedAt != null,
        profileImageUrl = user.ProfileImageUrl,
        bio = user.Bio,
        location = user.Location,
        websiteUrl = user.WebsiteUrl,
        role = user.Role
    });
});

// PATCH /api/auth/profile: Update the signed-in user's public profile details.
app.MapPatch("/api/auth/profile", async (UpdateProfileRequest req, HttpContext httpContext, AppDbContext db) =>
{
    var user = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (user == null) return Results.Unauthorized();

    var displayName = req.DisplayName?.Trim();
    var bio = req.Bio?.Trim();
    var location = req.Location?.Trim();
    var websiteUrl = req.WebsiteUrl?.Trim();
    var email = req.Email?.Trim().ToLowerInvariant();
    if (string.IsNullOrWhiteSpace(displayName) || displayName.Length > 100)
        return Results.BadRequest(new { message = "Display name is required and must be 100 characters or fewer." });
    if (bio?.Length > 500 || location?.Length > 100 || websiteUrl?.Length > 300)
        return Results.BadRequest(new { message = "Bio, location, or website exceeds the allowed length." });
    if (!string.IsNullOrWhiteSpace(email) && !System.Net.Mail.MailAddress.TryCreate(email, out _))
        return Results.BadRequest(new { message = "Enter a valid email address." });
    if (!string.IsNullOrWhiteSpace(email) && await db.Users.AnyAsync(u => u.Id != user.Id && (u.Email == email || u.PendingEmail == email)))
        return Results.Conflict(new { message = "That email address is already linked to another account." });
    if (!string.IsNullOrWhiteSpace(websiteUrl) &&
        (!Uri.TryCreate(websiteUrl, UriKind.Absolute, out var parsedWebsite) ||
         (parsedWebsite.Scheme != Uri.UriSchemeHttp && parsedWebsite.Scheme != Uri.UriSchemeHttps)))
        return Results.BadRequest(new { message = "Website must be a valid HTTP or HTTPS URL." });

    user.DisplayName = displayName;
    user.Bio = string.IsNullOrWhiteSpace(bio) ? null : bio;
    user.Location = string.IsNullOrWhiteSpace(location) ? null : location;
    user.WebsiteUrl = string.IsNullOrWhiteSpace(websiteUrl) ? null : websiteUrl;
    var changedRecoveryEmail = !string.Equals(user.Email, email, StringComparison.OrdinalIgnoreCase) || user.PendingEmail != null;
    if (changedRecoveryEmail)
    {
        user.PendingEmail = string.IsNullOrWhiteSpace(email) ? null : email;
        user.EmailVerificationTokenHash = null;
        user.EmailVerificationExpiresAt = null;
    }
    await db.SaveChangesAsync();

    return Results.Ok(new
    {
        id = user.Id,
        displayName = user.DisplayName,
        username = user.Username,
        email = user.Email,
        pendingEmail = user.PendingEmail,
        emailVerified = user.EmailVerifiedAt != null,
        profileImageUrl = user.ProfileImageUrl,
        bio = user.Bio,
        location = user.Location,
        websiteUrl = user.WebsiteUrl,
        role = user.Role
    });
});

app.MapPost("/api/auth/email/verification/request", async (HttpContext httpContext, AppDbContext db, IConfiguration configuration) =>
{
    var user = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (user == null) return Results.Unauthorized();
    if (string.IsNullOrWhiteSpace(user.PendingEmail)) return Results.BadRequest(new { message = "Add a recovery email to your profile first." });
    var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    user.EmailVerificationTokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    user.EmailVerificationExpiresAt = DateTime.UtcNow.AddHours(24);
    await db.SaveChangesAsync();
    var publicBaseUrl = configuration["PublicBaseUrl"]?.TrimEnd('/') ?? $"{httpContext.Request.Scheme}://{httpContext.Request.Host}";
    var link = $"{publicBaseUrl}/?verifyEmailToken={Uri.EscapeDataString(token)}";
    var sent = await SendConfiguredEmailAsync(configuration, user.PendingEmail, "Verify your TechPulse recovery email", $"Verify your recovery email within 24 hours:\n\n{link}\n\nIf you did not request this, ignore this email.", httpContext.RequestAborted);
    if (!sent) return Results.Json(new { message = "Email delivery is not configured. Ask the administrator to configure SMTP." }, statusCode: StatusCodes.Status503ServiceUnavailable);
    return Results.Ok(new { message = "Verification email sent. Check your inbox." });
});

app.MapPost("/api/auth/email/verification/confirm", async (PasswordResetConfirmRequest request, AppDbContext db) =>
{
    if (string.IsNullOrWhiteSpace(request.Token)) return Results.BadRequest(new { message = "Verification link is invalid." });
    var tokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Token)));
    var user = await db.Users.FirstOrDefaultAsync(u => u.EmailVerificationTokenHash == tokenHash && u.EmailVerificationExpiresAt > DateTime.UtcNow && u.PendingEmail != null && u.IsActive);
    if (user == null) return Results.BadRequest(new { message = "This verification link is invalid or expired." });
    if (await db.Users.AnyAsync(u => u.Id != user.Id && u.Email == user.PendingEmail)) return Results.Conflict(new { message = "That email address is already in use." });
    user.Email = user.PendingEmail;
    user.EmailVerifiedAt = DateTime.UtcNow;
    user.PendingEmail = null;
    user.EmailVerificationTokenHash = null;
    user.EmailVerificationExpiresAt = null;
    await db.SaveChangesAsync();
    return Results.Ok(new { message = "Recovery email verified. You can use it to reset your password." });
});

// POST /api/auth/profile/image: Upload a small PNG, JPEG, or WebP avatar.
app.MapPost("/api/auth/profile/image", async (HttpContext httpContext, AppDbContext db, IWebHostEnvironment environment) =>
{
    var user = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (user == null) return Results.Unauthorized();
    if (!httpContext.Request.HasFormContentType)
        return Results.BadRequest(new { message = "Upload an image using multipart form data." });

    var form = await httpContext.Request.ReadFormAsync();
    var file = form.Files.GetFile("image");
    if (file == null || file.Length == 0)
        return Results.BadRequest(new { message = "Select a profile image to upload." });
    if (file.Length > 2 * 1024 * 1024)
        return Results.BadRequest(new { message = "Profile images must be 2 MB or smaller." });

    var imageBytes = new byte[(int)file.Length];
    await using (var stream = file.OpenReadStream())
    {
        await stream.ReadExactlyAsync(imageBytes);
    }

    var extension = DetectImageExtension(imageBytes);
    if (extension == null)
        return Results.BadRequest(new { message = "Use a valid PNG, JPEG, or WebP image." });

    var profileDirectory = Path.Combine(environment.WebRootPath, "uploads", "profiles");
    Directory.CreateDirectory(profileDirectory);
    var fileName = $"{user.Id}_{Guid.NewGuid():N}{extension}";
    await File.WriteAllBytesAsync(Path.Combine(profileDirectory, fileName), imageBytes);

    var oldImageUrl = user.ProfileImageUrl;
    user.ProfileImageUrl = $"/uploads/profiles/{fileName}";
    await db.SaveChangesAsync();

    if (oldImageUrl?.StartsWith("/uploads/profiles/", StringComparison.Ordinal) == true)
    {
        var oldFileName = Path.GetFileName(oldImageUrl);
        var oldImagePath = Path.Combine(profileDirectory, oldFileName);
        if (!string.Equals(oldFileName, fileName, StringComparison.Ordinal) && File.Exists(oldImagePath))
            File.Delete(oldImagePath);
    }

    return Results.Ok(new { profileImageUrl = user.ProfileImageUrl });
});

// GET /api/notifications: Recent activity for the current user.
app.MapGet("/api/notifications/preferences", async (HttpContext httpContext, AppDbContext db) =>
{
    var user = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (user == null) return Results.Unauthorized();
    var preferences = await db.NotificationPreferences.FindAsync(user.Id);
    return Results.Ok(new { likesEnabled = preferences?.LikesEnabled ?? true, commentsEnabled = preferences?.CommentsEnabled ?? true });
});

app.MapPatch("/api/notifications/preferences", async (UpdateNotificationPreferencesRequest request, HttpContext httpContext, AppDbContext db) =>
{
    var user = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (user == null) return Results.Unauthorized();
    var preferences = await db.NotificationPreferences.FindAsync(user.Id);
    if (preferences == null)
    {
        preferences = new NotificationPreference { UserId = user.Id };
        db.NotificationPreferences.Add(preferences);
    }
    preferences.LikesEnabled = request.LikesEnabled;
    preferences.CommentsEnabled = request.CommentsEnabled;
    preferences.UpdatedAt = DateTime.UtcNow;
    await db.SaveChangesAsync();
    return Results.Ok(new { likesEnabled = preferences.LikesEnabled, commentsEnabled = preferences.CommentsEnabled });
});

app.MapGet("/api/notifications", async (HttpContext httpContext, AppDbContext db) =>
{
    var user = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (user == null) return Results.Unauthorized();

    var items = await (
        from notification in db.Notifications.AsNoTracking()
        where notification.RecipientUserId == user.Id
        join actor in db.Users.AsNoTracking() on notification.ActorUserId equals actor.Id
        join postItem in db.Posts.AsNoTracking() on notification.PostId equals (int?)postItem.Id into postJoin
        from post in postJoin.DefaultIfEmpty()
        orderby notification.CreatedAt descending
        select new
        {
            id = notification.Id,
            type = notification.Type,
            preview = notification.Preview,
            isRead = notification.IsRead,
            createdAt = notification.CreatedAt,
            actor = new
            {
                id = actor.Id,
                displayName = actor.DisplayName,
                username = actor.Username,
                profileImageUrl = actor.ProfileImageUrl
            },
            postId = notification.PostId,
            postTitle = post == null ? null : post.SinhalaTitle
        })
        .Take(30)
        .ToListAsync();
    var unreadCount = await db.Notifications.CountAsync(n => n.RecipientUserId == user.Id && !n.IsRead);
    return Results.Ok(new { unreadCount, items });
});

app.MapGet("/api/follows", async (HttpContext httpContext, AppDbContext db) =>
{
    var user = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (user == null) return Results.Unauthorized();
    var follows = await db.UserFollows.AsNoTracking().Where(f => f.FollowerUserId == user.Id)
        .Select(f => new { id = f.Id, userId = f.FollowedUserId, topic = f.Topic }).ToListAsync();
    return Results.Ok(follows);
});

app.MapGet("/api/follows/suggestions", async (HttpContext httpContext, AppDbContext db) =>
{
    var user = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (user == null) return Results.Unauthorized();

    var followedUserIds = await db.UserFollows.AsNoTracking()
        .Where(follow => follow.FollowerUserId == user.Id && follow.FollowedUserId.HasValue)
        .Select(follow => follow.FollowedUserId!.Value)
        .ToListAsync();

    var suggestions = await db.Users.AsNoTracking()
        .Where(candidate => candidate.IsActive && candidate.Id != user.Id && !followedUserIds.Contains(candidate.Id))
        .OrderByDescending(candidate => candidate.Posts.Count(post => post.Status == "Approved" && !post.IsAutoNews))
        .ThenByDescending(candidate => candidate.CreatedAt)
        .Take(5)
        .Select(candidate => new
        {
            id = candidate.Id,
            displayName = candidate.DisplayName,
            username = candidate.Username,
            profileImageUrl = candidate.ProfileImageUrl,
            bio = candidate.Bio,
            postCount = candidate.Posts.Count(post => post.Status == "Approved" && !post.IsAutoNews)
        })
        .ToListAsync();

    return Results.Ok(suggestions);
});

app.MapPost("/api/follows/users/{id:int}", async (int id, HttpContext httpContext, AppDbContext db) =>
{
    var user = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (user == null) return Results.Unauthorized();
    if (id == user.Id) return Results.BadRequest(new { message = "You cannot follow your own account." });
    if (!await db.Users.AnyAsync(u => u.Id == id && u.IsActive)) return Results.NotFound();
    var existing = await db.UserFollows.FirstOrDefaultAsync(f => f.FollowerUserId == user.Id && f.FollowedUserId == id);
    var followed = existing == null;
    if (existing == null) db.UserFollows.Add(new UserFollow { FollowerUserId = user.Id, FollowedUserId = id, CreatedAt = DateTime.UtcNow });
    else db.UserFollows.Remove(existing);
    await db.SaveChangesAsync();
    return Results.Ok(new { followed });
});

app.MapPost("/api/follows/topics/{tag}", async (string tag, HttpContext httpContext, AppDbContext db) =>
{
    var user = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (user == null) return Results.Unauthorized();
    var topic = NormalizeTag(tag);
    if (topic == "#Community" && !string.Equals(tag.TrimStart('#'), "Community", StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest(new { message = "Choose AI, Tech, or Community." });
    var existing = await db.UserFollows.FirstOrDefaultAsync(f => f.FollowerUserId == user.Id && f.FollowedUserId == null && f.Topic == topic);
    var followed = existing == null;
    if (existing == null) db.UserFollows.Add(new UserFollow { FollowerUserId = user.Id, Topic = topic, CreatedAt = DateTime.UtcNow });
    else db.UserFollows.Remove(existing);
    await db.SaveChangesAsync();
    return Results.Ok(new { followed, topic });
});

// GET /api/auth/activity: The signed-in user's post history and engagement totals.
app.MapGet("/api/auth/activity", async (HttpContext httpContext, AppDbContext db) =>
{
    var user = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (user == null) return Results.Unauthorized();

    var posts = await db.Posts.AsNoTracking()
        .Where(p => p.AuthorId == user.Id)
        .OrderByDescending(p => p.CreatedAt)
        .Select(p => new
        {
            id = p.Id,
            title = p.SinhalaTitle,
            summary = p.SinhalaSummary,
            content = p.SinhalaContent,
            imageUrl = p.ImageUrl,
            link = p.Link,
            tag = p.Tag,
            status = p.Status,
            createdAt = p.CreatedAt,
            likes = db.PostLikes.Count(l => l.PostId == p.Id),
            comments = p.Comments.Count
        })
        .Take(10)
        .ToListAsync();
    var postCount = await db.Posts.CountAsync(p => p.AuthorId == user.Id);
    var likesReceived = await db.PostLikes.CountAsync(l => l.Post.AuthorId == user.Id);
    var commentsReceived = await db.Comments.CountAsync(c => c.Post.AuthorId == user.Id);

    return Results.Ok(new { postCount, likesReceived, commentsReceived, posts });
});

app.MapGet("/api/posts/{id:int}/edit", async (int id, HttpContext httpContext, AppDbContext db) =>
{
    var user = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (user == null) return Results.Unauthorized();
    var post = await db.Posts.AsNoTracking().Where(p => p.Id == id && p.AuthorId == user.Id && !p.IsAutoNews)
        .Select(p => new { id = p.Id, title = p.SinhalaTitle, summary = p.SinhalaSummary, content = p.SinhalaContent, tag = p.Tag, imageUrl = p.ImageUrl, link = p.Link, status = p.Status })
        .FirstOrDefaultAsync();
    return post == null ? Results.NotFound() : Results.Ok(post);
});

// GET /api/users/{id}/profile: Public profile details and recent approved community posts.
app.MapGet("/api/users/{id:int}/profile", async (int id, HttpContext httpContext, AppDbContext db) =>
{
    var viewer = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (viewer == null) return Results.Unauthorized();

    var profile = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id && u.IsActive);
    if (profile == null) return Results.NotFound(new { message = "User profile not found." });

    var posts = await db.Posts.AsNoTracking()
        .Where(p => p.AuthorId == id && p.Status == "Approved")
        .OrderByDescending(p => p.CreatedAt)
        .Select(p => new
        {
            id = p.Id,
            title = p.SinhalaTitle,
            summary = p.SinhalaSummary,
            imageUrl = p.ImageUrl,
            tag = p.Tag,
            createdAt = p.CreatedAt,
            likes = db.PostLikes.Count(l => l.PostId == p.Id),
            comments = p.Comments.Count
        })
        .Take(12)
        .ToListAsync();

    return Results.Ok(new
    {
        id = profile.Id,
        displayName = profile.DisplayName,
        username = profile.Username,
        profileImageUrl = profile.ProfileImageUrl,
        bio = profile.Bio,
        location = profile.Location,
        websiteUrl = profile.WebsiteUrl,
        postCount = await db.Posts.CountAsync(p => p.AuthorId == id && p.Status == "Approved"),
        likesReceived = await db.PostLikes.CountAsync(l => l.Post.AuthorId == id),
        commentsReceived = await db.Comments.CountAsync(c => c.Post.AuthorId == id),
        posts
    });
});

// PATCH /api/notifications/read-all
app.MapPatch("/api/notifications/read-all", async (HttpContext httpContext, AppDbContext db) =>
{
    var user = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (user == null) return Results.Unauthorized();
    var unread = await db.Notifications.Where(n => n.RecipientUserId == user.Id && !n.IsRead).ToListAsync();
    foreach (var notification in unread) notification.IsRead = true;
    if (unread.Count > 0) await db.SaveChangesAsync();
    return Results.Ok(new { markedRead = unread.Count });
});

// PATCH /api/notifications/{id}/read
app.MapPatch("/api/notifications/{id:int}/read", async (int id, HttpContext httpContext, AppDbContext db) =>
{
    var user = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (user == null) return Results.Unauthorized();
    var notification = await db.Notifications.FirstOrDefaultAsync(n => n.Id == id && n.RecipientUserId == user.Id);
    if (notification == null) return Results.NotFound();
    notification.IsRead = true;
    await db.SaveChangesAsync();
    return Results.Ok(new { id = notification.Id, isRead = true });
});

// GET /api/feed (Requires authenticated & active user)
app.MapGet("/api/feed", async (HttpContext httpContext, AppDbContext db, int page = 1, int pageSize = 20, bool followingOnly = false, string? search = null, string? sort = "newest", string? tag = null) =>
{
    var currentUser = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (currentUser == null)
    {
        return httpContext.User.Identity?.IsAuthenticated == true
            ? Results.Json(new { message = "Your account has been deactivated. Please contact an administrator." }, statusCode: StatusCodes.Status403Forbidden)
            : Results.Unauthorized();
    }

    page = Math.Max(1, page);
    pageSize = Math.Clamp(pageSize, 1, 50);
    var freshNewsAfter = DateTime.UtcNow.AddDays(-30);
    var query = db.Posts
        .AsNoTracking()
        .Where(p => p.FeedType == "Tech" && p.Status == "Approved" && (!p.IsAutoNews || p.CreatedAt >= freshNewsAfter))
        ;
    if (!string.IsNullOrWhiteSpace(tag) && !string.Equals(tag, "All", StringComparison.OrdinalIgnoreCase))
    {
        var normalizedTag = NormalizeTag(tag);
        query = query.Where(p => p.Tag == normalizedTag);
    }
    if (!string.IsNullOrWhiteSpace(search))
    {
        var term = search.Trim();
        if (term.Length > 100) term = term[..100];
        query = query.Where(p => p.SinhalaTitle.Contains(term) || p.SinhalaSummary.Contains(term) || p.Source.Contains(term) || p.Tag.Contains(term) || (p.Author != null && p.Author.DisplayName.Contains(term)));
    }
    if (followingOnly)
    {
        query = query.Where(p => db.UserFollows.Any(f => f.FollowerUserId == currentUser.Id &&
            ((f.FollowedUserId.HasValue && f.FollowedUserId == p.AuthorId) || (f.Topic != null && f.Topic == p.Tag))));
    }
    var total = await query.CountAsync();
    var orderedQuery = sort?.ToLowerInvariant() switch
    {
        "oldest" => query.OrderBy(p => p.CreatedAt).ThenBy(p => p.Id),
        "popular" => query.OrderByDescending(p => db.PostLikes.Count(l => l.PostId == p.Id)).ThenByDescending(p => p.CreatedAt),
        "personalized" => query
            .OrderByDescending(p => db.UserFollows.Any(f => f.FollowerUserId == currentUser.Id &&
                ((f.FollowedUserId.HasValue && f.FollowedUserId == p.AuthorId) || (f.Topic != null && f.Topic == p.Tag))))
            .ThenByDescending(p => p.CreatedAt).ThenByDescending(p => p.Id),
        _ => query.OrderByDescending(p => p.CreatedAt).ThenByDescending(p => p.Id)
    };
    var posts = await orderedQuery
        .Skip((page - 1) * pageSize)
        .Take(pageSize)
        .Select(p => new
        {
            id = p.Id,
            sinhalaTitle = p.SinhalaTitle,
            sinhalaSummary = p.SinhalaSummary,
            sinhalaContent = p.SinhalaContent,
            imageUrl = p.ImageUrl,
            source = p.Source,
            link = p.Link,
            tag = p.Tag,
            isAutoNews = p.IsAutoNews,
            publishedAt = p.IsAutoNews ? p.CreatedAt : (DateTime?)null,
            imageIsAiGenerated = p.IsAutoNews && p.ImageUrl != null && p.ImageUrl.StartsWith("/uploads/articles/generated/"),
            status = p.Status,
            createdAt = p.CreatedAt,
            likeCount = db.PostLikes.Count(l => l.PostId == p.Id),
            likedByCurrentUser = db.PostLikes.Any(l => l.PostId == p.Id && l.UserId == currentUser.Id),
            bookmarkedByCurrentUser = db.PostBookmarks.Any(b => b.PostId == p.Id && b.UserId == currentUser.Id),
            followedAuthorByCurrentUser = p.AuthorId.HasValue && db.UserFollows.Any(f => f.FollowerUserId == currentUser.Id && f.FollowedUserId == p.AuthorId),
            followedTopicByCurrentUser = db.UserFollows.Any(f => f.FollowerUserId == currentUser.Id && f.Topic == p.Tag),
            author = p.Author == null ? null : new
            {
                id = p.Author.Id,
                displayName = p.Author.DisplayName,
                username = p.Author.Username,
                profileImageUrl = p.Author.ProfileImageUrl
            },
            comments = p.Comments
                .OrderBy(c => c.CreatedAt)
                .Select(c => new
                {
                    id = c.Id,
                    postId = c.PostId,
                    content = c.Content,
                    createdAt = c.CreatedAt,
                    user = new
                    {
                        id = c.User.Id,
                        displayName = c.User.DisplayName,
                        username = c.User.Username,
                        profileImageUrl = c.User.ProfileImageUrl
                    }
                }).ToList()
        })
        .ToListAsync();

    return Results.Ok(new { items = posts, page, pageSize, total, hasMore = page * pageSize < total });
});

// POST /api/posts/{id}/bookmark: Toggle a saved post for the current user.
app.MapPost("/api/posts/{id:int}/bookmark", async (int id, HttpContext httpContext, AppDbContext db) =>
{
    var currentUser = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (currentUser == null)
    {
        return httpContext.User.Identity?.IsAuthenticated == true
            ? Results.Json(new { message = "Your account has been deactivated. Please contact an administrator." }, statusCode: StatusCodes.Status403Forbidden)
            : Results.Unauthorized();
    }

    var postExists = await db.Posts.AnyAsync(p => p.Id == id && p.Status == "Approved");
    if (!postExists) return Results.NotFound(new { message = "Post not found." });

    var bookmark = await db.PostBookmarks.FirstOrDefaultAsync(b => b.PostId == id && b.UserId == currentUser.Id);
    var isBookmarked = bookmark == null;
    if (bookmark != null) db.PostBookmarks.Remove(bookmark);
    else db.PostBookmarks.Add(new PostBookmark { PostId = id, UserId = currentUser.Id, CreatedAt = DateTime.UtcNow });
    await db.SaveChangesAsync();
    return Results.Ok(new { bookmarked = isBookmarked });
});

// POST /api/posts (Authenticated users can submit a new post)
app.MapPost("/api/posts", async (CreatePostRequest req, HttpContext httpContext, AppDbContext db) =>
{
    var currentUser = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (currentUser == null)
    {
        return httpContext.User.Identity?.IsAuthenticated == true
            ? Results.Json(new { message = "Your account has been deactivated. Please contact an administrator." }, statusCode: StatusCodes.Status403Forbidden)
            : Results.Unauthorized();
    }

    if (string.IsNullOrWhiteSpace(req.SinhalaTitle) || string.IsNullOrWhiteSpace(req.SinhalaSummary) ||
        req.SinhalaTitle.Length > 500 || req.SinhalaSummary.Length > 10000 || req.SinhalaContent?.Length > 100000)
    {
        return Results.BadRequest(new { message = "A title (up to 500 characters) and summary (up to 10,000 characters) are required; article content must be 100,000 characters or fewer." });
    }

    var tag = NormalizeTag(req.Tag);

    var post = new Post
    {
        SinhalaTitle = req.SinhalaTitle.Trim(),
        SinhalaSummary = req.SinhalaSummary.Trim(),
        SinhalaContent = string.IsNullOrWhiteSpace(req.SinhalaContent) ? null : req.SinhalaContent.Trim(),
        ImageUrl = NormalizeOptionalHttpUrl(req.ImageUrl, allowRelativeUpload: true),
        Tag = tag,
        Link = NormalizeOptionalHttpUrl(req.Link),
        Source = currentUser.DisplayName,
        IsAutoNews = false,
        Status = "Pending", // saved with Status = "Pending" until an Admin approves it
        AuthorId = currentUser.Id,
        CreatedAt = DateTime.UtcNow
    };

    db.Posts.Add(post);
    await db.SaveChangesAsync();

    return Results.Created($"/api/posts/{post.Id}", new
    {
        id = post.Id,
        sinhalaTitle = post.SinhalaTitle,
        sinhalaSummary = post.SinhalaSummary,
        sinhalaContent = post.SinhalaContent,
        imageUrl = post.ImageUrl,
        source = post.Source,
        link = post.Link,
        tag = post.Tag,
        isAutoNews = post.IsAutoNews,
        status = post.Status,
        createdAt = post.CreatedAt,
        author = new
        {
            id = currentUser.Id,
            displayName = currentUser.DisplayName,
            username = currentUser.Username,
            profileImageUrl = currentUser.ProfileImageUrl
        }
    });
});

app.MapPost("/api/posts/images", async (HttpContext httpContext, IWebHostEnvironment environment, AppDbContext db) =>
{
    if (await GetAuthenticatedActiveUserAsync(httpContext, db) == null) return Results.Unauthorized();
    var form = await httpContext.Request.ReadFormAsync(httpContext.RequestAborted);
    var file = form.Files.GetFile("image");
    if (file == null || file.Length == 0) return Results.BadRequest(new { message = "Choose an image to upload." });
    if (file.Length > 5 * 1024 * 1024) return Results.BadRequest(new { message = "Post images must be 5 MB or smaller." });
    await using var input = file.OpenReadStream();
    using var memory = new MemoryStream();
    await input.CopyToAsync(memory, httpContext.RequestAborted);
    var bytes = memory.ToArray();
    var extension = DetectImageExtension(bytes);
    if (extension == null) return Results.BadRequest(new { message = "Upload a valid PNG, JPEG, or WebP image." });
    var uploadDirectory = Path.Combine(environment.WebRootPath, "uploads", "posts");
    Directory.CreateDirectory(uploadDirectory);
    var fileName = $"{Guid.NewGuid():N}{extension}";
    await File.WriteAllBytesAsync(Path.Combine(uploadDirectory, fileName), bytes, httpContext.RequestAborted);
    return Results.Ok(new { imageUrl = $"/uploads/posts/{fileName}" });
});

app.MapPatch("/api/posts/{id:int}", async (int id, UpdatePostRequest request, HttpContext httpContext, AppDbContext db) =>
{
    var user = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (user == null) return Results.Unauthorized();
    var post = await db.Posts.FirstOrDefaultAsync(p => p.Id == id && p.AuthorId == user.Id && !p.IsAutoNews);
    if (post == null) return Results.NotFound(new { message = "Your post was not found." });
    if (string.IsNullOrWhiteSpace(request.SinhalaTitle) || request.SinhalaTitle.Trim().Length > 500 || string.IsNullOrWhiteSpace(request.SinhalaSummary) || request.SinhalaSummary.Length > 10000)
        return Results.BadRequest(new { message = "A title (up to 500 characters) and summary (up to 10,000 characters) are required." });
    if (request.SinhalaContent?.Length > 100000) return Results.BadRequest(new { message = "Article content is too long." });
    post.SinhalaTitle = request.SinhalaTitle.Trim();
    post.SinhalaSummary = request.SinhalaSummary.Trim();
    post.SinhalaContent = string.IsNullOrWhiteSpace(request.SinhalaContent) ? null : request.SinhalaContent.Trim();
    post.Tag = NormalizeTag(request.Tag);
    post.Link = NormalizeOptionalHttpUrl(request.Link);
    post.ImageUrl = NormalizeOptionalHttpUrl(request.ImageUrl, allowRelativeUpload: true);
    post.Status = "Pending";
    await db.SaveChangesAsync();
    return Results.Ok(new { id = post.Id, status = post.Status, message = "Your edit was submitted for admin review." });
});

app.MapDelete("/api/posts/{id:int}", async (int id, HttpContext httpContext, AppDbContext db) =>
{
    var user = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (user == null) return Results.Unauthorized();
    var post = await db.Posts.FirstOrDefaultAsync(p => p.Id == id && p.AuthorId == user.Id && !p.IsAutoNews);
    if (post == null) return Results.NotFound(new { message = "Your post was not found." });
    db.Posts.Remove(post);
    await db.SaveChangesAsync();
    return Results.Ok(new { message = "Post deleted." });
});

app.MapPatch("/api/comments/{id:int}", async (int id, CreateCommentRequest request, HttpContext httpContext, AppDbContext db) =>
{
    var user = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (user == null) return Results.Unauthorized();
    var comment = await db.Comments.FirstOrDefaultAsync(c => c.Id == id && c.UserId == user.Id);
    if (comment == null) return Results.NotFound(new { message = "Your comment was not found." });
    var content = request.Content?.Trim();
    if (string.IsNullOrWhiteSpace(content) || content.Length > 2000) return Results.BadRequest(new { message = "Comment must be between 1 and 2,000 characters." });
    comment.Content = content;
    await db.SaveChangesAsync();
    return Results.Ok(new { id = comment.Id, content = comment.Content, updatedAt = DateTime.UtcNow });
});

app.MapDelete("/api/comments/{id:int}", async (int id, HttpContext httpContext, AppDbContext db) =>
{
    var user = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (user == null) return Results.Unauthorized();
    var comment = await db.Comments.FirstOrDefaultAsync(c => c.Id == id && c.UserId == user.Id);
    if (comment == null) return Results.NotFound(new { message = "Your comment was not found." });
    db.Comments.Remove(comment);
    await db.SaveChangesAsync();
    return Results.Ok(new { message = "Comment deleted." });
});

app.MapPost("/api/reports", async (CreateReportRequest request, HttpContext httpContext, AppDbContext db) =>
{
    var user = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (user == null) return Results.Unauthorized();
    if (request.PostId.HasValue == request.CommentId.HasValue) return Results.BadRequest(new { message = "Choose one post or comment to report." });
    var reason = request.Reason?.Trim();
    if (string.IsNullOrWhiteSpace(reason) || reason.Length > 500) return Results.BadRequest(new { message = "Add a reason (up to 500 characters)." });
    if (request.PostId.HasValue && !await db.Posts.AnyAsync(p => p.Id == request.PostId && p.Status == "Approved")) return Results.NotFound();
    if (request.CommentId.HasValue && !await db.Comments.AnyAsync(c => c.Id == request.CommentId)) return Results.NotFound();
    if (await db.PostReports.AnyAsync(r => r.ReporterUserId == user.Id && r.Status == "Open" && r.PostId == request.PostId && r.CommentId == request.CommentId))
        return Results.Conflict(new { message = "You have already reported this content. The moderation team will review it." });
    var report = new PostReport { ReporterUserId = user.Id, PostId = request.PostId, CommentId = request.CommentId, Reason = reason, CreatedAt = DateTime.UtcNow };
    db.PostReports.Add(report);
    await db.SaveChangesAsync();
    return Results.Created($"/api/reports/{report.Id}", new { report.Id, report.Status });
});

// POST /api/posts/{id}/like: Toggle the current user's like on an approved post.
app.MapPost("/api/posts/{id:int}/like", async (int id, HttpContext httpContext, AppDbContext db) =>
{
    var user = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (user == null) return Results.Unauthorized();

    var post = await db.Posts.FirstOrDefaultAsync(p => p.Id == id && p.Status == "Approved");
    if (post == null) return Results.NotFound(new { message = "Post not found." });

    var existingLike = await db.PostLikes.FirstOrDefaultAsync(l => l.PostId == id && l.UserId == user.Id);
    var liked = existingLike == null;
    if (existingLike != null)
    {
        db.PostLikes.Remove(existingLike);
    }
    else
    {
        db.PostLikes.Add(new PostLike { PostId = id, UserId = user.Id, CreatedAt = DateTime.UtcNow });
        if (post.AuthorId.HasValue && post.AuthorId.Value != user.Id &&
            (await db.NotificationPreferences.FindAsync(post.AuthorId.Value))?.LikesEnabled != false)
        {
            db.Notifications.Add(new Notification
            {
                RecipientUserId = post.AuthorId.Value,
                ActorUserId = user.Id,
                PostId = post.Id,
                Type = "Like",
                Preview = post.SinhalaTitle.Length > 300 ? post.SinhalaTitle[..300] : post.SinhalaTitle,
                CreatedAt = DateTime.UtcNow
            });
        }
    }
    await db.SaveChangesAsync();

    var likeCount = await db.PostLikes.CountAsync(l => l.PostId == id);
    return Results.Ok(new { postId = id, liked, likeCount });
});

// POST /api/posts/{id}/comments (Authenticated users can comment on any approved post)
app.MapPost("/api/posts/{id:int}/comments", async (int id, CreateCommentRequest req, HttpContext httpContext, AppDbContext db) =>
{
    var currentUser = await GetAuthenticatedActiveUserAsync(httpContext, db);
    if (currentUser == null)
    {
        return httpContext.User.Identity?.IsAuthenticated == true
            ? Results.Json(new { message = "Your account has been deactivated. Please contact an administrator." }, statusCode: StatusCodes.Status403Forbidden)
            : Results.Unauthorized();
    }

    if (string.IsNullOrWhiteSpace(req.Content))
    {
        return Results.BadRequest(new { message = "Comment content cannot be empty." });
    }

    var content = req.Content.Trim();
    if (content.Length > 2000)
    {
        return Results.BadRequest(new { message = "Comment content cannot exceed 2,000 characters." });
    }

    var post = await db.Posts.FindAsync(id);
    if (post == null)
    {
        return Results.NotFound(new { message = "Post not found." });
    }

    if (post.Status != "Approved")
    {
        return Results.BadRequest(new { message = "Comments can only be added to approved posts." });
    }

    var comment = new Comment
    {
        PostId = id,
        UserId = currentUser.Id,
        Content = content,
        CreatedAt = DateTime.UtcNow
    };

    db.Comments.Add(comment);
    if (post.AuthorId.HasValue && post.AuthorId.Value != currentUser.Id &&
        (await db.NotificationPreferences.FindAsync(post.AuthorId.Value))?.CommentsEnabled != false)
    {
        db.Notifications.Add(new Notification
        {
            RecipientUserId = post.AuthorId.Value,
            ActorUserId = currentUser.Id,
            PostId = post.Id,
            Type = "Comment",
            Preview = content.Length > 300 ? content[..300] : content,
            CreatedAt = DateTime.UtcNow
        });
    }
    await db.SaveChangesAsync();

    return Results.Created($"/api/posts/{id}/comments/{comment.Id}", new
    {
        id = comment.Id,
        postId = comment.PostId,
        content = comment.Content,
        createdAt = comment.CreatedAt,
        user = new
        {
            id = currentUser.Id,
            displayName = currentUser.DisplayName,
            username = currentUser.Username,
            profileImageUrl = currentUser.ProfileImageUrl
        }
    });
});

// ==========================================
// Admin Endpoints (Require Role == "Admin")
// ==========================================
var admin = app.MapGroup("/api/admin").RequireAuthorization("AdminOnly");

admin.MapGet("/news-sync/status", (NewsUpdaterService newsUpdater) => Results.Ok(newsUpdater.GetStatus()));

admin.MapGet("/news-health", async (AppDbContext db, CancellationToken cancellationToken) =>
{
    var now = DateTime.UtcNow;
    var freshAfter = now.AddDays(-30);
    var sources = await db.NewsSources.AsNoTracking()
        .OrderBy(source => source.Name)
        .Select(source => new
        {
            id = source.Id,
            source.Name,
            source.FeedUrl,
            source.Tag,
            source.IsEnabled,
            source.LastCheckedAt,
            source.LastItemCount,
            source.LastError
        })
        .ToListAsync(cancellationToken);
    var autoNews = db.Posts.AsNoTracking().Where(post => post.IsAutoNews && post.FeedType == "Tech");
    return Results.Ok(new
    {
        checkedAt = now,
        freshnessDays = 30,
        totalStories = await autoNews.CountAsync(cancellationToken),
        freshStories = await autoNews.CountAsync(post => post.CreatedAt >= freshAfter, cancellationToken),
        staleStories = await autoNews.CountAsync(post => post.CreatedAt < freshAfter, cancellationToken),
        storiesMissingImages = await autoNews.CountAsync(post => post.ImageUrl == null || post.ImageUrl == "", cancellationToken),
        publisherImages = await autoNews.CountAsync(post => post.ImageUrl != null && post.ImageUrl.StartsWith("/uploads/articles/publishers/"), cancellationToken),
        generatedImages = await autoNews.CountAsync(post => post.ImageUrl != null && post.ImageUrl.StartsWith("/uploads/articles/generated/"), cancellationToken),
        remoteImages = await autoNews.CountAsync(post => post.ImageUrl != null && (post.ImageUrl.StartsWith("http://") || post.ImageUrl.StartsWith("https://")), cancellationToken),
        enabledSources = sources.Count(source => source.IsEnabled),
        sourcesNeedingAttention = sources.Count(source => source.IsEnabled &&
            (source.LastError != null || !source.LastCheckedAt.HasValue || source.LastCheckedAt.Value < now.AddMinutes(-45))),
        sources
    });
});

admin.MapPost("/news-sync/start", async (NewsUpdaterService newsUpdater, CancellationToken cancellationToken) =>
{
    await newsUpdater.SetEnabledAsync(true, cancellationToken);
    var queued = newsUpdater.QueueRefresh();
    return Results.Ok(new { queued, status = newsUpdater.GetStatus() });
});

admin.MapPost("/news-sync/stop", async (NewsUpdaterService newsUpdater, CancellationToken cancellationToken) =>
{
    await newsUpdater.SetEnabledAsync(false, cancellationToken);
    return Results.Ok(newsUpdater.GetStatus());
});

admin.MapPost("/news-sync/refresh", (NewsUpdaterService newsUpdater) =>
{
    var queued = newsUpdater.QueueRefresh();
    return queued
        ? Results.Accepted("/api/admin/news-sync/status", new { queued, status = newsUpdater.GetStatus() })
        : Results.Conflict(new { queued, message = "A news refresh is already running.", status = newsUpdater.GetStatus() });
});

admin.MapGet("/news-sources", async (AppDbContext db) => Results.Ok(await db.NewsSources
    .AsNoTracking()
    .OrderBy(source => source.Name)
    .Select(source => new
    {
        id = source.Id,
        name = source.Name,
        feedUrl = source.FeedUrl,
        tag = source.Tag,
        isEnabled = source.IsEnabled,
        lastCheckedAt = source.LastCheckedAt,
        lastItemCount = source.LastItemCount,
        lastError = source.LastError
    })
    .ToListAsync()));

admin.MapPost("/news-sources/test", async (TestNewsSourceRequest request, NewsUpdaterService newsUpdater, CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(request.FeedUrl)) return Results.BadRequest(new { message = "Enter a public HTTPS feed or website URL." });
    var result = await newsUpdater.TestFeedAsync(request.FeedUrl.Trim(), cancellationToken);
    return result.IsValid ? Results.Ok(result) : Results.BadRequest(result);
});

admin.MapPost("/news-sources/add-built-in-websites", async (AppDbContext db, CancellationToken cancellationToken) =>
{
    var existingUrls = await db.NewsSources.Select(source => source.FeedUrl).ToListAsync(cancellationToken);
    var additions = NewsUpdaterService.DefaultSources
        .Where(source => source.Name.EndsWith("· Website", StringComparison.Ordinal) &&
                         !existingUrls.Contains(source.FeedUrl, StringComparer.OrdinalIgnoreCase))
        .Select(source => new NewsSource
        {
            Name = source.Name,
            FeedUrl = source.FeedUrl,
            Tag = source.Tag,
            IsEnabled = true,
            CreatedAt = DateTime.UtcNow
        })
        .ToList();
    if (additions.Count == 0)
        return Results.Ok(new { addedCount = 0, message = "All built-in website sources are already configured." });

    db.NewsSources.AddRange(additions);
    await db.SaveChangesAsync(cancellationToken);
    return Results.Ok(new { addedCount = additions.Count, message = "Website sources added. Select Fetch news now to import their latest stories." });
});

admin.MapPost("/news-sources", async (NewsSourceRequest request, AppDbContext db, NewsUpdaterService newsUpdater, CancellationToken cancellationToken) =>
{
    var name = request.Name?.Trim();
    var feedUrl = request.FeedUrl?.Trim();
    var tag = string.IsNullOrWhiteSpace(request.Tag) ? "#Tech" : request.Tag.Trim();
    if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || string.IsNullOrWhiteSpace(feedUrl) || feedUrl.Length > 1000 || tag.Length > 50 || !tag.StartsWith('#'))
        return Results.BadRequest(new { message = "Provide a source name, public HTTPS feed or website URL, and a topic tag such as #AI or #Tech." });

    var test = await newsUpdater.TestFeedAsync(feedUrl, cancellationToken);
    if (!test.IsValid) return Results.BadRequest(new { message = test.Error });
    if (await db.NewsSources.AnyAsync(source => source.FeedUrl == feedUrl, cancellationToken))
        return Results.Conflict(new { message = "That feed URL is already configured." });

    var source = new NewsSource { Name = name, FeedUrl = feedUrl, Tag = tag, IsEnabled = request.IsEnabled ?? true };
    db.NewsSources.Add(source);
    await db.SaveChangesAsync(cancellationToken);
    return Results.Created($"/api/admin/news-sources/{source.Id}", new { source.Id, source.Name, source.FeedUrl, source.Tag, source.IsEnabled, test.ItemCount });
});

admin.MapPut("/news-sources/{id:int}", async (int id, NewsSourceRequest request, AppDbContext db, NewsUpdaterService newsUpdater, CancellationToken cancellationToken) =>
{
    var source = await db.NewsSources.FindAsync([id], cancellationToken);
    if (source == null) return Results.NotFound(new { message = "News source not found." });
    var name = request.Name?.Trim();
    var feedUrl = request.FeedUrl?.Trim();
    var tag = string.IsNullOrWhiteSpace(request.Tag) ? source.Tag : request.Tag.Trim();
    if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || string.IsNullOrWhiteSpace(feedUrl) || feedUrl.Length > 1000 || tag.Length > 50 || !tag.StartsWith('#'))
        return Results.BadRequest(new { message = "Provide a source name, public HTTPS feed or website URL, and a topic tag such as #AI or #Tech." });

    if (await db.NewsSources.AnyAsync(item => item.Id != id && item.FeedUrl == feedUrl, cancellationToken))
        return Results.Conflict(new { message = "That feed URL is already configured." });
    if (!string.Equals(source.FeedUrl, feedUrl, StringComparison.Ordinal))
    {
        var test = await newsUpdater.TestFeedAsync(feedUrl, cancellationToken);
        if (!test.IsValid) return Results.BadRequest(new { message = test.Error });
    }

    source.Name = name;
    source.FeedUrl = feedUrl;
    source.Tag = tag;
    if (request.IsEnabled.HasValue) source.IsEnabled = request.IsEnabled.Value;
    source.LastError = null;
    await db.SaveChangesAsync(cancellationToken);
    return Results.Ok(new { source.Id, source.Name, source.FeedUrl, source.Tag, source.IsEnabled });
});

admin.MapDelete("/news-sources/{id:int}", async (int id, AppDbContext db) =>
{
    var source = await db.NewsSources.FindAsync(id);
    if (source == null) return Results.NotFound(new { message = "News source not found." });
    db.NewsSources.Remove(source);
    await db.SaveChangesAsync();
    return Results.Ok(new { message = "Source removed. Previously fetched stories are unchanged." });
});

admin.MapPatch("/news-sources/{id:int}/enabled", async (int id, SetNewsSourceEnabledRequest request, AppDbContext db) =>
{
    var source = await db.NewsSources.FindAsync(id);
    if (source == null) return Results.NotFound(new { message = "News source not found." });
    source.IsEnabled = request.IsEnabled;
    await db.SaveChangesAsync();
    return Results.Ok(new { source.Id, source.IsEnabled });
});

admin.MapGet("/news", async (AppDbContext db, int page = 1, int pageSize = 30) =>
{
    page = Math.Max(1, page);
    pageSize = Math.Clamp(pageSize, 1, 100);
    var query = db.Posts.AsNoTracking().Where(post => post.IsAutoNews && post.FeedType == "Tech");
    var total = await query.CountAsync();
    var items = await query.OrderByDescending(post => post.CreatedAt).ThenByDescending(post => post.Id)
        .Skip((page - 1) * pageSize).Take(pageSize)
        .Select(post => new { id = post.Id, title = post.SinhalaTitle, summary = post.SinhalaSummary, source = post.Source, link = post.Link, imageUrl = post.ImageUrl, imageIsAiGenerated = post.ImageUrl != null && post.ImageUrl.StartsWith("/uploads/articles/generated/"), publishedAt = post.CreatedAt, tag = post.Tag, status = post.Status, createdAt = post.CreatedAt })
        .ToListAsync();
    return Results.Ok(new { items, total, page, pageSize });
});

admin.MapGet("/community-posts", async (AppDbContext db, int page = 1, int pageSize = 20) =>
{
    page = Math.Max(1, page);
    pageSize = Math.Clamp(pageSize, 1, 50);
    var query = db.Posts.AsNoTracking().Where(post => !post.IsAutoNews && post.Status != "Pending");
    var total = await query.CountAsync();
    var items = await query.OrderByDescending(post => post.CreatedAt).ThenByDescending(post => post.Id)
        .Skip((page - 1) * pageSize).Take(pageSize)
        .Select(post => new
        {
            id = post.Id,
            title = post.SinhalaTitle,
            summary = post.SinhalaSummary,
            imageUrl = post.ImageUrl,
            link = post.Link,
            tag = post.Tag,
            status = post.Status,
            createdAt = post.CreatedAt,
            author = post.Author == null ? null : new { id = post.Author.Id, displayName = post.Author.DisplayName, username = post.Author.Username },
            comments = post.Comments.OrderByDescending(comment => comment.CreatedAt).Take(20)
                .Select(comment => new { id = comment.Id, content = comment.Content, createdAt = comment.CreatedAt, user = comment.User.DisplayName, username = comment.User.Username })
                .ToList()
        })
        .ToListAsync();
    return Results.Ok(new { items, total, page, pageSize });
});

admin.MapPatch("/community-posts/{id:int}/visibility", async (int id, SetNewsVisibilityRequest request, AppDbContext db) =>
{
    var post = await db.Posts.FirstOrDefaultAsync(item => item.Id == id && !item.IsAutoNews && item.Status != "Pending");
    if (post == null) return Results.NotFound(new { message = "Community post not found." });
    post.Status = request.Visible ? "Approved" : "Hidden";
    await db.SaveChangesAsync();
    return Results.Ok(new { post.Id, post.Status });
});

admin.MapPatch("/news/{id:int}/visibility", async (int id, SetNewsVisibilityRequest request, AppDbContext db) =>
{
    var post = await db.Posts.FirstOrDefaultAsync(item => item.Id == id && item.IsAutoNews && item.FeedType == "Tech");
    if (post == null) return Results.NotFound(new { message = "Imported news story not found." });
    post.Status = request.Visible ? "Approved" : "Hidden";
    await db.SaveChangesAsync();
    return Results.Ok(new { post.Id, post.Status });
});

admin.MapDelete("/news/{id:int}", async (int id, AppDbContext db) =>
{
    var post = await db.Posts.FirstOrDefaultAsync(item => item.Id == id && item.IsAutoNews && item.FeedType == "Tech");
    if (post == null) return Results.NotFound(new { message = "Imported news story not found." });
    db.Posts.Remove(post);
    await db.SaveChangesAsync();
    return Results.Ok(new { message = "Imported news story deleted.", id });
});

admin.MapGet("/insights", async (AppDbContext db) =>
{
    var since = DateTime.UtcNow.AddDays(-30);
    return Results.Ok(new
    {
        totalUsers = await db.Users.CountAsync(u => u.Role != "Admin"),
        activeUsers = await db.Users.CountAsync(u => u.Role != "Admin" && u.IsActive),
        newUsersLast30Days = await db.Users.CountAsync(u => u.Role != "Admin" && u.CreatedAt >= since),
        totalPosts = await db.Posts.CountAsync(p => p.Status == "Approved"),
        pendingPosts = await db.Posts.CountAsync(p => p.Status == "Pending"),
        postsLast30Days = await db.Posts.CountAsync(p => p.CreatedAt >= since && p.Status == "Approved"),
        totalComments = await db.Comments.CountAsync(),
        openReports = await db.PostReports.CountAsync(r => r.Status == "Open"),
        popularTopics = await db.Posts.Where(p => p.Status == "Approved").GroupBy(p => p.Tag)
            .Select(group => new { topic = group.Key, posts = group.Count() }).OrderByDescending(group => group.posts).Take(5).ToListAsync()
    });
});

admin.MapGet("/reports", async (AppDbContext db) =>
{
    var reports = await db.PostReports.AsNoTracking().OrderBy(r => r.Status).ThenByDescending(r => r.CreatedAt)
        .Select(r => new
        {
            id = r.Id, reporterUserId = r.ReporterUserId, postId = r.PostId, commentId = r.CommentId,
            reason = r.Reason, status = r.Status, createdAt = r.CreatedAt,
            postTitle = r.PostId.HasValue ? db.Posts.Where(p => p.Id == r.PostId.Value).Select(p => p.SinhalaTitle).FirstOrDefault() : null,
            commentContent = r.CommentId.HasValue ? db.Comments.Where(c => c.Id == r.CommentId.Value).Select(c => c.Content).FirstOrDefault() : null,
            reporter = db.Users.Where(u => u.Id == r.ReporterUserId).Select(u => u.Username).FirstOrDefault()
        }).ToListAsync();
    return Results.Ok(reports);
});

admin.MapPatch("/reports/{id:int}/resolve", async (int id, AppDbContext db) =>
{
    var report = await db.PostReports.FindAsync(id);
    if (report == null) return Results.NotFound();
    report.Status = "Resolved";
    report.ResolvedAt = DateTime.UtcNow;
    await db.SaveChangesAsync();
    return Results.Ok(new { report.Id, report.Status, report.ResolvedAt });
});

admin.MapDelete("/reports/{id:int}/content", async (int id, AppDbContext db) =>
{
    var report = await db.PostReports.FindAsync(id);
    if (report == null) return Results.NotFound();
    if (report.PostId.HasValue)
    {
        var post = await db.Posts.FindAsync(report.PostId.Value);
        if (post != null) db.Posts.Remove(post);
    }
    else if (report.CommentId.HasValue)
    {
        var comment = await db.Comments.FindAsync(report.CommentId.Value);
        if (comment != null) db.Comments.Remove(comment);
    }
    report.Status = "Resolved";
    report.ResolvedAt = DateTime.UtcNow;
    await db.SaveChangesAsync();
    return Results.Ok(new { message = "Reported content removed and report resolved." });
});

// GET /api/admin/users: List all users
admin.MapGet("/users", async (AppDbContext db) =>
{
    var users = await db.Users
        .AsNoTracking()
        .OrderBy(u => u.Id)
        .Select(u => new
        {
            id = u.Id,
            displayName = u.DisplayName,
            username = u.Username,
            profileImageUrl = u.ProfileImageUrl,
            bio = u.Bio,
            location = u.Location,
            role = u.Role,
            isActive = u.IsActive,
            createdAt = u.CreatedAt
        })
        .ToListAsync();

    return Results.Ok(users);
});

// PATCH /api/admin/users/{id}/toggle-active: Activate or deactivate a user
admin.MapPatch("/users/{id:int}/toggle-active", async (int id, HttpContext httpContext, AppDbContext db) =>
{
    var currentUserIdClaim = httpContext.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if (int.TryParse(currentUserIdClaim, out var currentUserId) && currentUserId == id)
    {
        return Results.BadRequest(new { message = "You cannot toggle activation on your own account." });
    }

    var user = await db.Users.FindAsync(id);
    if (user == null)
    {
        return Results.NotFound(new { message = "User not found." });
    }

    user.IsActive = !user.IsActive;
    await db.SaveChangesAsync();

    return Results.Ok(new
    {
        id = user.Id,
        displayName = user.DisplayName,
        username = user.Username,
        profileImageUrl = user.ProfileImageUrl,
        bio = user.Bio,
        location = user.Location,
        role = user.Role,
        isActive = user.IsActive,
        createdAt = user.CreatedAt
    });
});

// GET /api/admin/posts/pending: List all Pending user posts
admin.MapGet("/posts/pending", async (AppDbContext db) =>
{
    var pendingPosts = await db.Posts
        .AsNoTracking()
        .Where(p => p.Status == "Pending" && p.FeedType == "Tech")
        .OrderByDescending(p => p.CreatedAt)
        .Select(p => new
        {
            id = p.Id,
            sinhalaTitle = p.SinhalaTitle,
            sinhalaSummary = p.SinhalaSummary,
            sinhalaContent = p.SinhalaContent,
            imageUrl = p.ImageUrl,
            source = p.Source,
            link = p.Link,
            tag = p.Tag,
            isAutoNews = p.IsAutoNews,
            status = p.Status,
            createdAt = p.CreatedAt,
            author = p.Author == null ? null : new
            {
                id = p.Author.Id,
                displayName = p.Author.DisplayName,
                username = p.Author.Username,
                profileImageUrl = p.Author.ProfileImageUrl,
                bio = p.Author.Bio,
                location = p.Author.Location,
                websiteUrl = p.Author.WebsiteUrl
            }
        })
        .ToListAsync();

    return Results.Ok(pendingPosts);
});

// PATCH /api/admin/posts/{id}/approve: Approve a pending post
admin.MapPatch("/posts/{id:int}/approve", async (int id, AppDbContext db) =>
{
    var post = await db.Posts.Include(p => p.Author).FirstOrDefaultAsync(p => p.Id == id);
    if (post == null)
    {
        return Results.NotFound(new { message = "Post not found." });
    }

    if (post.FeedType == "Latest") return Results.Conflict(new { message = "Use Telegram Sources moderation to verify redistribution permission before publishing." });
    post.Status = "Approved";
    await db.SaveChangesAsync();

    return Results.Ok(new
    {
        id = post.Id,
        sinhalaTitle = post.SinhalaTitle,
        sinhalaSummary = post.SinhalaSummary,
        sinhalaContent = post.SinhalaContent,
        imageUrl = post.ImageUrl,
        source = post.Source,
        link = post.Link,
        tag = post.Tag,
        isAutoNews = post.IsAutoNews,
        status = post.Status,
        createdAt = post.CreatedAt,
        author = post.Author == null ? null : new
        {
            id = post.Author.Id,
            displayName = post.Author.DisplayName,
            username = post.Author.Username,
            profileImageUrl = post.Author.ProfileImageUrl,
            bio = post.Author.Bio,
            location = post.Author.Location,
            websiteUrl = post.Author.WebsiteUrl
        }
    });
});

// DELETE /api/admin/posts/{id}: Delete/reject any post
admin.MapDelete("/posts/{id:int}", async (int id, AppDbContext db) =>
{
    var post = await db.Posts.FindAsync(id);
    if (post == null)
    {
        return Results.NotFound(new { message = "Post not found." });
    }

    db.Posts.Remove(post);
    await db.SaveChangesAsync();

    return Results.Ok(new { message = "Post deleted successfully.", id });
});

// DELETE /api/admin/comments/{id}: Delete any comment
admin.MapDelete("/comments/{id:int}", async (int id, AppDbContext db) =>
{
    var comment = await db.Comments.FindAsync(id);
    if (comment == null)
    {
        return Results.NotFound(new { message = "Comment not found." });
    }

    db.Comments.Remove(comment);
    await db.SaveChangesAsync();

    return Results.Ok(new { message = "Comment deleted successfully.", id });
});

app.Run();

static string GetClientRateLimitKey(HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "unknown-client";

static bool IsStrongAdminPassword(string password)
{
    return password.Length >= 16 &&
        !password.Any(char.IsWhiteSpace) &&
        password.Any(char.IsUpper) &&
        password.Any(char.IsLower) &&
        password.Any(char.IsDigit) &&
        password.Any(character => !char.IsLetterOrDigit(character));
}

static async Task<bool> SendConfiguredEmailAsync(IConfiguration configuration, string recipient, string subject, string body, CancellationToken cancellationToken)
{
    var host = configuration["Smtp:Host"];
    var sender = configuration["Smtp:From"];
    if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(sender)) return false;
    try
    {
        using var message = new System.Net.Mail.MailMessage(sender, recipient, subject, body);
        using var client = new System.Net.Mail.SmtpClient(host, int.TryParse(configuration["Smtp:Port"], out var port) ? port : 587)
        {
            EnableSsl = !string.Equals(configuration["Smtp:EnableSsl"], "false", StringComparison.OrdinalIgnoreCase),
            Credentials = string.IsNullOrWhiteSpace(configuration["Smtp:Username"]) ? null : new System.Net.NetworkCredential(configuration["Smtp:Username"], configuration["Smtp:Password"])
        };
        await client.SendMailAsync(message, cancellationToken);
        return true;
    }
    catch (Exception ex) when (ex is System.Net.Mail.SmtpException or InvalidOperationException or ArgumentException)
    {
        return false;
    }
}

static string? DetectImageExtension(byte[] bytes)
{
    if (bytes.Length >= 8 && bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return ".png";
    if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return ".jpg";
    if (bytes.Length >= 12 &&
        bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) &&
        bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8)) return ".webp";
    return null;
}

static bool FixedTimeEquals(string expected, string actual)
{
    var expectedBytes = Encoding.UTF8.GetBytes(expected);
    var actualBytes = Encoding.UTF8.GetBytes(actual);
    return expectedBytes.Length == actualBytes.Length && CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
}

// Helper method to retrieve authenticated and active user
static async Task<User?> GetAuthenticatedActiveUserAsync(HttpContext context, AppDbContext db)
{
    if (context.User.Identity?.IsAuthenticated != true)
    {
        return null;
    }

    var userIdClaim = context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if (string.IsNullOrEmpty(userIdClaim) || !int.TryParse(userIdClaim, out var userId))
    {
        return null;
    }

    var user = await db.Users.FindAsync(userId);
    if (user == null || !user.IsActive)
    {
        return null;
    }

    return user;
}

// Helper method to normalize tags to #AI, #Tech, or #Community
static string NormalizeTag(string? rawTag)
{
    if (string.IsNullOrWhiteSpace(rawTag)) return "#Community";
    var trimmed = rawTag.Trim();
    if (!trimmed.StartsWith('#')) trimmed = "#" + trimmed;

    if (string.Equals(trimmed, "#AI", StringComparison.OrdinalIgnoreCase)) return "#AI";
    if (string.Equals(trimmed, "#Tech", StringComparison.OrdinalIgnoreCase)) return "#Tech";
    if (string.Equals(trimmed, "#Community", StringComparison.OrdinalIgnoreCase)) return "#Community";

    return "#Community";
}

static string? NormalizeOptionalHttpUrl(string? value, bool allowRelativeUpload = false)
{
    if (string.IsNullOrWhiteSpace(value)) return null;
    var trimmed = value.Trim();
    if (allowRelativeUpload && trimmed.StartsWith("/uploads/posts/", StringComparison.Ordinal) &&
        !trimmed.Contains("..", StringComparison.Ordinal)) return trimmed;
    return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) ? uri.ToString() : null;
}

public partial class Program { }
