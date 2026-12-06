/* Latest News uses the existing social endpoints and Post IDs. External captions never become HTML. */
let latestRequest = 0;
let latestAbort = null;
let latestLiveBusy = false;
let latestSourcesLoaded = false;
const latestEscape = value => String(value ?? '').replace(/[&<>"']/g, char => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[char]));

async function browseLatestNews() {
  document.body.classList.add('latest-guest');
  document.getElementById('auth-view').classList.add('hidden');
  document.getElementById('feed-view').classList.remove('hidden');
  document.getElementById('latest-signin').classList.remove('hidden');
  document.getElementById('live-connection-label').textContent = 'Auto refresh';
  document.getElementById('live-connection-status').title = 'Public news refreshes every 60 seconds';
  await switchNewsSection('Latest');
}

async function switchNewsSection(section) {
  if (section === 'Tech' && !currentUser) { location.href = '/'; return; }
  latestAbort?.abort();
  latestRequest++;
  newsSection = section;
  document.body.dataset.newsSection = section;
  document.getElementById('latest-filters').classList.toggle('hidden', section !== 'Latest');
  document.getElementById('tech-news-tab').setAttribute('aria-pressed', String(section === 'Tech'));
  document.getElementById('latest-news-tab').setAttribute('aria-pressed', String(section === 'Latest'));
  document.getElementById('feed-search').value = '';
  allPosts = []; feedPage = 1; feedHasMore = false; currentFilter = 'All'; pendingLivePostCount = 0;
  document.getElementById('new-posts-notice').classList.add('hidden');
  if (section === 'Latest' && !latestSourcesLoaded) {
    try {
      const responses = await Promise.all([fetch('/api/news/categories'), fetch('/api/news/sources')]);
      if (responses.some(response => !response.ok)) throw new Error('Filter options are unavailable.');
      const [categories, sources] = await Promise.all(responses.map(response => response.json()));
      for (const [id, items, title] of [['latest-category', categories, 'name'], ['latest-source', sources, 'displayName']]) {
        const select = document.getElementById(id);
        select.replaceChildren(select.options[0]);
        for (const item of items) select.add(new Option(item[title], String(item.id)));
      }
      latestSourcesLoaded = true;
    } catch (error) { showToast(error.message, 'error'); }
  }
  await loadFeed();
}

function latestParams(page = 1) {
  const params = new URLSearchParams({ page: String(page), pageSize: '20', search: document.getElementById('feed-search').value.trim(), saved: String(showingSavedPosts && !!currentUser) });
  for (const [field, query] of [['latest-category', 'categoryId'], ['latest-language', 'language'], ['latest-source', 'sourceId']]) {
    const value = document.getElementById(field).value;
    if (value) params.set(query, value);
  }
  const from = document.getElementById('latest-from').value;
  const to = document.getElementById('latest-to').value;
  if (from) params.set('from', new Date(from + 'T00:00:00').toISOString());
  if (to) params.set('to', new Date(to + 'T23:59:59.999').toISOString());
  return params;
}

async function loadLatestNews(append = false) {
  if (append && pendingLivePostCount) return loadLatestNews(false);
  const request = ++latestRequest;
  latestAbort?.abort(); latestAbort = new AbortController();
  const container = document.getElementById('posts-container');
  if (!append) {
    pendingLivePostCount = 0;
    document.getElementById('new-posts-notice').classList.add('hidden');
    container.innerHTML = '<div class="latest-skeleton" role="status" aria-label="Loading Latest News"><div></div><div></div><div></div></div>';
  }
  document.getElementById('feed-refresh-status').textContent = 'Loading…';
  try {
    const response = await fetch('/api/news/latest?' + latestParams(append ? feedPage + 1 : 1), { credentials: 'include', signal: latestAbort.signal });
    if (!response.ok) throw new Error('Latest News could not be loaded. Please try again.');
    const payload = await response.json();
    if (newsSection !== 'Latest' || request !== latestRequest) return;
    allPosts = append ? [...allPosts, ...payload.items.filter(item => !allPosts.some(post => post.id === item.id))] : payload.items;
    feedPage = payload.page; feedHasMore = payload.hasMore; feedTotal = payload.total;
    document.getElementById('load-more-posts').classList.toggle('hidden', !feedHasMore);
    document.getElementById('feed-refresh-status').textContent = 'Up to date';
    renderLatestNews();
    const sharedId = Number(new URLSearchParams(location.search).get('post'));
    if (sharedId && !append && !allPosts.some(post => post.id === sharedId)) {
      const detail = await fetch('/api/news/latest/' + sharedId);
      if (detail.ok && request === latestRequest) { allPosts.unshift(await detail.json()); renderLatestNews(); }
    }
  } catch (error) {
    if (error.name === 'AbortError' || request !== latestRequest || newsSection !== 'Latest') return;
    document.getElementById('feed-refresh-status').textContent = 'Refresh failed';
    if (!append) container.innerHTML = '<div class="latest-empty" role="alert"><h2>Latest News is unavailable</h2><p>Check your connection and try again.</p><button type="button" onclick="loadFeed()">Try again</button></div>';
    else showToast(error.message, 'error');
  }
}

async function refreshLatestNews() {
  if (newsSection !== 'Latest' || latestLiveBusy) return;
  latestLiveBusy = true;
  const request = latestRequest;
  try {
    const response = await fetch('/api/news/latest?' + latestParams(), { credentials: 'include' });
    if (!response.ok || newsSection !== 'Latest' || request !== latestRequest) return;
    const payload = await response.json();
    const newCount = payload.items.filter(item => !allPosts.some(post => post.id === item.id)).length;
    if (newCount) showNewPostsNotice(newCount);
    // Refresh visible IDs individually so source edits, takedowns and permission changes disappear promptly,
    // while preserving pagination and the reader's scroll position.
    for (const post of [...allPosts]) {
      const detail = await fetch('/api/news/latest/' + post.id, { credentials: 'include' });
      if (newsSection !== 'Latest' || request !== latestRequest) return;
      const index = allPosts.findIndex(item => item.id === post.id);
      if (detail.status === 404) { allPosts.splice(index, 1); document.getElementById('post-card-' + post.id)?.remove(); }
      else if (detail.ok) {
        const updated = await detail.json(); allPosts[index] = updated;
        if (post.caption !== updated.caption || post.editedAtUtc !== updated.editedAtUtc) {
          const card = document.getElementById('post-card-' + post.id);
          if (card) card.outerHTML = latestCardHtml(updated);
        }
      }
    }
  } catch (_) { /* Polling and reconnect recovery retry without interrupting reading. */ }
  finally { latestLiveBusy = false; }
}

function safeCaptionHtml(text, entities = []) {
  const container = document.createElement('span');
  const valid = entities.filter(entity => Number.isInteger(entity.offset) && Number.isInteger(entity.length) && entity.offset >= 0 && entity.length > 0 && entity.offset + entity.length <= text.length).slice(0, 100);
  const boundaries = [...new Set([0, text.length, ...valid.flatMap(entity => [entity.offset, entity.offset + entity.length])])].sort((a, b) => a - b);
  const tags = { bold: 'strong', italic: 'em', underline: 'u', strike: 's', code: 'code' };
  for (let i = 1; i < boundaries.length; i++) {
    const start = boundaries[i - 1], end = boundaries[i];
    let node = document.createTextNode(text.slice(start, end));
    let linked = false;
    for (const entity of valid.filter(entity => entity.offset <= start && entity.offset + entity.length >= end)) {
      let element;
      if (entity.type === 'link' && !linked) {
        try {
          const url = new URL(entity.url);
          if (!['https:', 'http:'].includes(url.protocol)) continue;
          element = document.createElement('a'); element.href = url.href; element.target = '_blank'; element.rel = 'noopener noreferrer nofollow'; linked = true;
        } catch (_) { continue; }
      } else if (tags[entity.type]) element = document.createElement(tags[entity.type]);
      if (element) { element.append(node); node = element; }
    }
    container.append(node);
  }
  return container.innerHTML;
}

function latestCardHtml(post) {
  const captions = post.media.filter(media => media.caption).map(media => safeCaptionHtml(media.caption, media.entities || [])).join('\n\n');
  const language = { Sinhala: 'si', Tamil: 'ta', English: 'en' }[post.language] || '';
  const name = latestEscape(post.source);
  return `<article class="social-post latest-post" id="post-card-${post.id}" aria-label="News from ${name}">
    <header class="latest-card-header"><div class="latest-avatar">${post.profileImageUrl ? `<img src="${post.profileImageUrl}" alt="" loading="lazy" onerror="this.hidden=true;this.nextElementSibling.hidden=false" /><span class="material-symbols-outlined" aria-hidden="true" hidden>newspaper</span>` : '<span class="material-symbols-outlined" aria-hidden="true">newspaper</span>'}</div>
      <div><h2>${name}</h2><time datetime="${post.publishedAt}" title="${new Date(post.publishedAt).toLocaleString()}">${formatRelativeTime(post.publishedAt)}</time></div><span class="latest-category-badge">${escapeHtml(post.category.name)}</span></header>
    <div class="latest-gallery" aria-label="News images">${post.media.map((media, index) => `<button type="button" onclick="openLatestLightbox(${post.id},${index})" aria-label="Enlarge image ${index + 1} of ${post.media.length}"><img src="${media.url}" width="${media.width}" height="${media.height}" alt="Original news image ${index + 1} from ${name}" loading="lazy" decoding="async" onerror="this.alt='Image unavailable. Use the original post link.'" />${post.media.length > 1 ? `<span>${index + 1} / ${post.media.length}</span>` : ''}</button>`).join('')}</div>
    <div class="latest-caption" dir="auto" lang="${language}">${post.caption.length > 500 ? `<p>${escapeHtml(post.caption.slice(0, 300))}…</p><details><summary>Read full caption</summary><div>${captions}</div></details>` : captions}</div>
    <div class="latest-attribution"><a href="${post.link}" target="_blank" rel="noopener noreferrer">View Original Post <span aria-hidden="true">↗</span></a><span>${post.editedAtUtc ? 'Edited · ' : ''}${escapeHtml(post.language)}</span></div>
    <div class="social-post-actions latest-actions">
      <button id="like-button-${post.id}" type="button" aria-label="Like post" onclick="latestSocial('like',${post.id})"><span class="material-symbols-outlined">thumb_up</span><span id="like-count-${post.id}">${post.likeCount}</span></button>
      <button type="button" onclick="toggleCommentsSection(${post.id})" aria-label="Comments"><span class="material-symbols-outlined">chat_bubble</span><span id="comment-count-${post.id}">${post.comments.length}</span></button>
      <button id="bookmark-button-${post.id}" type="button" aria-pressed="${post.bookmarkedByCurrentUser}" onclick="latestSocial('bookmark',${post.id})" aria-label="Save post"><span class="material-symbols-outlined">${post.bookmarkedByCurrentUser ? 'bookmark' : 'bookmark_add'}</span></button>
      <button type="button" onclick="shareLatestNews(${post.id})" aria-label="Share post"><span class="material-symbols-outlined">share</span></button>
      <button type="button" onclick="latestSocial('report',${post.id})" aria-label="Report post"><span class="material-symbols-outlined">flag</span></button>
    </div>
    <div id="comments-section-${post.id}" class="hidden latest-comments"><div id="comments-list-${post.id}">${post.comments.map(comment => renderCommentItemHtml(post.id, comment)).join('') || `<p id="empty-comment-${post.id}">No comments yet.</p>`}</div>${currentUser ? `<form onsubmit="handleAddComment(event,${post.id})"><label class="sr-only" for="comment-input-${post.id}">Comment</label><input id="comment-input-${post.id}" required maxlength="2000" placeholder="Write a comment…" /><button type="submit">Send</button></form>` : '<a href="/">Sign in to join the conversation</a>'}</div>
  </article>`;
}

function renderLatestNews() {
  const container = document.getElementById('posts-container');
  const shown = showingSavedPosts ? allPosts.filter(post => post.bookmarkedByCurrentUser) : allPosts;
  document.getElementById('feed-result-count').textContent = `${shown.length} ${shown.length === 1 ? 'story' : 'stories'} shown · ${feedTotal} total`;
  container.innerHTML = shown.map(latestCardHtml).join('') || '<div class="latest-empty"><span class="material-symbols-outlined" aria-hidden="true">newspaper</span><h2>No news yet</h2><p>Authorized news will appear here as publishers share it. Try another category or source.</p></div>';
}

function latestSocial(action, id) {
  if (!currentUser) { showToast('Sign in to like, save or report news.', 'info'); return; }
  if (action === 'like') togglePostLike(id);
  if (action === 'bookmark') togglePostBookmark(id);
  if (action === 'report') reportContent(id, null);
}

function openLatestLightbox(id, index) {
  const post = allPosts.find(item => item.id === id);
  if (!post?.media[index]) return;
  let dialog = document.getElementById('latest-lightbox');
  if (!dialog) {
    dialog = document.createElement('dialog'); dialog.id = 'latest-lightbox';
    dialog.setAttribute('aria-label', 'Original news image');
    dialog.innerHTML = '<div class="latest-lightbox-toolbar"><button type="button" data-step="-1" aria-label="Previous image">←</button><span></span><button type="button" data-step="1" aria-label="Next image">→</button><button type="button" aria-label="Close image">Close ×</button></div><img alt="" />';
    document.body.append(dialog);
    dialog.querySelectorAll('[data-step]').forEach(button => button.onclick = () => openLatestLightbox(Number(dialog.dataset.id), Number(dialog.dataset.index) + Number(button.dataset.step)));
    dialog.querySelector('button[aria-label="Close image"]').onclick = () => dialog.close();
    dialog.addEventListener('click', event => { if (event.target === dialog) dialog.close(); });
    dialog.addEventListener('keydown', event => { if (event.key === 'ArrowRight' || event.key === 'ArrowLeft') openLatestLightbox(Number(dialog.dataset.id), Number(dialog.dataset.index) + (event.key === 'ArrowRight' ? 1 : -1)); });
  }
  dialog.dataset.id = id; dialog.dataset.index = index;
  dialog.querySelector('img').src = post.media[index].url;
  dialog.querySelector('img').alt = `Original news image ${index + 1} from ${post.source}`;
  dialog.querySelector('span').textContent = `${index + 1} / ${post.media.length}`;
  dialog.querySelector('[data-step="-1"]').disabled = index === 0;
  dialog.querySelector('[data-step="1"]').disabled = index === post.media.length - 1;
  if (!dialog.open) dialog.showModal();
}

async function shareLatestNews(id) {
  const post = allPosts.find(item => item.id === id);
  const url = `${location.origin}/?section=latest&post=${id}`;
  try {
    if (navigator.share) await navigator.share({ title: post.source, url });
    else { await navigator.clipboard.writeText(url); showToast('News link copied.', 'success'); }
  } catch (_) { }
}

// Anonymous visitors use lightweight reconciliation; authenticated visitors also receive SignalR hints.
setInterval(() => { if (newsSection === 'Latest' && !document.hidden) refreshLatestNews(); }, 60000);
