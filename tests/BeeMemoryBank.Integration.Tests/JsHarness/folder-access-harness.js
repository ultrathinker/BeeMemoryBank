'use strict';
// Runs the script of the folder access dialog (wwwroot/js/pages/folder-access.js) in a small fake page, with no packages:
// node folder-access-harness.js <folder-access.js> <scenario>. What matters here is what the dialog warns about and offers.
// Prints one JSON line: { ok, detail }.

const fs = require('fs');
const vm = require('vm');

const [, , scriptPath, scenario] = process.argv;
const source = fs.readFileSync(scriptPath, 'utf8');

function element() {
    return {
        value: '', checked: false, textContent: '', innerHTML: '', style: {}, dataset: {}, listeners: [],
        addEventListener(type, fn) { this.listeners.push({ type, fn }); },
        show() {}, hide() {}, querySelector() { return this._msg || (this._msg = { textContent: '' }); },
    };
}

function page(rows, access) {
    const log = { confirms: [], requests: [] };
    const elements = {};
    for (const id of ['dlg-restrictions', 'restriction-list', 'restriction-user-name', 'restriction-access', 'restriction-access-text',
        'btn-restriction-access', 'restriction-add-row', 'restriction-managed-note', 'restriction-folder-search', 'restriction-folder-dropdown',
        'restriction-effect', 'restriction-readonly-row', 'restriction-readonly', 'restriction-error', 'btn-add-restriction']) elements[id] = element();
    const answers = Object.assign({ '/api-proxy/restrictions/user/7': rows.own, '/api-proxy/restrictions/user/7/access': access },
        rows.inherited ? { '/api-proxy/restrictions/role/user': rows.inherited } : {});
    const sandbox = {
        document: {
            readyState: 'complete',
            getElementById: id => elements[id] || null,
            querySelector: sel => sel === 'input[name="__RequestVerificationToken"]' ? { value: 'test-token' } : null,
            addEventListener() {},
        },
        console, setTimeout() { return 1; }, clearTimeout() {}, encodeURIComponent, Set, Promise, Array, Object, String, JSON,
        fetch(url) {
            const answer = answers[String(url).split('?')[0]];
            return Promise.resolve({ ok: answer !== undefined, json: () => Promise.resolve(answer) });
        },
        confirm(message) { log.confirms.push(message); return false; },
        bmbBusy: {
            async run(btn, fn) { await fn(); return true; },
            async request(url, opts) { log.requests.push({ url, method: opts.method, headers: opts.headers || {} }); return {}; },
        },
    };
    sandbox.window = sandbox;
    vm.createContext(sandbox);
    vm.runInContext(source, sandbox, { filename: scriptPath });
    return { sandbox, elements, log };
}

async function flush() { for (let i = 0; i < 20; i++) await new Promise(r => setImmediate(r)); }

/** The dialog opened on a user of the built-in role, and a click on the bin of the folder's row. */
async function opened(rows, access) {
    const p = page(rows, access);
    p.sandbox.folderAccess.open('user', 7, 'User: bob', { inheritedRole: 'user' });
    await flush();
    return p;
}

async function remove(p, folderId) {
    const button = { dataset: { folder: folderId } };
    for (const l of p.elements['restriction-list'].listeners.filter(x => x.type === 'click'))
        await l.fn({ target: { closest: sel => sel === '.acl-remove' ? button : null } });
    await flush();
}

const row = (folderId, effect, extra) => Object.assign({ folderId, folderPath: '/X', effect, isReadOnly: false, folderState: 'live', confirmFolderId: null }, extra || {});
const LISTED = { accessMode: 'listed', roleAccessMode: 'all', allowRules: 1, seesNothing: false };

function ok(detail) { return { ok: true, detail }; }
function fail(detail) { return { ok: false, detail }; }

const scenarios = {
    async removing_ones_own_deny_is_not_called_the_last_allow() {
        // The allow on the same folder is the role's: it stays.
        const p = await opened({ own: [row('f1', 'deny')], inherited: [row('f1', 'allow')] }, LISTED);
        await remove(p, 'f1');
        if (p.log.confirms.length) return fail('it warned: ' + p.log.confirms[0]);
        const del = p.log.requests.find(r => r.method === 'DELETE');
        if (!del) return fail('nothing was removed');
        if (del.headers.RequestVerificationToken !== 'test-token')
            return fail('missing RequestVerificationToken header: ' + JSON.stringify(del.headers));
        return ok('removed without a warning and sent the antiforgery token');
    },
    async removing_ones_only_allow_asks_first() {
        const p = await opened({ own: [row('f1', 'allow')] }, LISTED);
        await remove(p, 'f1');
        if (!/see nothing/.test(p.log.confirms[0] || '')) return fail('it did not warn');
        return p.log.requests.length ? fail('it removed although the answer was no') : ok('asked first');
    },
    async a_rule_of_a_folder_that_is_gone_has_no_read_only_switch() {
        const p = await opened({ own: [row('f1', 'allow', { folderState: 'kept', isReadOnly: true }), row('f2', 'allow', { folderState: 'deleted' })] }, LISTED);
        const html = p.elements['restriction-list'].innerHTML;
        if (/acl-toggle-ro/.test(html)) return fail('a switch is offered');
        return /acl-remove/.test(html) ? ok('they can only be removed') : fail('no row was drawn: ' + html);
    },
};

(async () => {
    if (scenario === '--list') { console.log(JSON.stringify(Object.keys(scenarios))); return; }
    const fn = scenarios[scenario];
    if (!fn) { console.log(JSON.stringify(fail('no such scenario: ' + scenario))); return; }
    try {
        console.log(JSON.stringify(await fn()));
    } catch (e) {
        console.log(JSON.stringify(fail('it threw: ' + (e && e.stack || e))));
    }
})();
