# Telegram API contract

The existing cookie authentication and AdminOnly policy remain authoritative. Latest News is publicly readable; social actions still require an active website account. All Telegram mutations require an active administrator, `X-Telegram-Admin: 1`, and a same-origin Origin header when the browser supplies one. Errors use `{ "message": "..." }`. Credentials and session paths never appear in responses.

| Method and path | Behavior |
|---|---|
| GET /api/news/latest | `{items,page,pageSize,total,hasMore}`; page >=1, size 1–50; categoryId, sourceId, language, search, from, to, saved; newest first with ID tie break. Published, authorized, non-deleted items within source retention only. |
| GET /api/news/latest/{id} | Published item or 404. ID is the existing Post ID. |
| GET /api/news/categories | Configurable categories `{id,name}`. |
| GET /api/news/sources | Public attribution for authorized sources only. |
| GET /api/news/media/{filename} | Validated locally hosted image only if referenced by a public item, or by an admin preview. No-store, nosniff. |
| GET, POST /api/admin/telegram/channels | List or register a resolved public broadcast channel. Unique normalized username and stable Telegram ID; 409 duplicates. Unconfirmed sources are link-only. |
| PUT, DELETE /api/admin/telegram/channels/{id} | Update settings or retire a source and suppress its items. A retired source keeps identity tombstones to prevent reimport. |
| POST /api/admin/telegram/channels/{id}/test | Resolve without downloading media; verify stable identity and protected-content status. |
| POST /api/admin/telegram/channels/{id}/sync | Queue bounded synchronization; 202 accepted, 409 disabled or unapproved. |
| POST /api/admin/telegram/sync | Queue all approved active channels. |
| GET /api/admin/telegram/status | Safe connection state, counts, dates, storage usage, defaults. |
| PUT /api/admin/telegram/pause | Persist `{isPaused}`; manual sync remains available while paused. |
| POST /api/admin/telegram/reconnect | Reopen the existing session, never prompt for secrets in HTTP. Initial authentication/reauthentication uses `--telegram-auth` on the server. |
| GET /api/admin/telegram/sync-history | Paginated history, optional channelId. |
| GET /api/admin/telegram/posts | Moderation queue, optional status and channelId. |
| PATCH /api/admin/telegram/posts/{id}/visibility | `{visible}`; publishing requires authorized source, retained media and no source deletion or takedown. |
| DELETE /api/admin/telegram/posts/{id} | Takedown with persistent suppression; media becomes inaccessible immediately. |
| POST /api/admin/telegram/cleanup | Archive expired items, detach media, remove unreferenced files older than 24 hours, trim history. |
| POST, PUT, DELETE /api/admin/telegram/categories[/{id}] | Manage category names; prevent deleting categories in use. |

Channel request fields: channel, categoryId, language (Sinhala/English/Tamil/Other), isActive, isAutoPublishEnabled, redistributionPermissionStatus (Unconfirmed/Authorized/Denied), permissionNotes, syncIntervalSeconds (30–86400), initialFetchLimit (1–100), maxPostsPerSync (1–500), retentionDays (1–365), displayPriority (0–1000). Authorization requires an evidence note; actor and UTC date are recorded. Global and channel auto-publishing switches must both be enabled.

SignalR adds `LatestNewsChanged` on the existing authenticated `/hubs/feed`, with no unpublished payload. Existing `FeedChanged` continues for Tech/social changes. Clients reconcile through the public query instead of trusting event content.

Executable coverage is in `NewsFeed.Tests/TelegramIntegrationTests.cs` and `TelegramSyncTests.cs`; external MTProto is faked, not sent to a live account.
