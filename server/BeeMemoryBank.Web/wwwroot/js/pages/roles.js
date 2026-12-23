(function () {
    var editRoleHasAllowRules = null;
    var editRolePolicyWas = null;

    function hideDlgError(id) {
        var el = document.getElementById(id);
        if (el) el.style.display = 'none';
    }

    function showDlgError(id, msg) {
        var el = document.getElementById(id);
        if (el) {
            var msgEl = el.querySelector('.msg');
            if (msgEl) msgEl.textContent = msg;
            el.style.display = 'block';
        }
    }

    // The one busy helper (BMB-311): the button spins while the node answers and the reason of a refusal comes back in full.
    // Resolves { ok, error }; the dialog that asked writes the error next to the button.
    async function postJson(url, body, method, btn) {
        var outcome = { ok: false, error: 'This is already in progress.' };
        var tokenInput = document.querySelector('input[name="__RequestVerificationToken"]');
        outcome.ok = await bmbBusy.run(btn || null, function () {
            return bmbBusy.request(url, {
                method: method || 'POST',
                headers: {
                    'Content-Type': 'application/json',
                    'RequestVerificationToken': tokenInput ? tokenInput.value : ''
                },
                body: body === null ? undefined : JSON.stringify(body)
            });
        }, { quiet: true, error: function (err) { outcome.error = err.message; } });
        return outcome;
    }

    function normalizeRoleName(raw) {
        return (raw || '')
            .toLowerCase()
            .replace(/[\s.]+/g, '-')
            .replace(/[^a-z0-9_-]/g, '')
            .replace(/^[^a-z0-9]+/, '');
    }

    function roleNameProblem(name) {
        if (name.length < 2) return 'Name must be at least 2 characters.';
        if (name.length > 32) return 'Name must be at most 32 characters.';
        return null;
    }

    var addRoleInput = document.getElementById('add-role-name');
    var addRolePreview = document.getElementById('add-role-name-preview');
    if (addRoleInput) {
        addRoleInput.addEventListener('sl-input', function () {
            var raw = addRoleInput.value;
            var norm = normalizeRoleName(raw);
            if (norm !== raw) addRoleInput.value = norm;
            if (addRolePreview) {
                addRolePreview.textContent = norm ? "Will be created as '" + norm + "'." : '';
                addRolePreview.style.display = norm ? '' : 'none';
            }
        });
    }

    function openAddRole() {
        hideDlgError('add-role-error');
        document.getElementById('add-role-name').value = '';
        document.getElementById('add-role-display').value = '';
        document.getElementById('add-role-description').value = '';
        document.getElementById('add-role-policy').value = 'closed';
        if (addRolePreview) { addRolePreview.textContent = ''; addRolePreview.style.display = 'none'; }
        document.getElementById('dlg-add-role')?.show();
        setTimeout(function () { document.getElementById('add-role-name')?.focus(); }, 100);
    }

    async function submitAddRole() {
        hideDlgError('add-role-error');
        var name = normalizeRoleName(document.getElementById('add-role-name').value.trim());
        if (!name) { showDlgError('add-role-error', 'Name is required.'); return; }
        var problem = roleNameProblem(name);
        if (problem) { showDlgError('add-role-error', problem); return; }

        var btn = document.getElementById('btn-add-role-submit');
        var result = await postJson('/api-proxy/roles', {
            name: name,
            displayName: document.getElementById('add-role-display').value.trim() || name,
            description: document.getElementById('add-role-description').value.trim() || null,
            basePolicy: document.getElementById('add-role-policy').value
        }, 'POST', btn);
        if (result.ok) window.location = '?msg=' + encodeURIComponent("Role '" + name + "' created");
        else showDlgError('add-role-error', result.error);
    }

    function updatePolicyWarning() {
        var warn = document.getElementById('edit-role-policy-warning');
        if (!warn) return;
        var closing = document.getElementById('edit-role-policy').value === 'closed';
        warn.style.display = (closing && editRoleHasAllowRules === false) ? '' : 'none';
    }

    var editRolePolicy = document.getElementById('edit-role-policy');
    if (editRolePolicy) {
        editRolePolicy.addEventListener('sl-change', updatePolicyWarning);
    }

    function openEditRole(name, displayName, description, basePolicy) {
        hideDlgError('edit-role-error');
        document.getElementById('edit-role-name').value = name;
        document.getElementById('edit-role-name-label').textContent = 'Name: ' + name + ' (cannot be changed)';
        document.getElementById('edit-role-display').value = displayName || '';
        document.getElementById('edit-role-description').value = description || '';
        document.getElementById('edit-role-policy').value = basePolicy || 'closed';
        editRolePolicyWas = basePolicy || 'closed';
        editRoleHasAllowRules = null;
        updatePolicyWarning();
        document.getElementById('dlg-edit-role')?.show();

        fetch('/api-proxy/restrictions/role/' + encodeURIComponent(name))
            .then(function (r) { return r.ok ? r.json() : null; })
            .then(function (rules) {
                if (!rules) return;
                editRoleHasAllowRules = rules.some(function (x) { return x.effect === 'allow'; });
                if (document.getElementById('edit-role-name').value === name) updatePolicyWarning();
            }).catch(function () {});
    }

    async function submitEditRole() {
        hideDlgError('edit-role-error');
        var name = document.getElementById('edit-role-name').value;
        var displayName = document.getElementById('edit-role-display').value.trim();
        if (!displayName) { showDlgError('edit-role-error', 'Display Name is required.'); return; }

        var policy = document.getElementById('edit-role-policy').value;
        if (policy === 'open' && editRolePolicyWas === 'closed' &&
            !confirm('Open the whole vault to everyone who holds this role?')) return;

        var btn = document.getElementById('btn-edit-role-submit');
        var result = await postJson('/api-proxy/roles/' + encodeURIComponent(name), {
            displayName: displayName,
            description: document.getElementById('edit-role-description').value.trim() || null,
            basePolicy: document.getElementById('edit-role-policy').value
        }, 'PUT', btn);
        if (result.ok) window.location = '?msg=' + encodeURIComponent('Role updated');
        else showDlgError('edit-role-error', result.error);
    }

    async function deleteRole(name, userCount) {
        var count = parseInt(userCount, 10) || 0;
        if (count > 0) {
            alert("'" + name + "' is still assigned to " + count + " user(s). Reassign them first — " +
                  "a user whose role no longer exists loses access to every folder.");
            return;
        }
        if (!confirm("Delete role '" + name + "' and all of its folder rules?")) return;

        var result = await postJson('/api-proxy/roles/' + encodeURIComponent(name), null, 'DELETE');
        if (result.ok) window.location = '?msg=' + encodeURIComponent("Role '" + name + "' deleted");
        else window.location = '?err=' + encodeURIComponent(result.error);
    }

    function openRoleFolderAccess(name, displayName) {
        if (window.folderAccess && window.folderAccess.open) {
            window.folderAccess.open('role', name,
                'Role: ' + displayName + '  —  applies to every user with this role');
        }
    }

    // Attach listeners
    var btnOpenAdd = document.getElementById('btn-open-add-role');
    if (btnOpenAdd) btnOpenAdd.addEventListener('click', openAddRole);

    var btnAddSubmit = document.getElementById('btn-add-role-submit');
    if (btnAddSubmit) btnAddSubmit.addEventListener('click', submitAddRole);

    var btnEditSubmit = document.getElementById('btn-edit-role-submit');
    if (btnEditSubmit) btnEditSubmit.addEventListener('click', submitEditRole);

    document.querySelectorAll('[data-dlg-cancel]').forEach(function (btn) {
        btn.addEventListener('click', function () {
            var dlgId = btn.getAttribute('data-dlg-cancel');
            document.getElementById(dlgId)?.hide();
        });
    });

    document.querySelectorAll('.btn-role-folder-access').forEach(function (btn) {
        btn.addEventListener('click', function () {
            openRoleFolderAccess(btn.dataset.name, btn.dataset.display);
        });
    });

    document.querySelectorAll('.btn-role-edit').forEach(function (btn) {
        btn.addEventListener('click', function () {
            openEditRole(btn.dataset.name, btn.dataset.display, btn.dataset.description, btn.dataset.policy);
        });
    });

    document.querySelectorAll('.btn-role-delete').forEach(function (btn) {
        btn.addEventListener('click', function () {
            deleteRole(btn.dataset.name, btn.dataset.users);
        });
    });

    // A link from the folder marks of the tree (BMB-338) is /Roles?access=<role name>: open that role's Folder Access dialog right away.
    // The custom elements are upgraded after this script has run, and a dialog is shown or filled before that only half-way, so wait for them.
    (function openRequestedFolderAccess() {
        var url = new URL(window.location.href);
        var wanted = url.searchParams.get('access');
        if (!wanted) return;
        var button = Array.prototype.find.call(document.querySelectorAll('.btn-role-folder-access'), function (b) { return b.dataset.name === wanted; });
        // Take it out of the address so that a reload (or a bookmark) does not reopen the dialog.
        url.searchParams.delete('access');
        try { history.replaceState(history.state, '', url.pathname + url.search + url.hash); } catch (e) { }
        if (!button) return;
        Promise.all(['sl-dialog', 'sl-input', 'sl-select', 'sl-switch', 'sl-icon-button', 'sl-badge'].map(function (tag) { return customElements.whenDefined(tag); }))
            .then(function () { openRoleFolderAccess(button.dataset.name, button.dataset.display); });
    })();

    ['form-add-role', 'form-edit-role'].forEach(function (fid) {
        var handlers = { 'form-add-role': submitAddRole, 'form-edit-role': submitEditRole };
        var form = document.getElementById(fid);
        if (!form) return;
        form.addEventListener('submit', function (e) {
            e.preventDefault();
            handlers[fid]();
        });
        form.addEventListener('keydown', function (e) {
            if (e.key === 'Enter' && e.target.tagName && e.target.tagName.toLowerCase() !== 'textarea') {
                e.preventDefault();
                handlers[fid]();
            }
        });
    });
})();
