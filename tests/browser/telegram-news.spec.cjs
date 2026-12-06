const { test, expect } = require('@playwright/test');
const caption = 'සිංහල පුවත්\nதமிழ் செய்திகள் 📰\nOriginal caption <img src=x onerror="window.captionExecuted=true">';
const post = {
  id: 101, feedType: 'Latest', source: 'Daily News · දිනපතා', caption, sinhalaTitle: 'Daily News', sinhalaSummary: caption,
  publishedAt: '2026-12-06T10:00:00Z', createdAt: '2026-12-06T10:00:00Z', category: { id: 1, name: 'Local News' }, language: 'Sinhala',
  status: 'Approved', link: 'https://t.me/example_news/123', likeCount: 7, comments: [], bookmarkedByCurrentUser: false,
  media: [1,2].map(index => ({ url: '/browser-fixture-photo-' + index + '.svg', width: 700, height: 850, caption: index === 1 ? caption : '', entities: [{ type: 'bold', offset: 0, length: 6 }, { type: 'link', offset: 7, length: 5, url: 'javascript:alert(1)' }] }))
};
const payload = items => ({ items, page: 1, pageSize: 20, total: items.length, hasMore: false });

async function mockNews(page, items = [post]) {
  await page.route('**/api/auth/me', route => route.fulfill({ status: 401, json: {} }));
  await page.route('**/api/news/categories', route => route.fulfill({ json: [{ id:1, name: 'Local News' },{ id:2, name: 'World News' }] }));
  await page.route('**/api/news/sources', route => route.fulfill({ json: [{ id:1, displayName: post.source }] }));
  await page.route('**/api/news/latest?**', route => route.fulfill({ json: payload(items) }));
  await page.route('**/browser-fixture-photo-*.svg', route => route.fulfill({ contentType: 'image/svg+xml', body: '<svg xmlns="http://www.w3.org/2000/svg" width="700" height="850"><rect width="700" height="850" fill="#123e51"/><rect x="35" y="35" width="630" height="780" rx="14" fill="#f1f7fb"/><text x="70" y="120" font-size="32" fill="#123e51">ORIGINAL NEWS GRAPHIC</text><text x="70" y="180" font-size="20" fill="#123e51">Browser test fixture — not Telegram content</text><text x="70" y="760" font-size="26" fill="#123e51">Full image remains visible</text></svg>' }));
}

test('guest feed preserves Unicode, escapes captions, and opens album lightbox', async ({ page }, testInfo) => {
  const errors = []; page.on('pageerror', error => errors.push(error.message));
  await mockNews(page); await page.goto('/?section=latest');
  await expect(page.getByRole('button', { name:'Latest News', exact:true })).toHaveAttribute('aria-pressed','true');
  await expect(page.locator('.latest-caption')).toContainText('தமிழ் செய்திகள்');
  await expect(page.locator('.latest-caption')).toContainText('<img src=x');
  await expect(page.locator('.latest-caption img')).toHaveCount(0); await expect(page.locator('.latest-caption a')).toHaveCount(0);
  await expect(page.locator('.latest-gallery img')).toHaveCount(2);
  expect(await page.locator('.latest-gallery img').first().evaluate(image => getComputedStyle(image).objectFit)).toBe('contain');
  await page.getByRole('button', { name:'Enlarge image 1 of 2', exact:true }).click();
  await expect(page.locator('#latest-lightbox')).toBeVisible();
  await page.getByRole('button', { name:'Next image', exact:true }).click();
  await expect(page.locator('#latest-lightbox span')).toHaveText('2 / 2');
  await page.keyboard.press('Escape'); await expect(page.locator('#latest-lightbox')).not.toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBeTruthy();
  await page.evaluate(() => document.documentElement.classList.add('dark'));
  await page.screenshot({ path: testInfo.outputPath('latest-news-dark.png'), fullPage: true, scale: 'css' });
  await page.evaluate(() => document.documentElement.classList.remove('dark'));
  await page.screenshot({ path: testInfo.outputPath('latest-news-light.png'), fullPage: true, scale: 'css' });
  expect(errors).toEqual([]);
});

test('guest filters request the selected source language and category', async ({ page }) => {
  await mockNews(page); await page.goto('/?section=latest'); await expect(page.locator('.latest-post')).toBeVisible();
  const request = page.waitForRequest(request => request.url().includes('/api/news/latest?') && request.url().includes('language=Tamil'));
  await page.locator('#latest-language').selectOption('Tamil'); await request;
  const categoryRequest = page.waitForRequest(request => request.url().includes('categoryId=2'));
  await page.locator('#latest-category').selectOption('2'); await categoryRequest;
  await page.getByRole('button', { name:'Save post', exact:true }).click(); await expect(page.getByText('Sign in to like, save or report news.')).toBeVisible();
});

test('feed has readable empty and recoverable error states', async ({ page }) => {
  await mockNews(page, []); await page.goto('/?section=latest'); await expect(page.getByRole('heading', {name:'No news yet'})).toBeVisible();
  await page.route('**/api/news/latest?**', route => route.fulfill({ status:503, json:{message:'Unavailable'} }));
  await page.locator('#latest-language').selectOption('Tamil'); await expect(page.getByRole('heading',{name:'Latest News is unavailable'})).toBeVisible();
  await page.route('**/api/news/latest?**', route => route.fulfill({ json:payload([post]) }));
  await page.getByRole('button',{name:'Try again', exact:true}).click(); await expect(page.locator('.latest-post')).toBeVisible();
});

test('admin source form validates settings and sends protected requests', async ({ page }, testInfo) => {
  const errors = []; page.on('pageerror', error => errors.push(error.message));
  await page.route('**/api/**', async route => {
    const path = new URL(route.request().url()).pathname;
    if (path === '/api/auth/me') return route.fulfill({json:{id:1,displayName:'Test Administrator',role:'Admin'}});
    if (path === '/api/news/categories') return route.fulfill({json:[{id:1,name:'Local News'}]});
    if (path === '/api/admin/telegram/status') return route.fulfill({json:{connection:{enabled:false,authenticated:false,state:'Disabled'},isPaused:false,totalChannels:0,activeChannels:0,importedNews:0,publishedNews:0,pendingModeration:0,importedToday:0,failedAttempts:0,mediaStorageBytes:0,defaults:{defaultSyncIntervalSeconds:60,initialFetchLimit:20,maxPostsPerSync:100,retentionDays:30}}});
    if (path === '/api/admin/telegram/channels') return route.fulfill({json:[]});
    if (path.includes('/telegram/posts') || path.includes('/sync-history')) return route.fulfill({json:{items:[],total:0,page:1,pageSize:20}});
    if (path.endsWith('/insights')) return route.fulfill({json:{popularTopics:[],totalPosts:0,pendingPosts:0,activeUsers:0,totalUsers:0,openReports:0,postsLast30Days:0,commentsLast30Days:0}});
    if (path.endsWith('/news-health')) return route.fulfill({json:{sources:[]}});
    if (path.endsWith('/news-sync/status')) return route.fulfill({json:{enabled:false,isRunning:false}});
    return route.fulfill({json:[]});
  });
  await page.goto('/admin'); await page.getByRole('button',{name:'Telegram Sources',exact:true}).click();
  await expect(page.getByText('Disabled in configuration')).toBeVisible();
  await page.screenshot({path:testInfo.outputPath('telegram-admin.png'),fullPage:true,scale:'css'});
  await page.getByRole('button',{name:'Add channel',exact:true}).click();
  await page.getByRole('textbox', {name:'Channel username or t.me URL',exact:true}).fill('@example_news');
  await expect(page.locator('[name="syncIntervalSeconds"]')).toHaveValue('60');
  const request = page.waitForRequest(request => request.method() === 'POST' && request.url().endsWith('/api/admin/telegram/channels'));
  await page.getByRole('button',{name:'Save source',exact:true}).click();
  const sent = await request; expect(sent.headers()['x-telegram-admin']).toBe('1'); expect(sent.postDataJSON().channel).toBe('@example_news');
  expect(errors).toEqual([]);
});
