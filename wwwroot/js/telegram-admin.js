let telegramChannels = [], telegramCategoryList = [], telegramDefaults = {};
let telegramPostPage = 1, telegramHistoryPage = 1;
const telegramEscape = value => String(value ?? '').replace(/[&<>"']/g, char => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[char]));
const telegramDate = value => value ? new Date(value).toLocaleString() : '—';

async function telegramApi(path, method = 'GET', body) {
  const response = await api('/api/admin/telegram/' + path, { method, headers: { 'Content-Type': 'application/json', 'X-Telegram-Admin': '1' }, ...(body === undefined ? {} : { body: JSON.stringify(body) }) });
  const data = response.status === 204 ? {} : await response.json();
  if (!response.ok) throw new Error(data.message || 'Telegram operation failed.');
  return data;
}

function telegramMessage(value, error = false) {
  const element = document.getElementById('telegram-message');
  element.textContent = value; element.classList.toggle('source-error', error);
}

async function telegramLoad() {
  try {
    const [status, channels, categories] = await Promise.all([telegramApi('status'), telegramApi('channels'), fetch('/api/news/categories').then(response => response.json())]);
    telegramChannels = channels; telegramCategoryList = categories; telegramDefaults = status.defaults;
    const metrics = [
      ['Connection', status.connection.state], ['Authentication', status.connection.authenticated ? 'Authenticated' : 'Setup required'],
      ['Synchronization', !status.connection.enabled ? 'Disabled in configuration' : status.isPaused ? 'Paused' : 'Automatic'],
      ['Channels', `${status.activeChannels} active / ${status.totalChannels}`], ['Imported news', status.importedNews], ['Published', status.publishedNews],
      ['Pending moderation', status.pendingModeration], ['Imported today (UTC)', status.importedToday], ['Failed attempts (30 days)', status.failedAttempts],
      ['Last successful sync', telegramDate(status.lastSuccessfulSyncAtUtc)], ['Next scheduled sync', status.isPaused ? 'Paused' : telegramDate(status.nextSyncAtUtc)],
      ['Media storage', `${(status.mediaStorageBytes / 1048576).toFixed(2)} MB`]
    ];
    document.getElementById('telegram-status').innerHTML = metrics.map(([name, value]) => `<div class="stat"><span>${telegramEscape(name)}</span><strong style="font-size:15px;overflow-wrap:anywhere">${telegramEscape(value)}</strong></div>`).join('');
    document.getElementById('telegram-channels').innerHTML = channels.map(channel => `<article class="card" style="margin-top:12px"><div class="card-head"><div><h2>${telegramEscape(channel.displayName)} <span class="badge ${channel.isActive ? '' : 'off'}">${channel.isActive ? 'Active' : 'Inactive'}</span></h2><a class="link" href="https://t.me/${channel.username}" target="_blank" rel="noopener noreferrer">@${channel.username} ↗</a><div class="meta">${telegramEscape(channel.language)} · ${telegramEscape(channel.redistributionPermissionStatus)} · every ${channel.syncIntervalSeconds}s · ${channel.retentionDays} day retention</div><div class="meta">Last sync: ${telegramDate(channel.lastSuccessfulSyncAtUtc)} · Next: ${telegramDate(channel.nextSyncAtUtc)} · Checkpoint: ${channel.lastMessageId}</div></div><div class="inline-actions"><button class="secondary" onclick="telegramEdit(${channel.id})">Edit</button><button class="secondary" onclick="telegramToggle(${channel.id})">${channel.isActive ? 'Disable' : 'Enable'}</button><button class="secondary" onclick="telegramChannelAction(${channel.id},'test')">Test</button><button class="secondary" onclick="telegramChannelAction(${channel.id},'sync')">Sync</button><button class="danger" onclick="telegramRemove(${channel.id})">Remove</button></div></div>${channel.lastError ? `<p class="source-error">${telegramEscape(channel.lastError)}</p>` : ''}</article>`).join('') || '<p class="empty">No Telegram sources configured. Add a public channel and record redistribution permission to begin.</p>';
    const historySource = document.getElementById('telegram-history-source');
    const selected = historySource.value;
    historySource.replaceChildren(new Option('All channels', ''));
    for (const channel of channels) historySource.add(new Option(channel.displayName, channel.id));
    historySource.value = selected;
    if (status.floodWaitUntilUtc && new Date(status.floodWaitUntilUtc) > new Date()) telegramMessage('Telegram flood-wait cooldown until ' + telegramDate(status.floodWaitUntilUtc));
    await Promise.all([telegramLoadPosts(), telegramLoadHistory()]);
  } catch (error) { telegramMessage(error.message, true); }
}

async function telegramControl(action) {
  try { const result = await telegramApi(action, 'POST'); telegramMessage(result.message || (action === 'cleanup' ? `Cleaned ${result.removedFiles} orphaned files.` : 'Session reconnected.')); await telegramLoad(); }
  catch (error) { telegramMessage(error.message, true); }
}
async function telegramPause(isPaused) {
  try { await telegramApi('pause', 'PUT', { isPaused }); telegramMessage(isPaused ? 'Automatic synchronization paused. Manual sync remains available.' : 'Automatic synchronization resumed.'); await telegramLoad(); }
  catch (error) { telegramMessage(error.message, true); }
}
async function telegramChannelAction(id, action) {
  try { const data = await telegramApi(`channels/${id}/${action}`, 'POST'); telegramMessage(data.message || (data.success ? 'Channel is accessible and permits redistribution at platform level. Recorded publisher permission is still required.' : 'Channel identity or protected-content check failed.')); }
  catch (error) { telegramMessage(error.message, true); }
}
async function telegramRemove(id) {
  if (!confirm('Retire this source and remove its imported content? Its identity will remain recorded to prevent automatic reimport.')) return;
  try { const data = await telegramApi(`channels/${id}`, 'DELETE'); telegramMessage(data.message); await telegramLoad(); }
  catch (error) { telegramMessage(error.message, true); }
}
function telegramRequest(channel) {
  return { channel: channel.username, categoryId: channel.categoryId, language: channel.language, isActive: channel.isActive, isAutoPublishEnabled: channel.isAutoPublishEnabled,
    redistributionPermissionStatus: channel.redistributionPermissionStatus, permissionNotes: channel.permissionNotes, syncIntervalSeconds: channel.syncIntervalSeconds, initialFetchLimit: channel.initialFetchLimit,
    maxPostsPerSync: channel.maxPostsPerSync, retentionDays: channel.retentionDays, displayPriority: channel.displayPriority };
}
async function telegramToggle(id) {
  const channel = telegramChannels.find(item => item.id === id);
  try { await telegramApi(`channels/${id}`, 'PUT', { ...telegramRequest(channel), isActive: !channel.isActive }); await telegramLoad(); }
  catch (error) { telegramMessage(error.message, true); }
}

function telegramDialog(html) {
  let dialog = document.getElementById('telegram-dialog');
  if (!dialog) { dialog = document.createElement('dialog'); dialog.id = 'telegram-dialog'; document.body.append(dialog); }
  dialog.innerHTML = html; if (!dialog.open) dialog.showModal(); return dialog;
}
function telegramAuthInstructions() {
  telegramDialog('<div class="list"><h2>Authenticate the dedicated account</h2><p class="summary">Use an interactive terminal on the application server as the service account. Stop the web service, run <code>dotnet cd-newsfeed.dll --telegram-auth</code>, enter the verification code and two-step verification password if requested, then start the service. Both processes must use the same private persistent session path. Codes and passwords stay in the terminal and are never stored by this website.</p><p class="meta">For a revoked session, revoke it in the official Telegram app, stop the service, securely archive the old session file, then run the command to create a new session. Read docs/TELEGRAM_NEWS_INTEGRATION.md before deployment.</p><button class="secondary" onclick="this.closest(\'dialog\').close()">Close</button></div>');
}

function telegramEdit(id) {
  const source = telegramChannels.find(item => item.id === id);
  const value = source || { username: '', categoryId: telegramCategoryList[0]?.id, language: 'Other', redistributionPermissionStatus: 'Unconfirmed', isActive: true,
    syncIntervalSeconds: telegramDefaults.defaultSyncIntervalSeconds || 60, initialFetchLimit: telegramDefaults.initialFetchLimit || 20, maxPostsPerSync: telegramDefaults.maxPostsPerSync || 100, retentionDays: telegramDefaults.retentionDays || 30, displayPriority: 0 };
  const field = (name, label, type = 'text', extra = '') => `<label><span>${label}</span><input class="field" name="${name}" type="${type}" value="${telegramEscape(value[name])}" ${extra} /></label>`;
  const select = (name, label, choices) => `<label><span>${label}</span><select class="field" name="${name}">${choices.map(([id, title]) => `<option value="${telegramEscape(id)}" ${String(value[name]) === String(id) ? 'selected' : ''}>${telegramEscape(title)}</option>`).join('')}</select></label>`;
  telegramDialog(`<form id="telegram-source-form" class="form-grid"><div class="wide card-head"><h2>${id ? 'Edit' : 'Add'} Telegram source</h2><button class="secondary" type="button" onclick="this.closest('dialog').close()">Close</button></div>
    <p class="meta wide">Use an accessible public broadcast channel. Sources without recorded redistribution authorization remain link-only; no captions or images are downloaded. Auto-publishing also requires the server-wide switch.</p>
    ${field('username', 'Channel username or t.me URL', 'text', 'required maxlength="100"')}${select('categoryId', 'Category', telegramCategoryList.map(item => [item.id, item.name]))}
    ${select('language', 'Original content language', ['Sinhala','English','Tamil','Other'].map(item => [item,item]))}${select('redistributionPermissionStatus', 'Redistribution permission', ['Unconfirmed','Authorized','Denied'].map(item => [item,item]))}
    <label class="wide"><span>Permission evidence / reference (required when authorized)</span><textarea class="field" name="permissionNotes" maxlength="1000" rows="3">${telegramEscape(value.permissionNotes)}</textarea></label>
    ${field('syncIntervalSeconds','Poll interval (seconds)','number','min="30" max="86400" required')}${field('initialFetchLimit','Initial eligible posts','number','min="1" max="100" required')}
    ${field('maxPostsPerSync','Posts per synchronization','number','min="1" max="500" required')}${field('retentionDays','Retention (days)','number','min="1" max="365" required')}${field('displayPriority','Display priority','number','min="0" max="1000" required')}
    <label class="wide"><input type="checkbox" name="isActive" style="width:auto" ${value.isActive ? 'checked' : ''} /> Enabled for synchronization</label>
    <label class="wide"><input type="checkbox" name="isAutoPublishEnabled" style="width:auto" ${value.isAutoPublishEnabled ? 'checked' : ''} /> Automatically publish authorized content</label>
    <p class="source-error wide" id="telegram-form-error" role="alert"></p><button class="primary wide" style="padding:12px" type="submit">Save source</button></form>`);
  document.getElementById('telegram-source-form').onsubmit = async event => {
    event.preventDefault();
    const form = event.target; const submit = form.querySelector('[type="submit"]'); submit.disabled = true;
    const data = Object.fromEntries(new FormData(form)); data.channel = data.username; delete data.username;
    for (const field of ['categoryId','syncIntervalSeconds','initialFetchLimit','maxPostsPerSync','retentionDays','displayPriority']) data[field] = Number(data[field]);
    data.isActive = form.elements.isActive.checked; data.isAutoPublishEnabled = form.elements.isAutoPublishEnabled.checked;
    try { await telegramApi(id ? `channels/${id}` : 'channels', id ? 'PUT' : 'POST', data); form.closest('dialog').close(); await telegramLoad(); telegramMessage('Source saved.'); }
    catch (error) { document.getElementById('telegram-form-error').textContent = error.message; }
    finally { submit.disabled = false; }
  };
}

async function telegramLoadPosts() {
  try {
    const query = new URLSearchParams({ page: telegramPostPage, pageSize: '10', status: document.getElementById('telegram-post-status').value });
    if (!query.get('status')) query.delete('status');
    const data = await telegramApi('posts?' + query);
    document.getElementById('telegram-posts').innerHTML = data.items.map(post => `<article class="card" style="margin:12px 0"><h2>${telegramEscape(post.source)} <span class="badge">${telegramEscape(post.status)}</span></h2><div class="meta">${telegramDate(post.publishedAt)} · ${telegramEscape(post.category.name)} · ${telegramEscape(post.language)}</div><p class="summary">${telegramEscape(post.caption)}</p><div style="display:flex;gap:8px;overflow-x:auto">${post.media.map(media => `<a href="${media.url}" target="_blank" rel="noopener"><img loading="lazy" src="${media.thumbnailUrl}" alt="Original image preview" style="height:180px;width:auto;object-fit:contain" /></a>`).join('')}</div><a class="link" href="${post.link}" target="_blank" rel="noopener noreferrer">View original post ↗</a><div class="inline-actions"><button class="secondary" onclick="telegramVisibility(${post.id},${post.status !== 'Approved'})">${post.status === 'Approved' ? 'Unpublish' : 'Publish'}</button><button class="danger" onclick="telegramDeletePost(${post.id})">Remove / takedown</button></div></article>`).join('') || '<p class="empty">No stories in this queue.</p>';
    document.getElementById('telegram-post-page').textContent = `Page ${data.page} · ${data.total} stories`;
    document.getElementById('telegram-post-next').disabled = data.page * data.pageSize >= data.total;
  } catch (error) { telegramMessage(error.message, true); }
}
async function telegramVisibility(id, visible) {
  try { await telegramApi(`posts/${id}/visibility`, 'PATCH', { visible }); await telegramLoad(); }
  catch (error) { telegramMessage(error.message, true); }
}
async function telegramDeletePost(id) {
  if (!confirm('Remove this story and suppress future imports of the same Telegram item?')) return;
  try { await telegramApi(`posts/${id}`, 'DELETE'); await telegramLoad(); }
  catch (error) { telegramMessage(error.message, true); }
}
function telegramChangePostPage(delta) { telegramPostPage = Math.max(1, telegramPostPage + delta); telegramLoadPosts(); }
function telegramChangeHistoryPage(delta) { telegramHistoryPage = Math.max(1, telegramHistoryPage + delta); telegramLoadHistory(); }
async function telegramLoadHistory() {
  try {
    const query = new URLSearchParams({ page: telegramHistoryPage, pageSize: '15' });
    const channel = document.getElementById('telegram-history-source').value; if (channel) query.set('channelId', channel);
    const data = await telegramApi('sync-history?' + query);
    document.getElementById('telegram-history').innerHTML = data.items.map(item => `<div class="topic-row"><div>${telegramEscape(telegramChannels.find(channel => channel.id === item.telegramChannelId)?.displayName || 'Source')}<div class="meta">${telegramDate(item.startedAtUtc)} · ${item.importedCount} imported</div>${item.error ? `<div class="source-error">${telegramEscape(item.error)}</div>` : ''}</div><span>${item.completedAtUtc ? item.success ? 'Success' : 'Failed' : 'Interrupted / in progress'}</span></div>`).join('') || '<p class="empty">No synchronization attempts yet.</p>';
    document.getElementById('telegram-history-page').textContent = `Page ${data.page} · ${data.total} attempts`;
    document.getElementById('telegram-history-next').disabled = data.page * data.pageSize >= data.total;
  } catch (error) { telegramMessage(error.message, true); }
}

function telegramCategories() {
  const dialog = telegramDialog(`<div class="list"><h2>News categories</h2><div id="telegram-category-message" role="alert" class="source-error"></div>${telegramCategoryList.map(category => `<div class="user-row"><span>${telegramEscape(category.name)}</span><div class="inline-actions"><button class="secondary" data-category-edit="${category.id}">Rename</button><button class="danger" data-category-delete="${category.id}">Delete</button></div></div>`).join('')}<form id="telegram-category-form"><label>New category<input class="field" name="name" maxlength="80" required /></label><button class="secondary" type="submit">Add category</button></form><button class="secondary" onclick="this.closest('dialog').close()">Close</button></div>`);
  const run = async (path, method, body) => { try { await telegramApi(path, method, body); await telegramLoad(); telegramCategories(); } catch (error) { document.getElementById('telegram-category-message').textContent = error.message; } };
  dialog.querySelector('#telegram-category-form').onsubmit = event => { event.preventDefault(); run('categories','POST',{ name: event.target.elements.name.value }); };
  dialog.querySelectorAll('[data-category-edit]').forEach(button => button.onclick = () => { const category = telegramCategoryList.find(item => item.id === Number(button.dataset.categoryEdit)); const name = prompt('Category name', category.name); if (name) run('categories/' + category.id,'PUT',{name}); });
  dialog.querySelectorAll('[data-category-delete]').forEach(button => button.onclick = () => { if (confirm('Delete this unused category?')) run('categories/' + button.dataset.categoryDelete,'DELETE'); });
}

setInterval(() => { if (currentAdmin && !document.hidden && !document.getElementById('section-telegram').classList.contains('hidden') && !document.getElementById('telegram-dialog')?.open) telegramLoad(); }, 60000);
