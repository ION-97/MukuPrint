const links = document.querySelector('#link-list');
const paperContent = document.querySelector('#paper-content');
const spacing = document.querySelector('#spacing');
const status = document.querySelector('#status');
const pasteFallback = document.querySelector('#paste-fallback');
const includeInputText = document.querySelector('#include-input-text');
const includeImages = document.querySelector('#include-images');
const imageScale = document.querySelector('#image-scale');
const pageBreakBetweenChats = document.querySelector('#page-break-between-chats');
let imported = [];

function setStatus(message, kind = '') { status.textContent = message; status.className = `status ${kind}`; }
function addRow(value = '') {
  const row = document.createElement('div'); row.className = 'link-row';
  const input = document.createElement('input'); input.className = 'link-input'; input.type = 'url'; input.placeholder = 'https://chatgpt.com/share/...'; input.value = value; input.setAttribute('aria-label', 'ChatGPT share link');
  const number = document.createElement('span'); number.className = 'link-number';
  const remove = document.createElement('button'); remove.type = 'button'; remove.className = 'remove-link'; remove.textContent = '×'; remove.title = 'Remove link'; remove.setAttribute('aria-label', 'Remove link');
  remove.addEventListener('click', () => { row.remove(); renumber(); });
  input.addEventListener('input', () => row.classList.remove('error'));
  row.append(number, input, remove); links.append(row); renumber(); input.focus();
}
function renumber() {
  [...links.querySelectorAll('.link-row')].forEach((row, i) => { row.querySelector('.link-number').textContent = String(i + 1).padStart(2, '0'); });
  document.querySelector('#count-pill').textContent = `${imported.length} added`;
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
        const img = document.createElement('img'); img.alt = image.alt || 'ChatGPT image'; img.src = `data:${image.contentType};base64,${image.data}`;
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
  const source = new Image();
  source.src = `data:${image.contentType};base64,${image.data}`;
  await source.decode();
  const canvas = document.createElement('canvas'); canvas.width = 9; canvas.height = 8;
  const context = canvas.getContext('2d', { willReadFrequently: true });
  context.drawImage(source, 0, 0, 9, 8);
  const pixels = context.getImageData(0, 0, 9, 8).data;
  const gray = (x, y) => { const i = (y * 9 + x) * 4; return pixels[i] * 0.299 + pixels[i + 1] * 0.587 + pixels[i + 2] * 0.114; };
  let hash = '';
  for (let y = 0; y < 8; y++) for (let x = 0; x < 8; x++) hash += gray(x, y) > gray(x + 1, y) ? '1' : '0';
  return hash;
}
function fingerprintDistance(left, right) {
  let distance = 0;
  for (let i = 0; i < left.length; i++) if (left[i] !== right[i]) distance++;
  return distance;
}
async function removeRepeatedImages() {
  const fingerprints = [];
  const exactImages = new Set();
  for (const chat of imported) for (const message of chat.messages) for (const group of message.imageGroups || []) {
    const unique = [];
    for (const image of group.images || []) {
      let fingerprint = '';
      try { fingerprint = await imageFingerprint(image); } catch { }
      const exactKey = `${image.contentType}:${image.data}`;
      const duplicate = exactImages.has(exactKey) || (fingerprint && fingerprints.some(existing => fingerprintDistance(fingerprint, existing) <= 2));
      if (duplicate) continue;
      exactImages.add(exactKey);
      if (fingerprint) fingerprints.push(fingerprint);
      unique.push(image);
    }
    group.images = unique;
  }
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
    section.style.marginTop = index ? `${Math.round(Number(spacing.value) * 0.55)}px` : '0';
    const heading = document.createElement('h3'); heading.contentEditable = 'true'; heading.spellcheck = true; heading.textContent = chat.title || `Conversation ${index + 1}`;
    section.append(heading);
    chat.messages.forEach(message => {
      if (message.role === 'user' && !includeInputText.checked) return;
      const card = document.createElement('div'); card.className = 'chat-message'; card.dataset.role = message.role;
      const speaker = document.createElement('div'); speaker.className = 'message-speaker'; speaker.textContent = message.role === 'user' ? 'You' : 'ChatGPT';
      const text = document.createElement('div'); text.className = 'message-text'; text.contentEditable = 'true'; text.spellcheck = true; text.dataset.source = message.text || '';
      text.addEventListener('input', () => { text.dataset.edited = 'true'; });
      renderMessageContent(message, text);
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

document.querySelector('#add-link').addEventListener('click', () => addRow());
document.querySelector('#doc-title').addEventListener('input', updateTitle);
document.querySelector('#use-pasted').addEventListener('click', () => {
  const text = document.querySelector('#pasted-chat').value.trim();
  if (!text) { setStatus('Paste the conversation text above first.', 'error'); return; }
  imported = [{ title: 'Pasted conversation', messages: [{ role: 'assistant', text, imageGroups: [] }] }];
  links.querySelectorAll('.link-row').forEach(row => { row.querySelector('.link-input').value = ''; row.classList.remove('error'); });
  pasteFallback.hidden = true; renderPreview();
  setStatus('Conversation added. You can edit it in the preview, then create your document.', 'success');
});
spacing.addEventListener('input', () => { document.querySelector('#spacing-label').textContent = spacing.value; renderPreview(); });
imageScale.addEventListener('input', applyImageScale);
includeInputText.addEventListener('change', renderPreview);
includeImages.addEventListener('change', renderPreview);
pageBreakBetweenChats.addEventListener('change', renderPreview);
document.querySelectorAll('.range').forEach(range => {
  const updateTrack = () => {
    const progress = ((Number(range.value) - Number(range.min)) / (Number(range.max) - Number(range.min))) * 100;
    range.style.setProperty('--range-fill', `${progress}%`);
  };
  updateTrack();
  range.addEventListener('input', updateTrack);
});
document.querySelectorAll('input[name="format"]').forEach(radio => radio.addEventListener('change', () => {
  document.querySelector('#word-card').classList.toggle('selected', radio.value === 'word' && radio.checked);
  document.querySelector('#pdf-card').classList.toggle('selected', radio.value === 'pdf' && radio.checked);
}));

document.querySelector('#create-button').addEventListener('click', async event => {
  const button = event.currentTarget;
  const entries = [...links.querySelectorAll('.link-input')].map(input => ({ input, url: input.value.trim() })).filter(item => item.url);
  if (!imported.length && !entries.length) { setStatus('Paste at least one public ChatGPT share link to begin.', 'error'); links.querySelector('.link-input')?.focus(); return; }
  button.disabled = true;
  try {
    if (entries.length) {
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
      pasteFallback.hidden = true;
      renderPreview(); updateTitle();
      setStatus(importedImages ? `Conversations imported with ${importedImages} image(s). Use the switches to choose what appears in the document.` : 'Conversations imported. Use the switches to choose what appears in the document.', 'success');
    }
    const sections = collectSections();
    if (!sections.length) { setStatus('Nothing is selected to include. Turn on input text or try another conversation.', 'error'); return; }
    const fileName = document.querySelector('#doc-title').value.trim() || 'MukuPrint';
    if (document.querySelector('input[name="format"]:checked').value === 'pdf') {
      setStatus('Preparing your PDF download…');
      const response = await fetch('/api/pdf', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ fileName, spacingPoints: Number(spacing.value), imageScale: Number(imageScale.value), pageBreakBetweenChats: pageBreakBetweenChats.checked, sections }) });
      if (!response.ok) throw new Error('The PDF could not be created. Please try again.');
      const blob = await response.blob(); const objectUrl = URL.createObjectURL(blob); const anchor = document.createElement('a'); anchor.href = objectUrl; anchor.download = `${fileName.replace(/[^a-z0-9_-]/gi, '-') || 'conversations'}.pdf`; anchor.click(); setTimeout(() => URL.revokeObjectURL(objectUrl), 1000);
      setStatus('Your PDF has been downloaded.', 'success');
    } else {
      setStatus('Preparing your formatted Word document…');
      const response = await fetch('/api/docx', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ fileName, spacingPoints: Number(spacing.value), imageScale: Number(imageScale.value), pageBreakBetweenChats: pageBreakBetweenChats.checked, sections }) });
      if (!response.ok) throw new Error('The Word document could not be created. Please try again.');
      const blob = await response.blob(); const objectUrl = URL.createObjectURL(blob); const anchor = document.createElement('a'); anchor.href = objectUrl; anchor.download = `${fileName.replace(/[^a-z0-9_-]/gi, '-') || 'conversations'}.docx`; anchor.click(); setTimeout(() => URL.revokeObjectURL(objectUrl), 1000);
      setStatus('Your formatted Word document is downloaded. You can edit it in Word and export it as PDF.', 'success');
    }
  } catch (error) { setStatus(error.message, 'error'); pasteFallback.hidden = false; }
  finally { button.disabled = false; }
});

addRow();
updateTitle();
