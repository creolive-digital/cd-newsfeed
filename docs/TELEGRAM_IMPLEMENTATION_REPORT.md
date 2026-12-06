# Telegram integration implementation report

## Outcome

Implemented a disabled-by-default Telegram Latest News module alongside the existing RSS Tech News feed. It uses the existing .NET application, SQL Server database, authentication, Post IDs/social relationships, SignalR hub and frontend. No production deployment or production secret changes were performed. Live Telegram acceptance remains pending dedicated-account authentication and publisher-approved sources.

## Delivered behavior

- Independent Latest News section, publicly readable without Telegram or website registration; existing social actions require the existing website account.
- MTProto public broadcast-channel access using WTelegramClient, with no bot installation requirement and no private/protected-content bypass.
- Terminal-only authentication utility supporting OTP and two-step verification, persistent sessions, private file permissions, owner locking, status and reconnection. The browser never submits Telegram credentials.
- Admin Telegram Sources management with normalized inputs, stable identity resolution, duplicate prevention, permission evidence, categories/languages, enabled/disabled state, polling/batch/initial/retention settings, priority, manual sync and connectivity tests.
- Independent bounded synchronization, durable watermarks/backfill cursors, album grouping, unsupported/protected-content filtering, safe original captions/entities, media download, duplicate protection, edits/deletion reconciliation, exponential retries, persisted flood waits, cancellation and shutdown handling.
- Publication moderation, global/channel auto-publishing switches, takedown suppression, report integration, permission revocation and source retirement.
- Controlled local media storage with size/type/dimension/complete-decode validation, deterministic names, lossless WebP or PNG, uncropped full images, thumbnails, duplicate reuse and retention/orphan cleanup.
- Separate LatestNewsChanged notifications, reconnect/periodic recovery, deduplication and a non-disruptive new-post banner.
- Responsive light/dark frontend with safe Unicode captions, gallery/lightbox, expandable text, filtering, pagination, lazy images, skeletons and empty/error states.
- CI browser verification and persistent-directory provisioning while preserving existing ports, backups and deployment steps.

## Architecture decisions

`Post` remains the interaction/moderation entity. Its additive FeedType field defaults existing data to Tech; Telegram metadata is kept separately rather than duplicating likes, comments and bookmarks. Telegram channels are separate from RSS NewsSource because their permissions, stable identity, MTProto access and synchronization controls differ. Existing NewsSource and NewsFetcherState remain RSS-specific.

One metadata item represents an album; media rows carry individual message IDs. Database unique indexes enforce identity. Per-group atomic SaveChanges plus persistent cursors and idempotency recover partial attempts. An operation lock prevents concurrent source sync/moderation/permission races. WTelegram has a single active client and session owner. Network errors and logs are sanitized.

Unconfirmed sources are link-only metadata; downloading requires recorded authorization. Edits of manually moderated published stories return to Pending. Takedowns retain suppression tombstones and clear captions/media so later edits cannot resurrect removed material. Retention archives social records and removes media references. Source removal retires identity rather than erasing the deduplication history.

SkiaSharp was selected after package verification found that ImageSharp's current Release build required a license. ImageSharp was removed; no license key or paid storage dependency is introduced. Only supported Telegram photo media is processed; animation is rejected rather than flattened.

## New files

| Files | Purpose |
|---|---|
| Models/TelegramModels.cs | Channel/category/metadata/media/state/history entities and request DTOs |
| Services/TelegramOptions.cs | Configurable defaults and channel input normalization |
| Services/ITelegramGateway.cs | Mockable MTProto contracts and safe result/error types |
| Services/TelegramSession.cs | Private session ownership and terminal authentication |
| Services/WTelegramGateway.cs | WTelegram adapter, reads/downloads/reconnection/update hints |
| Services/TelegramMediaStorage.cs | Replaceable storage abstraction and validated local images |
| Services/TelegramNewsUpdaterService.cs | Independent scheduler, import/reconciliation/backoff/cleanup |
| Services/TelegramNewsEndpoints.cs | Public feed/media and protected admin routes |
| Data/Migrations/20261206161249_AddTelegramNews.cs | Additive database upgrade and explicit Down definition |
| Data/Migrations/20261206161249_AddTelegramNews.Designer.cs | Generated EF target model |
| NewsFeed.Tests/TelegramTestSupport.cs | Fake gateway and isolated test fixture |
| NewsFeed.Tests/TelegramSyncTests.cs | Sync/media/reliability/normalization checks |
| NewsFeed.Tests/TelegramIntegrationTests.cs | Public/admin/social/security/RSS API checks |
| NewsFeed.Tests/TelegramSignalRTests.cs | Event separation and SQL/model/migration generation checks |
| wwwroot/js/telegram-news.js | Latest News browser behavior |
| wwwroot/js/telegram-admin.js | Telegram Sources admin controls |
| wwwroot/css/telegram-news.css | Existing-theme responsive news styles |
| playwright.config.cjs | Isolated browser-test server and desktop/mobile projects |
| tests/browser/telegram-news.spec.cjs | Mocked browser interactions and screenshots |
| docs/telegram-api-contract.md | Route, validation and event contract |
| docs/TELEGRAM_NEWS_INTEGRATION.md | Administrator setup, configuration, deployment and rollback guide |
| docs/TELEGRAM_IMPLEMENTATION_REPORT.md | This technical report |

`docs/screenshots/telegram-*.png` contains reviewed browser fixtures, not real Telegram content or credentials.

## Existing files changed

| File | Change |
|---|---|
| Program.cs | CLI entry point, dependency registrations, rate limiting, startup seeding, routes, Tech query isolation and legacy moderation guards; delayed DB provider selection to honor test configuration |
| Models/Post.cs | FeedType and Telegram metadata navigation |
| Data/AppDbContext.cs | Tables/relationships/indexes, source concurrency, separate events, legacy takedown suppression |
| Data/Migrations/AppDbContextModelSnapshot.cs | Generated updated schema |
| Services/NewsUpdaterService.cs | Restrict RSS duplicate/image-backfill queries to Tech items |
| Services/FeedHub.cs | Add Latest News group without replacing existing groups |
| NewsFeed.Tests/NewsFeedApplicationFactory.cs | Allow specialized fake-Telegram fixture |
| wwwroot/index.html | News section navigation/filter controls and integration hooks |
| wwwroot/admin/index.html | Telegram Sources management section |
| wwwroot/sw.js | New assets and cache version; existing API cache bypass retained |
| wwwroot/css/app.css, scripts/copy-fonts.cjs | Bundle Tamil font support with the existing self-hosted fonts |
| appsettings.example.json | Non-secret Telegram configuration examples |
| cd-newsfeed.csproj | Packages and private/generated artifact publish exclusions |
| package.json / package-lock.json | Playwright test dependency and test:ui command |
| .github/workflows/ci-cd.yml | Browser checks/artifacts and persistent directory provisioning |
| .gitignore | Private sessions/media and browser output exclusions |

The pre-existing untracked publish-check directory was not modified. A local ignored publish directory and ignored test artifacts were generated for verification.

## Dependencies added

| Dependency | Version | Role |
|---|---|---|
| WTelegramClient | 4.4.12 | .NET MTProto adapter |
| SkiaSharp | 4.159.0 | Cross-platform image validation/encoding |
| SkiaSharp.NativeAssets.Linux.NoDependencies | 4.159.0 | Native Linux image support for the existing VPS/CI |
| @playwright/test (development) | 1.65.2 | Browser verification |
| @fontsource-variable/noto-sans-tamil | 5.3.1 | Self-hosted Tamil glyph coverage |

Dependencies restored and compiled successfully against .NET 10. NuGet vulnerability audit reported no known vulnerable packages from the configured sources; npm install reported zero vulnerabilities. These are point-in-time advisory checks, not a security certification.

## Database and API changes

The migration adds `Posts.FeedType` with default Tech, NewsCategories, TelegramChannels, TelegramPosts, TelegramPostMedia, TelegramSyncStates and TelegramSyncHistory, plus uniqueness/pagination/scheduling indexes and foreign keys. No existing table/data is removed by Up. Runtime startup retains the existing migration mechanism. SQL generation was verified; the generated model has no pending changes.

Public routes: GET `/api/news/latest`, `/api/news/latest/{id}`, `/api/news/categories`, `/api/news/sources`, `/api/news/media/{fileName}`. Latest filtering supports page/size, categoryId, sourceId, language, search, from/to and saved.

Admin route prefix: `/api/admin/telegram`. Routes cover channels (GET/POST/PUT/DELETE), per-channel test/sync, global sync, status, pause, reconnect, sync-history, posts/moderation, media cleanup and category CRUD. See [the route contract](telegram-api-contract.md) for exact methods/validation.

Existing `/api/feed`, RSS admin health/news and pending-community review queries remain Tech-only. Existing like/comment/bookmark/report APIs are reused. Legacy generic approval cannot publish Telegram content; generic/report removal records suppression.

## Security controls

Active-admin authorization, custom-header/same-origin CSRF protection, admin request throttling, publisher permission evidence, protected-content enforcement, safe caption entity rendering, HTTP(S)-only links, fixed Telegram hostname/username validation, no arbitrary media URL fetches, SQL parameterization, fixed hash filenames, controlled media access, private file ACLs/modes, single session ownership, no secret HTTP endpoints, masked upstream failures and disabled WTelegram diagnostics are implemented. Session/media paths and credentials are excluded from public responses and published output. All API media bypasses the PWA cache and uses no-store/nosniff.

The existing deployment's HTTP/secure-cookie defaults were preserved. Before production administrative use, configure HTTPS as described in the deployment security guide. Telegram's current API sponsored-message requirements must also be reviewed before launch; sponsored-message UI is not implemented.

## Verification results

| Check | Recorded outcome |
|---|---|
| Release xUnit suite | **52 passed, 0 failed, 0 skipped**, including existing application tests |
| Browser checks, installed Microsoft Edge | **8 passed** across desktop/mobile; screenshots generated in both themes |
| npm run build:assets | Passed |
| JavaScript syntax checks | Both new scripts passed |
| dotnet build --configuration Release | Passed, 0 warnings / 0 errors |
| dotnet publish --configuration Release --output ./publish | Passed |
| EF pending-model check | No pending model changes; local EF tool 10.0.13 reports it is older than runtime 10.0.15 |
| SQL Server query/migration generation | Passed without connecting to a database |
| NuGet known-vulnerability audit | No vulnerable packages reported |

Backend tests use a fake MTProto gateway; browser tests use explicit fixture responses and a disposable app/database on port 5164. Actual account OTP/2FA, live channel permissions, network reconnection/flood waits, real MTProto albums, live SignalR delivery and production persistence have not been certified by those tests. The SignalR automated check verifies event routing and transport-failure isolation using a recording hub.

The first test invocation exposed a pre-existing fixture timing defect: database provider selection occurred before WebApplicationFactory applied its in-memory settings. That invocation reached the configured SQL database and applied the additive startup migration before failing to seed Telegram state. The provider-selection timing and identity seeding were corrected; all subsequent recorded suites use isolated in-memory databases. No destructive database rollback was attempted. Review the configured development database's migration history if a clean pre-feature schema is required.

## Deployment and operator actions

Follow [the administrator guide](TELEGRAM_NEWS_INTEGRATION.md) for exact commands. Back up SQL/media, review/apply the additive migration through the existing process, publish assets/application, provision `/var/lib/sinhala-news/telegram` and its media child, configure environment variables securely, and authenticate interactively as the service identity while the web service is stopped. Keep the existing application port. Use a persistent volume for these paths if containers are introduced later.

Required Telegram settings when enabling: `Telegram__Enabled`, `Telegram__ApiId`, `Telegram__ApiHash`, `Telegram__PhoneNumber`, `Telegram__SessionPath`, `Telegram__MediaStoragePath`. Keep `Telegram__EnableAutomaticPublishing=false` until verification and licenses are complete. Existing `ConnectionStrings__DefaultConnection` and admin/deployment secrets remain required as before.

Manual authentication: run `dotnet cd-newsfeed.dll --telegram-auth` from a secured interactive server terminal with the service's environment and OS identity. Enter OTP and two-step password only at its terminal prompts; restart the web service afterward. Missing/revoked sessions are never reauthenticated through the public/admin website. Do not provide actual secrets through conversation.

Recommended rollback disables Telegram, hides Latest items, restores the previous binary and retains the additive schema/data backups. Full schema downgrade is destructive and requires a separate DBA-reviewed/authorized plan; see the guide for the old application's feed-discriminator caveat.

## Remaining operator decisions and limits

1. Register the dedicated account/API app and authenticate on the target server.
2. Record publisher redistribution permission for each channel and approve publication policy.
3. Verify the Telegram API terms applicable to syndication, including sponsored messages, and configure HTTPS.
4. Perform live single-photo/album/edit/deletion/restart acceptance and storage backup/restore checks.
5. Deploy only when authorized; no production deployment was performed here.

The implementation supports one active client owner, photo-only media, bounded initial scans and eventual edit/delete reconciliation. It retains source/takedown tombstones; source DELETE is retirement, not physical metadata erasure. Unsupported formatting falls back to text. Animated/video/document adapters, cloud storage, distributed ownership and sponsored-message UI are not implemented. These limits and operational controls are documented rather than represented as tested live functionality.
