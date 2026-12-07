// ===== 快速模型（候选池 / 手动测速 / fast-copilot） =====
// 依赖 config.js 提供的 API_BASE / showToast。
// 左列 = 该类型下提供商的可见模型（由后端 /api/pool/candidates 计算，与工作台绑定下拉同口径）
// 右列 = 已加入候选池的模型 + 最近测速结果，按服务端排名顺序展示。

const FAST_TYPES = ['openai', 'anthropic'];

const fastState = {
    pool: null,
    candidates: { openai: [], anthropic: [] },
    selected: { openai: new Set(), anthropic: new Set() },
    poolSelected: { openai: new Set(), anthropic: new Set() },
    poolCollapsed: {
        openai: { enabled: false, disabled: false },
        anthropic: { enabled: false, disabled: false }
    },
    // 当前渲染的分组键（已按搜索过滤），分组内的全选/反选只作用于这些键
    poolGroups: {
        openai: { enabled: [], disabled: [] },
        anthropic: { enabled: [], disabled: [] }
    },
    pollTimer: null,
    cancelling: false,
    loaded: false
};

// 池/候选条目的唯一键：用 encodeURIComponent 保证可安全放进 HTML 属性
function encKey(providerId, model) {
    return encodeURIComponent(providerId) + '|' + encodeURIComponent(model);
}

function decKey(key) {
    const idx = key.indexOf('|');
    return {
        providerId: decodeURIComponent(key.slice(0, idx)),
        model: decodeURIComponent(key.slice(idx + 1))
    };
}

// config.js 的 escapeHtml 不转义引号，属性值需要单独处理
function fEsc(value) {
    return String(value ?? '')
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;')
        .replace(/'/g, '&#39;');
}

document.addEventListener('DOMContentLoaded', () => {
    if (!document.getElementById('fastmodel')) return;
    bindFastModelEvents();
    initFastModel();
});

function bindFastModelEvents() {
    FAST_TYPES.forEach(type => {
        const candList = document.getElementById(`candList-${type}`);
        if (candList) {
            candList.addEventListener('change', e => {
                if (!e.target.matches('input[type="checkbox"]')) return;
                const row = e.target.closest('.shuttle-row');
                if (!row) return;
                toggleCandidate(type, row.dataset.key, e.target.checked);
            });
            candList.addEventListener('dblclick', e => {
                const row = e.target.closest('.shuttle-row');
                if (!row || isTypeLocked(type)) return;
                addItems(type, [row.dataset.key]);
            });
        }

        const poolList = document.getElementById(`poolList-${type}`);
        if (!poolList) return;

        poolList.addEventListener('change', e => {
            const row = e.target.closest('.pool-row');
            if (!row) return;

            if (e.target.classList.contains('pool-select')) {
                togglePoolSelection(type, row.dataset.key, e.target.checked);
            } else if (e.target.classList.contains('pool-enabled')) {
                setEnabled(type, row.dataset.key, e.target.checked);
            }
        });

        poolList.addEventListener('click', e => {
            const groupBtn = e.target.closest('.pool-group-label [data-group-action]');
            if (groupBtn) {
                const group = groupBtn.closest('.pool-group-label').dataset.group;
                if (groupBtn.dataset.groupAction === 'all') toggleGroupPool(type, group);
                else invertGroupPool(type, group);
                return;
            }

            const label = e.target.closest('.pool-group-label');
            if (label) {
                const group = label.dataset.group;
                fastState.poolCollapsed[type][group] = !fastState.poolCollapsed[type][group];
                renderPool(type);
                return;
            }

            const row = e.target.closest('.pool-row');
            if (!row) return;

            if (e.target.classList.contains('pool-move-up')) {
                movePoolItem(type, row.dataset.key, -1);
            } else if (e.target.classList.contains('pool-move-down')) {
                movePoolItem(type, row.dataset.key, 1);
            }
        });

        poolList.addEventListener('dblclick', e => {
            if (e.target.closest('input') || e.target.closest('button')) return;
            const row = e.target.closest('.pool-row');
            if (row) removeItems(type, [row.dataset.key]);
        });
    });
}

async function initFastModel() {
    await Promise.all([refreshPool(), refreshCandidates('openai'), refreshCandidates('anthropic')]);
    fastState.loaded = true;
    renderAll();
    if (fastState.pool?.probe?.running) startPolling();
}

/// 刷新“快速模型”页的数据：候选池、两种类型的可添加列表、当前映射。
/// 只读，测速进行中也可以点。
async function refreshFastModel() {
    const btn = document.getElementById('fastRefreshBtn');
    if (btn) btn.disabled = true;

    try {
        const [poolOk] = await Promise.all([
            refreshPool(),
            refreshCandidates('openai'),
            refreshCandidates('anthropic')
        ]);

        fastState.loaded = true;
        renderAll();

        if (fastState.pool?.probe?.running) startPolling();
        if (poolOk) showToast('已刷新');
    } finally {
        if (btn) btn.disabled = false;
    }
}

// ===== 数据加载 =====

async function refreshPool() {
    try {
        const res = await fetch(`${API_BASE}/pool`);
        if (!res.ok) throw new Error('加载候选池失败');
        fastState.pool = await res.json();
        return true;
    } catch (e) {
        showToast(e.message, 'error');
        return false;
    }
}

async function refreshCandidates(type) {
    try {
        const res = await fetch(`${API_BASE}/pool/candidates?type=${type}`);
        fastState.candidates[type] = res.ok ? await res.json() : [];
    } catch {
        fastState.candidates[type] = [];
    }
}

// ===== 渲染 =====

function isTypeLocked(type) {
    const probe = fastState.pool?.probe;
    if (!probe || !probe.running) return false;
    return !probe.type || probe.type === type;
}

function renderAll() {
    if (!fastState.loaded) return;
    FAST_TYPES.forEach(renderPanel);
    renderProbeModal();
}

/// 测速进度用弹窗 + 进度条展示，取消入口也在弹窗里
function renderProbeModal() {
    const modal = document.getElementById('probeModal');
    if (!modal) return;

    const probe = fastState.pool?.probe || {};
    const running = !!probe.running;
    const cancelling = fastState.cancelling || probe.cancelling;

    if (running) {
        const total = probe.total ?? 0;
        const done = probe.done ?? 0;
        const percent = total > 0 ? Math.min(100, Math.round((done / total) * 100)) : 0;

        modal.style.display = 'flex';
        document.getElementById('probeTitle').textContent = cancelling ? '正在取消…' : '测速中…';
        document.getElementById('probeTarget').textContent =
            probe.type === 'openai' ? 'OpenAI 协议'
                : probe.type === 'anthropic' ? 'Anthropic 协议'
                    : '全部协议';
        document.getElementById('probeCounter').textContent = `${done} / ${total}`;
        document.getElementById('probePercent').textContent = `${percent}%`;
        document.getElementById('probeFill').style.width = `${percent}%`;
        document.getElementById('probeCancelBtn').disabled = cancelling;
    } else {
        modal.style.display = 'none';
    }

    FAST_TYPES.forEach(type => {
        const locked = isTypeLocked(type);
        syncPoolProbeButton(type);

        const panel = document.getElementById(`poolPanel-${type}`);
        if (panel) panel.classList.toggle('locked', locked);
    });
}

function renderPanel(type) {
    const sortSelect = document.getElementById(`poolSort-${type}`);
    const sortBy = fastState.pool?.settings?.[type]?.sortBy || 'ttft';
    if (sortSelect && sortSelect.value !== sortBy) sortSelect.value = sortBy;

    const currentEl = document.getElementById(`poolCurrent-${type}`);
    if (currentEl) currentEl.innerHTML = renderCurrent(type);

    renderCandidates(type);
    renderPool(type);
}

function renderCurrent(type) {
    const current = fastState.pool?.current?.[type];
    if (!current) return '当前映射：<span class="pool-current-none">未配置</span>';

    // fast-copilot 不再回退 auto-copilot：无可用候选时直接展示不可用及原因
    if (current.source === 'unavailable') {
        const title = current.reason ? ` title="${fEsc(current.reason)}"` : '';
        return `当前映射：<span class="pool-badge err"${title}>无可用模型</span>`;
    }

    const name = fEsc(current.qualified || current.model);

    const metrics = [];
    if (current.ttftMs) metrics.push(`TTFT ${current.ttftMs}ms`);
    if (current.tps) metrics.push(`${Number(current.tps).toFixed(1)} tok/s`);
    const tail = metrics.length ? ` <span class="pool-current-metric">${metrics.join(' · ')}</span>` : '';

    return `当前映射：${name}${tail}`;
}

function poolItemsOf(type) {
    return (fastState.pool?.items || []).filter(i => i.providerType === type);
}

function orderedPoolItems(type) {
    const ranking = fastState.pool?.rankings?.[type] || [];
    const rankMap = new Map();
    ranking.forEach((r, index) => rankMap.set(encKey(r.providerId, r.model), index + 1));

    return poolItemsOf(type)
        .map(item => ({ ...item, rank: rankMap.get(encKey(item.providerId, item.model)) || null }))
        .sort((a, b) => {
            if (a.rank && b.rank) return a.rank - b.rank;
            if (a.rank) return -1;
            if (b.rank) return 1;
            return new Date(a.addedAt) - new Date(b.addedAt);
        });
}

function renderCandidates(type) {
    const container = document.getElementById(`candList-${type}`);
    if (!container) return;

    const search = (document.getElementById(`candSearch-${type}`)?.value || '').trim().toLowerCase();
    const inPool = new Set(poolItemsOf(type).map(i => encKey(i.providerId, i.model)));

    // 左右互斥：已经在池里的不再出现在左列
    const available = fastState.candidates[type].filter(c => !inPool.has(encKey(c.providerId, c.model)));
    const list = available
        .filter(c => !search || (c.qualified || '').toLowerCase().includes(search))
        .sort((a, b) => (a.qualified || '').localeCompare(b.qualified || ''));

    // 只清理“已加入池子 / 已不存在”的选中项，搜索过滤不影响已选
    const availableKeys = new Set(available.map(c => encKey(c.providerId, c.model)));
    Array.from(fastState.selected[type]).forEach(key => {
        if (!availableKeys.has(key)) fastState.selected[type].delete(key);
    });

    document.getElementById(`candCount-${type}`).textContent = list.length;

    if (list.length === 0) {
        const emptyText = fastState.candidates[type].length === 0
            ? '该类型下没有可添加的模型。请到「提供商管理」确认已添加对应类型的提供商，并勾选了可见模型。'
            : available.length === 0
                ? '该类型下的模型已全部加入候选池'
                : '没有匹配的模型';
        container.innerHTML = `<div class="shuttle-empty">${fEsc(emptyText)}</div>`;
        syncCandidateFooter(type);
        return;
    }

    const locked = isTypeLocked(type);
    container.innerHTML = list.map(c => {
        const key = encKey(c.providerId, c.model);
        const checked = fastState.selected[type].has(key);
        return `<label class="shuttle-row${checked ? ' selected' : ''}" data-key="${fEsc(key)}">
            <input type="checkbox" ${checked ? 'checked' : ''} ${locked ? 'disabled' : ''}>
            <span class="shuttle-name" title="${fEsc(c.qualified)}">${fEsc(c.qualified)}</span>
        </label>`;
    }).join('');

    syncCandidateFooter(type);
}

function comparePoolMetric(a, b, sortBy) {
    const aValue = sortBy === 'tps' ? a.tps : a.ttftMs;
    const bValue = sortBy === 'tps' ? b.tps : b.ttftMs;
    const aHas = aValue !== null && aValue !== undefined;
    const bHas = bValue !== null && bValue !== undefined;
    if (aHas !== bHas) return aHas ? -1 : 1;
    if (aHas) {
        // TTFT 越小越好，TPS 越大越好
        const cmp = sortBy === 'tps'
            ? Number(bValue) - Number(aValue)
            : Number(aValue) - Number(bValue);
        if (cmp !== 0) return cmp;
    }
    return new Date(a.addedAt) - new Date(b.addedAt);
}

function renderPool(type) {
    const container = document.getElementById(`poolList-${type}`);
    if (!container) return;

    const ordered = orderedPoolItems(type);
    const search = (document.getElementById(`poolSearch-${type}`)?.value || '').trim().toLowerCase();
    const list = ordered.filter(i => !search || (i.qualified || '').toLowerCase().includes(search));

    document.getElementById(`poolCount-${type}`).textContent = ordered.length;

    if (list.length === 0) {
        const emptyText = ordered.length === 0
            ? '候选池为空，请从左侧添加模型'
            : '没有匹配的模型';
        fastState.poolGroups[type] = { enabled: [], disabled: [] };
        container.innerHTML = `<div class="shuttle-empty">${fEsc(emptyText)}</div>`;
        syncPoolFooter(type);
        return;
    }

    const sortBy = fastState.pool?.settings?.[type]?.sortBy || 'ttft';
    const sortFn = sortBy === 'manual'
        ? (a, b) => {
            const cmp = Number(a.manualOrder || 0) - Number(b.manualOrder || 0);
            return cmp !== 0 ? cmp : new Date(a.addedAt) - new Date(b.addedAt);
        }
        : (a, b) => comparePoolMetric(a, b, sortBy);

    // 用完整分组计算首尾，避免搜索过滤让箭头的可用状态失真
    const allEnabled = poolItemsOf(type).filter(i => i.enabled).sort(sortFn);
    const allDisabled = poolItemsOf(type).filter(i => !i.enabled).sort(sortFn);
    const groupKeys = {
        enabled: allEnabled.map(i => encKey(i.providerId, i.model)),
        disabled: allDisabled.map(i => encKey(i.providerId, i.model))
    };

    const enabled = list.filter(i => i.enabled).sort(sortFn);
    const disabled = list.filter(i => !i.enabled).sort(sortFn);

    const locked = isTypeLocked(type);
    const rowHtml = item => {
        const key = encKey(item.providerId, item.model);
        const selected = fastState.poolSelected[type].has(key);
        const ttft = item.ttftMs ? `${item.ttftMs}ms` : '—';
        const tps = item.tps ? Number(item.tps).toFixed(1) : '—';
        const stale = item.stale && item.lastProbeAt ? ' is-stale' : '';
        const keys = item.enabled ? groupKeys.enabled : groupKeys.disabled;
        const index = keys.indexOf(key);
        const upDisabled = locked || index <= 0;
        const downDisabled = locked || index < 0 || index >= keys.length - 1;

        return `<div class="pool-row${stale}" data-key="${fEsc(key)}">
            <input type="checkbox" class="pool-select" ${selected ? 'checked' : ''} ${locked ? 'disabled' : ''}>
            <span class="pool-rank${item.rank ? '' : ' is-none'}">${item.rank || '—'}</span>
            <span class="shuttle-name" title="${fEsc(item.qualified)}">${fEsc(item.qualified)}</span>
            <span class="pool-metric">${ttft}</span>
            <span class="pool-metric pool-metric-tps">${tps}</span>
            <span class="pool-status">${renderStatus(item)}</span>
            <input type="checkbox" class="pool-enabled" role="switch" ${item.enabled ? 'checked' : ''} ${locked ? 'disabled' : ''} title="${item.enabled ? '已启用，点击停用' : '已停用，点击启用'}">
            <button class="pool-move-up" ${upDisabled ? 'disabled' : ''} title="上移">▲</button>
            <button class="pool-move-down" ${downDisabled ? 'disabled' : ''} title="下移">▼</button>
        </div>`;
    };

    fastState.poolGroups[type] = {
        enabled: enabled.map(i => encKey(i.providerId, i.model)),
        disabled: disabled.map(i => encKey(i.providerId, i.model))
    };

    const groupLabel = (group, title, count) => {
        const collapsed = !!fastState.poolCollapsed[type][group];
        const groupLocked = collapsed || locked;
        return `<div class="pool-group-label${collapsed ? ' is-collapsed' : ''}" data-group="${group}"
            title="${collapsed ? '展开' : '折叠'}">
            <span class="pool-group-title">${title} · ${count}</span>
            <span class="pool-group-actions">
                <button type="button" class="pool-group-btn" data-group-action="all" title="全选本分组的模型" ${groupLocked ? 'disabled' : ''}>全选</button>
                <button type="button" class="pool-group-btn" data-group-action="invert" title="反选本分组的模型" ${groupLocked ? 'disabled' : ''}>反选</button>
            </span>
            <span class="pool-group-toggle">${collapsed ? '▸' : '▾'}</span>
        </div>`;
    };

    container.innerHTML =
        (enabled.length ? groupLabel('enabled', '已启用', enabled.length) +
            (fastState.poolCollapsed[type].enabled ? '' : enabled.map(rowHtml).join('')) : '') +
        (disabled.length ? groupLabel('disabled', '已禁用', disabled.length) +
            (fastState.poolCollapsed[type].disabled ? '' : disabled.map(rowHtml).join('')) : '');

    syncPoolFooter(type);
}

function renderStatus(item) {
    // 降级优先展示：它已经不在路由里了，比"上次测速结果"更重要
    if (item.demoted) {
        return '<span class="pool-badge demoted" title="出错后已停止路由，勾选后点测速成功即可恢复">已降级</span>';
    }

    if (!item.lastProbeAt) return '<span class="pool-badge muted">未测速</span>';

    const map = {
        ok: ['ok', '正常'],
        throttled: ['warn', '限流'],
        timeout: ['err', '超时'],
        error: ['err', '失败'],
        misconfigured: ['err', '配置错误'],
        orphaned: ['muted', '提供商已删除']
    };

    const [cls, label] = map[item.status] || ['muted', item.status || '未知'];
    const title = item.lastError ? ` title="${fEsc(item.lastError)}"` : '';
    return `<span class="pool-badge ${cls}"${title}>${label}</span>`;
}

function candidateRows(type) {
    return Array.from(document.querySelectorAll(`#candList-${type} .shuttle-row`));
}

function poolRows(type) {
    return Array.from(document.querySelectorAll(`#poolList-${type} .pool-row`));
}

function syncCandidateFooter(type) {
    const btn = document.getElementById(`candAdd-${type}`);
    const all = document.getElementById(`candAll-${type}`);
    const inv = document.getElementById(`candInv-${type}`);
    const rows = candidateRows(type);
    const count = fastState.selected[type].size;
    const locked = isTypeLocked(type);
    const allSelected = rows.length > 0 && rows.every(row => fastState.selected[type].has(row.dataset.key));
    const disabled = rows.length === 0 || locked;

    if (btn) {
        btn.disabled = count === 0 || locked;
        btn.textContent = count > 0 ? `添加 ${count} 个 →` : '添加 →';
    }

    if (all) {
        all.disabled = disabled;
        all.classList.toggle('is-active', allSelected);
        all.textContent = allSelected ? '取消全选' : '全选';
    }

    if (inv) inv.disabled = disabled;
}

function syncPoolFooter(type) {
    const btn = document.getElementById(`poolRemove-${type}`);
    const count = fastState.poolSelected[type].size;
    const locked = isTypeLocked(type);

    if (btn) {
        btn.disabled = count === 0 || locked;
        btn.textContent = count > 0 ? `← 移除 ${count} 个` : '← 移除';
    }

    syncPoolGroupButtons(type);
    syncPoolProbeButton(type);
}

/// 同步每个分组标题栏里的全选/反选按钮（分组各自独立）
function syncPoolGroupButtons(type) {
    const container = document.getElementById(`poolList-${type}`);
    if (!container) return;

    const locked = isTypeLocked(type);
    container.querySelectorAll('.pool-group-label').forEach(label => {
        const group = label.dataset.group;
        const collapsed = !!fastState.poolCollapsed[type][group];
        const keys = poolGroupKeys(type, group);
        const allSelected = keys.length > 0 && keys.every(k => fastState.poolSelected[type].has(k));
        const disabled = locked || collapsed || keys.length === 0;

        const all = label.querySelector('[data-group-action="all"]');
        if (all) {
            all.disabled = disabled;
            all.classList.toggle('is-active', allSelected);
            all.textContent = allSelected ? '取消全选' : '全选';
        }

        const inv = label.querySelector('[data-group-action="invert"]');
        if (inv) inv.disabled = disabled;
    });
}

/// 多选批量测速：没有勾选任何模型时按钮不可用
function syncPoolProbeButton(type) {
    const btn = document.getElementById(`poolProbe-${type}`);
    if (!btn) return;

    const probe = fastState.pool?.probe || {};
    const running = !!probe.running;
    const locked = isTypeLocked(type);
    const count = fastState.poolSelected[type].size;

    btn.disabled = running || count === 0;
    const label = btn.querySelector('.probe-btn-label');
    if (label) label.textContent = locked ? '测速中…' : (count > 0 ? `测速 ${count} 个` : '测速');
}

// ===== 交互 =====

function toggleCandidate(type, key, checked) {
    if (checked) fastState.selected[type].add(key);
    else fastState.selected[type].delete(key);

    const row = document.querySelector(`#candList-${type} .shuttle-row[data-key="${cssEsc(key)}"]`);
    if (row) row.classList.toggle('selected', checked);

    syncCandidateFooter(type);
}

/// 左列全选 / 取消全选（只作用于当前搜索结果）
function toggleAllCandidates(type) {
    if (isTypeLocked(type)) return;

    const rows = candidateRows(type);
    const allSelected = rows.length > 0 && rows.every(row => fastState.selected[type].has(row.dataset.key));
    const next = !allSelected;

    rows.forEach(row => {
        const key = row.dataset.key;
        if (next) fastState.selected[type].add(key);
        else fastState.selected[type].delete(key);

        row.classList.toggle('selected', next);
        const box = row.querySelector('input[type="checkbox"]');
        if (box) box.checked = next;
    });

    syncCandidateFooter(type);
}

/// 左列反选（只作用于当前搜索结果）
function invertCandidates(type) {
    if (isTypeLocked(type)) return;

    candidateRows(type).forEach(row => {
        const key = row.dataset.key;
        const box = row.querySelector('input[type="checkbox"]');
        const next = !(box ? box.checked : fastState.selected[type].has(key));

        if (next) fastState.selected[type].add(key);
        else fastState.selected[type].delete(key);

        row.classList.toggle('selected', next);
        if (box) box.checked = next;
    });

    syncCandidateFooter(type);
}

/// 当前渲染的某个分组的键（已应用搜索过滤）
function poolGroupKeys(type, group) {
    const groups = fastState.poolGroups[type];
    return (groups && groups[group]) || [];
}

/// 把某个分组内所有行（含因折叠未渲染的行）的勾选状态同步到 checkbox
function applyGroupSelection(type, keys, selected) {
    const keySet = new Set(keys);
    poolRows(type).forEach(row => {
        if (!keySet.has(row.dataset.key)) return;
        const box = row.querySelector('.pool-select');
        if (box) box.checked = selected;
    });
}

/// 分组内全选 / 取消全选（只作用于所在分组）
function toggleGroupPool(type, group) {
    if (isTypeLocked(type) || fastState.poolCollapsed[type][group]) return;

    const keys = poolGroupKeys(type, group);
    if (keys.length === 0) return;

    const next = !keys.every(k => fastState.poolSelected[type].has(k));

    keys.forEach(key => {
        if (next) fastState.poolSelected[type].add(key);
        else fastState.poolSelected[type].delete(key);
    });

    applyGroupSelection(type, keys, next);
    syncPoolFooter(type);
}

/// 分组内反选（只作用于所在分组）
function invertGroupPool(type, group) {
    if (isTypeLocked(type) || fastState.poolCollapsed[type][group]) return;

    const keys = poolGroupKeys(type, group);
    keys.forEach(key => {
        if (fastState.poolSelected[type].has(key)) fastState.poolSelected[type].delete(key);
        else fastState.poolSelected[type].add(key);
    });

    const keySet = new Set(keys);
    poolRows(type).forEach(row => {
        if (!keySet.has(row.dataset.key)) return;
        const box = row.querySelector('.pool-select');
        if (box) box.checked = fastState.poolSelected[type].has(row.dataset.key);
    });

    syncPoolFooter(type);
}

function togglePoolSelection(type, key, checked) {
    if (checked) fastState.poolSelected[type].add(key);
    else fastState.poolSelected[type].delete(key);
    syncPoolFooter(type);
}

function addSelected(type) {
    const keys = Array.from(fastState.selected[type]);
    addItems(type, keys);
}

function removeSelected(type) {
    const keys = Array.from(fastState.poolSelected[type]);
    removeItems(type, keys);
}

async function addItems(type, keys) {
    if (isTypeLocked(type)) {
        showToast('测速进行中，暂不支持修改候选池', 'error');
        return;
    }
    if (!keys || keys.length === 0) return;

    try {
        const res = await fetch(`${API_BASE}/pool/items`, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ items: keys.map(decKey) })
        });
        const data = await res.json();
        if (!res.ok) throw new Error(data?.error?.message || '添加失败');

        keys.forEach(key => fastState.selected[type].delete(key));

        if (data.skipped && data.skipped.length > 0) {
            showToast(`已添加 ${data.affected} 个，跳过 ${data.skipped.length} 个（${data.skipped[0]}）`, 'error');
        } else {
            showToast(`已添加 ${data.affected} 个模型`);
        }

        await refreshPool();
        renderAll();
    } catch (e) {
        showToast(e.message, 'error');
    }
}

async function removeItems(type, keys) {
    if (isTypeLocked(type)) {
        showToast('测速进行中，暂不支持修改候选池', 'error');
        return;
    }
    if (!keys || keys.length === 0) return;

    const items = keys.map(decKey);
    const hasResult = items.some(i => {
        const row = poolItemsOf(type).find(x => x.providerId === i.providerId && x.model === i.model);
        return row && row.lastProbeAt;
    });

    if (hasResult && !confirm('移除后将一并删除这些模型的测速结果，确定继续？')) return;

    try {
        const res = await fetch(`${API_BASE}/pool/items/remove`, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ items })
        });
        const data = await res.json();
        if (!res.ok) throw new Error(data?.error?.message || '移除失败');

        keys.forEach(key => fastState.poolSelected[type].delete(key));
        showToast(`已移除 ${data.affected} 个模型`);

        await refreshPool();
        renderAll();
    } catch (e) {
        showToast(e.message, 'error');
    }
}

async function setEnabled(type, key, enabled) {
    const item = decKey(key);
    try {
        const res = await fetch(`${API_BASE}/pool/items/enabled`, {
            method: 'PATCH',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ providerId: item.providerId, model: item.model, enabled })
        });
        if (!res.ok) {
            const data = await res.json().catch(() => null);
            throw new Error(data?.error?.message || '操作失败');
        }

        await refreshPool();
        renderAll();
    } catch (e) {
        showToast(e.message, 'error');
        await refreshPool();
        renderAll();
    }
}

async function changeSort(type, sortBy) {
    try {
        const res = await fetch(`${API_BASE}/pool/settings`, {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ type, sortBy })
        });
        if (!res.ok) throw new Error('保存排序方式失败');

        await refreshPool();
        renderAll();
    } catch (e) {
        showToast(e.message, 'error');
    }
}

async function startProbe(type) {
    const items = Array.from(fastState.poolSelected[type]).map(decKey);
    if (items.length === 0) {
        showToast('请先勾选要测速的模型', 'error');
        return;
    }

    try {
        const res = await fetch(`${API_BASE}/pool/probe`, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ type, items })
        });
        const data = await res.json();
        if (!res.ok) throw new Error(data?.error?.message || '无法开始测速');

        fastState.cancelling = false;
        showToast(`开始测速，共 ${data.total} 个模型`);
        await refreshPool();
        renderAll();
        startPolling();
    } catch (e) {
        showToast(e.message, 'error');
    }
}

async function cancelProbe() {
    try {
        fastState.cancelling = true;
        const res = await fetch(`${API_BASE}/pool/probe/cancel`, { method: 'POST' });
        const data = await res.json();

        if (!data.cancelled) {
            fastState.cancelling = false;
            showToast(data.message || '当前没有正在进行的测速');
        } else {
            showToast('正在取消测速…');
        }

        await refreshPool();
        renderAll();
    } catch (e) {
        fastState.cancelling = false;
        showToast(e.message, 'error');
    }
}

/// 手动排序：在当前分组内上移/下移，并自动切换为手动排序
async function movePoolItem(type, key, direction) {
    if (isTypeLocked(type)) return;

    const sortBy = fastState.pool?.settings?.[type]?.sortBy || 'ttft';
    const sortFn = sortBy === 'manual'
        ? (a, b) => {
            const cmp = Number(a.manualOrder || 0) - Number(b.manualOrder || 0);
            return cmp !== 0 ? cmp : new Date(a.addedAt) - new Date(b.addedAt);
        }
        : (a, b) => comparePoolMetric(a, b, sortBy);

    const all = poolItemsOf(type);
    const target = all.find(i => encKey(i.providerId, i.model) === key);
    if (!target) return;

    const enabled = all.filter(i => i.enabled).sort(sortFn);
    const disabled = all.filter(i => !i.enabled).sort(sortFn);
    const group = target.enabled ? enabled : disabled;
    const index = group.findIndex(i => encKey(i.providerId, i.model) === key);
    const swapIndex = index + direction;
    if (index < 0 || swapIndex < 0 || swapIndex >= group.length) return;

    [group[index], group[swapIndex]] = [group[swapIndex], group[index]];

    // 顺序按“启用组在前、禁用组在后”提交，切换为手动排序后即可原样展示
    const ordered = [...enabled, ...disabled];

    try {
        const res = await fetch(`${API_BASE}/pool/items/reorder`, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                type,
                items: ordered.map(i => ({ providerId: i.providerId, model: i.model }))
            })
        });
        const data = await res.json().catch(() => null);
        if (!res.ok) throw new Error(data?.error?.message || '调整顺序失败');

        await refreshPool();
        renderAll();
    } catch (e) {
        showToast(e.message, 'error');
    }
}

// ===== 轮询 =====

function startPolling() {
    if (fastState.pollTimer) return;

    fastState.pollTimer = setInterval(async () => {
        await refreshPool();
        renderAll();

        if (fastState.pool?.probe?.running) return;

        stopPolling();

        const cancelled = fastState.cancelling;
        fastState.cancelling = false;

        // 测速结束后刷新左右两列（可能已有新结果 / 新候选）
        await Promise.all([refreshCandidates('openai'), refreshCandidates('anthropic')]);
        renderAll();

        showToast(cancelled ? '已取消测速，未测到的模型保留上次结果' : '测速完成');
    }, 1000);
}

function stopPolling() {
    if (fastState.pollTimer) {
        clearInterval(fastState.pollTimer);
        fastState.pollTimer = null;
    }
}

// 供属性选择器使用的转义
function cssEsc(value) {
    return String(value ?? '').replace(/(["\\])/g, '\\$1');
}
