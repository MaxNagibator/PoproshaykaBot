(() => {
    if (window !== window.top || location.origin !== 'https://lk.donate.stream' || location.pathname !== '/donate-alerts') return;
    const query = new URLSearchParams(location.search);
    const live = query.has('pb_live');
    const run = query.get(live ? 'pb_live' : 'pb_history');
    const page = live ? 1 : Number(query.get('pb_page'));
    if (!/^[a-f0-9]{32}$/.test(run ?? '') || !Number.isSafeInteger(page) || page < 1) return;

    let owner, ownerName, response, sent = false;
    let joined = false, announced = false;
    const waiting = [];
    const post = data => window.chrome.webview.postMessage({run, page, ...data});
    const fields = ({uid,date,nickname,message,sum,is_hand}) => ({uid,date,nickname,message,sum,is_hand});
    function announce() {
        if (!joined || !owner || announced || sent) return;
        announced = true;
        post({owner, ownerName, ready:true});
        for (const entry of waiting) post({entry});
        waiting.length = 0;
    }
    if (live) {
        const Native = window.WebSocket;
        window.WebSocket = class extends Native {
            constructor(...args) {
                super(...args);
                const url = new URL(this.url);
                if (url.origin !== 'wss://donate.stream' || url.pathname !== '/wss/socket.io/') return;
                this.addEventListener('close', () => send({error:'network'}));
                this.addEventListener('message', ({data}) => {
                    if (sent || typeof data !== 'string' || !data.startsWith('42[')) return;
                    try {
                        const [name, body] = JSON.parse(data.slice(2));
                        if (name === 'authResult' && body?.success !== 1 && body?.success !== true) send({error:'access'});
                        if (name === 'join_room_result' && body?.success === true && body.message === 'Joined the room lk') {
                            joined = true;
                            announce();
                        }
                        if (joined && name === 'new_donate_alert') {
                            const entry = fields(body);
                            if (announced) post({entry});
                            else if (waiting.length < 200) waiting.push(entry);
                            else send({error:'network'});
                        }
                    } catch { send({error:'schema'}); }
                });
            }
        };
    }
    function send(data) {
        if (sent) return;
        sent = true;
        post(data);
    }
    function route(raw, method) {
        if (method.toUpperCase() !== 'GET') return null;
        const url = new URL(raw, location.href);
        if (url.origin !== 'https://donate.stream') return null;
        if (url.pathname === '/api/v1/user.getInfo') return {kind: 'owner'};
        if (live || url.pathname !== '/api/v1/donateAlert.paginate' || url.searchParams.get('page') !== '1') return null;
        if (page === 1) return {kind: 'list'};
        url.searchParams.set('page', String(page));
        return {kind: 'list', url};
    }
    function checkStatus(status) {
        if (status === 200) return true;
        let error = 'request';
        if (status === 401 || status === 403) error = 'access';
        else if (status === 429) error = 'rate';
        else if (status === 0 || status === 408) error = 'network';
        else if (status >= 500) error = 'server';
        send({error});
        return false;
    }
    function receive(kind, data) {
        if (!data?.response) { send({error: 'schema'}); return; }
        if (kind === 'owner') {
            if (live && owner && owner !== data.response.uid) { send({error:'access'}); return; }
            owner = data.response.uid;
            ownerName = typeof data.response.nickname === 'string' ? data.response.nickname.trim() : undefined;
            if (typeof owner !== 'string' || !owner.trim()) { send({error: 'schema'}); return; }
            if (live) { announce(); return; }
        } else {
            const {data: rows, current_page, last_page, total} = data.response;
            if (!Array.isArray(rows) || current_page !== page) { send({error: 'schema'}); return; }
            response = {current_page, last_page, total, data: rows.map(fields)};
        }
        if (owner && response) send({owner, ownerName, response});
    }
    const fetch = window.fetch;
    window.fetch = async function(input, init) {
        const request = input instanceof Request;
        const op = route(request ? input.url : input, init?.method ?? (request ? input.method : 'GET'));
        if (!op) return fetch.call(this, input, init);
        try {
            const target = op.url ? (request ? new Request(op.url, input) : op.url) : input;
            const result = await fetch.call(this, target, init);
            if (checkStatus(result.status)) {
                result.clone().json().then(data => receive(op.kind, data)).catch(() => send({error: 'schema'}));
            }
            return result;
        } catch (e) { send({error: 'network'}); throw e; }
    };
    const open = XMLHttpRequest.prototype.open;
    XMLHttpRequest.prototype.open = function(method, url, ...rest) {
        const op = route(url, method);
        if (op) this.addEventListener('loadend', () => {
            if (!checkStatus(this.status)) return;
            try {
                receive(op.kind, this.responseType === 'json' ? this.response : JSON.parse(this.responseText));
            } catch { send({error: 'schema'}); }
        }, {once: true});
        return open.call(this, method, op?.url?.href ?? url, ...rest);
    };
})();
