// ===== Global State =====
const API_BASE = '/api';
let config = null;
let providers = [];
let autocopilot = null;
let apiKeys = [];
let byokEnv = null;
let modelCatalog = [];

// ===== Initialization =====
document.addEventListener('DOMContentLoaded', () => {
    loadConfigWithRetry();
    setupNavigation();
});

// 服务刚启动时接口可能尚未就绪，失败后重试几次，避免只弹一个 toast 就停在空页面
async function loadConfigWithRetry(maxAttempts = 3) {
    for (let attempt = 1; attempt <= maxAttempts; attempt++) {
        const ok = await loadConfig(attempt !== maxAttempts);
        if (ok) return;
        if (attempt < maxAttempts) {
            await new Promise(resolve => setTimeout(resolve, 500 * attempt));
        }
    }
}

async function loadConfig(silent = false) {
    try {
        const catalogPromise = fetch(`${API_BASE}/model-catalog`)
            .then(res => res.ok ? res.json() : [])
            .catch(() => []);

        const [configRes, providersRes, autocopilotRes, keysRes, byokRes, catalogData] = await Promise.all([
            fetch(`${API_BASE}/config`),
            fetch(`${API_BASE}/providers`),
            fetch(`${API_BASE}/autocopilot`),
            fetch(`${API_BASE}/keys`),
            fetch(`${API_BASE}/byok`),
            catalogPromise
        ]);

        config = await configRes.json();
        providers = await providersRes.json();
        autocopilot = await autocopilotRes.json();
        apiKeys = await keysRes.json();
        byokEnv = await byokRes.json();
        modelCatalog = Array.isArray(catalogData) ? catalogData : [];

        renderProviders();
        renderAutoCopilot();
        updateAutoCopilotBindingSummary();
        renderApiKeys();
        renderConnectionInfo();
        renderByokForm();
        return true;
    } catch (err) {
        if (!silent) showToast('加载配置失败: ' + err.message, 'error');
        return false;
    }
}

// ===== Navigation =====
function setupNavigation() {
    const navItems = document.querySelectorAll('.nav-item');
    const tabs = document.querySelectorAll('.tab-content');

    navItems.forEach(item => {
        item.addEventListener('click', () => {
            const tab = item.dataset.tab;
            navItems.forEach(n => n.classList.remove('active'));
            tabs.forEach(t => t.classList.remove('active'));
            item.classList.add('active');
            document.getElementById(tab).classList.add('active');
        });
    });
}

// ===== Provider Management =====
function renderProviders() {
    const openaiGrid = document.getElementById('openaiProvidersGrid');
    const anthropicGrid = document.getElementById('anthropicProvidersGrid');
    const openaiEmpty = document.getElementById('openaiProvidersEmpty');
    const anthropicEmpty = document.getElementById('anthropicProvidersEmpty');

    const openaiList = providers.filter(p => p.type === 'openai');
    const anthropicList = providers.filter(p => p.type === 'anthropic');

    if (openaiGrid) {
        if (openaiList.length === 0) {
            openaiGrid.innerHTML = '';
            if (openaiEmpty) openaiEmpty.style.display = 'block';
        } else {
            if (openaiEmpty) openaiEmpty.style.display = 'none';
            openaiGrid.innerHTML = openaiList.map(p => renderProviderCard(p)).join('');
        }
    }

    if (anthropicGrid) {
        if (anthropicList.length === 0) {
            anthropicGrid.innerHTML = '';
            if (anthropicEmpty) anthropicEmpty.style.display = 'block';
        } else {
            if (anthropicEmpty) anthropicEmpty.style.display = 'none';
            anthropicGrid.innerHTML = anthropicList.map(p => renderProviderCard(p)).join('');
        }
    }
}

function renderProviderCard(p) {
    const visibleSet = new Set(p.visibleModels || []);
    const allModels = p.models || [];
    const visibleModels = allModels.filter(m => visibleSet.has(m));
    const hiddenCount = allModels.length - visibleModels.length;

    return `
        <div class="provider-card" data-id="${p.id}">
            <div class="provider-card-header">
                <h3>${escapeHtml(p.name)}</h3>
                <span class="provider-type-badge ${p.type}">
                    ${p.type === 'openai' ? '🟢 OpenAI' : '🟣 Anthropic'}
                </span>
            </div>
            <div class="provider-card-body">
                <div class="info-row">
                    <span class="info-label">基础 URL</span>
                    <span class="info-value" title="${escapeHtml(p.baseUrl)}">${escapeHtml(p.baseUrl)}</span>
                </div>
                <div class="info-row">
                    <span class="info-label">API 密钥</span>
                    <span class="info-value api-key-value" data-key="${escapeHtml(p.apiKey)}">
                        <span class="key-masked">${maskKey(p.apiKey)}</span>
                        <span class="key-full" style="display:none">${escapeHtml(p.apiKey)}</span>
                        <button class="btn-icon key-toggle" onclick="toggleKeyVisibility(this)" title="显示/隐藏">
                            <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" style="width:14px;height:14px">
                                <path d="M1 12s4-8 11-8 11 8 11 8-4 8-11 8-11-8-11-8z"/><circle cx="12" cy="12" r="3"/>
                            </svg>
                        </button>
                        <button class="btn-icon key-copy" onclick="copyKey(this)" title="复制">
                            <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" style="width:14px;height:14px">
                                <rect x="9" y="9" width="13" height="13" rx="2"/><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1"/>
                            </svg>
                        </button>
                    </span>
                </div>
                ${p.description ? `<div class="info-row"><span class="info-label">描述</span><span class="info-value">${escapeHtml(p.description)}</span></div>` : ''}
                <div class="provider-models-section">
                    <div class="models-header">
                        <span class="models-label">可见模型 (${visibleModels.length}${hiddenCount > 0 ? ` / ${allModels.length}` : ''})</span>
                    </div>
                    <div class="provider-models-list">
                        ${visibleModels.map(m => `<span class="model-tag active">${escapeHtml(m)}</span>`).join('')}
                        ${hiddenCount > 0 ? `<span class="model-tag hidden">+${hiddenCount} 隐藏</span>` : ''}
                    </div>
                </div>
            </div>
            <div class="provider-card-footer">
                <button class="btn btn-secondary btn-sm" onclick="editProvider('${p.id}')">编辑</button>
                <button class="btn btn-danger btn-sm" onclick="deleteProvider('${p.id}')">删除</button>
            </div>
        </div>
    `;
}

function maskKey(key) {
    if (!key || key.length < 10) return '***';
    return key.substring(0, 6) + '...' + key.substring(key.length - 4);
}

function toggleKeyVisibility(btn) {
    const container = btn.closest('.api-key-value');
    if (container) {
        const masked = container.querySelector('.key-masked');
        const full = container.querySelector('.key-full');
        const isHidden = full.style.display === 'none';

        if (isHidden) {
            masked.style.display = 'none';
            full.style.display = 'inline';
            btn.innerHTML = `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" style="width:14px;height:14px"><path d="M17.94 17.94A10.07 10.07 0 0 1 12 20c-7 0-11-8-11-8a18.45 18.45 0 0 1 5.06-5.94M9.9 4.24A9.12 9.12 0 0 1 12 4c7 0 11 8 11 8a18.5 18.5 0 0 1-2.16 3.19m-6.72-1.07a3 3 0 1 1-4.24-4.24"/><line x1="1" y1="1" x2="23" y2="23"/></svg>`;
            btn.title = '隐藏';
        } else {
            masked.style.display = 'inline';
            full.style.display = 'none';
            btn.innerHTML = `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" style="width:14px;height:14px"><path d="M1 12s4-8 11-8 11 8 11 8-4 8-11 8-11-8-11-8z"/><circle cx="12" cy="12" r="3"/></svg>`;
            btn.title = '显示';
        }
        return;
    }

    // For password input in dialog
    const input = btn.previousElementSibling;
    if (input && input.type === 'password') {
        input.type = 'text';
        btn.innerHTML = `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" style="width:16px;height:16px"><path d="M17.94 17.94A10.07 10.07 0 0 1 12 20c-7 0-11-8-11-8a18.45 18.45 0 0 1 5.06-5.94M9.9 4.24A9.12 9.12 0 0 1 12 4c7 0 11 8 11 8a18.5 18.5 0 0 1-2.16 3.19m-6.72-1.07a3 3 0 1 1-4.24-4.24"/><line x1="1" y1="1" x2="23" y2="23"/></svg>`;
        btn.title = '隐藏';
    } else if (input) {
        input.type = 'password';
        btn.innerHTML = `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" style="width:16px;height:16px"><path d="M1 12s4-8 11-8 11 8 11 8-4 8-11 8-11-8-11-8z"/><circle cx="12" cy="12" r="3"/></svg>`;
        btn.title = '显示';
    }
}

function copyKey(btn) {
    const container = btn.closest('.api-key-value');
    const full = container.querySelector('.key-full');
    const text = full.textContent || '';
    navigator.clipboard.writeText(text).then(() => {
        showToast('已复制到剪贴板');
    }).catch(() => {
        const textarea = document.createElement('textarea');
        textarea.value = text;
        document.body.appendChild(textarea);
        textarea.select();
        document.execCommand('copy');
        document.body.removeChild(textarea);
        showToast('已复制到剪贴板');
    });
}

function showAddProviderDialog() {
    const overlay = document.createElement('div');
    overlay.className = 'dialog-overlay';
    overlay.innerHTML = `
        <div class="dialog dialog-wide">
            <div class="dialog-header">
                <h3>添加模型提供商</h3>
                <button class="dialog-close" onclick="this.closest('.dialog-overlay').remove()">✕</button>
            </div>
            <div class="dialog-body">
                <div class="form-group">
                    <label>类型</label>
                    <div class="radio-group">
                        <label class="radio-card">
                            <input type="radio" name="providerType" value="openai" checked onchange="onProviderTypeChange(this)">
                            <div class="radio-content">
                                <span class="radio-icon">🟢</span>
                                <span>OpenAI 兼容</span>
                            </div>
                        </label>
                        <label class="radio-card">
                            <input type="radio" name="providerType" value="anthropic" onchange="onProviderTypeChange(this)">
                            <div class="radio-content">
                                <span class="radio-icon">🟣</span>
                                <span>Anthropic</span>
                            </div>
                        </label>
                    </div>
                </div>
                <div class="form-row">
                    <div class="form-group">
                        <label>名称 <span class="required">*</span></label>
                        <input type="text" class="providerName" placeholder="例如：我的 OpenAI" autofocus>
                    </div>
                    <div class="form-group">
                        <label>基础 URL <span class="required">*</span></label>
                        <input type="text" class="providerBaseUrl" placeholder="https://api.openai.com/v1">
                    </div>
                </div>
                <div class="form-row">
                    <div class="form-group">
                        <label>API 密钥 <span class="required">*</span></label>
                        <div class="input-with-icon">
                            <input type="password" class="providerApiKey" placeholder="sk-...">
                            <button type="button" class="btn-icon" onclick="toggleKeyVisibility(this)" title="显示/隐藏">
                                <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" style="width:16px;height:16px">
                                    <path d="M1 12s4-8 11-8 11 8 11 8-4 8-11 8-11-8-11-8z"/><circle cx="12" cy="12" r="3"/>
                                </svg>
                            </button>
                        </div>
                    </div>
                    <div class="form-group">
                        <label>&nbsp;</label>
                        <div style="display:flex; align-items:center; gap:8px; flex-wrap:wrap;">
                            <button class="btn btn-secondary" onclick="fetchModelsFromProvider(this)">
                                <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" style="width:14px;height:14px;display:inline;vertical-align:middle;margin-right:4px">
                                    <polyline points="23 4 23 10 17 10"/><path d="M20.49 15a9 9 0 1 1-2.12-9.36L23 10"/>
                                </svg>
                                获取模型
                            </button>
                            <input type="checkbox" id="freeonly">
                            <label for="freeonly" title="适用于 kilocode/openrouter 等">仅免费模型</label>
                            <button class="btn btn-secondary" onclick="fetchModelDetails(this)" title="通过 auto-copilot 查询类型、规模和备注">
                                <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" style="width:14px;height:14px;display:inline;vertical-align:middle;margin-right:4px">
                                    <circle cx="12" cy="12" r="10"/><line x1="12" y1="16" x2="12" y2="12"/><line x1="12" y1="8" x2="12.01" y2="8"/>
                                </svg>
                                查询详情
                            </button>
                        </div>
                    </div>
                </div>
                <div class="form-group">
                    <input type="text" class="providerModels" placeholder="手动输入模型，逗号分隔（如自动获取失败）" oninput="onManualModelsInput(this)">
                    <label>模型列表 <span class="model-count">(0/0)</span></label>
                    <div id="fetchedModelsContainer" class="fetched-models-container" style="display:none">
                        <p class="models-hint">勾选要在工作台显示的模型；点击“查询详情”可通过 auto-copilot 补全类型、规模和备注：</p>
                        <div class="fetched-models-list" id="fetchedModelsList"></div>
                    </div>
                </div>
                <div class="form-group">
                    <label>描述（可选）</label>
                    <textarea class="providerDescription" placeholder="备注信息"></textarea>
                </div>
            </div>
            <div class="dialog-footer">
                <button class="btn btn-secondary" onclick="this.closest('.dialog-overlay').remove()">取消</button>
                <button class="btn btn-primary" onclick="saveNewProvider(this)">保存</button>
            </div>
        </div>
    `;
    document.body.appendChild(overlay);
    overlay.querySelector('.providerName').focus();
}

function onProviderTypeChange(radio) {
    const dialog = radio.closest('.dialog');
    const baseUrlInput = dialog.querySelector('.providerBaseUrl');
    if (!baseUrlInput.value) {
        baseUrlInput.value = radio.value === 'openai' ? 'https://api.openai.com/v1' : 'https://api.anthropic.com';
    }
}

function sortModelNames(models) {
    return [...(models || [])].sort((a, b) => String(a).localeCompare(String(b)));
}

const MODEL_INFO_BATCH_SIZE = 20;

function escapeAttr(str) {
    return escapeHtml(str).replace(/"/g, '&quot;').replace(/'/g, '&#39;');
}

function findModelInfo(name) {
    if (!name) return null;
    const lower = String(name).toLowerCase();
    return (modelCatalog || []).find(m => String(m.model || '').toLowerCase() === lower) || null;
}

function upsertLocalModelInfo(info) {
    if (!info || !info.model) return;
    const lower = String(info.model).toLowerCase();
    const index = modelCatalog.findIndex(m => String(m.model || '').toLowerCase() === lower);
    if (index >= 0) {
        modelCatalog[index] = { ...modelCatalog[index], ...info };
    } else {
        modelCatalog.push(info);
    }
}

// visibleSet 为 null 表示全部勾选；否则按集合决定。
function renderModelRows(models, visibleSet) {
    const rows = (models || []).map(m => {
        const info = findModelInfo(m);
        const checked = visibleSet == null ? true : visibleSet.has(m);
        const type = info?.type || '—';
        const paramSize = info?.paramSize || '—';
        const notes = info?.notes || '—';
        return `
            <label class="model-row" data-model="${escapeAttr(m)}">
                <input type="checkbox" value="${escapeAttr(m)}" ${checked ? 'checked' : ''}>
                <span class="model-name" title="${escapeAttr(m)}">${escapeHtml(m)}</span>
                <span class="model-type" title="${escapeAttr(info?.type || '')}">${escapeHtml(type)}</span>
                <span class="model-param" title="${escapeAttr(info?.paramSize || '')}">${escapeHtml(paramSize)}</span>
                <span class="model-notes" title="${escapeAttr(info?.notes || '')}">${escapeHtml(notes)}</span>
            </label>
        `;
    }).join('');

    return `
        <div class="model-table-header">
            <span>可见</span>
            <span>模型</span>
            <span>类型</span>
            <span>规模</span>
            <span>备注</span>
        </div>
        ${rows}
    `;
}

function updateModelCount(dialog) {
    const el = dialog.querySelector('.model-count');
    if (!el) return;
    const total = dialog.querySelectorAll('#fetchedModelsList .model-row').length;
    const visible = dialog.querySelectorAll('#fetchedModelsList input[type="checkbox"]:checked').length;
    el.textContent = `(${visible}/${total})`;
}

function bindModelSelection(dialog) {
    const list = dialog.querySelector('#fetchedModelsList');
    if (list) {
        list.onchange = (e) => {
            if (e.target && e.target.matches('input[type="checkbox"]')) {
                updateModelCount(dialog);
            }
        };
    }
    updateModelCount(dialog);
}

function setModelRows(dialog, models, visibleSet) {
    const container = dialog.querySelector('#fetchedModelsContainer');
    const list = dialog.querySelector('#fetchedModelsList');
    if (!container || !list) return;

    if (!models || models.length === 0) {
        list.innerHTML = '';
        container.style.display = 'none';
        bindModelSelection(dialog);
        return;
    }

    list.innerHTML = renderModelRows(models, visibleSet);
    container.style.display = 'block';
    bindModelSelection(dialog);
}

function updateModelRow(dialog, info) {
    if (!info?.model) return;
    const lower = String(info.model).toLowerCase();
    const rows = dialog.querySelectorAll('#fetchedModelsList .model-row');
    for (const row of rows) {
        if (String(row.dataset.model || '').toLowerCase() !== lower) continue;

        const typeEl = row.querySelector('.model-type');
        const paramEl = row.querySelector('.model-param');
        const notesEl = row.querySelector('.model-notes');

        if (typeEl) {
            typeEl.textContent = info.type || '—';
            typeEl.title = info.type || '';
        }
        if (paramEl) {
            paramEl.textContent = info.paramSize || '—';
            paramEl.title = info.paramSize || '';
        }
        if (notesEl) {
            notesEl.textContent = info.notes || '—';
            notesEl.title = info.notes || '';
        }
    }
}

async function fetchModelDetails(btn) {
    const dialog = btn.closest('.dialog');
    const rows = Array.from(dialog.querySelectorAll('#fetchedModelsList .model-row'));
    const models = rows.map(row => row.dataset.model).filter(Boolean);

    if (models.length === 0) {
        showToast('请先获取或输入模型', 'warning');
        return;
    }

    const unique = [];
    const seen = new Set();
    for (const model of models) {
        const key = model.toLowerCase();
        if (seen.has(key)) continue;
        seen.add(key);
        unique.push(model);
    }

    const batches = [];
    for (let i = 0; i < unique.length; i += MODEL_INFO_BATCH_SIZE) {
        batches.push(unique.slice(i, i + MODEL_INFO_BATCH_SIZE));
    }

    const originalHtml = btn.innerHTML;
    const fetchBtn = dialog.querySelector('button[onclick="fetchModelsFromProvider(this)"]');
    btn.disabled = true;
    if (fetchBtn) fetchBtn.disabled = true;

    let updated = 0;
    let failed = 0;
    let lastError = null;

    try {
        for (let i = 0; i < batches.length; i++) {
            btn.innerHTML = `<span style="display:inline-block;width:14px;height:14px;border:2px solid currentColor;border-right-color:transparent;border-radius:50%;animation:spin 0.6s linear infinite;vertical-align:middle;margin-right:4px"></span>查询中 ${i + 1}/${batches.length}`;

            try {
                const res = await fetch(`${API_BASE}/models/info`, {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ models: batches[i] })
                });
                const data = await res.json().catch(() => null);

                if (!res.ok) {
                    throw new Error(data?.error || `HTTP ${res.status}`);
                }
                if (data?.error) {
                    lastError = data.error;
                    failed += batches[i].length;
                    // 配置类错误后续批次也会失败，直接停止
                    if (/auto-copilot|配置/i.test(data.error)) break;
                    continue;
                }

                for (const info of (data?.models || [])) {
                    upsertLocalModelInfo(info);
                    updateModelRow(dialog, info);
                    updated++;
                }
                if (data?.missing?.length) failed += data.missing.length;
            } catch (err) {
                lastError = err.message;
                failed += batches[i].length;
                if (/auto-copilot|配置/i.test(err.message)) break;
            }
        }

        if (updated > 0) {
            showToast(
                `已更新 ${updated} 个模型信息${failed > 0 ? `，${failed} 个未获取到` : ''}`,
                failed > 0 ? 'warning' : 'success');
        } else if (lastError) {
            showToast(lastError, 'error');
        } else {
            showToast('未获取到模型信息', 'warning');
        }
    } finally {
        btn.disabled = false;
        btn.innerHTML = originalHtml;
        if (fetchBtn) fetchBtn.disabled = false;
    }
}

async function fetchModelsFromProvider(btn) {
    const dialog = btn.closest('.dialog');
    const baseUrl = dialog.querySelector('.providerBaseUrl').value.trim();
    const apiKey = dialog.querySelector('.providerApiKey').value.trim();
    const freeOnly = dialog.querySelector('#freeonly').checked;

    if (!baseUrl || !apiKey) {
        showToast('请填写基础 URL 和 API 密钥', 'error');
        return;
    }

    btn.disabled = true;
    btn.innerHTML = `<span style="display:inline-block;width:14px;height:14px;border:2px solid currentColor;border-right-color:transparent;border-radius:50%;animation:spin 0.6s linear infinite;vertical-align:middle;margin-right:4px"></span>获取中...`;

    try {
        const res = await fetch(`${API_BASE}/providers/fetch-models`, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ baseUrl, apiKey, freeOnly})
        });

        const data = await res.json();
        const modelsInput = dialog.querySelector('.providerModels');

        if (data.models && data.models.length > 0) {
            const models = sortModelNames(data.models);
            setModelRows(dialog, models, null);
            modelsInput.value = models.join(', ');
            showToast(`成功获取 ${models.length} 个模型`);
        } else if (data.error) {
            showToast(data.error, 'warning');
        } else {
            showToast('未获取到模型列表，请手动输入', 'warning');
        }
    } catch (err) {
        showToast('获取模型失败: ' + err.message, 'error');
    } finally {
        btn.disabled = false;
        btn.innerHTML = `
            <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" style="width:14px;height:14px;display:inline;vertical-align:middle;margin-right:4px">
                <polyline points="23 4 23 10 17 10"/><path d="M20.49 15a9 9 0 1 1-2.12-9.36L23 10"/>
            </svg>
            获取模型
        `;
    }
}

function onManualModelsInput(input) {
    const dialog = input.closest('.dialog');
    const models = sortModelNames(input.value.split(',').map(s => s.trim()).filter(Boolean));
    setModelRows(dialog, models, null);
}

function getSelectedModels(dialog) {
    const checkboxes = dialog.querySelectorAll('#fetchedModelsList input[type="checkbox"]:checked');
    if (checkboxes.length > 0) {
        return Array.from(checkboxes).map(cb => cb.value);
    }
    return [];// 当所有模型都不勾选时，返回空数组（而不是所有模型）
    //const manualInput = dialog.querySelector('.providerModels');
    //return manualInput.value.split(',').map(s => s.trim()).filter(Boolean);
}

function getAllModels(dialog) {
    const checkboxes = dialog.querySelectorAll('#fetchedModelsList input[type="checkbox"]');
    if (checkboxes.length > 0) {
        return Array.from(checkboxes).map(cb => cb.value);
    }
    const manualInput = dialog.querySelector('.providerModels');
    return manualInput.value.split(',').map(s => s.trim()).filter(Boolean);
}

async function saveNewProvider(btn) {
    const dialog = btn.closest('.dialog');
    const type = dialog.querySelector('input[name="providerType"]:checked').value;
    const name = dialog.querySelector('.providerName').value.trim();
    const baseUrl = dialog.querySelector('.providerBaseUrl').value.trim();
    const apiKey = dialog.querySelector('.providerApiKey').value.trim();
    const allModels = getAllModels(dialog);
    const visibleModels = getSelectedModels(dialog);
    const description = dialog.querySelector('.providerDescription').value.trim();

    if (!name || !baseUrl || !apiKey) {
        showToast('请填写必填字段', 'error');
        return;
    }

    if (allModels.length === 0) {
        showToast('请至少配置一个模型', 'error');
        return;
    }

    const provider = { type, name, baseUrl, apiKey, models: allModels, visibleModels, description };

    try {
        const res = await fetch(`${API_BASE}/providers`, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(provider)
        });

        if (!res.ok) {
            const err = await res.json();
            throw new Error(err.error || '保存失败');
        }

        showToast('提供商添加成功');
        dialog.closest('.dialog-overlay').remove();
        loadConfig();
    } catch (err) {
        showToast('保存失败: ' + err.message, 'error');
    }
}

function editProvider(id) {
    const p = providers.find(x => x.id === id);
    if (!p) return;

    const allModels = sortModelNames(p.models || []);
    const visibleSet = new Set(p.visibleModels || []);

    const overlay = document.createElement('div');
    overlay.className = 'dialog-overlay';
    overlay.innerHTML = `
        <div class="dialog dialog-wide">
            <div class="dialog-header">
                <h3>编辑提供商</h3>
                <button class="dialog-close" onclick="this.closest('.dialog-overlay').remove()">✕</button>
            </div>
            <div class="dialog-body">
                <div class="form-group">
                    <label>类型</label>
                    <div class="radio-group">
                        <label class="radio-card">
                            <input type="radio" name="providerType" value="openai" ${p.type === 'openai' ? 'checked' : ''}>
                            <div class="radio-content">
                                <span class="radio-icon">🟢</span>
                                <span>OpenAI 兼容</span>
                            </div>
                        </label>
                        <label class="radio-card">
                            <input type="radio" name="providerType" value="anthropic" ${p.type === 'anthropic' ? 'checked' : ''}>
                            <div class="radio-content">
                                <span class="radio-icon">🟣</span>
                                <span>Anthropic</span>
                            </div>
                        </label>
                    </div>
                </div>
                <div class="form-row">
                    <div class="form-group">
                        <label>名称</label>
                        <input type="text" class="providerName" value="${escapeHtml(p.name)}">
                    </div>
                    <div class="form-group">
                        <label>基础 URL</label>
                        <input type="text" class="providerBaseUrl" value="${escapeHtml(p.baseUrl)}">
                    </div>
                </div>
                <div class="form-row">
                    <div class="form-group">
                        <label>API 密钥（留空则不修改）</label>
                        <div class="input-with-icon">
                            <input type="password" class="providerApiKey" value="${escapeHtml(p.apiKey)}" placeholder="留空保持不变">
                            <button type="button" class="btn-icon" onclick="toggleKeyVisibility(this)" title="显示/隐藏">
                                <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" style="width:16px;height:16px">
                                    <path d="M1 12s4-8 11-8 11 8 11 8-4 8-11 8-11-8-11-8z"/><circle cx="12" cy="12" r="3"/>
                                </svg>
                            </button>
                        </div>
                    </div>
                    <div class="form-group">
                        <label>&nbsp;</label>
                        <div style="display:flex; align-items:center; gap:8px; flex-wrap:wrap;">
                            <button class="btn btn-secondary" onclick="fetchModelsFromProvider(this)">
                                <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" style="width:14px;height:14px;display:inline;vertical-align:middle;margin-right:4px">
                                    <polyline points="23 4 23 10 17 10"/><path d="M20.49 15a9 9 0 1 1-2.12-9.36L23 10"/>
                                </svg>
                                获取模型
                            </button>
                            <input type="checkbox" id="freeonly">
                            <label for="freeonly" title="适用于 kilocode/openrouter 等">仅免费模型</label>
                            <button class="btn btn-secondary" onclick="fetchModelDetails(this)" title="通过 auto-copilot 查询类型、规模和备注">
                                <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" style="width:14px;height:14px;display:inline;vertical-align:middle;margin-right:4px">
                                    <circle cx="12" cy="12" r="10"/><line x1="12" y1="16" x2="12" y2="12"/><line x1="12" y1="8" x2="12.01" y2="8"/>
                                </svg>
                                查询详情
                            </button>
                        </div>
                    </div>
                </div>
                <div class="form-group">
                    <input type="text" class="providerModels" value="${allModels.join(', ')}" placeholder="手动输入模型，逗号分隔" oninput="onManualModelsInput(this)">
                    <label>模型可见性 <span class="model-count">(${allModels.filter(m => visibleSet.has(m)).length}/${allModels.length})</span></label>
                    <div id="fetchedModelsContainer" class="fetched-models-container" style="display:${allModels.length > 0 ? 'block' : 'none'}">
                        <p class="models-hint">勾选要在工作台显示的模型；点击“查询详情”可通过 auto-copilot 补全类型、规模和备注：</p>
                        <div class="fetched-models-list" id="fetchedModelsList">
                            ${allModels.length > 0 ? renderModelRows(allModels, visibleSet) : ''}
                        </div>
                    </div>
                </div>
                <div class="form-group">
                    <label>描述（可选）</label>
                    <textarea class="providerDescription">${escapeHtml(p.description || '')}</textarea>
                </div>
            </div>
            <div class="dialog-footer">
                <button class="btn btn-secondary" onclick="this.closest('.dialog-overlay').remove()">取消</button>
                <button class="btn btn-primary" onclick="updateProvider(this, '${p.id}')">更新</button>
            </div>
        </div>
    `;
    document.body.appendChild(overlay);
    bindModelSelection(overlay.querySelector('.dialog'));
}

async function updateProvider(btn, id) {
    const dialog = btn.closest('.dialog');
    const type = dialog.querySelector('input[name="providerType"]:checked').value;
    const name = dialog.querySelector('.providerName').value.trim();
    const baseUrl = dialog.querySelector('.providerBaseUrl').value.trim();
    const apiKey = dialog.querySelector('.providerApiKey').value.trim();
    const allModels = getAllModels(dialog);
    const visibleModels = getSelectedModels(dialog);
    const description = dialog.querySelector('.providerDescription').value.trim();

    if (!name || !baseUrl) {
        showToast('请填写必填字段', 'error');
        return;
    }

    const p = providers.find(x => x.id === id);
    const provider = {
        id, type, name, baseUrl,
        apiKey: apiKey || p.apiKey,
        models: allModels,
        visibleModels,
        description,
        createdAt: p.createdAt
    };

    try {
        const res = await fetch(`${API_BASE}/providers/${id}`, {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(provider)
        });

        if (!res.ok) {
            const err = await res.json();
            throw new Error(err.error || '更新失败');
        }

        const data = await res.json().catch(() => null);
        showToast(data?.removedFromPool > 0
            ? `更新成功，已从候选池移除 ${data.removedFromPool} 个不可用模型`
            : '更新成功');
        dialog.closest('.dialog-overlay').remove();
        loadConfig();
    } catch (err) {
        showToast('更新失败: ' + err.message, 'error');
    }
}

async function deleteProvider(id) {
    if (!confirm('确定要删除此提供商吗？')) return;

    try {
        const res = await fetch(`${API_BASE}/providers/${id}`, { method: 'DELETE' });
        const data = await res.json().catch(() => null);
        if (!res.ok) throw new Error(data?.error || '删除失败');

        showToast(data?.removedFromPool > 0
            ? `已删除，并从候选池移除 ${data.removedFromPool} 个模型`
            : '已删除');
        loadConfig();
    } catch (err) {
        showToast('删除失败: ' + err.message, 'error');
    }
}

// ===== AutoCopilot =====
function buildAutoCopilotOptions(type) {
    const entries = [];
    for (const p of providers.filter(p => p.type === type)) {
        const visibleSet = new Set(p.visibleModels || p.models || []);
        for (const m of p.models || []) {
            if (!visibleSet.has(m)) continue;
            entries.push({ qualified: `${p.name},${m}`, providerId: p.id });
        }
    }
    entries.sort((a, b) => a.qualified.localeCompare(b.qualified));

    let options = `<option value="">-- 选择${type === 'openai' ? ' OpenAI ' : ' Anthropic '}模型 --</option>`;
    for (const { qualified, providerId } of entries) {
        const selected = type === 'openai'
            ? (autocopilot.openAICurrentModel === qualified && autocopilot.openAICurrentProviderId === providerId)
            : (autocopilot.anthropicCurrentModel === qualified && autocopilot.anthropicCurrentProviderId === providerId);
        options += `<option value="${escapeHtml(qualified)}" data-provider="${providerId}" ${selected ? 'selected' : ''}>${escapeHtml(qualified)}</option>`;
    }

    return options;
}

function renderAutoCopilot() {
    const openAISelect = document.getElementById('autocopilotOpenAIModel');
    const anthropicSelect = document.getElementById('autocopilotAnthropicModel');

    if (openAISelect) {
        openAISelect.innerHTML = buildAutoCopilotOptions('openai');
    }
    if (anthropicSelect) {
        anthropicSelect.innerHTML = buildAutoCopilotOptions('anthropic');
    }
}

function updateAutoCopilotBindingSummary() {
    const bindingEl = document.getElementById('conn-binding');
    const dot = document.getElementById('binding-dot');
    const openAISummary = autocopilot?.openAICurrentModel || '未配置';
    const anthropicSummary = autocopilot?.anthropicCurrentModel || '未配置';
    const hasAnyBinding = !!(autocopilot?.openAICurrentModel || autocopilot?.anthropicCurrentModel);

    if (bindingEl) {
        //bindingEl.textContent = `OpenAI: ${openAISummary} | Anthropic: ${anthropicSummary}`;
        bindingEl.innerHTML = `<b>OpenAI:</b> ${openAISummary} <br/><b>Anthropic:</b> ${anthropicSummary}`;
    }
    if (dot) {
        dot.classList.toggle('active', hasAnyBinding);
    }
}

async function switchAutoCopilotModel(type) {
    const isOpenAI = type === 'openai';
    const select = document.getElementById(isOpenAI ? 'autocopilotOpenAIModel' : 'autocopilotAnthropicModel');
    const option = select?.options[select.selectedIndex];
    const model = select?.value || '';
    const providerId = option?.dataset.provider || '';

    if (!model) {
        showToast(`请选择一个${isOpenAI ? ' OpenAI ' : ' Anthropic '}模型`, 'error');
        return;
    }

    const payload = {
        openAICurrentModel: isOpenAI ? model : (autocopilot?.openAICurrentModel || ''),
        openAICurrentProviderId: isOpenAI ? providerId : (autocopilot?.openAICurrentProviderId || ''),
        anthropicCurrentModel: isOpenAI ? (autocopilot?.anthropicCurrentModel || '') : model,
        anthropicCurrentProviderId: isOpenAI ? (autocopilot?.anthropicCurrentProviderId || '') : providerId
    };

    try {
        const res = await fetch(`${API_BASE}/autocopilot`, {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(payload)
        });

        if (!res.ok) throw new Error('切换失败');

        autocopilot = payload;
        updateAutoCopilotBindingSummary();

        const msg = document.getElementById('autocopilotStatus');
        if (msg) {
            msg.textContent = `✓ 已切换${isOpenAI ? ' OpenAI ' : ' Anthropic '}绑定到 ${model}`;
            msg.className = 'status-msg success';
        }

        showToast(`已切换${isOpenAI ? ' OpenAI ' : ' Anthropic '}绑定到 ${model}`);
    } catch (err) {
        const msg = document.getElementById('autocopilotStatus');
        if (msg) {
            msg.textContent = '✗ 切换失败';
            msg.className = 'status-msg error';
        }
        showToast('切换失败', 'error');
    }
}

// ===== API Keys =====
function maskApiKey(key) {
    if (!key) return '';
    if (key.length <= 15) return key;
    return key.slice(0, 9) + '...' + key.slice(-6);
}

function renderApiKeys() {
    const list = document.getElementById('keysList');
    if (!list) return;

    if (apiKeys.length === 0) {
        list.innerHTML = '<p class="empty-text">尚未配置 API 密钥</p>';
        return;
    }

    list.innerHTML = apiKeys.map(k => `
        <div class="key-item">
            <div class="key-info">
                <div class="key-name">${escapeHtml(k.name)}</div>
                <div class="key-meta" style="font-family:var(--font-mono)">${escapeHtml(maskApiKey(k.key))}</div>
                <div class="key-meta">创建于 ${new Date(k.createdAt).toLocaleString('zh-CN')}</div>
            </div>
            <div style="display:flex;gap:8px;align-items:center">
                <button class="btn btn-secondary btn-sm" onclick="copyApiKey('${k.id}')" title="复制完整密钥">复制</button>
                <button class="btn btn-danger btn-sm" onclick="deleteApiKey('${k.id}')">删除</button>
            </div>
        </div>
    `).join('');
}

function generateApiKey() {
    const chars = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789';
    let result = 'sk-';
    for (let i = 0; i < 48; i++) {
        result += chars.charAt(Math.floor(Math.random() * chars.length));
    }
    return result;
}

function showAddKeyDialog() {
    const overlay = document.createElement('div');
    overlay.className = 'dialog-overlay';
    overlay.innerHTML = `
        <div class="dialog">
            <div class="dialog-header">
                <h3>添加 API 密钥</h3>
                <button class="dialog-close" onclick="this.closest('.dialog-overlay').remove()">✕</button>
            </div>
            <div class="dialog-body">
                <div class="form-group">
                    <label>名称</label>
                    <input type="text" class="keyName" placeholder="例如：生产环境密钥" autofocus>
                </div>
                <div class="form-group">
                    <label>密钥值 <span style="color:var(--text-tertiary);font-size:12px;font-weight:400">（已自动生成，可重新生成）</span></label>
                    <div style="display:flex;gap:8px;align-items:center">
                        <input type="text" class="keyValue" value="${generateApiKey()}" readonly
                            style="font-family:var(--font-mono);font-size:13px;background:var(--bg-base);color:var(--text-secondary);flex:1">
                        <button class="btn btn-secondary" onclick="regenerateKey(this)" title="重新生成" style="flex-shrink:0;padding:8px 12px">
                            <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" style="width:16px;height:16px">
                                <polyline points="23 4 23 10 17 10"/><path d="M20.49 15a9 9 0 1 1-2.12-9.36L23 10"/>
                            </svg>
                        </button>
                        <button class="btn btn-secondary" onclick="copyGeneratedKey(this)" title="复制密钥" aria-label="复制密钥" style="flex-shrink:0;padding:8px 12px">
                            <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" style="width:16px;height:16px">
                                <rect x="9" y="9" width="13" height="13" rx="2" ry="2"/><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1"/>
                            </svg>
                        </button>
                    </div>
                </div>
            </div>
            <div class="dialog-footer">
                <button class="btn btn-secondary" onclick="this.closest('.dialog-overlay').remove()">取消</button>
                <button class="btn btn-primary" onclick="saveApiKey(this)">保存</button>
            </div>
        </div>
    `;
    document.body.appendChild(overlay);
    overlay.querySelector('.keyName').focus();
}

function regenerateKey(btn) {
    const dialog = btn.closest('.dialog');
    const input = dialog.querySelector('.keyValue');
    if (input) input.value = generateApiKey();
}

async function copyTextToClipboard(text) {
    try {
        await navigator.clipboard.writeText(text);
        showToast('已复制到剪贴板');
    } catch {
        const textarea = document.createElement('textarea');
        textarea.value = text;
        textarea.style.position = 'fixed';
        textarea.style.opacity = '0';
        document.body.appendChild(textarea);
        textarea.select();
        document.execCommand('copy');
        textarea.remove();
        showToast('已复制到剪贴板');
    }
}

async function copyGeneratedKey(btn) {
    const dialog = btn.closest('.dialog');
    const input = dialog?.querySelector('.keyValue');
    if (input) await copyTextToClipboard(input.value);
}

async function copyApiKey(id) {
    const item = (apiKeys || []).find(k => k.id === id);
    if (!item || !item.key) {
        showToast('未找到密钥', 'error');
        return;
    }
    await copyTextToClipboard(item.key);
}

async function saveApiKey(btn) {
    const dialog = btn.closest('.dialog');
    const name = dialog.querySelector('.keyName').value.trim();
    const key = dialog.querySelector('.keyValue').value.trim();

    if (!name || !key) {
        showToast('请填写必填字段', 'error');
        return;
    }

    try {
        const res = await fetch(`${API_BASE}/keys`, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ name, key })
        });

        if (!res.ok) {
            const err = await res.json();
            throw new Error(err.error || '保存失败');
        }

        showToast('密钥添加成功');
        dialog.closest('.dialog-overlay').remove();
        loadConfig();
    } catch (err) {
        showToast('保存失败: ' + err.message, 'error');
    }
}

async function deleteApiKey(id) {
    if (!confirm('确定要删除此密钥吗？')) return;

    try {
        await fetch(`${API_BASE}/keys/${id}`, { method: 'DELETE' });
        showToast('已删除');
        loadConfig();
    } catch (err) {
        showToast('删除失败: ' + err.message, 'error');
    }
}

// ===== BYOK Form =====
function renderByokForm() {
    if (!byokEnv) return;

    const fields = {
        'byok-providerBaseUrl': byokEnv.providerBaseUrl || window.location.origin + '/v1',
        'byok-providerType': byokEnv.providerType || 'openai',
        'byok-providerApiKey': byokEnv.providerApiKey || '',
        'byok-providerBearerToken': byokEnv.providerBearerToken || '',
        'byok-providerWireApi': byokEnv.providerWireApi || 'completions',
        'byok-providerAzureApiVersion': byokEnv.providerAzureApiVersion || '',
        'byok-model': byokEnv.model || 'auto-copilot',
        'byok-providerModelId': byokEnv.providerModelId || '',
        'byok-providerWireModel': byokEnv.providerWireModel || '',
        'byok-providerMaxPromptTokens': byokEnv.providerMaxPromptTokens ?? '',
        'byok-providerMaxOutputTokens': byokEnv.providerMaxOutputTokens ?? ''
    };

    for (const [id, value] of Object.entries(fields)) {
        const el = document.getElementById(id);
        if (el) el.value = value;
    }
}

async function saveByokEnv() {
    const form = document.getElementById('byokForm');
    const formData = new FormData(form);

    const payload = {
        providerBaseUrl: formData.get('providerBaseUrl')?.trim() || '',
        providerType: formData.get('providerType')?.trim() || 'openai',
        providerApiKey: formData.get('providerApiKey')?.trim() || '',
        providerBearerToken: formData.get('providerBearerToken')?.trim() || '',
        providerWireApi: formData.get('providerWireApi')?.trim() || 'completions',
        providerAzureApiVersion: formData.get('providerAzureApiVersion')?.trim() || '',
        model: formData.get('model')?.trim() || 'auto-copilot',
        providerModelId: formData.get('providerModelId')?.trim() || formData.get('model')?.trim() || 'auto-copilot',
        providerWireModel: formData.get('providerWireModel')?.trim() || '',
        providerMaxPromptTokens: formData.get('providerMaxPromptTokens') ? parseInt(formData.get('providerMaxPromptTokens')) : null,
        providerMaxOutputTokens: formData.get('providerMaxOutputTokens') ? parseInt(formData.get('providerMaxOutputTokens')) : null
    };

    if (!payload.providerBaseUrl) {
        showToast('请填写 COPILOT_PROVIDER_BASE_URL', 'error');
        return;
    }

    try {
        const res = await fetch(`${API_BASE}/byok`, {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(payload)
        });

        if (!res.ok) throw new Error('保存失败');

        const status = document.getElementById('byokSaveStatus');
        if (status) {
            status.textContent = '✓ 配置已保存';
            status.className = 'status-msg success';
            setTimeout(() => { status.textContent = ''; }, 3000);
        }
        showToast('BYOK 配置已保存');
        loadConfig();
    } catch (err) {
        const status = document.getElementById('byokSaveStatus');
        if (status) {
            status.textContent = '✗ 保存失败';
            status.className = 'status-msg error';
        }
        showToast('保存失败: ' + err.message, 'error');
    }
}

// ===== Connection Info =====
function renderConnectionInfo() {
    const baseUrl = window.location.origin;
    const openaiUrl = `${baseUrl}/v1`;
    const anthropicUrl = `${baseUrl}/v1`;

    const openaiCode = document.getElementById('openaiUrl');
    const anthropicCode = document.getElementById('anthropicUrl');
    const proxyCode = document.getElementById('proxyModel');

    if (openaiCode) openaiCode.textContent = openaiUrl;
    if (anthropicCode) anthropicCode.textContent = anthropicUrl;
    if (proxyCode) proxyCode.textContent = 'auto-copilot';
}

// ===== Copy to Clipboard =====
async function copyToClipboard(elementId) {
    const el = document.getElementById(elementId);
    if (!el) return;

    const text = el.textContent || el.value;
    try {
        await navigator.clipboard.writeText(text);
        showToast('已复制到剪贴板');
    } catch {
        const textarea = document.createElement('textarea');
        textarea.value = text;
        document.body.appendChild(textarea);
        textarea.select();
        document.execCommand('copy');
        document.body.removeChild(textarea);
        showToast('已复制到剪贴板');
    }
}

// ===== Toast =====
function showToast(message, type = 'success') {
    let toast = document.querySelector('.toast');
    if (!toast) {
        toast = document.createElement('div');
        toast.className = 'toast';
        document.body.appendChild(toast);
    }

    toast.className = `toast ${type}`;
    toast.textContent = message;
    clearTimeout(toast._dismissTimer);
    toast.hidden = false;
    toast.style.animation = 'none';
    toast.offsetHeight;
    toast.style.animation = '';
    toast._dismissTimer = setTimeout(() => {
        toast.hidden = true;
    }, 4200);
}

// ===== Utility =====
function escapeHtml(str) {
    if (!str) return '';
    const div = document.createElement('div');
    div.textContent = str;
    return div.innerHTML;
}
