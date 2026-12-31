const {test} = require('node:test');
const assert = require('node:assert/strict');
const {readFileSync} = require('node:fs');
const {join} = require('node:path');
const vm = require('node:vm');
const source = readFileSync(join(__dirname, '..', '..', 'PoproshaykaBot.Wpf', 'Assets', 'donate-stream-history.js'), 'utf8');
const feed = 'https://lk.donate.stream/donate-alerts?pb_history=' + '1'.repeat(32) + '&pb_page=2';
const api = 'https://donate.stream/api/v1/';

function launch(href = feed, failure = null) {
    const calls = [], messages = [];
    let posted;
    const nextMessage = new Promise(resolve => { posted = resolve; });
    function response(url) {
        return url.pathname.endsWith('getInfo') ? {uid:'owner',nickname:'Канал',email:'private@example.invalid'} : {data:[{uid:'id',sum:'20.00',message:'тест',field_private_comment:'закрыто'}],current_page:Number(url.searchParams.get('page')),last_page:2,total:2};
    }
    function record(raw) {
        const u = new URL(raw, href);
        calls.push(u);
        return {response:response(u)};
    }
    class Xhr {
        open(method, url) {
            this.responseText = failure?.body ?? JSON.stringify(record(url));
            this.responseType = 'text'; this.status = failure?.status ?? 200;
        }
        addEventListener(_, cb) {this.loaded = cb;}
        send() {this.loaded?.();}
    }
    class Socket extends EventTarget { constructor(url) {super(); this.url = url;} frame(name,body) {this.dispatchEvent(new MessageEvent("message", {data:"42"+JSON.stringify([name,body])}));} }
    const win = {WebSocket:Socket, fetch:async u => {
        if (failure?.status === 0) throw new TypeError('network');
        if (failure) return new Response(failure.body, {status:failure.status});
        return Response.json(record(u instanceof Request ? u.url : u));
    }, chrome:{webview:{postMessage:m=>{messages.push(m); posted();}}}};
    win.top = win;
    vm.runInNewContext(source, {window:win,location:new URL(href),XMLHttpRequest:Xhr,URL,URLSearchParams,Request});
    return {calls,messages,win,Xhr,nextMessage};
}

for (const transport of ['fetch','xhr']) {
    test(`страница 2, ${transport}: только штатная операция, uid аккаунта и разрешённые поля`, async () => {
        const {calls,messages,win,Xhr,nextMessage} = launch();
        async function read(url) {
            if (transport === 'fetch') await win.fetch(url);
            else {const x = new Xhr(); x.open('GET', url); x.send();}
        }
        await read(api + 'donateAlert.paginate?page=1&app=fixture');
        assert.equal(calls[0].searchParams.get('page'), '2');
        assert.equal(calls[0].searchParams.get('app'), 'fixture');
        assert.equal(messages.length, 0);
        await read(api + 'user.getInfo');
        await nextMessage;
        assert.equal(messages.length, 1);
        assert.equal(messages[0].owner, 'owner');
        assert.equal(messages[0].ownerName, 'Канал');
        assert.ok(!JSON.stringify(messages[0]).includes('private@example.invalid'));
        assert.equal(messages[0].response.current_page, 2);
        assert.equal(messages[0].response.data[0].message, 'тест');
        assert.ok(!JSON.stringify(messages[0]).includes('закрыто'));
        await read('https://example.invalid/api/v1/donateAlert.paginate?page=1');
        assert.equal(calls.at(-1).searchParams.get('page'), '1');
    });
}

test('на другой странице наблюдатель не устанавливается', async () => {
    const {calls,messages,win} = launch(feed.replace('lk.donate.stream','example.invalid'));
    await win.fetch(api + 'donateAlert.paginate?page=1');
    assert.equal(calls[0].searchParams.get('page'),'1');
    assert.equal(messages.length,0);
});

for (const transport of ['fetch','xhr']) {
    for (const [status, body, error] of [
        [401,'<html>','access'], [403,'{}','access'], [429,'<html>','rate'],
        [503,'{}','server'], [0,'','network'], [200,'<html>','schema'], [200,'{}','schema'],
        [404,'{}','request']
    ]) {
        test(`${transport}: HTTP ${status}, ${body} → ${error}`, async () => {
            const {messages, win, Xhr, nextMessage} = launch(feed, {status, body});
            const url = api + 'user.getInfo';
            if (transport === 'xhr') {
                const x = new Xhr(); x.open('GET', url); x.send();
            } else if (status === 0) await assert.rejects(win.fetch(url));
            else assert.equal((await win.fetch(url)).status, status);
            await nextMessage;
            assert.equal(messages.length, 1);
            assert.deepEqual(Object.keys(messages[0]).sort(), ['error','page','run']);
            assert.equal(messages[0].error, error);
        });
    }
}

const live = feed.replace('pb_history=', 'pb_live=');
const endpoint = 'wss://donate.stream/wss/socket.io/?EIO=4&transport=websocket';
for (const ownerFirst of [true,false]) {
    test(`кабинет: uid и комната обязательны, владелец первым: ${ownerFirst}`, async () => {
        const {win,Xhr,messages} = launch(live);
        const socket = new win.WebSocket(endpoint);
        function owner() {const x = new Xhr(); x.open('GET', api+'user.getInfo'); x.send();}
        if (ownerFirst) owner();
        const row = {uid:'event', nickname:'Тест', sum:'50', date:'today', is_hand:1, message:'Текст', field_private_comment:'секрет'};
        socket.frame('join_room_result',{success:true,message:'Joined the room notify'});
        socket.frame('new_donate_alert',row);
        assert.equal(messages.length,0);
        socket.frame('join_room_result',{success:true,message:'Joined the room lk'});
        socket.frame('new_donate_alert',row);
        if (!ownerFirst) {assert.equal(messages.length,0); owner();}
        assert.equal(messages.length,2);
        assert.equal(messages[0].owner,'owner'); assert.equal(messages[0].ownerName,'Канал'); assert.equal(messages[0].ready,true);
        assert.equal(messages[1].entry.uid,'event'); assert.equal(messages[1].entry.is_hand,1);
        assert.ok(!JSON.stringify(messages).includes('секрет'));
        socket.dispatchEvent(new Event('close'));
        socket.frame('new_donate_alert',row);
        assert.equal(messages.length,3); assert.equal(messages[2].error,'network');
    });
}
test('чужой сокет и отказ доступа не передают донаты', () => {
    const {win,messages} = launch(live);
    new win.WebSocket('wss://example.invalid/wss/socket.io/').frame('authResult',{success:0});
    const s = new win.WebSocket(endpoint); s.frame('authResult',{success:0});
    s.frame('new_donate_alert',{uid:'hidden'});
    assert.deepEqual(messages.map(x=>x.error),['access']);
});
