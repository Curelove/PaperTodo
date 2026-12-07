/* PaperTodo Mobile UI Controller — Editorial Paper Desk + Editor + GitHub Self-Updater */
(function () {
  'use strict';

  const { PaperTodoSyncEngine, randomId } = window.PaperTodoSync;
  const APP_VERSION = (window.PaperTodoNative && typeof window.PaperTodoNative.getAppVersion === 'function')
    ? String(window.PaperTodoNative.getAppVersion())
    : '1.0.0';

  const $ = (id) => document.getElementById(id);

  // Local UI preferences
  const prefs = loadPrefs();
  let currentScope = 'all'; // all | desktop | hidden | trash
  let currentTag = '';
  let searchQuery = '';
  let activePaperId = null;
  let editorPreviewMode = false;
  let editorSaveTimer = null;
  let latestReleaseInfo = null;
  let toastTimer = null;

  const sync = new PaperTodoSyncEngine({
    onStatus: (status, detail) => updateSyncStatusUi(status, detail),
    onDataChanged: (updatedId) => {
      renderDesk();
      if (activePaperId && updatedId === activePaperId) {
        refreshOpenEditorFromStore();
      }
    },
    onLog: (logs) => {
      const box = $('sync-log-box');
      if (box) box.textContent = logs.slice(0, 8).join('\n');
    }
  });

  function loadPrefs() {
    const def = { theme: 'system', scheme: 'warm', emptyStyle: 'mist' };
    try {
      const raw = localStorage.getItem('pt_mobile_prefs_v1');
      if (raw) return Object.assign(def, JSON.parse(raw));
    } catch (_) {}
    return def;
  }

  function savePrefs() {
    try {
      localStorage.setItem('pt_mobile_prefs_v1', JSON.stringify(prefs));
    } catch (_) {}
  }

  function applyThemePrefs() {
    const prefersDark = window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)').matches;
    const resolvedTheme = prefs.theme === 'system' ? (prefersDark ? 'dark' : 'light') : prefs.theme;
    document.body.setAttribute('data-theme', resolvedTheme);
    document.body.setAttribute('data-scheme', prefs.scheme || 'warm');

    const meta = $('meta-theme-color');
    const bgColor = getComputedStyle(document.body).getPropertyValue('--bg').trim() || '#F3ECE0';
    if (meta) meta.setAttribute('content', bgColor);
    if (window.PaperTodoNative && typeof window.PaperTodoNative.setSystemBars === 'function') {
      try {
        window.PaperTodoNative.setSystemBars(bgColor, resolvedTheme === 'dark');
      } catch (_) {}
    }

    syncSegActive('seg-theme', prefs.theme);
    syncSegActive('seg-scheme', prefs.scheme);
    syncSegActive('seg-empty-style', prefs.emptyStyle);
  }

  function syncSegActive(containerId, val) {
    const el = $(containerId);
    if (!el) return;
    el.querySelectorAll('button[data-val]').forEach(btn => {
      btn.classList.toggle('active', btn.dataset.val === val);
    });
  }

  function showToast(msg) {
    const el = $('toast');
    if (!el) return;
    el.textContent = msg;
    el.hidden = false;
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => { el.hidden = true; }, 2200);
  }

  function isPaperEmpty(paper) {
    if (!paper) return true;
    if (paper.type === 'todo') {
      const items = Array.isArray(paper.items) ? paper.items : [];
      return items.every(it => !String(it.text || '').trim());
    }
    return !String(paper.content || '').trim();
  }

  function resolvePaperTitle(paper) {
    const t = String(paper.title || '').trim();
    if (t) return t;
    if (paper.type === 'todo') {
      const first = (paper.items || []).find(i => String(i.text || '').trim());
      return first ? first.text.trim().slice(0, 24) : '未命名待办';
    }
    const line = String(paper.content || '').split('\n').map(l => l.trim()).find(Boolean);
    return line ? line.replace(/^#+\s*/, '').slice(0, 24) : '空白笔记';
  }

  function stripMarkdownForSnippet(raw) {
    return String(raw || '')
      .replace(/```[\s\S]*?```/g, (m) => m.replace(/```[a-zA-Z0-9_-]*\n?/g, '').replace(/```/g, '').trim())
      .replace(/^#{1,6}\s+/gm, '')
      .replace(/^>\s?/gm, '')
      .replace(/^[-*+]\s+\[[ xX]\]\s+/gm, '')
      .replace(/^[-*+]\s+/gm, '· ')
      .replace(/\[([^\]]+)\]\((https?:\/\/[^)\s]+)\)/g, '$1')
      .replace(/(\*\*|__|~~|`)/g, '')
      .replace(/(?<!\*)\*([^*]+)\*(?!\*)/g, '$1')
      .replace(/\s+/g, ' ')
      .trim();
  }

  function escapeHtml(s) {
    return String(s || '')
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  function renderMarkdownHtml(src) {
    const raw = String(src || '').replace(/\r\n/g, '\n');
    if (!raw.trim()) {
      return '<p class="md-empty-hint">这张纸片目前为空，点右上角「编辑」或直接点击此处开始输入。</p>';
    }
    const lines = raw.split('\n');
    let out = '';
    let inCode = false;
    let inList = false;

    const inline = (txt) => {
      let s = escapeHtml(txt);
      s = s.replace(/`([^`]+)`/g, '<code>$1</code>');
      s = s.replace(/\[([^\]]+)\]\((https?:\/\/[^)\s]+)\)/g, '<a href="$2" target="_blank" rel="noopener">$1</a>');
      s = s.replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>');
      s = s.replace(/~~([^~]+)~~/g, '<del>$1</del>');
      s = s.replace(/(?<!\*)\*([^*]+)\*(?!\*)/g, '<em>$1</em>');
      return s;
    };

    for (const line of lines) {
      const tr = line.trimStart();
      if (tr.startsWith('```')) {
        if (inList) { out += '</ul>'; inList = false; }
        if (!inCode) { out += '<pre><code>'; inCode = true; }
        else { out += '</code></pre>'; inCode = false; }
        continue;
      }
      if (inCode) {
        out += escapeHtml(line) + '\n';
        continue;
      }
      if (!line.trim()) {
        if (inList) { out += '</ul>'; inList = false; }
        continue;
      }
      if (tr === '---' || tr === '***' || tr === '___') {
        if (inList) { out += '</ul>'; inList = false; }
        out += '<hr />';
        continue;
      }
      if (tr.startsWith('### ')) {
        if (inList) { out += '</ul>'; inList = false; }
        out += `<h3>${inline(tr.slice(4))}</h3>`;
        continue;
      }
      if (tr.startsWith('## ')) {
        if (inList) { out += '</ul>'; inList = false; }
        out += `<h2>${inline(tr.slice(3))}</h2>`;
        continue;
      }
      if (tr.startsWith('# ')) {
        if (inList) { out += '</ul>'; inList = false; }
        out += `<h1>${inline(tr.slice(2))}</h1>`;
        continue;
      }
      if (tr.startsWith('> ')) {
        if (inList) { out += '</ul>'; inList = false; }
        out += `<blockquote>${inline(tr.slice(2))}</blockquote>`;
        continue;
      }
      if (tr.startsWith('- [x] ') || tr.startsWith('- [X] ')) {
        if (!inList) { out += '<ul>'; inList = true; }
        out += `<li><del>${inline(tr.slice(6))}</del></li>`;
        continue;
      }
      if (tr.startsWith('- [ ] ')) {
        if (!inList) { out += '<ul>'; inList = true; }
        out += `<li>${inline(tr.slice(6))}</li>`;
        continue;
      }
      if (tr.startsWith('- ') || tr.startsWith('* ')) {
        if (!inList) { out += '<ul>'; inList = true; }
        out += `<li>${inline(tr.slice(2))}</li>`;
        continue;
      }
      if (inList) { out += '</ul>'; inList = false; }
      out += `<p>${inline(line)}</p>`;
    }
    if (inCode) out += '</code></pre>';
    if (inList) out += '</ul>';
    return out;
  }

  function svgPaperIcon(type, empty) {
    if (type === 'todo') {
      if (empty) {
        return '<svg class="card-type-ico" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><rect x="4" y="4" width="16" height="16" rx="3"/></svg>';
      }
      return '<svg class="card-type-ico" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><rect x="4" y="4" width="16" height="16" rx="3"/><polyline points="8.5 12 11 14.5 16 9.5"/></svg>';
    }
    if (empty) {
      return '<svg class="card-type-ico" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8z"/><polyline points="14 3 14 8 19 8"/></svg>';
    }
    return '<svg class="card-type-ico" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8z"/><polyline points="14 3 14 8 19 8"/><line x1="9" y1="13" x2="15" y2="13"/><line x1="9" y1="17" x2="13" y2="17"/></svg>';
  }

  function updateSyncStatusUi(status, detail) {
    const dot = $('sync-dot');
    const lbl = $('sync-pill-label');
    const sBadge = $('settings-sync-status');
    const banner = $('pair-banner');

    dot.className = 'status-dot';
    let text = '未配对';
    if (status === 'connected') {
      dot.classList.add('connected');
      text = '已实时同步';
    } else if (status === 'connecting' || status === 'reconnecting') {
      dot.classList.add('connecting');
      text = status === 'connecting' ? '连接中…' : '重连中…';
    } else if (status === 'error') {
      dot.classList.add('error');
      text = '连接异常';
    }
    lbl.textContent = text;
    if (sBadge) sBadge.textContent = detail ? `${text} · ${detail}` : text;
    if (banner) banner.hidden = sync.hasPairing();
  }

  function renderDesk() {
    const active = sync.getActivePapers();
    const trashed = sync.getTrashedPapers();
    const desktopCount = active.filter(p => p.pcVisible !== false).length;
    const hiddenCount = active.filter(p => p.pcVisible === false).length;

    $('brand-count-sub').textContent = `${active.length} 张纸片 · 桌面 ${desktopCount}`;
    $('cnt-all').textContent = String(active.length);
    $('cnt-desktop').textContent = String(desktopCount);
    $('cnt-hidden').textContent = String(hiddenCount);
    $('cnt-trash').textContent = String(trashed.length);

    document.querySelectorAll('.scope-tab').forEach(tab => {
      tab.classList.toggle('active', tab.dataset.scope === currentScope);
    });

    // Render tag ribbon (hidden in Trash view)
    const ribbon = $('tag-ribbon');
    ribbon.innerHTML = '';
    if (currentScope !== 'trash') {
      const tags = sync.getSavedTags();
      const usedTags = new Set(active.map(p => p.tag).filter(Boolean));
      const allTags = Array.from(new Set([...tags, ...usedTags]));
      if (allTags.length > 0) {
        const allBtn = document.createElement('button');
        allBtn.type = 'button';
        allBtn.className = 'tag-chip' + (!currentTag ? ' active' : '');
        allBtn.textContent = '全部标签';
        allBtn.onclick = () => { currentTag = ''; renderDesk(); };
        ribbon.appendChild(allBtn);

        for (const t of allTags) {
          const btn = document.createElement('button');
          btn.type = 'button';
          btn.className = 'tag-chip' + (currentTag === t ? ' active' : '');
          btn.textContent = `# ${t}`;
          btn.onclick = () => { currentTag = currentTag === t ? '' : t; renderDesk(); };
          ribbon.appendChild(btn);
        }
      }
    }

    // Filter dataset
    let list = currentScope === 'trash' ? trashed : active;
    if (currentScope === 'desktop') list = list.filter(p => p.pcVisible !== false);
    if (currentScope === 'hidden') list = list.filter(p => p.pcVisible === false);
    if (currentScope !== 'trash' && currentTag) {
      list = list.filter(p => p.tag === currentTag);
    }

    const q = searchQuery.trim().toLowerCase();
    if (q) {
      const terms = q.split(/\s+/).filter(Boolean);
      list = list.filter(p => {
        const hay = [
          p.title || '',
          p.tag ? '#' + p.tag : '',
          p.content || '',
          ...(p.items || []).map(i => i.text || '')
        ].join(' ').toLowerCase();
        return terms.every(t => hay.includes(t));
      });
    }

    const desk = $('paper-desk');
    const emptyEl = $('empty-desk');
    const dock = $('bottom-dock');
    desk.innerHTML = '';
    dock.hidden = currentScope === 'trash';

    if (list.length === 0) {
      emptyEl.hidden = false;
      if (currentScope === 'trash') {
        $('empty-title').textContent = '回收站为空';
        $('empty-desc').textContent = '在电脑或手机上删除的纸片会先保留在这里 30 天，随时可还原。';
      } else if (q || currentTag) {
        $('empty-title').textContent = '没有匹配的纸片';
        $('empty-desc').textContent = '换个关键词或切换上方筛选标签试试。';
      } else {
        $('empty-title').textContent = '桌面上还没有纸片';
        $('empty-desc').textContent = '点击下方按钮新建笔记或待办，或绑定电脑端同步已有纸片。';
      }
      return;
    }

    emptyEl.hidden = true;
    for (const paper of list) {
      desk.appendChild(buildPaperCard(paper, currentScope === 'trash'));
    }
  }

  function buildPaperCard(paper, isTrash) {
    const empty = isPaperEmpty(paper);
    const card = document.createElement('div');
    card.className = 'paper-card';
    if (!isTrash && empty && prefs.emptyStyle === 'mist') card.classList.add('is-empty-mist');
    if (!isTrash && empty && prefs.emptyStyle === 'dashed') card.classList.add('is-empty-dashed');

    const title = resolvePaperTitle(paper);
    const headHtml = `
      <div class="card-head">
        ${svgPaperIcon(paper.type, empty && prefs.emptyStyle !== 'off')}
        <div class="card-title">${escapeHtml(title)}</div>
        ${paper.tag ? `<span class="card-tag">${escapeHtml(paper.tag)}</span>` : ''}
      </div>
    `;

    let bodyHtml = '';
    if (paper.type === 'todo') {
      const items = (paper.items || []).filter(i => String(i.text || '').trim());
      if (items.length === 0) {
        bodyHtml = '<div class="card-snippet">空白待办纸 · 点开添加事项</div>';
      } else {
        const tickSvg = '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round"><polyline points="3.2 8.2 6.6 11.5 12.8 4.8"/></svg>';
        const rows = items.slice(0, 3).map(it => `
          <div class="card-todo-row ${it.done ? 'done' : ''}">
            <span class="mini-box">${it.done ? tickSvg : ''}</span>
            <span>${escapeHtml(it.text)}</span>
          </div>
        `).join('');
        bodyHtml = `<div class="card-todo-preview">${rows}</div>`;
      }
    } else {
      const text = stripMarkdownForSnippet(paper.content || '');
      bodyHtml = text
        ? `<div class="card-snippet">${escapeHtml(text.slice(0, 180))}</div>`
        : '<div class="card-snippet">空白便签 · 点开记录内容</div>';
    }

    let footHtml = '';
    if (isTrash) {
      const daysLeft = Math.max(1, Math.ceil((30 * 86400000 - (Date.now() - (paper.trashedAt || Date.now()))) / 86400000));
      footHtml = `
        <div class="card-foot">
          <span>30 天回收站 · 剩余约 ${daysLeft} 天</span>
        </div>
        <div class="trash-actions">
          <button type="button" class="btn-primary-sm" data-act="restore">还原到双端</button>
          <button type="button" class="btn-danger-ghost-sm" data-act="purge">彻底清空</button>
        </div>
      `;
    } else {
      const visLabel = paper.pcVisible === false ? '电脑已隐藏' : '电脑桌面显示';
      const metric = paper.type === 'todo'
        ? `${(paper.items || []).filter(i => i.done).length}/${(paper.items || []).length} 已完成`
        : (empty ? '空便签' : `${String(paper.content || '').length} 字`);
      footHtml = `
        <div class="card-foot">
          <span class="card-state-badge">${visLabel}</span>
          <span>${metric}</span>
        </div>
      `;
    }

    card.innerHTML = headHtml + bodyHtml + footHtml;
    if (isTrash) {
      card.querySelector('[data-act="restore"]').onclick = (e) => {
        e.stopPropagation();
        sync.restorePaper(paper.id);
        showToast('已还原纸片并同步至电脑');
      };
      card.querySelector('[data-act="purge"]').onclick = (e) => {
        e.stopPropagation();
        sync.purgePaper(paper.id);
        showToast('已彻底清空');
      };
    } else {
      card.onclick = () => openEditor(paper.id);
    }
    return card;
  }

  // Editor Sheet
  function openEditor(paperId, startInEdit = false) {
    const paper = sync.getPaperById(paperId);
    if (!paper) return;
    activePaperId = paperId;
    editorPreviewMode = paper.type === 'note' && !startInEdit && !isPaperEmpty(paper);

    $('editor-sheet').hidden = false;
    $('editor-more-menu').hidden = true;
    populateEditorFields(paper);
  }

  function populateEditorFields(paper) {
    $('editor-title').value = paper.title || '';
    $('editor-tag-label').textContent = paper.tag ? `# ${paper.tag}` : '添加标签';
    $('editor-pc-vis-label').textContent = paper.pcVisible === false ? '电脑已隐藏' : '电脑桌面显示';
    $('editor-save-state').textContent = '已同步';

    const isNote = paper.type !== 'todo';
    $('editor-note-wrap').hidden = !isNote;
    $('editor-todo-wrap').hidden = isNote;
    $('btn-editor-mode').hidden = !isNote;

    if (isNote) {
      $('note-textarea').value = paper.content || '';
      updateNoteEditorModeUi();
    } else {
      $('md-toolbar').hidden = true;
      renderTodoEditorRows(paper);
    }
  }

  function refreshOpenEditorFromStore() {
    if (!activePaperId) return;
    const paper = sync.getPaperById(activePaperId);
    if (!paper || paper.state !== 'active') {
      closeEditor();
      return;
    }
    // Avoid clobbering active typing cursor inside textarea
    const ta = $('note-textarea');
    if (document.activeElement !== ta && document.activeElement !== $('editor-title')) {
      populateEditorFields(paper);
    }
  }

  function updateNoteEditorModeUi() {
    const previewEl = $('md-preview');
    const ta = $('note-textarea');
    const toolbar = $('md-toolbar');
    const modeBtn = $('btn-editor-mode');

    if (editorPreviewMode) {
      previewEl.innerHTML = renderMarkdownHtml(ta.value);
      previewEl.hidden = false;
      ta.hidden = true;
      toolbar.hidden = true;
      modeBtn.textContent = '编辑';
    } else {
      previewEl.hidden = true;
      ta.hidden = false;
      toolbar.hidden = false;
      modeBtn.textContent = '预览';
    }
  }

  function renderTodoEditorRows(paper) {
    const listEl = $('todo-list');
    listEl.innerHTML = '';
    const items = Array.isArray(paper.items) ? paper.items : [];
    let doneCount = 0;

    items.forEach((it, idx) => {
      if (it.done) doneCount++;
      const row = document.createElement('div');
      row.className = 'todo-row' + (it.done ? ' done' : '');

      const chk = document.createElement('button');
      chk.type = 'button';
      chk.className = 'todo-check';
      chk.setAttribute('aria-label', it.done ? '取消完成' : '标记完成');
      chk.innerHTML = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.6" stroke-linecap="round" stroke-linejoin="round"><polyline points="5 12.5 10 17.5 19 7.5"/></svg>';
      chk.onclick = () => {
        it.done = !it.done;
        commitActivePaperChange(true);
        renderTodoEditorRows(paper);
      };

      const inp = document.createElement('input');
      inp.type = 'text';
      inp.className = 'todo-text-input';
      inp.value = it.text || '';
      inp.oninput = () => {
        it.text = inp.value;
        scheduleEditorSave();
      };

      const ops = document.createElement('div');
      ops.className = 'todo-row-ops';
      if (idx > 0) {
        const up = document.createElement('button');
        up.type = 'button';
        up.className = 'todo-mini-btn';
        up.title = '上移';
        up.innerHTML = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round"><polyline points="18 15 12 9 6 15"/></svg>';
        up.onclick = () => {
          [items[idx - 1], items[idx]] = [items[idx], items[idx - 1]];
          commitActivePaperChange(true);
          renderTodoEditorRows(paper);
        };
        ops.appendChild(up);
      }

      const del = document.createElement('button');
      del.type = 'button';
      del.className = 'todo-mini-btn danger';
      del.title = '删除事项';
      del.innerHTML = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round"><line x1="6" y1="6" x2="18" y2="18"/><line x1="18" y1="6" x2="6" y2="18"/></svg>';
      del.onclick = () => {
        items.splice(idx, 1);
        commitActivePaperChange(true);
        renderTodoEditorRows(paper);
      };
      ops.appendChild(del);

      row.append(chk, inp, ops);
      listEl.appendChild(row);
    });

    $('todo-stats').textContent = `${doneCount} / ${items.length} 已完成`;
  }

  function scheduleEditorSave() {
    $('editor-save-state').textContent = '保存中…';
    clearTimeout(editorSaveTimer);
    editorSaveTimer = setTimeout(() => commitActivePaperChange(false), 420);
  }

  async function commitActivePaperChange(immediate) {
    clearTimeout(editorSaveTimer);
    if (!activePaperId) return;
    const paper = sync.getPaperById(activePaperId);
    if (!paper) return;

    const updated = Object.assign({}, paper, {
      title: $('editor-title').value,
      content: paper.type === 'todo' ? '' : $('note-textarea').value
    });
    await sync.savePaperLocalAndSync(updated);
    $('editor-save-state').textContent = sync.status === 'connected' ? '已实时同步' : '已本地保存';
    if (immediate) renderDesk();
  }

  async function closeEditor() {
    if (activePaperId) {
      await commitActivePaperChange(true);
    }
    activePaperId = null;
    $('editor-sheet').hidden = true;
    $('editor-more-menu').hidden = true;
  }

  // Create new papers
  async function createNewPaper(type) {
    const paper = await sync.savePaperLocalAndSync({
      id: randomId('p'),
      type,
      title: '',
      tag: currentTag || '',
      content: '',
      items: [],
      pcVisible: true
    });
    renderDesk();
    openEditor(paper.id, true);
    setTimeout(() => {
      if (type === 'note') $('note-textarea').focus();
      else $('todo-new-input').focus();
    }, 60);
  }

  // Markdown toolbar insertion
  function applyMdSnippet(kind) {
    const ta = $('note-textarea');
    const start = ta.selectionStart || 0;
    const end = ta.selectionEnd || 0;
    const sel = ta.value.slice(start, end);
    let insert = '';
    if (kind === 'h2') insert = `## ${sel || '小标题'}`;
    else if (kind === 'bold') insert = `**${sel || '重点内容'}**`;
    else if (kind === 'list') insert = `- ${sel || '列表项'}`;
    else if (kind === 'check') insert = `- [ ] ${sel || '待办项'}`;
    else if (kind === 'quote') insert = `> ${sel || '引用内容'}`;
    else if (kind === 'code') insert = sel.includes('\n') ? `\`\`\`\n${sel}\n\`\`\`` : `\`${sel || '代码'}\``;
    ta.setRangeText(insert, start, end, 'end');
    ta.focus();
    scheduleEditorSave();
  }

  // Tag Picker Modal
  function openTagModal() {
    if (!activePaperId) return;
    const paper = sync.getPaperById(activePaperId);
    if (!paper) return;
    const grid = $('tag-picker-grid');
    grid.innerHTML = '';

    const noneBtn = document.createElement('button');
    noneBtn.type = 'button';
    noneBtn.className = 'tag-pick-btn' + (!paper.tag ? ' active' : '');
    noneBtn.textContent = '无标签';
    noneBtn.onclick = async () => {
      paper.tag = '';
      await commitActivePaperChange(true);
      $('editor-tag-label').textContent = '添加标签';
      $('tag-modal').hidden = true;
    };
    grid.appendChild(noneBtn);

    for (const tag of sync.getSavedTags()) {
      const b = document.createElement('button');
      b.type = 'button';
      b.className = 'tag-pick-btn' + (paper.tag === tag ? ' active' : '');
      b.textContent = `# ${tag}`;
      b.onclick = async () => {
        paper.tag = tag;
        await commitActivePaperChange(true);
        $('editor-tag-label').textContent = `# ${tag}`;
        $('tag-modal').hidden = true;
      };
      grid.appendChild(b);
    }
    $('tag-modal').hidden = false;
  }

  // Settings Modal
  function openSettingsModal() {
    $('input-device-name').value = sync.config.deviceName || '';
    $('input-pair-code').value = sync.hasPairing()
      ? `papertodo-sync://v1?r=${encodeURIComponent(sync.config.roomId)}&k=${encodeURIComponent(sync.config.secretKey)}&b=${encodeURIComponent(sync.config.brokerUrl)}`
      : '';
    $('input-github-repo').value = sync.config.githubRepo || 'Curelove/PaperTodo';
    $('app-version-badge').textContent = `v${APP_VERSION}`;
    $('sync-log-box').textContent = sync.logs.slice(0, 8).join('\n');
    updateSyncStatusUi(sync.status, '');
    $('settings-modal').hidden = false;
  }

  // GitHub Release In-App Self-Updater (with China mirror fallback + mandatory SHA-256 verification)
  function compareSemver(a, b) {
    const pa = String(a || '').replace(/^v/i, '').split(/[-+]/)[0].split('.').map(n => parseInt(n, 10) || 0);
    const pb = String(b || '').replace(/^v/i, '').split(/[-+]/)[0].split('.').map(n => parseInt(n, 10) || 0);
    for (let i = 0; i < Math.max(pa.length, pb.length); i++) {
      const va = pa[i] || 0;
      const vb = pb[i] || 0;
      if (va !== vb) return va > vb ? 1 : -1;
    }
    return 0;
  }

  async function checkGitHubUpdate(silent = false) {
    const repo = ($('input-github-repo') ? $('input-github-repo').value.trim() : '') || sync.config.githubRepo || 'Curelove/PaperTodo';
    sync.updateGitHubRepo(repo);

    const box = $('update-box');
    const head = $('update-head');
    const notes = $('update-notes');
    const st = $('update-status-text');
    const installBtn = $('btn-install-update');
    if (!silent) {
      box.hidden = false;
      head.textContent = '正在检查 GitHub 最新版本…';
      notes.textContent = '';
      st.textContent = '';
      installBtn.hidden = true;
    }

    try {
      const release = await fetchLatestRelease(repo);
      if (!release) {
        if (!silent) head.textContent = '仓库暂无可下载的安卓 Release 版本';
        return;
      }

      const remoteVer = release.version;
      const isNewer = compareSemver(remoteVer, APP_VERSION) > 0;
      latestReleaseInfo = release;

      if (isNewer) {
        $('settings-update-dot').hidden = false;
      }

      if (!silent) {
        head.textContent = isNewer
          ? `发现新版本：v${remoteVer}（当前 v${APP_VERSION}）`
          : `当前已是最新版本（v${APP_VERSION}）`;
        notes.textContent = release.notes || '包含最新跨端同步优化与体验修复。';
        if (release.apkUrl) {
          installBtn.hidden = false;
          installBtn.textContent = isNewer ? `一键下载并安装 v${remoteVer}` : `重新下载安装 v${remoteVer}`;
        }
        st.textContent = release.sha256 ? `已获取 SHA-256 校验摘要：${release.sha256.slice(0, 16)}…` : '准备就绪';
      }
    } catch (err) {
      if (!silent) {
        head.textContent = '检查更新失败';
        st.textContent = (err && err.message) ? err.message : '网络暂时不可用，请稍后重试';
      }
    }
  }

  async function fetchLatestRelease(repo) {
    if (window.PaperTodoNative && typeof window.PaperTodoNative.fetchReleaseMetadata === 'function') {
      const raw = String(window.PaperTodoNative.fetchReleaseMetadata(repo));
      if (!raw) return null;
      const parsed = JSON.parse(raw);
      if (parsed.error) throw new Error(parsed.error);
      return parsed;
    }

    const resp = await fetch(`https://api.github.com/repos/${repo}/releases/latest`, {
      headers: { Accept: 'application/vnd.github+json' }
    });
    if (!resp.ok) throw new Error(`GitHub API HTTP ${resp.status}`);
    const data = await resp.json();
    const assets = Array.isArray(data.assets) ? data.assets : [];
    const apk = assets.find(a => /\.apk$/i.test(a.name || ''));
    const shaAsset = assets.find(a => /sha256/i.test(a.name || ''));
    let sha256 = '';
    if (shaAsset && apk) {
      try {
        const sResp = await fetch(shaAsset.browser_download_url);
        if (sResp.ok) {
          const text = await sResp.text();
          for (const line of text.split(/\r?\n/)) {
            if (line.includes(apk.name)) {
              const m = line.match(/[a-fA-F0-9]{64}/);
              if (m) sha256 = m[0].toLowerCase();
            }
          }
        }
      } catch (_) {}
    }
    const verMatch = String(data.tag_name || '').match(/(\d+\.\d+(?:\.\d+)?)/);
    return {
      tag: data.tag_name || '',
      version: verMatch ? verMatch[1] : String(data.tag_name || '').replace(/^v/i, ''),
      notes: String(data.body || '').slice(0, 800),
      apkName: apk ? apk.name : '',
      apkUrl: apk ? apk.browser_download_url : '',
      sha256
    };
  }

  function startInAppUpdateInstall() {
    if (!latestReleaseInfo || !latestReleaseInfo.apkUrl) {
      showToast('未找到 APK 下载地址');
      return;
    }
    if (window.PaperTodoNative && typeof window.PaperTodoNative.downloadAndInstallApk === 'function') {
      $('update-progress-track').hidden = false;
      $('update-progress-fill').style.width = '8%';
      $('update-status-text').textContent = '正在下载安装包…';
      window.PaperTodoNative.downloadAndInstallApk(
        latestReleaseInfo.apkUrl,
        latestReleaseInfo.apkName || 'PaperTodo-Mobile.apk',
        latestReleaseInfo.sha256 || ''
      );
    } else {
      window.open(latestReleaseInfo.apkUrl, '_blank');
    }
  }

  // Native Android Update Progress Callbacks
  window.__onUpdateProgress = function (pct, message) {
    $('update-box').hidden = false;
    $('update-progress-track').hidden = false;
    $('update-progress-fill').style.width = `${Math.max(0, Math.min(100, pct))}%`;
    $('update-status-text').textContent = message || `下载中 ${pct}%`;
  };
  window.__onUpdateError = function (message) {
    $('update-box').hidden = false;
    $('update-status-text').textContent = `更新失败：${message}`;
    showToast(message || '更新失败');
  };
  window.__onNativeBackPressed = function () {
    if (!$('tag-modal').hidden) { $('tag-modal').hidden = true; return true; }
    if (!$('settings-modal').hidden) { $('settings-modal').hidden = true; return true; }
    if (!$('editor-sheet').hidden) { closeEditor(); return true; }
    return false;
  };
  window.__onNativePairingUri = async function (uri) {
    if (await sync.setPairingFromCode(uri)) {
      showToast('扫码配对成功，正在同步纸片');
      renderDesk();
    }
  };

  // Wire all DOM events
  function bindEvents() {
    $('btn-sync-pill').onclick = openSettingsModal;
    $('btn-settings').onclick = openSettingsModal;
    $('btn-banner-pair').onclick = openSettingsModal;
    $('btn-settings-close').onclick = () => { $('settings-modal').hidden = true; };

    $('btn-search-toggle').onclick = () => {
      const d = $('search-drawer');
      d.hidden = !d.hidden;
      if (!d.hidden) $('search-input').focus();
      else {
        searchQuery = '';
        $('search-input').value = '';
        $('btn-search-clear').hidden = true;
        renderDesk();
      }
    };
    $('search-input').oninput = (e) => {
      searchQuery = e.target.value;
      $('btn-search-clear').hidden = !searchQuery;
      renderDesk();
    };
    $('btn-search-clear').onclick = () => {
      searchQuery = '';
      $('search-input').value = '';
      $('btn-search-clear').hidden = true;
      renderDesk();
    };

    document.querySelectorAll('.scope-tab').forEach(tab => {
      tab.onclick = () => {
        currentScope = tab.dataset.scope;
        renderDesk();
      };
    });

    $('btn-new-note').onclick = () => createNewPaper('note');
    $('btn-new-todo').onclick = () => createNewPaper('todo');

    $('btn-editor-back').onclick = closeEditor;
    $('editor-title').oninput = scheduleEditorSave;
    $('note-textarea').oninput = scheduleEditorSave;
    $('md-preview').onclick = () => {
      editorPreviewMode = false;
      updateNoteEditorModeUi();
      $('note-textarea').focus();
    };
    $('btn-editor-mode').onclick = () => {
      editorPreviewMode = !editorPreviewMode;
      updateNoteEditorModeUi();
      if (!editorPreviewMode) $('note-textarea').focus();
    };
    $('btn-editor-tag').onclick = openTagModal;
    $('btn-editor-pc-vis').onclick = async () => {
      const paper = sync.getPaperById(activePaperId);
      if (!paper) return;
      paper.pcVisible = paper.pcVisible === false;
      $('editor-pc-vis-label').textContent = paper.pcVisible ? '电脑桌面显示' : '电脑已隐藏';
      await commitActivePaperChange(true);
      showToast(paper.pcVisible ? '已切换为在电脑桌面显示' : '已切换为在电脑隐藏');
    };

    $('btn-editor-more').onclick = (e) => {
      e.stopPropagation();
      $('editor-more-menu').hidden = !$('editor-more-menu').hidden;
    };
    document.addEventListener('click', () => {
      $('editor-more-menu').hidden = true;
    });

    $('act-copy-paper').onclick = async () => {
      const paper = sync.getPaperById(activePaperId);
      if (!paper) return;
      const text = paper.type === 'todo'
        ? (paper.items || []).map(i => `${i.done ? '[x]' : '[ ]'} ${i.text}`).join('\n')
        : (paper.content || '');
      try {
        if (window.PaperTodoNative && typeof window.PaperTodoNative.copyText === 'function') {
          window.PaperTodoNative.copyText(text);
        } else if (navigator.clipboard) {
          await navigator.clipboard.writeText(text);
        }
        showToast('已复制正文内容');
      } catch (_) {
        showToast('复制失败');
      }
    };

    $('act-export-md').onclick = () => {
      const paper = sync.getPaperById(activePaperId);
      if (!paper) return;
      const title = resolvePaperTitle(paper);
      const body = paper.type === 'todo'
        ? (paper.items || []).map(i => `- [${i.done ? 'x' : ' '}] ${i.text}`).join('\n')
        : (paper.content || '');
      const md = `# ${title}\n\n${body}\n`;
      const blob = new Blob([md], { type: 'text/markdown;charset=utf-8' });
      const url = URL.createObjectURL(blob);
      const a = document.createElement('a');
      a.href = url;
      a.download = `${title.replace(/[\\/:*?"<>|]/g, '_')}.md`;
      a.click();
      setTimeout(() => URL.revokeObjectURL(url), 1000);
    };

    $('act-trash-paper').onclick = async () => {
      if (!activePaperId) return;
      const id = activePaperId;
      activePaperId = null;
      $('editor-sheet').hidden = true;
      await sync.trashPaper(id);
      showToast('已移入 30 天回收站');
    };

    // Todo Add & Clear Done
    const addTodoItem = () => {
      const inp = $('todo-new-input');
      const txt = inp.value.trim();
      if (!txt || !activePaperId) return;
      const paper = sync.getPaperById(activePaperId);
      if (!paper) return;
      paper.items = Array.isArray(paper.items) ? paper.items : [];
      paper.items.push({ id: randomId('i'), text: txt, done: false, order: paper.items.length });
      inp.value = '';
      commitActivePaperChange(true);
      renderTodoEditorRows(paper);
    };
    $('btn-todo-add').onclick = addTodoItem;
    $('todo-new-input').onkeydown = (e) => {
      if (e.key === 'Enter') { e.preventDefault(); addTodoItem(); }
    };
    $('btn-todo-clear-done').onclick = () => {
      const paper = sync.getPaperById(activePaperId);
      if (!paper) return;
      paper.items = (paper.items || []).filter(i => !i.done);
      commitActivePaperChange(true);
      renderTodoEditorRows(paper);
    };

    // Markdown Toolbar
    $('md-toolbar').querySelectorAll('button[data-md]').forEach(btn => {
      btn.onclick = () => applyMdSnippet(btn.dataset.md);
    });

    // Tag modal
    $('btn-tag-close').onclick = () => { $('tag-modal').hidden = true; };
    $('btn-add-new-tag').onclick = async () => {
      const inp = $('input-new-tag');
      const v = inp.value.trim();
      if (!v) return;
      await sync.addSavedTag(v);
      inp.value = '';
      openTagModal();
    };

    // Settings controls
    $('input-device-name').onchange = (e) => sync.updateDeviceName(e.target.value);
    $('btn-pair-connect').onclick = async () => {
      const raw = $('input-pair-code').value.trim();
      if (await sync.setPairingFromCode(raw)) {
        showToast('配对成功，正在与电脑双向同步');
      } else {
        showToast('配对码格式无效，请从电脑端复制完整配对码');
      }
    };
    $('btn-pair-paste').onclick = async () => {
      try {
        let clip = '';
        if (window.PaperTodoNative && typeof window.PaperTodoNative.readClipboard === 'function') {
          clip = String(window.PaperTodoNative.readClipboard() || '');
        } else if (navigator.clipboard) {
          clip = await navigator.clipboard.readText();
        }
        if (clip.trim()) {
          $('input-pair-code').value = clip.trim();
          if (await sync.setPairingFromCode(clip.trim())) {
            showToast('已粘贴并连接电脑');
          } else {
            showToast('已粘贴，但不是有效的 PaperTodo 配对码');
          }
        } else {
          showToast('剪贴板为空');
        }
      } catch (_) {
        showToast('请长按输入框手动粘贴配对码');
      }
    };
    $('btn-sync-now').onclick = () => {
      sync.forceFullSync();
      showToast('正在执行双向对账…');
    };
    $('btn-pair-clear').onclick = () => {
      sync.clearPairing();
      $('input-pair-code').value = '';
      showToast('已解除配对');
    };

    $('seg-theme').querySelectorAll('button').forEach(b => {
      b.onclick = () => { prefs.theme = b.dataset.val; savePrefs(); applyThemePrefs(); };
    });
    $('seg-scheme').querySelectorAll('button').forEach(b => {
      b.onclick = () => { prefs.scheme = b.dataset.val; savePrefs(); applyThemePrefs(); };
    });
    $('seg-empty-style').querySelectorAll('button').forEach(b => {
      b.onclick = () => { prefs.emptyStyle = b.dataset.val; savePrefs(); applyThemePrefs(); renderDesk(); };
    });

    $('btn-check-update').onclick = () => checkGitHubUpdate(false);
    $('btn-install-update').onclick = startInAppUpdateInstall;

    // Close modals when tapping backdrop
    ['settings-modal', 'tag-modal'].forEach(id => {
      $(id).onclick = (e) => {
        if (e.target === $(id)) $(id).hidden = true;
      };
    });

    if (window.matchMedia) {
      window.matchMedia('(prefers-color-scheme: dark)').addEventListener('change', applyThemePrefs);
    }
  }

  // Expose testing hook for automated visual verification (populates rich realistic state without touching real rooms)
  window.__paperTodoInjectDemoData = function (demo) {
    if (!demo) return;
    sync.ledger = Object.assign(sync.ledger, demo);
    sync._saveLedger();
    if (demo._mockConnected) {
      sync.config.roomId = 'pt_demo';
      sync.config.secretKey = 'demo_secret_key_for_visual_audit_1234';
      sync.status = 'connected';
      updateSyncStatusUi('connected', '0.3s');
    }
    renderDesk();
  };
  window.__paperTodoSetPrefs = function (p) {
    Object.assign(prefs, p || {});
    applyThemePrefs();
    renderDesk();
  };
  window.__paperTodoOpenEditor = openEditor;
  window.__paperTodoOpenSettings = openSettingsModal;

  bindEvents();
  applyThemePrefs();
  renderDesk();
  updateSyncStatusUi(sync.hasPairing() ? 'connecting' : 'unpaired', '');
  if (sync.hasPairing()) {
    sync.connect();
  }

  // Quiet background update check at most once every 24h
  try {
    const lastCheck = parseInt(localStorage.getItem('pt_last_update_chk') || '0', 10);
    if (Date.now() - lastCheck > 24 * 60 * 60 * 1000) {
      localStorage.setItem('pt_last_update_chk', String(Date.now()));
      setTimeout(() => checkGitHubUpdate(true), 4500);
    }
  } catch (_) {}
})();
