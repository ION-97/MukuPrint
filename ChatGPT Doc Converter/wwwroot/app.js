const links = document.querySelector('#link-list');
const paperContent = document.querySelector('#paper-content');
const spacing = document.querySelector('#spacing');
const status = document.querySelector('#status');
const pasteFallback = document.querySelector('#paste-fallback');
const includeInputText = document.querySelector('#include-input-text');
const includeImages = document.querySelector('#include-images');
const imageScale = document.querySelector('#image-scale');
const imageScaleSetting = document.querySelector('#image-scale-setting');
const pageBreakBetweenChats = document.querySelector('#page-break-between-chats');
let imported = [];
let showLinkNumbers = false;
let selectedMode = '';
let existingDocxId = '';

function setStatus(message, kind = '') { status.textContent = message; status.className = `status ${kind}`; }
function addRow(value = '', focusInput = true) {
  const row = document.createElement('div'); row.className = 'link-row';
  const input = document.createElement('input'); input.className = 'link-input'; input.type = 'url'; input.placeholder = 'https://chatgpt.com/share/...'; input.value = value; input.setAttribute('aria-label', 'ChatGPT share link');
  const number = document.createElement('span'); number.className = 'link-number';
  const remove = document.createElement('button'); remove.type = 'button'; remove.className = 'remove-link'; remove.textContent = '×'; remove.title = 'Remove link'; remove.setAttribute('aria-label', 'Remove link');
  remove.addEventListener('click', () => { row.remove(); renumber(); updateProgressiveVisibility(); });
  input.addEventListener('input', () => {
    row.classList.remove('error');
    const found = extractShareLinks(input.value);
    if (found.length > 1) {
      showLinkNumbers = true;
      input.value = found[0];
      found.slice(1).forEach(url => addRow(url, false));
    }
    renumber(); updateProgressiveVisibility();
  });
  row.append(number, input, remove); links.append(row); renumber(); if (focusInput) input.focus();
}
function renumber() {
  const rows = [...links.querySelectorAll('.link-row')];
  rows.forEach((row, i) => { const badge = row.querySelector('.link-number'); badge.textContent = String(i + 1); badge.hidden = !showLinkNumbers || rows.length < 2; });
  const linkCount = rows.reduce((total, row) => total + extractShareLinks(row.querySelector('.link-input').value).length, 0);
  const countPill = document.querySelector('#count-pill');
  countPill.textContent = linkCount
    ? `${linkCount} link${linkCount === 1 ? '' : 's'} found`
    : `${imported.length} added`;
}
function extractShareLinks(value) {
  const candidates = value.match(/(?:https?:\/\/)?(?:www\.)?(?:chatgpt\.com|chat\.openai\.com)\/share\/(?:(?!https?:\/\/)[^\s<>"'])+/gi) || [];
  return [...new Set(candidates.map(raw => {
    try {
      const clean = raw.replace(/[),.;]+$/, '');
      const url = new URL(/^https?:\/\//i.test(clean) ? clean : `https://${clean}`);
      return /^(chatgpt\.com|www\.chatgpt\.com|chat\.openai\.com)$/.test(url.hostname) && /\/share\//i.test(url.pathname) ? url.href : '';
    } catch { return ''; }
  }).filter(Boolean))];
}
function updateProgressiveVisibility() {
  const linkCount = [...links.querySelectorAll('.link-input')].reduce((total, input) => total + extractShareLinks(input.value).length, 0);
  const hasLinks = linkCount > 0;
  const fileReady = selectedMode !== 'continue' || Boolean(existingDocxId);
  const show = hasLinks && fileReady;
  document.querySelector('#conversation-entry').hidden = !fileReady;
  document.querySelector('#document-options').hidden = !show;
  document.querySelector('#after-name').hidden = !show || !document.querySelector('#doc-title').value.trim();
  document.querySelector('#multi-chat-options').hidden = !show || linkCount < 2;
}
function chooseMode(mode) {
  selectedMode = mode;
  document.querySelector('#mode-picker').hidden = true;
  document.querySelector('#builder-form').hidden = false;
  document.querySelector('#continue-upload').hidden = mode !== 'continue';
  document.querySelector('#conversation-entry').hidden = mode === 'continue';
  if (mode === 'fresh') updateProgressiveVisibility();
}
function updateTitle() {
  const title = document.querySelector('#doc-title').value.trim() || 'MukuPrint';
  document.querySelector('#paper-title').textContent = title;
  document.querySelector('#preview-name').textContent = title;
}
function escapeHtml(text) {
  return text.replace(/[&<>"']/g, char => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[char]));
}
function inlineHtml(text) {
  return escapeHtml(text)
    .replace(/\*\*(.+?)\*\*/g, '<strong>$1</strong>')
    .replace(/__(.+?)__/g, '<strong>$1</strong>')
    .replace(/`([^`]+)`/g, '<code>$1</code>')
    .replace(/(^|[^*])\*([^*]+)\*(?!\*)/g, '$1<em>$2</em>')
    .replace(/\[([^\]]+)\]\(https?:\/\/[^)]+\)/g, '$1');
}
function renderMarkdownPreview(text, container) {
  const lines = text.replace(/<\s*AsyncImage(?:Group)?\b[^>]*?\/?\s*>/gi, '').replace(/\r/g, '').split('\n');
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i];
    if (!line.trim()) continue;
    const heading = line.match(/^\s{0,3}(#{1,6})\s+(.+)$/);
    if (heading) {
      const h = document.createElement(`h${Math.min(4, heading[1].length + 1)}`); h.innerHTML = inlineHtml(heading[2]); container.append(h); continue;
    }
    if (line.trimStart().startsWith('|') && i + 1 < lines.length && /^[\s|:\-]+$/.test(lines[i + 1]) && lines[i + 1].includes('-')) {
      const rows = [line]; i += 2;
      while (i < lines.length && lines[i].trimStart().startsWith('|')) rows.push(lines[i++]);
      i--;
      const table = document.createElement('table');
      rows.forEach((row, rowIndex) => {
        if (/^[\s|:\-]+$/.test(row)) return;
        const tr = document.createElement('tr');
        row.trim().replace(/^\||\|$/g, '').split('|').forEach(cell => {
          const td = document.createElement(rowIndex === 0 ? 'th' : 'td'); td.innerHTML = inlineHtml(cell.trim()); tr.append(td);
        });
        table.append(tr);
      });
      container.append(table); continue;
    }
    const bullet = line.match(/^\s{0,3}[-*+]\s+(.+)$/);
    const numbered = line.match(/^\s{0,3}\d+[.)]\s+(.+)$/);
    if (bullet || numbered) {
      const list = document.createElement(bullet ? 'ul' : 'ol');
      const pattern = bullet ? /^\s{0,3}[-*+]\s+(.+)$/ : /^\s{0,3}\d+[.)]\s+(.+)$/;
      do { const li = document.createElement('li'); li.innerHTML = inlineHtml((lines[i].match(pattern) || [,''])[1]); list.append(li); i++; }
      while (i < lines.length && pattern.test(lines[i]));
      i--; container.append(list); continue;
    }
    if (/^\s*```/.test(line)) {
      const code = [];
      while (++i < lines.length && !/^\s*```/.test(lines[i])) code.push(lines[i]);
      const pre = document.createElement('pre'); pre.textContent = code.join('\n'); container.append(pre); continue;
    }
    const p = document.createElement('p'); p.innerHTML = inlineHtml(line); container.append(p);
  }
}
function renderMessageContent(message, container) {
  const source = message.text || '';
  const tokenPattern = /\[\[CHATFOLIO_IMAGE_GROUP_(\d+)\]\]/g;
  let position = 0;
  for (const token of source.matchAll(tokenPattern)) {
    if (token.index > position) renderMarkdownPreview(source.slice(position, token.index), container);
    const groupIndex = Number(token[1]);
    const group = message.imageGroups?.[groupIndex];
    const groupElement = document.createElement('div'); groupElement.className = 'message-images'; groupElement.dataset.groupIndex = String(groupIndex);
    if (includeImages.checked && group?.images?.length) {
      group.images.forEach(image => {
        const img = document.createElement('img'); img.alt = image.alt || 'ChatGPT image'; img.loading = 'lazy'; img.decoding = 'async'; img.src = `data:${image.contentType};base64,${image.data}`;
        img.dataset.data = image.data; img.dataset.contentType = image.contentType; img.dataset.width = image.width; img.dataset.height = image.height; img.dataset.alt = img.alt;
        groupElement.append(img);
      });
    }
    if (!groupElement.children.length) groupElement.hidden = true;
    container.append(groupElement);
    position = token.index + token[0].length;
  }
  if (position < source.length) renderMarkdownPreview(source.slice(position), container);
}
async function imageFingerprint(image) {
  if (image.fingerprint) return image.fingerprint;
  const source = new Image();
  source.decoding = 'async';
  source.src = `data:${image.contentType};base64,${image.data}`;
  try {
    await source.decode();
    const canvas = document.createElement('canvas'); canvas.width = 9; canvas.height = 8;
    const context = canvas.getContext('2d', { willReadFrequently: true });
    context.drawImage(source, 0, 0, 9, 8);
    const pixels = context.getImageData(0, 0, 9, 8).data;
    const gray = (x, y) => { const i = (y * 9 + x) * 4; return pixels[i] * .299 + pixels[i + 1] * .587 + pixels[i + 2] * .114; };
    let hash = '';
    for (let y = 0; y < 8; y++) for (let x = 0; x < 8; x++) hash += gray(x, y) > gray(x + 1, y) ? '1' : '0';
    image.fingerprint = hash;
    canvas.width = canvas.height = 0;
    return hash;
  } finally { source.removeAttribute('src'); }
}
function fingerprintDistance(left, right) {
  let distance = 0;
  for (let i = 0; i < left.length; i++) if (left[i] !== right[i] && ++distance > 2) return distance;
  return distance;
}
async function removeRepeatedImages() {
  const exactImages = new Set();
  const fingerprints = new Set();
  // Only inspect chats imported in this run. Images already inside an uploaded
  // Continue document are intentionally left untouched.
  const fingerprintBuckets = Array.from({ length: 5 }, () => new Map());
  const cuts = [0, 13, 26, 39, 52, 64];
  const bucketKey = (hash, part) => `${part}:${hash.slice(cuts[part], cuts[part + 1])}`;
  const possibleDuplicates = hash => {
    const candidates = new Set();
    for (let part = 0; part < fingerprintBuckets.length; part++)
      for (const candidate of fingerprintBuckets[part].get(bucketKey(hash, part)) || []) candidates.add(candidate);
    return [...candidates];
  };
  const rememberFingerprint = hash => {
    fingerprints.add(hash);
    for (let part = 0; part < fingerprintBuckets.length; part++) {
      const key = bucketKey(hash, part);
      if (!fingerprintBuckets[part].has(key)) fingerprintBuckets[part].set(key, []);
      fingerprintBuckets[part].get(key).push(hash);
    }
  };
  let hasNearDuplicates = false;
  for (const chat of imported) for (const message of chat.messages) for (const group of message.imageGroups || []) {
    const unique = [];
    for (const image of group.images || []) {
      if (exactImages.has(image.data)) continue;
      exactImages.add(image.data);
      let fingerprint = '';
      try { fingerprint = await imageFingerprint(image); } catch { }
      const duplicate = fingerprint && possibleDuplicates(fingerprint).some(existing => fingerprintDistance(fingerprint, existing) <= 4);
      if (duplicate) { hasNearDuplicates = true; continue; }
      if (fingerprint && !fingerprints.has(fingerprint)) rememberFingerprint(fingerprint);
      unique.push(image);
    }
    group.images = unique;
  }
  if (hasNearDuplicates) console.info('MukuPrint removed visually repeated conversation images.');
  return imported.reduce((total, chat) => total + chat.messages.reduce((sum, message) => sum + (message.imageGroups || []).reduce((n, group) => n + group.images.length, 0), 0), 0);
}
function applyImageScale() {
  const scale = Number(imageScale.value);
  document.querySelector('#image-scale-label').textContent = scale.toFixed(2);
  document.querySelectorAll('.message-images img').forEach(img => { img.style.width = `${63 * scale}%`; });
}
function renderPreview() {
  paperContent.replaceChildren();
  if (!imported.length) {
    const empty = document.createElement('div'); empty.className = 'empty-preview';
    empty.innerHTML = '<div class="empty-icon">↳</div><b>Your conversations will appear here</b><span>Add a public ChatGPT link to get started.</span>';
    paperContent.append(empty); return;
  }
  imported.forEach((chat, index) => {
    const section = document.createElement('section'); section.className = 'conversation';
    if (index > 0 && pageBreakBetweenChats.checked) section.classList.add('page-break-before');
    section.style.marginTop = index ? '18px' : '0';
    const heading = document.createElement('h3'); heading.contentEditable = 'true'; heading.spellcheck = true; heading.textContent = chat.title || `Conversation ${index + 1}`;
    section.append(heading);
    chat.messages.forEach(message => {
      if (message.role === 'user' && !includeInputText.checked) return;
      const card = document.createElement('div'); card.className = 'chat-message'; card.dataset.role = message.role;
      const speaker = document.createElement('div'); speaker.className = 'message-speaker'; speaker.textContent = message.role === 'user' ? 'You' : 'ChatGPT';
      const text = document.createElement('div'); text.className = 'message-text'; text.contentEditable = 'true'; text.spellcheck = true; text.dataset.source = message.text || '';
      text.addEventListener('input', () => { text.dataset.edited = 'true'; });
      renderMessageContent(message, text);
      card.style.marginTop = `${Number(spacing.value) * 4 / 3}px`;
      card.append(speaker, text);
      section.append(card);
    });
    paperContent.append(section);
  });
  applyImageScale();
  renumber();
}
function collectSections() {
  return [...paperContent.querySelectorAll('.conversation')].map((section, i) => ({
    title: section.querySelector('h3').innerText.trim() || `Conversation ${i + 1}`,
    messages: [...section.querySelectorAll('.chat-message')].filter(card => card.dataset.role !== 'user' || includeInputText.checked).map(card => ({
      role: card.dataset.role,
      text: card.querySelector('.message-text').dataset.edited === 'true' ? card.querySelector('.message-text').innerText.trim() : card.querySelector('.message-text').dataset.source,
      imageGroups: [...card.querySelectorAll('.message-images')].map(group => ({ images: includeImages.checked ? [...group.querySelectorAll('img')].map(img => ({ data: img.dataset.data, contentType: img.dataset.contentType, width: Number(img.dataset.width), height: Number(img.dataset.height), alt: img.dataset.alt })) : [] }))
    }))
  })).filter(section => section.messages.length);
}

function parsePastedConversation(value) {
  let text = value.replace(/\\n/g, '\n').replace(/\r\n?/g, '\n').trim();
  text = text.replace(/<\s*AsyncImage(?:Group)?\b[^>]*?\/?\s*>/gi, '');
  text = text.replace(/<\s*Cite\b[^>]*?\/\s*>/gi, '').replace(/<\s*Cite\b[^>]*>[\s\S]*?<\/\s*Cite\s*>/gi, '');
  text = text.replace(/<\s*badge\b[^>]*>([\s\S]*?)<\/\s*badge\s*>/gi, '$1');
  text = text.replace(/<\s*\/?\s*(?:box|row)\b[^>]*>/gi, '');
  text = text.replace(/<\s*Entity\b([^>]*)\/?\s*>/gi, (_, attrs) => {
    const value = attrs.match(/\bvalue\s*=\s*["']([^"']*)["']/i)?.[1] || '';
    const location = attrs.match(/\blocation\s*=\s*["']([^"']*)["']/i)?.[1] || '';
    return value ? `${value}${location ? ` (${location})` : ''}` : '';
  });
  text = text.replace(/\s+(?=#{1,6}\s|\d+[.)]\s|[-*+]\s|•\s)/g, '\n');
  if (!text.includes('\n')) text = text.replace(/([.!?])\s+(?=[A-Z0-9])/g, '$1\n');

  const markerPattern = /(?:^|\s)(You|User|ChatGPT|Assistant)\s*:\s*/gim;
  const markers = [...text.matchAll(markerPattern)];
  if (markers.length < 2) return [{ role: 'assistant', text, imageGroups: [] }];

  return markers.map((marker, index) => {
    const start = marker.index + marker[0].length;
    const end = index + 1 < markers.length ? markers[index + 1].index : text.length;
    const speaker = marker[1].toLowerCase();
    return { role: speaker === 'you' || speaker === 'user' ? 'user' : 'assistant', text: text.slice(start, end).trim(), imageGroups: [] };
  }).filter(message => message.text);
}

document.querySelector('#start-fresh').addEventListener('click', () => chooseMode('fresh'));
document.querySelector('#continue-existing').addEventListener('click', () => chooseMode('continue'));
document.querySelector('#change-mode').addEventListener('click', () => {
  selectedMode = ''; existingDocxId = ''; imported = []; showLinkNumbers = false;
  links.replaceChildren(); addRow('', false); document.querySelector('#word-file').value = '';
  document.querySelector('#doc-title').value = ''; updateTitle();
  document.querySelectorAll('input[name="format"]').forEach(input => { input.checked = false; input.closest('.format-card').classList.remove('selected'); });
  updateFormatSelection();
  document.querySelector('#builder-form').hidden = true; document.querySelector('#mode-picker').hidden = false;
  document.querySelector('#document-options').hidden = true; document.querySelector('#conversation-entry').hidden = true;
});
document.querySelector('#word-file').addEventListener('change', async event => {
  const file = event.target.files[0]; existingDocxId = '';
  if (!file) { updateProgressiveVisibility(); return; }
  if (!file.name.toLowerCase().endsWith('.docx')) { setStatus('Choose a modern Word .docx file.', 'error'); event.target.value = ''; return; }
  if (file.size > 15 * 1024 * 1024) { setStatus('Please choose a Word file smaller than 15 MB.', 'error'); event.target.value = ''; return; }
  updateProgressiveVisibility(); setStatus('Uploading your Word document…');
  try {
    const response = await fetch('/api/upload-docx', { method: 'POST', headers: { 'Content-Type': file.type || 'application/vnd.openxmlformats-officedocument.wordprocessingml.document' }, body: file });
    if (!response.ok) throw new Error((await response.text()).trim() || 'The Word file could not be uploaded.');
    const result = await response.json(); existingDocxId = result.id;
    setStatus('Word document ready. Add the ChatGPT links to append.', 'success');
  } catch (error) { setStatus(error.message, 'error'); event.target.value = ''; }
  updateProgressiveVisibility();
});
document.querySelector('#add-link').addEventListener('click', () => { showLinkNumbers = true; addRow(); });
document.querySelector('#doc-title').addEventListener('input', () => { updateTitle(); updateProgressiveVisibility(); });
document.querySelector('#use-pasted').addEventListener('click', () => {
  const text = document.querySelector('#pasted-chat').value.trim();
  if (!text) { setStatus('Paste the conversation text above first.', 'error'); return; }
  imported = [{ title: 'Pasted conversation', messages: parsePastedConversation(text) }];
  links.querySelectorAll('.link-row').forEach(row => { row.querySelector('.link-input').value = ''; row.classList.remove('error'); });
  pasteFallback.hidden = true; renderPreview();
  setStatus('Conversation added. You can edit it in the preview, then create your document.', 'success');
});
spacing.addEventListener('input', () => { document.querySelector('#spacing-label').textContent = spacing.value; renderPreview(); });
imageScale.addEventListener('input', applyImageScale);
includeInputText.addEventListener('change', renderPreview);
includeImages.addEventListener('change', () => { imageScaleSetting.hidden = !includeImages.checked; renderPreview(); });
pageBreakBetweenChats.addEventListener('change', renderPreview);
document.querySelectorAll('.range').forEach(range => {
  const updateTrack = () => {
    const progress = ((Number(range.value) - Number(range.min)) / (Number(range.max) - Number(range.min))) * 100;
    range.style.setProperty('--range-fill', `${progress}%`);
  };
  updateTrack();
  range.addEventListener('input', updateTrack);
});
function updateFormatSelection() {
  const word = document.querySelector('input[name="format"][value="word"]').checked;
  const pdf = document.querySelector('input[name="format"][value="pdf"]').checked;
  document.querySelector('#word-card').classList.toggle('selected', word);
  document.querySelector('#pdf-card').classList.toggle('selected', pdf);
  document.querySelector('#create-button').disabled = !word && !pdf;
}
document.querySelectorAll('input[name="format"]').forEach(format => format.addEventListener('change', updateFormatSelection));
updateFormatSelection();
imageScaleSetting.hidden = !includeImages.checked;

document.querySelector('#create-button').addEventListener('click', async event => {
  const button = event.currentTarget;
  const entries = [...links.querySelectorAll('.link-input')].map(input => ({ input, url: input.value.trim() })).filter(item => item.url);
  if (!imported.length && !entries.length) { setStatus('Paste at least one public ChatGPT share link to begin.', 'error'); links.querySelector('.link-input')?.focus(); return; }
  const fileName = document.querySelector('#doc-title').value.trim();
  if (!fileName) { setStatus('Enter a name for your document first.', 'error'); document.querySelector('#doc-title').focus(); return; }
  const formats = [...document.querySelectorAll('input[name="format"]:checked')].map(input => input.value);
  if (!formats.length) { setStatus('Choose Word, PDF, or both formats first.', 'error'); return; }
  button.disabled = true;
  let importingConversations = false;
  try {
    if (entries.length) {
      importingConversations = true;
      imported = [];
      for (let i = 0; i < entries.length; i++) {
        setStatus(`Opening conversation ${i + 1} of ${entries.length}…`);
        const response = await fetch('/api/import', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ url: entries[i].url, includeImages: includeImages.checked }) });
        const result = await response.json();
        if (!response.ok || !result.success) { entries[i].input.closest('.link-row').classList.add('error'); throw new Error(result.message || 'Could not import this link.'); }
        imported.push({ title: result.title.replace(/\s*[|–-]\s*ChatGPT\s*$/i, '').trim() || `Conversation ${i + 1}`, messages: result.messages });
        entries[i].input.closest('.link-row').classList.add('done');
      }
      const importedImages = await removeRepeatedImages();
      importingConversations = false;
      pasteFallback.hidden = true;
      renderPreview(); updateTitle();
      setStatus(importedImages ? `Conversations imported with ${importedImages} image(s). Use the switches to choose what appears in the document.` : 'Conversations imported. Use the switches to choose what appears in the document.', 'success');
    }
    const sections = collectSections();
    if (!sections.length) { setStatus('Nothing is selected to include. Turn on input text or try another conversation.', 'error'); return; }
    const baseName = fileName.replace(/[^a-z0-9_-]/gi, '-') || 'MukuPrint';
    const documentRequest = { fileName, spacingPoints: Number(spacing.value), imageScale: Number(imageScale.value), pageBreakBetweenChats: pageBreakBetweenChats.checked, sections, existingDocxId: existingDocxId || null };
    const requestBody = JSON.stringify(documentRequest);
    const completed = [];
    const downloads = [];
    const downloadBlob = (blob, extension) => {
      const objectUrl = URL.createObjectURL(blob);
      const anchor = document.createElement('a'); anchor.href = objectUrl; anchor.download = `${baseName}.${extension}`; anchor.style.display = 'none';
      document.body.append(anchor); anchor.click(); anchor.remove();
      setTimeout(() => URL.revokeObjectURL(objectUrl), 60_000);
    };
    const wantsWord = formats.includes('word');
    const wantsPdf = formats.includes('pdf');
    setStatus('Creating your Word document… This may take a little while for chats with images.');
    const wordResponse = await fetch('/api/docx', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: requestBody });
    if (!wordResponse.ok) {
      if (wordResponse.status === 413) throw new Error('The uploaded Word file and chat data are too large. Turn off Copy images or use a smaller Word file and try again.');
      const detail = (await wordResponse.text()).trim();
      throw new Error(`Word document creation failed.${detail && detail.length < 220 ? ` ${detail}` : ' Please try again.'}`);
    }
    const wordBlob = await wordResponse.blob();
    if (wantsWord) {
      downloads.push({ blob: wordBlob, extension: 'docx' });
      completed.push('Word document');
    }
    if (wantsPdf) {
      setStatus('Converting that Word document to PDF…');
      const pdfResponse = await fetch('/api/pdf-from-docx', { method: 'POST', headers: { 'Content-Type': 'application/vnd.openxmlformats-officedocument.wordprocessingml.document' }, body: wordBlob });
      if (!pdfResponse.ok) {
        const detail = (await pdfResponse.text()).trim();
        if (wantsWord) downloadBlob(wordBlob, 'docx');
        throw new Error(`PDF conversion failed${completed.length ? '; Word document already downloaded' : ''}.${detail && detail.length < 220 ? ` ${detail}` : ' Please try again.'}`);
      }
      downloads.push({ blob: await pdfResponse.blob(), extension: 'pdf' });
      completed.push('PDF');
    }
    // Trigger both anchors in the same task after all async work has finished,
    // so the browser sees them as one user initiated multi-download action.
    downloads.forEach(file => downloadBlob(file.blob, file.extension));
    setStatus(completed.length === 2 ? 'Your Word and PDF files are downloading.' : `Your ${completed[0]} is downloading.`, 'success');
  } catch (error) { setStatus(error.message, 'error'); if (importingConversations) pasteFallback.hidden = false; }
  finally { button.disabled = false; }
});

addRow('', false);
updateTitle();
