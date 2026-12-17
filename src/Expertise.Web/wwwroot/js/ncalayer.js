// Подпись запросов ключом ЭЦП через NCALayer (НУЦ РК).
// NCALayer — локальное приложение, которое слушает wss://127.0.0.1:13579 и подписывает данные
// ключом из файла (.p12) или с токена/удостоверения личности. Закрытый ключ не покидает компьютер.
(function () {
    'use strict';

    const NCALAYER_URL = 'wss://127.0.0.1:13579/';
    const AUTH_OID = '1.3.6.1.5.5.7.3.2'; // ключ аутентификации (AUTH_…)
    const SIGN_OID = '1.3.6.1.5.5.7.3.4'; // ключ подписи документов (RSA256_… / GOSTKNCA_…)

    class EdsError extends Error {
        constructor(message, unavailable) {
            super(message);
            this.unavailable = !!unavailable;
        }
    }

    // Один запрос к NCALayer по WebSocket.
    function call(message) {
        return new Promise((resolve, reject) => {
            let ws, opened = false, done = false;
            const finish = (fn, value) => {
                if (done) return;
                done = true;
                try { ws.close(); } catch { /* уже закрыт */ }
                fn(value);
            };
            try {
                ws = new WebSocket(NCALAYER_URL);
            } catch {
                reject(new EdsError('NCALayer недоступен.', true));
                return;
            }
            ws.onopen = () => { opened = true; ws.send(JSON.stringify(message)); };
            ws.onerror = () => { if (!opened) finish(reject, new EdsError('NCALayer не запущен.', true)); };
            ws.onclose = () => finish(reject, opened
                ? new EdsError('NCALayer закрыл соединение.')
                : new EdsError('NCALayer не запущен.', true));
            ws.onmessage = e => {
                let data;
                try { data = JSON.parse(e.data); } catch { return; }
                // При подключении NCALayer присылает свою версию — это не ответ на запрос.
                if (data && data.result && data.result.version && data.status === undefined && data.code === undefined) return;
                finish(resolve, data);
            };
        });
    }

    const isCancel = text => /cancel|отмен/i.test(text || '');

    async function signXmlNcaLayer(xml) {
        // NCALayer 1.4+: модуль basics.
        const r = await call({
            module: 'kz.gov.pki.knca.basics',
            method: 'sign',
            args: {
                allowedStorages: null,
                format: 'xml',
                data: xml,
                signingParams: {},
                signerParams: { extKeyUsageOids: [AUTH_OID] },
                locale: 'ru'
            }
        });
        if (r.status === true) {
            const result = r.body && r.body.result;
            return Array.isArray(result) ? result[0] : result;
        }
        const details = String(r.details || r.message || '');
        if (isCancel(details) || isCancel(r.code)) throw new EdsError('Подписание отменено.');

        // Старые версии NCALayer: модуль commonUtils.
        if (r.status === undefined || /module|not found|не найден|unknown/i.test(details)) {
            const legacy = await call({
                module: 'kz.gov.pki.knca.commonUtils',
                method: 'signXml',
                args: ['PKCS12', 'AUTHENTICATION', xml, '', '']
            });
            if (String(legacy.code) === '200') return legacy.responseObject;
            if (isCancel(legacy.message)) throw new EdsError('Подписание отменено.');
            throw new EdsError('NCALayer: ' + (legacy.message || 'ошибка подписи'));
        }
        throw new EdsError('NCALayer: ' + (details || 'ошибка подписи'));
    }

    // Подпись документа: открепленная CMS (PKCS#7) над байтами файла (Base64), ключом ПОДПИСИ.
    async function signCmsNcaLayer(base64) {
        const r = await call({
            module: 'kz.gov.pki.knca.basics',
            method: 'sign',
            args: {
                allowedStorages: null,
                format: 'cms',
                data: base64,
                signingParams: { decode: true, encapsulate: false, digested: false },
                signerParams: { extKeyUsageOids: [SIGN_OID] },
                locale: 'ru'
            }
        });
        if (r.status === true) {
            const result = r.body && r.body.result;
            return Array.isArray(result) ? result[0] : result;
        }
        const details = String(r.details || r.message || '');
        if (isCancel(details) || isCancel(r.code)) throw new EdsError('Подписание отменено.');
        if (r.status === undefined || /module|not found|не найден|unknown/i.test(details)) {
            // Старые версии NCALayer: CAdES без вложенных данных.
            const legacy = await call({
                module: 'kz.gov.pki.knca.commonUtils',
                method: 'createCAdESFromBase64',
                args: ['PKCS12', 'SIGNATURE', base64, false]
            });
            if (String(legacy.code) === '200') return legacy.responseObject;
            if (isCancel(legacy.message)) throw new EdsError('Подписание отменено.');
            throw new EdsError('NCALayer: ' + (legacy.message || 'ошибка подписи'));
        }
        throw new EdsError('NCALayer: ' + (details || 'ошибка подписи'));
    }

    // Режим разработки: выбор между настоящим NCALayer и тестовыми ключами учебного УЦ.
    // kind: 'xml' — вход/регистрация (ключ аутентификации), 'cms' — подпись документа (ключ подписи).
    function signInDevMode(payload, kind) {
        kind = kind || 'xml';
        return new Promise((resolve, reject) => {
            const modalEl = document.getElementById('eds-dev-modal');
            const list = modalEl.querySelector('[data-eds-keys]');
            const modal = bootstrap.Modal.getOrCreateInstance(modalEl);
            let settled = false;
            const settle = (fn, value) => { if (!settled) { settled = true; modal.hide(); fn(value); } };

            modalEl.addEventListener('hidden.bs.modal', () => settle(reject, new EdsError('Подписание отменено.')), { once: true });
            modalEl.querySelector('[data-eds-use-ncalayer]').onclick = () => {
                settled = true;
                modal.hide();
                (kind === 'cms' ? signCmsNcaLayer(payload) : signXmlNcaLayer(payload)).then(resolve, reject);
            };

            list.innerHTML = '<div class="small text-muted p-2">Загрузка ключей…</div>';
            modal.show();

            fetch('/DevEds/Keys', { cache: 'no-store' })
                .then(r => r.json())
                .then(keys => {
                    list.innerHTML = '';
                    if (!keys.length) {
                        list.innerHTML = '<div class="small text-muted p-2">Тестовых ключей нет.</div>';
                        return;
                    }
                    // Для документа подходят ключи ПОДПИСИ — показываем их первыми.
                    keys.sort((a, b) => (kind === 'cms' ? (a.authKey - b.authKey) : (b.authKey - a.authKey)));
                    for (const k of keys) {
                        const b = document.createElement('button');
                        b.type = 'button';
                        b.className = 'list-group-item list-group-item-action';
                        const title = document.createElement('div');
                        title.className = 'fw-semibold';
                        title.textContent = k.label;
                        const sub = document.createElement('div');
                        sub.className = 'small text-muted';
                        sub.textContent = `${k.fullName} · ИИН ${k.iin} · ` + (k.bin ? `БИН ${k.bin}` : 'без БИН') +
                            (k.authKey ? ' · ключ ВХОДА (AUTH)' : ' · ключ ПОДПИСИ (RSA256)');
                        b.append(title, sub);
                        b.onclick = async () => {
                            b.disabled = true;
                            const r = await fetch(kind === 'cms' ? '/DevEds/SignCms' : '/DevEds/Sign', {
                                method: 'POST',
                                headers: { 'Content-Type': 'application/json' },
                                body: JSON.stringify(kind === 'cms' ? { keyId: k.id, data: payload } : { keyId: k.id, xml: payload })
                            });
                            if (!r.ok) settle(reject, new EdsError('Эмулятор не смог подписать данные.'));
                            else {
                                const json = await r.json();
                                settle(resolve, kind === 'cms' ? json.cms : json.signedXml);
                            }
                        };
                        list.append(b);
                    }
                })
                .catch(() => { list.innerHTML = '<div class="small text-danger p-2">Не удалось загрузить ключи.</div>'; });
        });
    }

    async function signChallenge(purpose) {
        const r = await fetch('/Account/EdsChallenge?purpose=' + encodeURIComponent(purpose), { cache: 'no-store' });
        if (!r.ok) throw new EdsError('Не удалось получить запрос на подпись.');
        const { xml } = await r.json();
        return window.EDS_DEV ? signInDevMode(xml, 'xml') : signXmlNcaLayer(xml);
    }

    // Кнопка [data-eds-cms] в форме [data-eds-cms-form]: получить подлинник документа, подписать CMS и отправить.
    document.addEventListener('click', async e => {
        const btn = e.target.closest('[data-eds-cms]');
        if (!btn) return;
        const form = btn.closest('form');
        const status = form.querySelector('[data-eds-status]');
        const show = (text, cls) => {
            if (!status) return;
            status.textContent = text;
            status.className = 'small mt-2 ' + (cls || 'text-muted');
        };
        btn.disabled = true;
        show('Получаем документ…');
        try {
            const r = await fetch(form.dataset.edsSource, { cache: 'no-store' });
            if (!r.ok) throw new EdsError('Не удалось получить документ для подписи.');
            const { data, sha256 } = await r.json();
            show('Выберите ключ ПОДПИСИ и введите пароль в окне NCALayer…');
            const cms = window.EDS_DEV ? await signInDevMode(data, 'cms') : await signCmsNcaLayer(data);
            form.querySelector('input[name=cms]').value = cms;
            form.querySelector('input[name=sha256]').value = sha256;
            show('Подпись получена, проверяем…');
            form.submit();
        } catch (err) {
            btn.disabled = false;
            show(err.unavailable
                ? 'NCALayer не запущен. Установите его с сайта pki.gov.kz, запустите и обновите страницу.'
                : (err.message || 'Ошибка подписи.'), 'text-danger');
        }
    });

    // Кнопка [data-eds-sign] внутри формы с data-eds-purpose: подписать вызов и отправить форму.
    document.addEventListener('click', async e => {
        const btn = e.target.closest('[data-eds-sign]');
        if (!btn) return;
        const form = btn.closest('form');
        const status = form.querySelector('[data-eds-status]');
        const show = (text, cls) => {
            if (!status) return;
            status.textContent = text;
            status.className = 'small mt-2 ' + (cls || 'text-muted');
        };

        btn.disabled = true;
        show('Выберите ключ и введите пароль в окне NCALayer…');
        try {
            form.querySelector('input[name=signedXml]').value = await signChallenge(form.dataset.edsPurpose);
            show('Подпись получена, проверяем…');
            form.submit();
        } catch (err) {
            btn.disabled = false;
            show(err.unavailable
                ? 'NCALayer не запущен. Установите его с сайта pki.gov.kz, запустите и обновите страницу.'
                : (err.message || 'Ошибка подписи.'), 'text-danger');
        }
    });
})();
