// Metrics dashboard
let currentPeriod = '24h';
let currentPage = 1;
let modelChart = null;
let latencyChart = null;
let hourlyReqChart = null;
let hourlyTokenChart = null;
let hourlyLatencyChart = null;
let hourlyTpsChart = null;

// Tab switching - use nav-item like config.js
document.querySelectorAll('.nav-item').forEach(btn => {
    btn.addEventListener('click', () => {
        const tab = btn.dataset.tab;
        document.querySelectorAll('.nav-item').forEach(n => n.classList.remove('active'));
        document.querySelectorAll('.tab-content').forEach(c => c.classList.remove('active'));
        btn.classList.add('active');
        document.getElementById(tab).classList.add('active');

        if (tab === 'metrics') {
            loadMetrics();
        }

        if (tab === "logs") {
            loadLogs();
        }
    });
});

// Period selector
document.querySelectorAll('.period-btn').forEach(btn => {
    btn.addEventListener('click', () => {
        document.querySelectorAll('.period-btn').forEach(b => b.classList.remove('active'));
        btn.classList.add('active');
        currentPeriod = btn.dataset.period;
        loadMetrics();
    });
});

async function loadLogs() {
    await Promise.all([
        loadModelFilter(),
        loadRequestLog()
    ]);
}

async function loadMetrics() {
    await Promise.all([
        loadSummary(),
        loadCharts(),
        loadHourlyCharts(),
        // loadModelFilter(),
        // loadRequestLog()
    ]);
}

async function loadSummary() {
    try {
        const response = await fetch(`/api/metrics/summary?period=${currentPeriod}`);
        const data = await response.json();

        const totalEl = document.getElementById('m-total-requests');
        const successEl = document.getElementById('m-success-rate');
        const promptEl = document.getElementById('m-prompt-tokens');
        const completionEl = document.getElementById('m-completion-tokens');
        const cachedEl = document.getElementById('m-cached-tokens');
        const costEl = document.getElementById('m-est-cost');
        const latencyEl = document.getElementById('m-avg-latency');
        const cacheEl = document.getElementById('m-cache-rate');

        if (totalEl) totalEl.textContent = formatNumber(data.totalRequests);
        if (successEl) successEl.textContent = data.successRate + '%';
        if (promptEl) promptEl.textContent = formatNumber(data.tokenUsage.promptTokens);
        if (completionEl) completionEl.textContent = formatNumber(data.tokenUsage.completionTokens);
        if (cachedEl) cachedEl.textContent = formatNumber(data.tokenUsage.cachedTokens);
        if (costEl) costEl.textContent = '$' + data.tokenUsage.estimatedCost.toFixed(4);
        if (latencyEl) latencyEl.textContent = data.performance.avgLatencyMs + 'ms';
        if (cacheEl) cacheEl.textContent = data.performance.cacheHitRate + '%';
    } catch (err) {
        console.error('Failed to load summary:', err);
    }
}

// Vibrant color palette for dark backgrounds
const CHART_COLORS = [
    '#60a5fa', // blue-400
    '#f472b6', // pink-400
    '#34d399', // emerald-400
    '#fbbf24', // amber-400
    '#a78bfa', // violet-400
    '#fb7185', // rose-400
    '#22d3ee', // cyan-400
    '#a3e635', // lime-400
    '#f87171', // red-400
    '#2dd4bf', // teal-400
];

const CHART_FILLS = CHART_COLORS.map(c => c + '25');

async function loadCharts() {
    try {
        const response = await fetch(`/api/metrics/summary?period=${currentPeriod}`);
        const data = await response.json();

        // Model usage pie chart
        const modelCtx = document.getElementById('model-chart');
        if (modelCtx) {
            if (modelChart) modelChart.destroy();

            const labels = data.modelBreakdown.map(m => m.model);
            const values = data.modelBreakdown.map(m => m.requests);

            if (labels.length === 0) {
                modelChart = new Chart(modelCtx, {
                    type: 'doughnut',
                    data: { labels: ['暂无数据'], datasets: [{ data: [1], backgroundColor: ['#3a3a3a'] }] },
                    options: { responsive: true, maintainAspectRatio: false, plugins: { legend: { display: false } } }
                });
            } else {
                modelChart = new Chart(modelCtx, {
                    type: 'doughnut',
                    data: {
                        labels: labels,
                        datasets: [{
                            data: values,
                            backgroundColor: CHART_COLORS,
                            borderWidth: 0
                        }]
                    },
                    options: {
                        responsive: true,
                        maintainAspectRatio: false,
                        cutout: '55%',
                        plugins: {
                            legend: { position: 'bottom', labels: { usePointStyle: true, padding: 16, color: '#c0c0c0' } }
                        }
                    }
                });
            }
        }

        // Latency bar chart
        const latencyCtx = document.getElementById('latency-chart');
        if (latencyCtx) {
            if (latencyChart) latencyChart.destroy();

            const labels = data.modelBreakdown.map(m => m.model);

            if (labels.length === 0) {
                latencyChart = new Chart(latencyCtx, {
                    type: 'bar',
                    data: { labels: ['暂无数据'], datasets: [{ data: [0], backgroundColor: '#3a3a3a' }] },
                    options: { responsive: true, maintainAspectRatio: false, plugins: { legend: { display: false } } }
                });
            } else {
                latencyChart = new Chart(latencyCtx, {
                    type: 'bar',
                    data: {
                        labels: labels,
                        datasets: [{
                            label: '平均延迟 (ms)',
                            data: data.modelBreakdown.map(m => m.avgLatencyMs),
                            backgroundColor: CHART_COLORS[0],
                            borderRadius: 6,
                            barThickness: 32
                        }]
                    },
                    options: {
                        responsive: true,
                        maintainAspectRatio: false,
                        scales: {
                            y: { beginAtZero: true, grid: { color: 'rgba(255,255,255,0.06)' }, ticks: { color: '#888' } },
                            x: { grid: { display: false }, ticks: { color: '#888' } }
                        },
                        plugins: { legend: { display: false } }
                    }
                });
            }
        }
    } catch (err) {
        console.error('Failed to load charts:', err);
    }
}

async function loadHourlyCharts() {
    try {
        const response = await fetch(`/api/metrics/hourly?period=${currentPeriod}`);
        const data = await response.json();

        const hours = buildHourlyLabels(data.hours.length);
        const series = data.series;

        const makeDataset = (propFn) => series.map((s, i) => ({
            label: s.provider ? `${s.provider} / ${s.model}` : s.model,
            data: propFn(s),
            borderColor: CHART_COLORS[i % CHART_COLORS.length],
            backgroundColor: CHART_FILLS[i % CHART_FILLS.length],
            fill: true,
            tension: 0.4,
            pointRadius: 4,
            pointHoverRadius: 7,
            pointBackgroundColor: CHART_COLORS[i % CHART_COLORS.length],
            pointBorderColor: '#1e1e1e',
            pointBorderWidth: 2,
            borderWidth: 2.5
        }));

        const commonOptions = {
            responsive: true,
            maintainAspectRatio: false,
            interaction: { mode: 'index', intersect: false },
            scales: {
                x: {
                    grid: { color: 'rgba(255,255,255,0.04)' },
                    ticks: { color: '#888', maxRotation: 0, autoSkip: true, maxTicksLimit: 12 }
                },
                y: {
                    beginAtZero: true,
                    grid: { color: 'rgba(255,255,255,0.06)' },
                    ticks: { color: '#888' }
                }
            },
            plugins: {
                legend: {
                    position: 'top',
                    labels: { usePointStyle: true, boxWidth: 10, padding: 14, color: '#c0c0c0' }
                },
                tooltip: {
                    backgroundColor: 'rgba(30,30,30,0.95)',
                    titleColor: '#fff',
                    bodyColor: '#ccc',
                    padding: 12,
                    cornerRadius: 8,
                    borderColor: 'rgba(255,255,255,0.1)',
                    borderWidth: 1
                }
            }
        };

        const emptyDataset = [{ data: [0], borderColor: '#3a3a3a', backgroundColor: 'transparent' }];

        // Hourly requests
        const reqCtx = document.getElementById('hourly-requests-chart');
        if (reqCtx) {
            if (hourlyReqChart) hourlyReqChart.destroy();
            hourlyReqChart = new Chart(reqCtx, {
                type: 'line',
                data: series.length === 0 ? { labels: ['暂无数据'], datasets: emptyDataset } : { labels: hours, datasets: makeDataset(s => s.requests) },
                options: commonOptions
            });
        }

        // Hourly tokens
        const tokenCtx = document.getElementById('hourly-tokens-chart');
        if (tokenCtx) {
            if (hourlyTokenChart) hourlyTokenChart.destroy();
            hourlyTokenChart = new Chart(tokenCtx, {
                type: 'line',
                data: series.length === 0 ? { labels: ['暂无数据'], datasets: emptyDataset } : { labels: hours, datasets: makeDataset(s => s.tokens) },
                options: commonOptions
            });
        }

        // Hourly latency
        const latCtx = document.getElementById('hourly-latency-chart');
        if (latCtx) {
            if (hourlyLatencyChart) hourlyLatencyChart.destroy();
            hourlyLatencyChart = new Chart(latCtx, {
                type: 'line',
                data: series.length === 0 ? { labels: ['暂无数据'], datasets: emptyDataset } : { labels: hours, datasets: makeDataset(s => s.latency) },
                options: commonOptions
            });
        }

        // Hourly TPS
        const tpsCtx = document.getElementById('hourly-tps-chart');
        if (tpsCtx) {
            if (hourlyTpsChart) hourlyTpsChart.destroy();
            hourlyTpsChart = new Chart(tpsCtx, {
                type: 'line',
                data: series.length === 0 ? { labels: ['暂无数据'], datasets: emptyDataset } : { labels: hours, datasets: makeDataset(s => s.tps) },
                options: commonOptions
            });
        }
    } catch (err) {
        console.error('Failed to load hourly charts:', err);
    }
}

async function loadModelFilter() {
    try {
        const response = await fetch('/api/metrics/models');
        const models = await response.json();
        const select = document.getElementById('log-filter');
        if (!select) return;

        const currentVal = select.value;
        select.innerHTML = '<option value="">全部模型</option>';
        models.forEach(m => {
            const opt = document.createElement('option');
            opt.value = m;
            opt.textContent = m;
            select.appendChild(opt);
        });
        select.value = currentVal;
    } catch (err) {
        console.error('Failed to load model filter:', err);
    }
}

async function loadRequestLog(page = 1) {
    currentPage = page;
    const model = document.getElementById('log-filter')?.value?.trim() || '';

    try {
        const url = `/api/metrics/requests?page=${page}&pageSize=20${model ? '&model=' + encodeURIComponent(model) : ''}`;
        const response = await fetch(url);
        const data = await response.json();

        const tbody = document.getElementById('logBody');
        if (!tbody) return;

        if (data.data.length === 0) {
            tbody.innerHTML = '<tr><td colspan="11" class="empty-cell">暂无数据</td></tr>';
        } else {
                tbody.innerHTML = data.data.map(r => `
                <tr>
                    <td>${formatLocalDateTime(r.timestamp)}</td>
                    <td>${escapeHtml(r.requestedModel)}</td>
                    <td>${escapeHtml(r.actualModel)}</td>
                    <td>${escapeHtml(r.provider)}</td>
                    <td>${formatNumber(r.promptTokens)}</td>
                    <td>${formatNumber(r.completionTokens)}</td>
                    <td>${formatNumber(r.cachedTokens || 0)}</td>
                    <td>${r.latencyMs}ms</td>
                    <td>${r.tokensPerSecond}</td>
                    <!--<td>$${r.estimatedCost?.toFixed(4) || '0'}</td>-->
                    <td class="log-status-cell">
                        <span class="status-badge ${r.isSuccess ? 'success' : 'error'}">${r.isSuccess ? '✓' : '✗'}</span>
                        ${page === 1 && r.hasCachedBody && r.requestId ? `
                            <button type="button" class="log-detail-btn" title="查看请求/响应详情" onclick="showRequestDetail('${escapeHtml(r.requestId)}')">
                                <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
                                    <path d="M1 12s4-8 11-8 11 8 11 8-4 8-11 8-11-8-11-8z"/><circle cx="12" cy="12" r="3"/>
                                </svg>
                            </button>` : ''}
                    </td>
                </tr>
            `).join('');
        }

        renderPagination(data.pagination);
    } catch (err) {
        console.error('Failed to load request log:', err);
    }
}

function renderPagination(pagination) {
    const container = document.getElementById('logPagination');
    if (!container) return;

    if (!pagination || pagination.totalPages <= 1) {
        container.innerHTML = '';
        return;
    }

    let html = '';
    html += `<button onclick="loadRequestLog(${currentPage - 1})" ${currentPage === 1 ? 'disabled' : ''}>← 上一页</button>`;

    for (let i = 1; i <= pagination.totalPages; i++) {
        if (i === 1 || i === pagination.totalPages || Math.abs(i - currentPage) <= 2) {
            html += `<button onclick="loadRequestLog(${i})" class="${i === currentPage ? 'active' : ''}">${i}</button>`;
        } else if (Math.abs(i - currentPage) === 3) {
            html += '<span>...</span>';
        }
    }

    html += `<button onclick="loadRequestLog(${currentPage + 1})" ${currentPage === pagination.totalPages ? 'disabled' : ''}>下一页 →</button>`;
    container.innerHTML = html;
}

function refreshMetrics() {
    loadMetrics();
}

async function exportCsv() {
    try {
        const response = await fetch(`/api/metrics/export`);
        const blob = await response.blob();
        const url = URL.createObjectURL(blob);
        const a = document.createElement('a');
        a.href = url;
        a.download = `metrics-export-${new Date().toISOString().slice(0,10)}.csv`;
        a.click();
        URL.revokeObjectURL(url);
    } catch (err) {
        console.error('Failed to export CSV:', err);
    }
}

function formatNumber(num) {
    if (num >= 1000000) return (num / 1000000).toFixed(1) + 'M';
    if (num >= 1000) return (num / 1000).toFixed(1) + 'K';
    return num?.toString() || '0';
}

function buildHourlyLabels(count) {
    const labels = [];
    const now = new Date();
    const currentHour = new Date(Date.UTC(
        now.getUTCFullYear(),
        now.getUTCMonth(),
        now.getUTCDate(),
        now.getUTCHours(),
        0, 0
    ));
    const start = new Date(currentHour);
    start.setUTCHours(start.getUTCHours() - Math.max(0, count - 1));

    for (let i = 0; i < count; i++) {
        const utcHour = new Date(start);
        utcHour.setUTCHours(start.getUTCHours() + i);
        labels.push(formatLocalHour(utcHour));
    }

    return labels;
}

function formatLocalHour(date) {
    return new Intl.DateTimeFormat('zh-CN', {
        timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
        hour: '2-digit',
        minute: '2-digit',
        hour12: false
    }).format(date).replace(/^24:/, '00:');
}

function formatLocalDateTime(value) {
    const date = parseUtcDate(value);
    if (!date) return escapeHtml(String(value));

    return new Intl.DateTimeFormat('zh-CN', {
        timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
        year: 'numeric',
        month: '2-digit',
        day: '2-digit',
        hour: '2-digit',
        minute: '2-digit',
        second: '2-digit',
        hour12: false
    }).format(date).replace(/^24:/, '00:');
}

function parseUtcDate(value) {
    if (!value) return null;

    if (value instanceof Date) {
        return Number.isNaN(value.getTime()) ? null : value;
    }

    const text = String(value).trim();
    if (!text) return null;

    const normalized = /z$/i.test(text) || /[+-]\d{2}:?\d{2}$/.test(text)
        ? text
        : text.replace(' ', 'T') + 'Z';

    const date = new Date(normalized);
    return Number.isNaN(date.getTime()) ? null : date;
}

function escapeHtml(text) {
    const div = document.createElement('div');
    div.textContent = text;
    return div.innerHTML;
}

const LOG_DETAIL_PRETTY_LIMIT = 300 * 1024;
let logDetailState = null;

async function showRequestDetail(id) {
    if (!id) return;

    try {
        const response = await fetch(`/api/metrics/requests/${encodeURIComponent(id)}/body`);
        const data = await response.json().catch(() => null);
        if (!response.ok) {
            throw new Error(data?.error || `读取请求详情失败 (HTTP ${response.status})`);
        }
        openLogDetailDialog(data);
    } catch (err) {
        showToast(err.message || '读取请求详情失败', 'error');
    }
}

function openLogDetailDialog(data) {
    const existing = document.querySelector('.log-detail-overlay');
    if (existing) existing.remove();

    logDetailState = {
        data,
        tab: 'request',
        pretty: true,
        overlay: null,
        currentText: ''
    };

    const overlay = document.createElement('div');
    overlay.className = 'dialog-overlay log-detail-overlay';
    overlay.innerHTML = `
        <div class="dialog dialog-log">
            <div class="dialog-header">
                <h3>请求 / 响应详情</h3>
                <button class="dialog-close" onclick="closeLogDetail()">✕</button>
            </div>
            <div class="dialog-body log-detail-body">
                <div class="log-detail-meta" id="logDetailMeta"></div>
                <div class="log-detail-toolbar">
                    <div class="log-detail-tabs">
                        <button type="button" class="log-detail-tab" data-tab="request" onclick="switchLogDetailTab('request')">请求</button>
                        <button type="button" class="log-detail-tab" data-tab="response" onclick="switchLogDetailTab('response')">响应</button>
                    </div>
                    <div class="log-detail-actions">
                        <button type="button" class="btn btn-secondary btn-sm" id="logDetailFormatBtn" onclick="toggleLogDetailFormat()"></button>
                        <button type="button" class="btn btn-secondary btn-sm" onclick="copyLogDetail()">复制</button>
                    </div>
                </div>
                <div class="log-detail-note" id="logDetailNote" hidden></div>
                <div class="log-detail-warning" id="logDetailWarning" hidden></div>
                <pre class="log-detail-content" id="logDetailContent"></pre>
            </div>
        </div>
    `;

    overlay.addEventListener('click', (e) => {
        if (e.target === overlay) closeLogDetail();
    });

    document.body.appendChild(overlay);
    logDetailState.overlay = overlay;

    const metaEl = overlay.querySelector('#logDetailMeta');
    const metaParts = [];
    if (data.timestamp) {
        metaParts.push(`<span>时间：${escapeHtml(formatLocalDateTime(data.timestamp))}</span>`);
    }
    metaParts.push(`<span>状态：${escapeHtml(String(data.statusCode ?? ''))} ${data.isSuccess ? '✓' : '✗'}</span>`);
    metaParts.push(`<span>类型：${data.isStreaming ? '流式' : '非流式'}</span>`);
    metaEl.innerHTML = metaParts.join('');

    renderLogDetail();
}

function closeLogDetail() {
    if (logDetailState?.overlay) {
        logDetailState.overlay.remove();
    }
    logDetailState = null;
}

function switchLogDetailTab(tab) {
    if (!logDetailState) return;
    logDetailState.tab = tab;
    renderLogDetail();
}

function toggleLogDetailFormat() {
    if (!logDetailState) return;
    logDetailState.pretty = !logDetailState.pretty;
    renderLogDetail();
}

function renderLogDetail() {
    if (!logDetailState?.overlay) return;

    const { data, tab, pretty, overlay } = logDetailState;

    overlay.querySelectorAll('.log-detail-tab').forEach(btn => {
        btn.classList.toggle('active', btn.dataset.tab === tab);
    });

    const isRequest = tab === 'request';
    const raw = isRequest ? (data.request || '') : (data.response || '');
    const truncated = isRequest ? !!data.requestTruncated : !!data.responseTruncated;
    const isSseResponse = !isRequest && (!!data.isStreaming || looksLikeSse(raw));

    const warningEl = overlay.querySelector('#logDetailWarning');
    warningEl.hidden = !truncated;
    warningEl.textContent = truncated ? '内容超过 1MB，仅保留并显示前 1MB。' : '';

    const formatted = formatLogBody(raw, {
        pretty,
        isStreaming: !isRequest && !!data.isStreaming
    });

    overlay.querySelector('#logDetailContent').textContent = formatted.text;
    logDetailState.currentText = formatted.text;

    const noteEl = overlay.querySelector('#logDetailNote');
    if (isSseResponse && pretty) {
        noteEl.hidden = false;
        noteEl.textContent = formatted.synthesized
            ? '已将 SSE 事件流合并为最终响应内容；“查看原始 SSE”可查看逐条原始事件。'
            : '未能从 SSE 中识别可合并的文本，当前显示原始事件流。';
    } else if (isSseResponse && !pretty) {
        noteEl.hidden = false;
        noteEl.textContent = '当前显示原始 SSE 事件流。';
    } else {
        noteEl.hidden = true;
        noteEl.textContent = '';
    }

    const formatBtn = overlay.querySelector('#logDetailFormatBtn');
    if (isSseResponse) {
        formatBtn.textContent = pretty ? '查看原始 SSE' : '显示合成内容';
        formatBtn.title = pretty ? '显示逐条原始 SSE 事件' : '把 SSE 片段合并为最终响应内容';
    } else {
        formatBtn.textContent = pretty ? '查看原始' : '格式化显示';
        formatBtn.title = pretty ? '显示未经格式化的原始内容' : '尝试美化 JSON';
    }
}

function formatLogBody(raw, options) {
    const text = raw == null ? '' : String(raw);
    if (!text.trim()) return { text: '', synthesized: false };
    if (!options.pretty) return { text, synthesized: false };

    if (options.isStreaming || looksLikeSse(text)) {
        const synthesized = synthesizeSseResponse(text);
        if (synthesized) {
            return {
                text: formatSynthesizedResponse(synthesized),
                synthesized: true
            };
        }
    }

    if (text.length > LOG_DETAIL_PRETTY_LIMIT) {
        return { text: sanitizeLogDisplay(text), synthesized: false };
    }

    try {
        const parsed = JSON.parse(text);
        return {
            text: sanitizeLogDisplay(JSON.stringify(parsed, null, 2)),
            synthesized: false
        };
    } catch {
        return { text: sanitizeLogDisplay(text), synthesized: false };
    }
}

function looksLikeSse(text) {
    return /^\s*data:/m.test(text);
}

/// 把 SSE 事件流合并成最终响应：支持 OpenAI chat.completions、Anthropic messages、
/// OpenAI responses 三种流式格式，并聚合 content / reasoning / tool_calls / usage。
function synthesizeSseResponse(raw) {
    const events = [];
    for (const line of raw.split(/\r?\n/)) {
        const trimmed = line.trim();
        if (!trimmed.startsWith('data:')) continue;

        const payload = trimmed.slice(5).trim();
        if (!payload || payload === '[DONE]') continue;

        try {
            events.push(JSON.parse(payload));
        } catch {
            // 单个事件不是完整 JSON，忽略；原始内容仍可在原始视图里看到
        }
    }

    if (events.length === 0) return null;

    const result = {
        id: '',
        model: '',
        content: '',
        reasoning: '',
        toolCalls: [],
        finishReason: '',
        usage: null,
        error: null
    };

    const toolMap = new Map();
    const getTool = (key) => {
        if (!toolMap.has(key)) {
            toolMap.set(key, { id: '', type: 'function', name: '', arguments: '' });
        }
        return toolMap.get(key);
    };
    const mergeUsage = (usage) => {
        if (!usage || typeof usage !== 'object') return;
        result.usage = { ...(result.usage || {}), ...usage };
    };

    for (const ev of events) {
        if (!ev || typeof ev !== 'object') continue;

        if (ev.error) {
            result.error = ev.error;
            continue;
        }

        // OpenAI /v1/chat/completions 流式 chunk
        if (Array.isArray(ev.choices)) {
            if (ev.id) result.id = ev.id;
            if (ev.model) result.model = ev.model;
            if (ev.usage) mergeUsage(ev.usage);

            for (const choice of ev.choices) {
                if ((choice.index ?? 0) !== 0) continue;
                if (choice.finish_reason) result.finishReason = choice.finish_reason;

                const delta = choice.delta || choice.message;
                if (!delta) continue;
                appendOpenAiDelta(delta, result, getTool);
            }
            continue;
        }

        if (typeof ev.type !== 'string') continue;

        // Anthropic Messages 流式事件
        if (ev.type === 'message_start' && ev.message) {
            result.id = ev.message.id || result.id;
            result.model = ev.message.model || result.model;
            mergeUsage(ev.message.usage);
        } else if (ev.type === 'content_block_start' && ev.content_block) {
            const block = ev.content_block;
            if (block.type === 'text' && typeof block.text === 'string') {
                result.content += block.text;
            } else if (block.type === 'thinking' && typeof block.thinking === 'string') {
                result.reasoning += block.thinking;
            } else if (block.type === 'tool_use') {
                const tool = getTool(`anthropic:${ev.index ?? 0}`);
                tool.id = block.id || '';
                tool.name = block.name || '';
                if (block.input && typeof block.input === 'object' && Object.keys(block.input).length > 0) {
                    tool.arguments = JSON.stringify(block.input);
                }
            }
        } else if (ev.type === 'content_block_delta' && ev.delta) {
            const delta = ev.delta;
            if (delta.type === 'text_delta' && typeof delta.text === 'string') {
                result.content += delta.text;
            } else if (delta.type === 'thinking_delta' && typeof delta.thinking === 'string') {
                result.reasoning += delta.thinking;
            } else if (delta.type === 'input_json_delta' && typeof delta.partial_json === 'string') {
                getTool(`anthropic:${ev.index ?? 0}`).arguments += delta.partial_json;
            }
        } else if (ev.type === 'message_delta') {
            if (ev.delta?.stop_reason) result.finishReason = ev.delta.stop_reason;
            mergeUsage(ev.usage);
        } else if (ev.type === 'error') {
            result.error = ev.error || ev.message || 'stream error';
        }
        // OpenAI /v1/responses 流式事件
        else if (ev.type === 'response.created' || ev.type === 'response.in_progress') {
            if (ev.response) {
                result.id = ev.response.id || result.id;
                result.model = ev.response.model || result.model;
            }
        } else if (ev.type === 'response.output_text.delta') {
            if (typeof ev.delta === 'string') result.content += ev.delta;
        } else if (ev.type === 'response.reasoning_summary_text.delta' || ev.type === 'response.reasoning_text.delta') {
            if (typeof ev.delta === 'string') result.reasoning += ev.delta;
        } else if (ev.type === 'response.output_item.added' && ev.item) {
            const item = ev.item;
            if (item.type === 'function_call') {
                const tool = getTool(`resp:${item.id || ev.output_index || 0}`);
                tool.id = item.call_id || item.id || '';
                tool.name = item.name || '';
                if (typeof item.arguments === 'string') tool.arguments = item.arguments;
            }
        } else if (ev.type === 'response.function_call_arguments.delta') {
            if (typeof ev.delta === 'string') {
                const key = `resp:${ev.item_id || ev.call_id || ev.output_index || 0}`;
                getTool(key).arguments += ev.delta;
            }
        } else if (ev.type === 'response.output_item.done' && ev.item?.type === 'function_call') {
            const item = ev.item;
            const tool = getTool(`resp:${item.id || item.call_id || ev.output_index || 0}`);
            tool.id = item.call_id || item.id || tool.id;
            tool.name = item.name || tool.name;
            if (typeof item.arguments === 'string' && item.arguments) tool.arguments = item.arguments;
        } else if (ev.type === 'response.completed' && ev.response) {
            result.id = ev.response.id || result.id;
            result.model = ev.response.model || result.model;
            mergeUsage(ev.response.usage);
            if (ev.response.status === 'failed' && ev.response.error) result.error = ev.response.error;
        } else if (ev.type === 'response.failed' && ev.response) {
            result.error = ev.response.error || 'response failed';
        }
    }

    result.toolCalls = Array.from(toolMap.values())
        .filter(t => t.name || t.arguments || t.id);

    if (!result.content && !result.reasoning && result.toolCalls.length === 0 && !result.error) {
        return null;
    }

    return result;
}

function appendOpenAiDelta(delta, result, getTool) {
    if (typeof delta.content === 'string') {
        result.content += delta.content;
    } else if (Array.isArray(delta.content)) {
        for (const part of delta.content) {
            if (part?.type === 'text' && typeof part.text === 'string') result.content += part.text;
        }
    }

    const reasoning = typeof delta.reasoning_content === 'string'
        ? delta.reasoning_content
        : typeof delta.reasoning === 'string'
            ? delta.reasoning
            : typeof delta.thinking === 'string' ? delta.thinking : '';
    if (reasoning) result.reasoning += reasoning;

    if (Array.isArray(delta.tool_calls)) {
        for (const tc of delta.tool_calls) {
            const tool = getTool(`openai:${tc.index ?? 0}`);
            if (tc.id) tool.id = tc.id;
            if (tc.type) tool.type = tc.type;
            if (tc.function?.name) tool.name += tc.function.name;
            if (typeof tc.function?.arguments === 'string') tool.arguments += tc.function.arguments;
        }
    }
}

function formatSynthesizedResponse(synth) {
    const lines = [];
    if (synth.id) lines.push(`id: ${synth.id}`);
    if (synth.model) lines.push(`model: ${synth.model}`);
    if (synth.finishReason) lines.push(`finish_reason: ${synth.finishReason}`);

    if (synth.error) {
        lines.push('', '--- 错误 ---');
        lines.push(typeof synth.error === 'string' ? synth.error : JSON.stringify(synth.error, null, 2));
    }
    if (synth.reasoning) {
        lines.push('', '--- 思考内容 ---', synth.reasoning);
    }
    if (synth.content) {
        lines.push('', '--- 回复内容 ---', synth.content);
    }
    if (synth.toolCalls.length > 0) {
        lines.push('', `--- 工具调用 (${synth.toolCalls.length}) ---`);
        synth.toolCalls.forEach((tc, index) => {
            lines.push(`${index + 1}. ${tc.name || '(未命名)'}${tc.id ? ` [${tc.id}]` : ''}`);
            if (tc.arguments) {
                try {
                    lines.push(JSON.stringify(JSON.parse(tc.arguments), null, 2));
                } catch {
                    lines.push(tc.arguments);
                }
            }
        });
    }
    if (synth.usage) {
        lines.push('', '--- Usage ---', JSON.stringify(synth.usage, null, 2));
    }

    return sanitizeLogDisplay(lines.join('\n').trim());
}

function sanitizeLogDisplay(text) {
    return String(text).replace(
        /(data:[^;,\s"']+;base64,)[A-Za-z0-9+/=]{200,}/g,
        '$1<base64 内容已省略>'
    );
}

async function copyLogDetail() {
    const text = logDetailState?.currentText ?? '';
    if (!text) {
        showToast('没有可复制的内容', 'warning');
        return;
    }

    try {
        await navigator.clipboard.writeText(text);
        showToast('已复制到剪贴板');
    } catch {
        const textarea = document.createElement('textarea');
        textarea.value = text;
        document.body.appendChild(textarea);
        textarea.select();
        document.execCommand('copy');
        textarea.remove();
        showToast('已复制到剪贴板');
    }
}

// Add status badge styles dynamically
const style = document.createElement('style');
style.textContent = `
    .status-badge {
        display: inline-block;
        padding: 0.25rem 0.5rem;
        border-radius: 4px;
        font-weight: bold;
        font-size: 12px;
    }
    .status-badge.success {
        background: #d1fae5;
        color: #065f46;
    }
    .status-badge.error {
        background: #fee2e2;
        color: #991b1b;
    }
`;
document.head.appendChild(style);
