// Окно переписки: отправка сообщений с вложениями (fetch + FormData), предпросмотр файлов,
// перетаскивание и вставка из буфера, опрос новых сообщений каждые 4 секунды.
(function () {
    'use strict';

    const MAX_FILES = 5;
    const IMAGE_RE = /\.(jpe?g|png|webp|gif)$/i;
    const VIDEO_RE = /\.(mp4|m4v|mov|webm)$/i;

    function humanSize(b) {
        if (b < 1024) return b + ' Б';
        if (b < 1024 * 1024) return (b / 1024).toFixed(1).replace('.0', '') + ' КБ';
        return (b / 1024 / 1024).toFixed(1).replace('.0', '') + ' МБ';
    }

    function init(panel) {
        if (panel.dataset.chatReady) return;
        panel.dataset.chatReady = '1';

        const log = panel.querySelector('[data-chat-log]');
        const empty = panel.querySelector('[data-chat-empty]');
        const form = panel.querySelector('[data-chat-form]');
        let conversation = panel.dataset.conversation || '';
        const project = panel.dataset.project || '';
        let files = [];
        let sending = false;

        const lastTs = () => {
            const items = log.querySelectorAll('[data-ts]');
            return items.length ? items[items.length - 1].dataset.ts : '0';
        };
        const nearBottom = () => log.scrollHeight - log.scrollTop - log.clientHeight < 120;
        const scrollDown = () => { log.scrollTop = log.scrollHeight; };

        // Картинки и видео меняют высоту после загрузки — докручиваем вниз.
        log.addEventListener('load', e => { if (e.target.matches('img') && nearBottom()) scrollDown(); }, true);
        scrollDown();

        async function poll(force) {
            if (!conversation) return;
            if (!force && document.hidden) return;
            const url = panel.dataset.pollUrl + '?conversationId=' + encodeURIComponent(conversation) +
                '&after=' + encodeURIComponent(lastTs());
            try {
                const r = await fetch(url, { headers: { 'X-Requested-With': 'fetch' }, cache: 'no-store' });
                if (!r.ok) return;
                const html = (await r.text()).trim();
                if (!html) return;
                const stick = nearBottom() || force;
                const tmp = document.createElement('div');
                tmp.innerHTML = html;
                tmp.querySelectorAll('[data-ts]').forEach(el => {
                    if (el.id && document.getElementById(el.id)) return; // уже показано
                    log.appendChild(el);
                });
                empty && empty.classList.add('d-none');
                if (stick) scrollDown();
            } catch { /* сеть недоступна — попробуем позже */ }
        }
        setInterval(poll, 4000);
        document.addEventListener('visibilitychange', () => { if (!document.hidden) poll(); });

        if (!form) return;

        const text = form.querySelector('[data-chat-text]');
        const input = form.querySelector('[data-chat-files]');
        const previews = form.querySelector('[data-chat-previews]');
        const error = form.querySelector('[data-chat-error]');
        const sendBtn = form.querySelector('[data-chat-send]');

        function showError(msg) {
            error.textContent = msg;
            error.classList.toggle('d-none', !msg);
        }

        function autoGrow() {
            text.style.height = 'auto';
            text.style.height = Math.min(text.scrollHeight, 180) + 'px';
        }
        text.addEventListener('input', autoGrow);

        function addFiles(list) {
            showError('');
            for (const f of list) {
                if (files.length >= MAX_FILES) {
                    showError('К одному сообщению — не больше ' + MAX_FILES + ' файлов.');
                    break;
                }
                files.push(f);
            }
            renderPreviews();
        }

        function renderPreviews() {
            previews.querySelectorAll('[data-url]').forEach(el => URL.revokeObjectURL(el.dataset.url));
            previews.innerHTML = '';
            files.forEach((f, i) => {
                const item = document.createElement('div');
                item.className = 'chat-preview';
                if (IMAGE_RE.test(f.name)) {
                    const url = URL.createObjectURL(f);
                    item.dataset.url = url;
                    const img = document.createElement('img');
                    img.src = url;
                    img.alt = '';
                    item.appendChild(img);
                } else {
                    const ext = document.createElement('span');
                    ext.className = 'chat-preview-ext';
                    ext.textContent = VIDEO_RE.test(f.name) ? '▶' : (f.name.split('.').pop() || '?').toUpperCase().slice(0, 4);
                    item.appendChild(ext);
                }
                const meta = document.createElement('span');
                meta.className = 'chat-preview-meta';
                meta.textContent = f.name + ' · ' + humanSize(f.size);
                item.appendChild(meta);
                const rm = document.createElement('button');
                rm.type = 'button';
                rm.className = 'btn-close btn-close-sm';
                rm.setAttribute('aria-label', 'Убрать ' + f.name);
                rm.addEventListener('click', () => { files.splice(i, 1); renderPreviews(); });
                item.appendChild(rm);
                previews.appendChild(item);
            });
        }

        input.addEventListener('change', () => { addFiles(input.files); input.value = ''; });

        // Перетаскивание файлов в окно переписки.
        ['dragenter', 'dragover'].forEach(t => panel.addEventListener(t, e => {
            if (e.dataTransfer && [...e.dataTransfer.types].includes('Files')) {
                e.preventDefault();
                panel.classList.add('chat-drop');
            }
        }));
        ['dragleave', 'drop'].forEach(t => panel.addEventListener(t, e => {
            if (t === 'dragleave' && panel.contains(e.relatedTarget)) return;
            panel.classList.remove('chat-drop');
        }));
        panel.addEventListener('drop', e => {
            if (e.dataTransfer && e.dataTransfer.files.length) {
                e.preventDefault();
                addFiles(e.dataTransfer.files);
            }
        });

        // Скриншот из буфера обмена.
        text.addEventListener('paste', e => {
            const pasted = [...(e.clipboardData?.files || [])];
            if (!pasted.length) return;
            e.preventDefault();
            addFiles(pasted.map((f, i) => f.name && f.name !== 'image.png'
                ? f
                : new File([f], 'скриншот-' + new Date().toISOString().slice(0, 19).replace(/[T:]/g, '-') + (i ? '-' + i : '') + '.png', { type: f.type })));
        });

        text.addEventListener('keydown', e => {
            if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) {
                e.preventDefault();
                form.requestSubmit();
            }
        });

        form.addEventListener('submit', async e => {
            e.preventDefault();
            if (sending) return;
            if (!text.value.trim() && files.length === 0) {
                showError('Напишите сообщение или прикрепите файл.');
                return;
            }
            sending = true;
            sendBtn.disabled = true;
            showError('');
            const fd = new FormData();
            fd.append('__RequestVerificationToken', form.querySelector('[name="__RequestVerificationToken"]').value);
            if (conversation) fd.append('conversationId', conversation);
            else if (project) fd.append('projectId', project);
            fd.append('text', text.value);
            files.forEach(f => fd.append('files', f, f.name));
            const label = sendBtn.querySelector('span');
            const old = label ? label.textContent : '';
            if (label && files.length) label.textContent = 'Загрузка…';
            try {
                const r = await fetch(panel.dataset.sendUrl, { method: 'POST', body: fd });
                const data = r.headers.get('content-type')?.includes('json') ? await r.json() : null;
                if (r.status === 413) throw new Error('Файлы слишком большие.');
                if (!r.ok || !data) throw new Error('Не удалось отправить (код ' + r.status + '). Попробуйте ещё раз.');
                if (!data.ok) throw new Error(data.error);
                conversation = data.conversationId;
                panel.dataset.conversation = conversation;
                text.value = '';
                autoGrow();
                files = [];
                renderPreviews();
                if (panel.dataset.reloadAfterSend) { location.reload(); return; }
                await poll(true);
            } catch (err) {
                showError(err.message || 'Не удалось отправить сообщение.');
            } finally {
                sending = false;
                sendBtn.disabled = false;
                if (label) label.textContent = old;
                text.focus();
            }
        });
    }

    const start = () => document.querySelectorAll('[data-chat]').forEach(init);
    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start);
    else start();
})();
