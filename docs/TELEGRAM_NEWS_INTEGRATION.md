# CD NewsFeed: Telegram Latest News integration

## 1. Architecture and operating model

The application remains one ASP.NET Core .NET 10 service, using the existing SQL Server, EF Core, cookie authentication, AdminOnly policy, SignalR FeedHub and static frontend. No additional backend or cloud storage is required. Telegram is disabled unless explicitly enabled. Existing RSS imports, translation, AI image handling and community features remain in Tech News.

`TelegramNewsUpdaterService` operates independently of `NewsUpdaterService`. The injectable `ITelegramGateway` uses WTelegramClient 4.4.12 and one dedicated user account over MTProto. It resolves accessible public broadcast channels; it never joins private channels, impersonates a bot, or bypasses protected content. `ITelegramMediaStorage` has a local implementation and can be replaced with an object-storage implementation later.

Existing `Post` records are reused for social features and moderation. `FeedType=Tech` is the default for all existing records. Telegram items use `FeedType=Latest` and one `TelegramPost` metadata row per photo post or album. `TelegramPostMedia` records every constituent message ID, caption, safe formatting entities and stored image. `TelegramChannel`, `NewsCategory`, `TelegramSyncState` and `TelegramSyncHistory` hold source configuration and durable recovery state.

Unique indexes cover normalized usernames, stable Telegram channel IDs, channel/import keys, channel/message IDs, and each album member's channel/message ID. UTC dates and a feed/status/date/ID index support pagination. Channel versions are optimistic concurrency tokens. Each SaveChanges is atomic; completed groups are committed before the high watermark. A failure leaves checkpoints retryable and previously committed groups deduplicate on retry.

One operation lock coordinates synchronization, source changes, moderation and cleanup. A file lock prevents two clients sharing one session. Deploy exactly one application instance owning this Telegram account. Shared-session horizontal scaling requires a distributed owner/lease and is not implemented.

## 2. Register the Telegram API application

1. Create and maintain a dedicated Telegram user account in an official Telegram application. Enable two-step verification there.
2. Sign in at [my.telegram.org](https://my.telegram.org/). The web login code is delivered through Telegram.
3. Open **API development tools**, register this application, and obtain its **API ID** and **API Hash**. Use your own application credentials.
4. Store the API ID, API Hash and dedicated account phone number in the server secret store. Do not place these in source files, tickets, screenshots, frontend code or chat.
5. Review [Telegram's application registration requirements](https://core.telegram.org/api/obtaining_api_id), [API documentation](https://core.telegram.org/api), and [API terms](https://core.telegram.org/api/terms).

The owner of a public channel does not need to add a bot. Public access is separate from permission to redistribute copyrighted content. Obtain publisher authorization before importing media.

## 3. Configuration and local development

Install the .NET 10 SDK and Node for the existing frontend asset build. Copy `appsettings.example.json` to your private development settings if needed; never commit real values. .NET User Secrets are supported through the project's existing UserSecretsId:

```powershell
dotnet user-secrets set "Telegram:ApiId" "<your-api-id>"
dotnet user-secrets set "Telegram:ApiHash" "<your-api-hash>"
dotnet user-secrets set "Telegram:PhoneNumber" "<international-phone-number>"
dotnet user-secrets set "Telegram:SessionPath" "<absolute-private-session-path>"
dotnet user-secrets set "Telegram:MediaStoragePath" "<absolute-persistent-media-directory>"
```

Enter the values directly in your own private terminal. Shell history is subject to your machine's security controls. These examples contain placeholders, not valid credentials.

```powershell
npm ci
npm run build:assets
dotnet restore
dotnet build
dotnet run
```

The existing development launch profile remains `http://localhost:5163`. For isolated development with disposable data, set `USE_INMEMORY_DB=true`; do not use this setting for production. SQL Server uses `ConnectionStrings__DefaultConnection` as before.

## 4. Initial authentication, OTP and two-step verification

Authentication uses a dedicated command in the same .NET application. It runs before database initialization or web hosting and never sends OTP/password values through HTTP.

1. Stop the web service so it releases the session owner lock.
2. Configure the API ID, API Hash, phone number, persistent session path and media path in that process environment or Development User Secrets.
3. Run in an interactive terminal as the same OS identity that will run the service:

   ```powershell
   $env:ASPNETCORE_ENVIRONMENT="Development"
   dotnet run --no-launch-profile -- --telegram-auth
   ```

   For a published installation, from the application directory:

   ```sh
   dotnet cd-newsfeed.dll --telegram-auth
   ```

4. Read the verification code in the dedicated account's official Telegram app, or the delivery method Telegram selects, and enter it at the terminal prompt. Input is not echoed.
5. If prompted, enter the account's two-step verification password. It is not echoed or persisted by the integration.
6. Wait for **Telegram session authenticated and saved**. The process exits with code 0 on success and 1 on failure.
7. Start the web service with the same session path and OS identity. Enable Telegram, then use **Admin → Telegram Sources → Reconnect session** to check it.

The web process refuses to create an unauthenticated session file. It resumes existing sessions without automatic relogin; missing or revoked credentials require the terminal workflow. It never prompts publicly for a code or password. The setup utility does not register new Telegram accounts or support email-based account enrollment; complete account setup in the official app.

On the documented systemd VPS, this command runs setup in an interactive terminal as the service identity with the existing protected EnvironmentFile, without copying its secrets into shell arguments:

```sh
sudo systemctl stop sinhala-news.service
sudo systemd-run --pty --wait --collect --uid=sinhala-news --gid=sinhala-news --working-directory=/var/www/sinhala-news --property=EnvironmentFile=/etc/sinhala-news/sinhala-news.env /usr/bin/dotnet /var/www/sinhala-news/cd-newsfeed.dll --telegram-auth
sudo systemctl start sinhala-news.service
```

Run the start command only after successful setup; if setup fails, correct its configuration before enabling Telegram. The account's verification code and two-step password are entered at the temporary terminal prompt.

For manual reauthentication, stop the service, revoke the old session using Telegram's official **Devices** settings if appropriate, securely archive/remove the old session file on the server, and repeat the command. The admin **Reauthenticate** button provides these instructions; **Reconnect session** only retries an existing session. Never run setup and the web service concurrently.

## 5. Production environment variables

Add the following to the existing protected systemd EnvironmentFile or equivalent secret store. Placeholders must be replaced locally by the administrator:

```ini
Telegram__Enabled=true
Telegram__ApiId=<your-api-id>
Telegram__ApiHash=<your-api-hash>
Telegram__PhoneNumber=<international-phone-number>
Telegram__SessionPath=/var/lib/sinhala-news/telegram/session.dat
Telegram__MediaStoragePath=/var/lib/sinhala-news/telegram/media
Telegram__DefaultSyncIntervalSeconds=60
Telegram__InitialFetchLimit=20
Telegram__MaxPostsPerSync=100
Telegram__RetentionDays=30
Telegram__MaxImageSizeMB=10
Telegram__EnableImageOptimization=true
Telegram__EnableRealTimeUpdates=true
Telegram__EnableAutomaticPublishing=false
```

These are native .NET configuration overrides. `appsettings.example.json` lists all options, including pixel limits, history page budget, reconciliation batch size and request timeout. Global automatic publishing defaults to false, even after login. Normal RSS configuration, ports, admin secrets and connection strings are unchanged.

Do not paste an EnvironmentFile containing secrets into support tickets. Ensure it is mode 0600 and only accessible to the service administrator. The existing deployment uses HTTP by default; enable the HTTPS reverse-proxy configuration described in `docs/deployment-security.md` before production administrative use. OTP stays in a terminal, but website admin cookies still require HTTPS protection.

## 6. Persistent session and media storage

Use absolute paths outside the deployment directory, web root and ephemeral container filesystem. On the existing VPS:

```sh
sudo install -d -o sinhala-news -g sinhala-news -m 700 /var/lib/sinhala-news/telegram
sudo install -d -o sinhala-news -g sinhala-news -m 700 /var/lib/sinhala-news/telegram/media
```

The workflow provisions these directories on authorized deployments and installs private configuration from encrypted Actions secrets, as described below. Account authentication is completed interactively before deployment. Defaults under App_Data are intended for local development.

### GitHub Actions deployment with private Telegram settings

The deployment job now reads four encrypted Actions secrets: `TELEGRAM_API_ID`, `TELEGRAM_API_HASH`, `TELEGRAM_PHONE_NUMBER`, and `TELEGRAM_SESSION_B64`. Configure these in the repository's **Settings → Secrets and variables → Actions**, or use the GitHub CLI with stdin. Never commit actual values. The session secret contains a Base64 encoding of the authenticated session file; Base64 is only a transport encoding, while GitHub encrypts the stored secret. Session data must never be placed in a public artifact or printed in logs.

`deploy/configure-telegram.sh` receives values through stdin over the existing encrypted SSH deployment connection. It writes a root-owned mode-0600 service EnvironmentFile and bootstraps `/var/lib/sinhala-news/telegram/session.dat` as the service user with mode 0600. An existing server-maintained session is preserved on later deployments. Unrelated environment settings are retained. Automatic publishing stays false. No OTP or two-step password is stored in GitHub or transferred to the server.

During the authorized release, the service is stopped to release single-client ownership, and the existing authentication utility validates the saved session in a transient systemd process using the protected EnvironmentFile. A valid session resumes without an OTP. A failed check reports no credential values, restarts the website, and fails deployment so an administrator can investigate. The release then checks that the Latest News categories endpoint responds successfully.

Before moving this session to production, stop every local client and disable local automatic Telegram synchronization. Only one installation should actively own the account/session. Do not restart local polling using the same session after production connects. Update the encrypted bootstrap secret after an explicitly authorized reauthentication; keep the live server's newer session intact.

Pushes to `feat/telegram-news-integration` run CI and a read-only VPS readiness check, without deployment. Manual workflow dispatch also runs only the readiness check. That check reports the service database target, applied migrations, health, and session presence without printing credentials or session contents. Pushes to `main` retain the existing backup-and-deploy behavior and require the operator's authorization for any pending production migration.

The application sets session directory/file permissions to 0700/0600 on Unix. On Windows it removes inherited directory ACLs and grants the current service identity full control. Provision a dedicated directory for this purpose, not a shared data root, and use restricted ACLs on existing files. Keep backups encrypted and protect them like an account password: an authenticated session grants account access.

For a future Docker deployment, mount a persistent volume at the configured session/media parent directory. No Docker service is introduced by this change. Do not store the session in the image. `.gitignore` and publish exclusions prevent default App_Data and session artifacts from being committed or shipped. Backup media and the SQL database together to preserve references. Session backups must not be restored into multiple active clients.

## 7. Database migration and deployment

The additive migration is `20261206161249_AddTelegramNews`. It adds `Posts.FeedType` with default **Tech** and creates the Telegram/category/state/history tables and indexes. Existing posts, users, comments, likes and bookmarks are preserved. No existing table is dropped.

1. Review the migration and take a verified SQL Server backup using the existing deployment process.
2. Generate and review the upgrade SQL without connecting to production:

   ```sh
   dotnet ef migrations script 20261114100200_InitialCreate 20261206161249_AddTelegramNews --idempotent --output telegram-upgrade.sql
   ```

3. Apply the reviewed script using your existing authorized SQL deployment mechanism. Alternatively, existing application startup applies pending migrations as before. The design-time factory uses a design database; do not assume `dotnet ef database update` targets the configured runtime connection. Pass `--connection` only through your secure administration tooling if using that command.
4. Build frontend assets and publish:

   ```sh
   npm ci
   npm run build:assets
   dotnet test NewsFeed.Tests/NewsFeed.Tests.csproj --configuration Release
   dotnet publish cd-newsfeed.csproj --configuration Release --output ./publish
   ```

5. Follow the existing deployment workflow, preserving its application port and persistent `/var/lib/sinhala-news/telegram` directory. Keep Telegram disabled until authentication and source permission checks are complete.
6. Confirm Tech News, existing login and admin actions, Latest News, media serving, and the source status dashboard after restart.

CI restores/builds assets, runs xUnit with a fake Telegram gateway and isolated in-memory databases, runs browser checks with mocked news, and publishes only after checks pass. It requires no Telegram credentials. Existing VPS backup and restart steps remain. Browser artifacts are uploaded as `telegram-ui-checks`. This implementation has not been deployed to production.

## 8. Add and configure channels

1. Sign in at `/admin` using the existing administrator account. Open **Telegram Sources**.
2. Select **Add channel** and enter one of `@channelusername`, `channelusername`, `https://t.me/channelusername`, or `https://t.me/s/channelusername`.
3. Choose category, original language, polling interval, initial eligible-post limit, batch limit, retention and display priority. Categories can be added, renamed and removed through **Manage categories**; assigned categories cannot be deleted.
4. Set redistribution permission to **Unconfirmed**, **Authorized** or **Denied**. **Authorized** requires a permission evidence/reference note; the administrator ID and UTC time are recorded.
5. Enable automatic publishing only when the license allows it. Both the source setting and `Telegram__EnableAutomaticPublishing=true` must be enabled; otherwise imports go to **Pending review**.
6. Save. The service verifies an accessible public broadcast channel, resolves stable identity and rejects duplicates or protected sources. A renamed channel can be updated only if it resolves to the same stable ID.
7. Use **Test** to check identity and platform protection, then **Sync**. Test success does not itself grant copyright permission.

Unconfirmed/denied sources are metadata and original-channel links only; their message histories, captions and images are not imported. No Telegram widget or scrape-based fallback is used. Permission changes or disabling a source hide its content immediately. Reenabling a source requires explicit republishing of previously hidden items. **Remove** retires the source and suppresses its items, retaining identity tombstones for recovery and deduplication; it is not a destructive erasure of synchronization history.

## 9. Synchronization and reliability

Defaults: latest 20 eligible photo items, polling every 60 seconds, 30-day retention, maximum 100 items per run. Per-source validation allows polling 30–86400 seconds, initial imports 1–100, batches 1–500, retention 1–365 days, and priority 0–1000. Scheduler resolution is five seconds. Display priority orders source polling and the public source selector; the news feed itself always orders by publication time and ID.

Only photo messages with original captions are supported. A photo album is one item, using Telegram's grouped media ID. The adapter fetches neighboring IDs to recover albums crossing page boundaries and waits at least ten seconds for newly arriving albums. Mixed unsupported/protected albums are skipped, not partially republished. Video-only posts, audio, voice, stickers, documents, service messages and text-only messages are skipped. Animated media is rejected rather than flattened; a future media adapter must preserve it.

Initial scans are bounded by `MaxHistoryPagesPerSync` (default 10 pages of up to 100 messages); a source with very sparse eligible photos may import fewer than the requested initial count. Incremental catch-up persists a backward cursor/high watermark, so a busy source does not skip messages across bounded runs. Successful group writes survive partial failures. Duplicate attempts and restarts reuse channel/message/import keys.

Telegram new/edit/delete update events are bounded hints that accelerate polling/reconciliation. They do not require joining channels. Delivery is not guaranteed for channels the account has not joined. Periodic reconciliation rotates through imported message IDs in batches (`ReconcileBatchSize`, default 100). Source edits refresh captions/media; with auto-publishing disabled, edited published content returns to moderation. Source deletions hide items; partial album deletions update remaining images if an eligible caption remains. Deletions are only inferred after a successful explicit message lookup, not from a timeout or an empty history page. All old retained items are eventually checked; this is not an immediate deletion guarantee.

Each channel fails independently. Transient errors use exponential backoff up to one hour. Telegram FLOOD_WAIT errors persist an account-wide cooldown and prevent early retries; admin Telegram network actions also respect it. WTelegram handles transport reconnects; the next attempt reopens a failed session. Call deadlines and cancellation dispose failed clients. Graceful shutdown releases the client/session owner lock. **Pause** persists across restarts and stops automatic synchronization; **Sync** remains available manually for approved sources.

## 10. Media processing and cleanup

Authorized image downloads go directly through MTProto into a size-limited server stream, never through untrusted URLs. SkiaSharp validates actual JPEG, PNG or WebP bytes, dimensions and complete decoding. Maximum input bytes and pixel count are configurable. Unsupported, truncated or animated files are rejected. Re-encoding removes external metadata/payloads. Lossless WebP is the default; setting `EnableImageOptimization=false` uses PNG. Transparency and the full image aspect ratio are retained. Full news graphics are never resized/cropped; thumbnails fit within 640×640. The website displays images with `object-fit: contain`.

Files use SHA-256 content names; existing Telegram photo IDs reuse retained downloads, and repeated bytes share files. Writes use temporary files and atomic rename. The storage abstraction is replaceable for S3/Azure later, with no paid storage requirement.

`/api/news/media/{name}` accepts only managed hash filenames, rejects reparse-point files and serves only images currently referenced by publicly eligible items or authorized admin previews. It never returns internal paths. Responses use `no-store`, `nosniff` and a restrictive image response CSP. The service worker bypasses all API paths. Revocation removes future website access even when a visitor guessed a previous URL; it cannot erase copies someone already downloaded.

Retention archives expired posts and removes media references; social relationships and identity tombstones remain. Automatic cleanup runs hourly after an initial five-minute delay. **Clean up media** can run it manually. Files unreferenced for at least 24 hours are removed, protecting partial in-flight writes and shared images. Synchronization history is retained for 30 days. Database tombstones are deliberately not pruned automatically; plan storage maintenance if needed over many years.

## 11. Frontend and real-time behavior

Use **Tech News** and **Latest News** navigation inside the existing feed. Anonymous visitors can choose **Browse Latest News** or open `/?section=latest`. No Telegram account or app is needed. Existing website authentication is required for social actions.

Latest News supports category, source, language, keyword, publication date and saved-item filtering; pagination; lazy images; galleries and a keyboard-accessible dialog lightbox; expandable captions; loading/empty/error states; and existing themes. Captions preserve Unicode, line breaks, emojis and supported bold/italic/underline/strike/code/link entities using DOM text nodes and an HTTP(S) link allowlist. Unsupported formatting is rendered as plain text. Telegram HTML is never trusted. Cards retain channel attribution and **View Original Post**.

`LatestNewsChanged` is sent on a separate group of the existing authenticated FeedHub with no post or credential payload. Existing `FeedChanged` behavior is retained for Tech/social changes. Clients reconcile through the API, deduplicate by Post ID, and show **New posts are available** without scrolling the reader away. Reconnect and periodic refresh recover missed notifications; anonymous readers poll every 60 seconds. The flag `EnableRealTimeUpdates=false` disables Telegram change events. SignalR delivery itself is not a durable queue.

## 12. Moderation, copyright and takedowns

Source authorization is mandatory even for manual publication. Source protection overrides publisher records. Admins can publish/unpublish retained eligible items, remove inappropriate content, review the existing **Reports** queue, and retire sources. Existing likes/comments/bookmarks/report records use the same Post IDs. Legacy approval paths reject Latest News to prevent bypassing permission checks. Legacy report removal also creates suppression tombstones, preventing a later edit or sync from reimporting removed content.

Takedown: find the item in Telegram Sources moderation or the Reports queue, unpublish immediately, then select **Remove / takedown**. For a source-wide revocation, set permission **Denied** or retire the source. Media access disappears immediately; orphan bytes are purged after the cleanup grace period. Record the request/evidence in source permission notes or your normal ticket system. Removed captions/media are cleared from the item; administrative identity tombstones remain.

Public content is not copyright-free. Before production, review the current [Telegram API terms](https://core.telegram.org/api/terms), including section 3.3 about official sponsored messages in clients accessing channel content, and confirm how they apply to this publisher-authorized syndication use. Official sponsored-message display is not implemented here. This is a deployment review item; do not assume publisher permission alone settles Telegram platform terms. Telegram-derived data is never sent to the application's AI services.

## 13. Security controls

- Secrets are supplied server-side through environment variables or User Secrets. No credential/OTP/password HTTP endpoints exist. Account identifiers, library diagnostics and exception details are not sent to public APIs or logs.
- AdminOnly plus an active-admin database check protects every Telegram administration route. Mutations require a same-origin custom header and reject cross-site Origin/Sec-Fetch-Site values. Admin operations have a fixed-window rate limit of 60 requests/minute/IP.
- Username validation prevents arbitrary URL fetching; channel identity is verified server-side. EF parameterization protects database queries. Media filenames never derive from external paths. Captions are safely encoded and links are scheme-checked.
- Session files are private, excluded from publishing/source control, and single-owner locked. Use one dedicated account and one replica. Do not move session files into wwwroot or expose App_Data through the web server.
- Administrative browser requests use existing cookies. Protect deployment with HTTPS and appropriate reverse proxy trust. See the existing security document for its current HTTP-only deployment caveat.

## 14. Troubleshooting

| Symptom | Administrator action |
|---|---|
| Disabled | Set Telegram__Enabled=true in the service environment and restart. |
| Authentication required | Stop the service and run --telegram-auth interactively with the same paths and OS user. |
| Session owner lock unavailable | Check for a second application/setup process. Stop it; do not copy a live session to another instance. |
| Connection unavailable | Verify server egress to Telegram, API credentials, dedicated account status, and file permissions. Reconnect after the issue is resolved. Raw upstream errors are intentionally masked. |
| Source rejected | Use a public broadcast channel, not a user, group, invite URL or private/protected source. |
| Username now belongs to another channel | Register a new source and record new permission; stable identity checks prevent silently changing publisher. |
| No imports | Check active/authorized state, eligibility, pending moderation, scan budget and initial-import limit. Text/video/document posts are skipped. |
| Flood wait | Wait until the dashboard cooldown expires. Do not create another session or account to evade it. |
| Failed media | Check byte/pixel limits and disk space. Invalid/animated media is deliberately rejected. |
| Images 404 | Check publication, permission, source activation, retention and media volume mount. Admin previews are private. |
| Edited/deleted content appears briefly | Reconciliation is bounded and eventual. Use unpublish/takedown for immediate removal. |
| New items pending | Global and channel automatic-publishing switches must both be enabled; otherwise review manually. |
| UI assets missing | Run npm ci and npm run build:assets before publishing. The PWA cache version has been incremented. |

## 15. Tests and verification

Run:

```sh
dotnet test NewsFeed.Tests/NewsFeed.Tests.csproj --configuration Release
npm run build:assets
npx playwright install chromium
npm run test:ui
dotnet build --configuration Release
dotnet ef migrations has-pending-model-changes
```

On Windows with an installed Edge browser, `PLAYWRIGHT_CHANNEL=msedge` can select Edge instead of downloading Chromium. Browser tests launch an isolated in-memory app on port **5164**, mock Telegram/public/admin responses, and generate screenshots under ignored `test-results/`. This test port does not change normal application ports. The xUnit suite also uses isolated in-memory databases and a fake MTProto gateway; no real Telegram credentials are required. SQL generation tests verify retention translation, unique indexes and additive migration SQL without opening a SQL connection.

Automated checks cover normalization/validation, duplicate sources/items, Unicode captions, albums, edits/deletions, permission filtering, checkpoints, flood waits, failure isolation, concurrent attempts, cancellation, image validation/deduplication, retention/cleanup, API filtering/pagination, active-admin/CSRF enforcement, moderation guards, shared social actions, SignalR event separation and existing RSS/auth tests. Browser tests cover mobile/desktop themes, untrusted captions, galleries/lightbox, filters, loading recovery and the admin source form. See `docs/TELEGRAM_IMPLEMENTATION_REPORT.md` for recorded results and limits.

## 16. Known limits and live acceptance

Live OTP/2FA, channel resolution, actual Telegram media downloads, real flood-wait behavior, and Telegram event delivery have not been verified with a real account. They require a server-side dedicated account and publisher-approved channels; never provide those secrets in chat. Test the initial session, one single-photo post, one album, a source edit/deletion, restart recovery, and media persistence on the target server before enabling automatic publishing.

Only photo media is supported. Animation/video/document support, cloud storage adapters, distributed scheduling, exact reconstruction of historical edits and Telegram sponsored-message UI remain outside this implementation. Reconciliation is eventual, initial history scans are bounded, and retired-source/takedown identities are retained. Admin permissions are recorded at source level rather than using a separate per-post license database.

## 17. Rollback

The recommended rollback is operational and non-destructive: set `Telegram__Enabled=false`, pause synchronization, hide/retire affected sources if needed, and redeploy the previous application binary while retaining the additive schema and persistent media/session backups. The old application does not understand FeedType; **before** deploying it, set all Latest Post statuses to Hidden using the new administrator controls so old feed queries cannot mix them into Tech News. Keep the new application's data backup for forward recovery.

Do not automatically run the migration's Down method in production. It drops Telegram metadata tables and the FeedType column; retained Latest rows in Posts would then be indistinguishable from other news. For a full schema rollback, obtain explicit approval, stop the service, back up the database and media, export Telegram identities/social relationships, and use a DBA-reviewed cleanup/restore plan in a maintenance window. Test restoring to a separate staging database first. No destructive rollback was executed during implementation.

## 18. Reference links

- [WTelegramClient documentation and examples](https://github.com/wiz0u/WTelegramClient)
- [Telegram API and authentication](https://core.telegram.org/api)
- [Telegram API registration](https://core.telegram.org/api/obtaining_api_id)
- [Telegram error and flood-wait requirements](https://core.telegram.org/api/errors)
- [API contract and route details](telegram-api-contract.md)
- [Existing deployment security](deployment-security.md)
