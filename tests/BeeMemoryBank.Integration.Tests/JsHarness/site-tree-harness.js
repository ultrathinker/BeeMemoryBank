'use strict';
// Runs site-tree.js and site-search.js in a small fake DOM with no packages:
//   node site-tree-harness.js <wwwroot/js dir> <scenario>
// The fake querySelector parses attribute selectors [attr="..."] strictly like a browser and
// throws SyntaxError on unescaped quotes/backslashes/newlines inside the quoted value.
// Prints one JSON line: { ok, detail }.

const fs = require('fs');
const path = require('path');
const vm = require('vm');

const [, , jsDir, scenario] = process.argv;
const treeSource = fs.readFileSync(path.join(jsDir, 'site-tree.js'), 'utf8');
const searchSource = fs.readFileSync(path.join(jsDir, 'site-search.js'), 'utf8');

// CSSOM CSS.escape implementation (https://drafts.csswg.org/cssom/#serialize-an-identifier).
function cssEscape(value) {
    const str = String(value);
    const length = str.length;
    let result = '';
    for (let i = 0; i < length; i++) {
        const codeUnit = str.charCodeAt(i);
        if (codeUnit === 0x0000) {
            result += '\uFFFD';
            continue;
        }
        if (
            (codeUnit >= 0x0001 && codeUnit <= 0x001F) || codeUnit === 0x007F ||
            (i === 0 && codeUnit >= 0x0030 && codeUnit <= 0x0039) ||
            (i === 1 && codeUnit >= 0x0030 && codeUnit <= 0x0039 && str.charCodeAt(0) === 0x002D)
        ) {
            result += '\\' + codeUnit.toString(16) + ' ';
            continue;
        }
        if (i === 0 && length === 1 && codeUnit === 0x002D) {
            result += '\\' + str.charAt(i);
            continue;
        }
        if (
            codeUnit >= 0x0080 || codeUnit === 0x002D || codeUnit === 0x005F ||
            (codeUnit >= 0x0030 && codeUnit <= 0x0039) ||
            (codeUnit >= 0x0041 && codeUnit <= 0x005A) ||
            (codeUnit >= 0x0061 && codeUnit <= 0x007A)
        ) {
            result += str.charAt(i);
            continue;
        }
        result += '\\' + str.charAt(i);
    }
    return result;
}

function unescapeCssString(raw) {
    let out = '';
    for (let i = 0; i < raw.length; i++) {
        const ch = raw[i];
        if (ch === '\\') {
            if (i + 1 >= raw.length) {
                throw new SyntaxError("Failed to execute 'querySelector': trailing backslash");
            }
            const next = raw[i + 1];
            if (/[0-9a-fA-F]/.test(next)) {
                let hex = '';
                let j = i + 1;
                while (j < raw.length && hex.length < 6 && /[0-9a-fA-F]/.test(raw[j])) {
                    hex += raw[j++];
                }
                if (j < raw.length && raw[j] === ' ') j++;
                out += String.fromCodePoint(parseInt(hex, 16));
                i = j - 1;
            } else {
                out += next;
                i++;
            }
        } else if (ch === '"' || ch === '\n' || ch === '\r') {
            throw new SyntaxError(`Failed to execute 'querySelector': invalid selector containing unescaped ${JSON.stringify(ch)}`);
        } else {
            out += ch;
        }
    }
    return out;
}

function parseSimpleSelector(selector) {
    if (typeof selector !== 'string' || !selector.trim()) {
        throw new SyntaxError(`Failed to execute 'querySelector': '${selector}' is not a valid selector.`);
    }
    // Split off optional ":scope > " prefix
    let s = selector.trim();
    if (s.startsWith(':scope > ')) s = s.slice(':scope > '.length).trim();

    // Parse tag / classes / attribute selectors [name="value"]
    const attrs = [];
    const classes = [];
    let tag = null;
    let i = 0;
    while (i < s.length) {
        const ch = s[i];
        if (ch === '.') {
            let j = i + 1;
            while (j < s.length && /[a-zA-Z0-9_-]/.test(s[j])) j++;
            classes.push(s.slice(i + 1, j));
            i = j;
        } else if (ch === '[') {
            let j = i + 1;
            while (j < s.length && s[j] !== '=' && s[j] !== ']') j++;
            const name = s.slice(i + 1, j).trim();
            if (s[j] !== '=') {
                attrs.push({ name, value: null });
                i = j + 1;
                continue;
            }
            j++; // skip '='
            if (s[j] !== '"') {
                throw new SyntaxError(`Failed to execute 'querySelector': expected '"' in selector '${selector}'`);
            }
            j++; // skip opening '"'
            let raw = '';
            while (j < s.length) {
                if (s[j] === '\\' && j + 1 < s.length) {
                    raw += s[j] + s[j + 1];
                    j += 2;
                } else if (s[j] === '"') {
                    break;
                } else {
                    raw += s[j++];
                }
            }
            if (s[j] !== '"') {
                throw new SyntaxError(`Failed to execute 'querySelector': unterminated string in '${selector}'`);
            }
            j++; // skip closing '"'
            if (s[j] !== ']') {
                throw new SyntaxError(`Failed to execute 'querySelector': unexpected token after attribute string in '${selector}'`);
            }
            j++; // skip ']'
            attrs.push({ name, value: unescapeCssString(raw) });
            i = j;
        } else if (/[a-zA-Z]/.test(ch)) {
            let j = i;
            while (j < s.length && /[a-zA-Z0-9_-]/.test(s[j])) j++;
            tag = s.slice(i, j).toLowerCase();
            i = j;
        } else {
            throw new SyntaxError(`Failed to execute 'querySelector': unsupported syntax in '${selector}'`);
        }
    }
    return { tag, classes, attrs };
}

function createFakeDom(options) {
    const opts = options || {};
    const store = new Map();
    if (opts.initialExpandedRaw !== undefined) {
        store.set('bee-tree-expanded-v2', opts.initialExpandedRaw);
    }
    const sessionData = new Map();
    const treeDataByPath = opts.treeDataByPath || {};
    const fetches = [];
    const docListeners = {};
    const winListeners = {};

    function decodeHtml(s) {
        return String(s)
            .replace(/&quot;/g, '"')
            .replace(/&#39;/g, "'")
            .replace(/&lt;/g, '<')
            .replace(/&gt;/g, '>')
            .replace(/&amp;/g, '&');
    }

    class FakeClassList {
        constructor(el) { this.el = el; this.set = new Set(); }
        add(...cs) { cs.forEach(c => c && this.set.add(c)); }
        remove(...cs) { cs.forEach(c => this.set.delete(c)); }
        contains(c) { return this.set.has(c); }
    }

    class FakeElement {
        constructor(tag) {
            this.tagName = String(tag || 'div').toUpperCase();
            this.attrs = {};
            this.children = [];
            this.parentElement = null;
            this.parentNode = null;
            this.classList = new FakeClassList(this);
            this.listeners = {};
            this.style = {};
            this.scrollTop = 0;
            this.offsetWidth = 0;
            this._html = '';
        }
        setAttribute(k, v) {
            const val = String(v);
            this.attrs[k] = val;
            if (k === 'class') {
                this.classList.set = new Set(val.split(/\s+/).filter(Boolean));
            }
        }
        getAttribute(k) { return Object.prototype.hasOwnProperty.call(this.attrs, k) ? this.attrs[k] : null; }
        removeAttribute(k) { delete this.attrs[k]; }
        appendChild(child) {
            child.parentElement = this;
            child.parentNode = this;
            this.children.push(child);
            return child;
        }
        removeChild(child) {
            this.children = this.children.filter(c => c !== child);
            child.parentElement = null;
            child.parentNode = null;
        }
        set innerHTML(html) {
            this._html = String(html);
            this.children = parseHtmlFragment(this._html, this);
        }
        get innerHTML() { return this._html; }
        addEventListener(type, fn) { (this.listeners[type] = this.listeners[type] || []).push(fn); }
        closest(sel) {
            const parsed = parseSimpleSelector(sel);
            let cur = this;
            while (cur) {
                if (matches(cur, parsed)) return cur;
                cur = cur.parentElement;
            }
            return null;
        }
        querySelector(sel) {
            const parsed = parseSimpleSelector(sel);
            const scopeDirect = sel.trim().startsWith(':scope > ');
            if (scopeDirect) {
                return this.children.find(c => matches(c, parsed)) || null;
            }
            return findFirst(this, parsed);
        }
        querySelectorAll(sel) {
            const parsed = parseSimpleSelector(sel);
            const out = [];
            collectAll(this, parsed, out);
            return out;
        }
        scrollIntoView() {}
        click() {
            const ev = { target: this, preventDefault() {}, stopPropagation() {} };
            let cur = this;
            while (cur) {
                (cur.listeners.click || []).forEach(fn => fn(ev));
                cur = cur.parentElement;
            }
        }
    }

    function matches(el, parsed) {
        if (!el || !el.tagName) return false;
        if (parsed.tag && el.tagName.toLowerCase() !== parsed.tag) return false;
        for (const c of parsed.classes) {
            if (!el.classList.contains(c)) return false;
        }
        for (const a of parsed.attrs) {
            const v = el.getAttribute(a.name);
            if (a.value === null ? v === null : v !== a.value) return false;
        }
        return true;
    }

    function findFirst(root, parsed) {
        for (const c of root.children) {
            if (matches(c, parsed)) return c;
            const nested = findFirst(c, parsed);
            if (nested) return nested;
        }
        return null;
    }

    function collectAll(root, parsed, out) {
        for (const c of root.children) {
            if (matches(c, parsed)) out.push(c);
            collectAll(c, parsed, out);
        }
    }

    // Minimal HTML parser enough for site-tree.js's rendered markup.
    function parseHtmlFragment(html, rootParent) {
        const stack = [{ children: [], el: rootParent }];
        const re = /<\/?([a-zA-Z0-9-]+)((?:\s+[a-zA-Z0-9_-]+(?:="[^"]*")?)*)\s*(\/?)>/g;
        let m;
        while ((m = re.exec(html)) !== null) {
            const full = m[0];
            const tag = m[1];
            const attrStr = m[2] || '';
            const selfClose = m[3] === '/';
            if (full.startsWith('</')) {
                if (stack.length > 1) stack.pop();
                continue;
            }
            const el = new FakeElement(tag);
            const attrRe = /([a-zA-Z0-9_-]+)="([^"]*)"/g;
            let am;
            while ((am = attrRe.exec(attrStr)) !== null) {
                el.setAttribute(am[1], decodeHtml(am[2]));
            }
            const parent = stack[stack.length - 1];
            el.parentElement = parent.el;
            el.parentNode = parent.el;
            parent.children.push(el);
            if (!selfClose && tag !== 'br' && tag !== 'hr' && tag !== 'img' && tag !== 'input') {
                stack.push({ children: el.children, el });
            }
        }
        return stack[0].children;
    }

    const treeContainer = new FakeElement('div');
    treeContainer.setAttribute('id', 'tree-container');
    const sidebar = new FakeElement('div');
    sidebar.setAttribute('id', 'app-sidebar');
    sidebar.appendChild(treeContainer);

    const elementsById = {
        'tree-container': treeContainer,
        'app-sidebar': sidebar,
    };

    const location = {
        origin: 'http://localhost',
        pathname: opts.pathname || '/',
        search: opts.search || '',
        hash: ''
    };

    const windowObj = {
        location,
        addEventListener(type, fn) { (winListeners[type] = winListeners[type] || []).push(fn); },
    };

    const document = {
        activeElement: null,
        getElementById: id => elementsById[id] || null,
        createElement: tag => new FakeElement(tag),
        addEventListener(type, fn) { (docListeners[type] = docListeners[type] || []).push(fn); },
    };

    const localStorage = {
        getItem: k => (store.has(k) ? store.get(k) : null),
        setItem: (k, v) => { store.set(k, String(v)); },
        removeItem: k => { store.delete(k); },
    };

    const sessionStorage = {
        getItem: k => (sessionData.has(k) ? sessionData.get(k) : null),
        setItem: (k, v) => { sessionData.set(k, String(v)); },
        removeItem: k => { sessionData.delete(k); },
    };

    function fetchImpl(url) {
        fetches.push(url);
        const u = new URL(url, 'http://localhost');
        if (u.pathname === '/api-proxy/tree/children') {
            const p = u.searchParams.get('path') || '/';
            const payload = treeDataByPath[p] || { folders: [], articles: [] };
            return Promise.resolve({ ok: true, json: () => Promise.resolve(payload) });
        }
        return Promise.resolve({ ok: true, json: () => Promise.resolve({}) });
    }

    const sandbox = {
        window: windowObj,
        document,
        localStorage,
        sessionStorage,
        CSS: { escape: cssEscape },
        URL,
        URLSearchParams,
        fetch: fetchImpl,
        setTimeout: (fn) => { fn(); return 0; },
        clearTimeout: () => {},
        Promise,
        Set,
        Array,
        JSON,
        Date,
        Math,
        console,
        encodeURIComponent,
        decodeURIComponent,
    };
    windowObj.document = document;
    windowObj.localStorage = localStorage;
    windowObj.sessionStorage = sessionStorage;
    windowObj.CSS = sandbox.CSS;
    windowObj.URLSearchParams = URLSearchParams;
    windowObj.fetch = fetchImpl;

    vm.createContext(sandbox);
    vm.runInContext(treeSource, sandbox, { filename: 'site-tree.js' });
    vm.runInContext(searchSource, sandbox, { filename: 'site-search.js' });

    return { sandbox, window: windowObj, treeContainer, store, fetches };
}

function flushPromises() {
    return new Promise(resolve => setImmediate(() => setImmediate(() => setImmediate(resolve))));
}

function assert(cond, msg) {
    if (!cond) throw new Error(msg);
}

const scenarios = {
    async folder_with_quotes_in_path_loads_and_toggles_without_error() {
        const quoted = '/My "best" notes';
        const nested = '/My "best" notes/sub\\dir]x';
        const dom = createFakeDom({
            treeDataByPath: {
                '/': { folders: [{ path: quoted }], articles: [] },
                [quoted]: { folders: [{ path: nested }], articles: [] },
                [nested]: { folders: [], articles: [{ id: '11111111-1111-1111-1111-111111111111', title: 'Inside' }] },
            },
        });
        await dom.window.bmbTree.loadTree();
        await flushPromises();
        assert(!dom.treeContainer.innerHTML.includes('Failed to load tree'), 'tree failed to load root: ' + dom.treeContainer.innerHTML);

        const chevron = dom.treeContainer.querySelector('.tree-chevron[data-toggle-path="' + cssEscape(quoted) + '"]');
        assert(chevron, 'missing chevron for quoted folder');
        chevron.click();
        await flushPromises();

        assert(dom.window.bmbTree.expandedPaths.has(quoted), 'quoted folder was not added to expandedPaths');
        const nestedChevron = dom.treeContainer.querySelector('.tree-chevron[data-toggle-path="' + cssEscape(nested) + '"]');
        assert(nestedChevron, 'missing nested chevron after expanding quoted folder');

        // Expand nested folder with backslash and bracket too.
        nestedChevron.click();
        await flushPromises();
        const nestedChildren = dom.treeContainer.querySelector('.tree-children[data-owner-path="' + cssEscape(nested) + '"]');
        assert(nestedChildren && nestedChildren.innerHTML.includes('Inside'), 'article inside special-char nested folder was not rendered');

        // Reload tree with both special-char paths already persisted in localStorage.
        await dom.window.bmbTree.loadTree();
        await flushPromises();
        assert(!dom.treeContainer.innerHTML.includes('Failed to load tree'), 'tree failed to reload with quoted path in localStorage');
        const reloadedNestedChildren = dom.treeContainer.querySelector('.tree-children[data-owner-path="' + cssEscape(nested) + '"]');
        assert(reloadedNestedChildren && reloadedNestedChildren.innerHTML.includes('Inside'), 'nested article disappeared after reload');
    },

    async corrupted_local_storage_does_not_break_tree() {
        const quoted = '/Folder "A"';
        const samples = [
            '{not valid json',
            '123',
            '"/just-a-string"',
            '{"a":1}',
            JSON.stringify([null, 42, {}, '', '/missing', quoted]),
        ];

        for (const raw of samples) {
            const dom = createFakeDom({
                initialExpandedRaw: raw,
                treeDataByPath: {
                    '/': { folders: [{ path: quoted }], articles: [] },
                    [quoted]: { folders: [], articles: [{ id: '22222222-2222-2222-2222-222222222222', title: 'OK' }] },
                },
            });
            await dom.window.bmbTree.loadTree();
            await flushPromises();
            assert(!dom.treeContainer.innerHTML.includes('Failed to load tree'), 'tree broke on localStorage=' + raw + ': ' + dom.treeContainer.innerHTML);
            assert(dom.treeContainer.innerHTML.includes('Folder &quot;A&quot;'), 'root folder missing for localStorage=' + raw);
            const expanded = Array.from(dom.window.bmbTree.expandedPaths);
            assert(expanded.every(x => typeof x === 'string' && x.length > 0), 'expandedPaths contains non-strings for localStorage=' + raw);
            const rawAfter = dom.store.get('bee-tree-expanded-v2');
            if (rawAfter && rawAfter !== raw) {
                const saved = JSON.parse(rawAfter);
                assert(Array.isArray(saved) && saved.every(x => typeof x === 'string'), 'saved expanded set contains non-strings for localStorage=' + raw);
            }
        }
    },

    async site_search_locate_in_tree_handles_special_chars_in_path() {
        const parent = '/My "best" notes';
        const child = '/My "best" notes/Child "2"';
        const dom = createFakeDom({
            treeDataByPath: {
                '/': { folders: [{ path: parent }], articles: [] },
                [parent]: { folders: [{ path: child }], articles: [] },
                [child]: { folders: [], articles: [] },
            },
        });
        await dom.window.bmbTree.loadTree();
        await flushPromises();

        dom.window.bmbLocateInTree(child);
        await flushPromises();
        await flushPromises();
        await flushPromises();

        const node = dom.treeContainer.querySelector('.tree-node[data-path="' + cssEscape(child) + '"]');
        assert(node, 'located node not found');
        const row = node.querySelector(':scope > .tree-node-row');
        assert(row && row.classList.contains('active'), 'located row should be active');
        const parentChevron = dom.treeContainer.querySelector('.tree-chevron[data-toggle-path="' + cssEscape(parent) + '"]');
        assert(parentChevron && parentChevron.classList.contains('expanded'), 'parent chevron should be expanded');
    },

    async highlight_active_item_handles_special_chars_in_query_params() {
        const parent = '/My "best" notes';
        const articleId = '33333333-3333-3333-3333-333333333333';
        const dom = createFakeDom({
            initialExpandedRaw: JSON.stringify([parent]),
            pathname: '/Article/View',
            search: '?id=' + encodeURIComponent(articleId),
            treeDataByPath: {
                '/': { folders: [{ path: parent }], articles: [] },
                [parent]: { folders: [], articles: [{ id: articleId, title: 'Target' }] },
            },
        });
        await dom.window.bmbTree.loadTree();
        await flushPromises();
        assert(!dom.treeContainer.innerHTML.includes('Failed to load tree'), 'tree failed with active article inside quoted folder');

        // Collapse parent manually, then re-highlight: line using ownerPath in selector must escape it.
        const parentChildren = dom.treeContainer.querySelector('.tree-children[data-owner-path="' + cssEscape(parent) + '"]');
        parentChildren.classList.add('hidden');
        const parentChevron = dom.treeContainer.querySelector('.tree-chevron[data-toggle-path="' + cssEscape(parent) + '"]');
        parentChevron.classList.remove('expanded');

        dom.window.bmbTree.highlightActiveItem(false);
        assert(parentChevron.classList.contains('expanded'), 'parent chevron was not re-expanded by highlightActiveItem');

        // Malicious/invalid id query parameter must not throw SyntaxError.
        dom.window.location.search = '?id=' + encodeURIComponent('bad"selector\\]');
        dom.window.bmbTree.highlightActiveItem(false);
    },
};

process.on('unhandledRejection', (err) => {
    console.log(JSON.stringify({ ok: false, detail: 'unhandledRejection: ' + String(err && err.stack ? err.stack : err) }));
    process.exit(1);
});

(async () => {
    const fn = scenarios[scenario];
    if (!fn) {
        console.log(JSON.stringify({ ok: false, detail: 'unknown scenario: ' + scenario }));
        process.exit(1);
    }
    try {
        await fn();
        console.log(JSON.stringify({ ok: true, detail: '' }));
    } catch (err) {
        console.log(JSON.stringify({ ok: false, detail: String(err && err.stack ? err.stack : err) }));
        process.exit(1);
    }
})();
