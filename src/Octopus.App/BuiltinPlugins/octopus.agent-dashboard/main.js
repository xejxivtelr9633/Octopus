// Built-in plugin: Multi-Agent Running Dashboard (#103).
// Surfaces live cross-session state (running, waiting approval, error, workflow phase, active tool,
// subagents/shells, elapsed duration, tokens/cost) in status bar, right panel, and full dashboard tab.

import { commands, config, env, panels, permissions, projects, sessions, statusBar, ui, views, workspace } from 'octopus';

const STATUS_ITEM_ID = 'octopus.agent-dashboard.summary';
const BOARD_VIEW_ID = 'octopus.agent-dashboard.board';
const PANEL_ID = 'octopus.agent-dashboard.panel';

const t = (zh, en) => ((env.language ?? '').startsWith('zh') ? zh : en);

let snapshot = [];
let loading = false;
let lastError = null;
let refreshInFlight = null;
let refreshQueued = false;
let barItem;
let elapsedTimer = null;

const openViews = new Set();

function invalidateAll() {
  for (const v of openViews) v();
}

function cfg() {
  return {
    showIdle: config.get('octopus.agent-dashboard.showIdleSessions') ?? true,
    showBarWhenIdle: config.get('octopus.agent-dashboard.showStatusBarWhenIdle') ?? false,
  };
}

function fmtTokens(n) {
  if (n == null || !Number.isFinite(n) || n <= 0) return '0';
  if (n >= 1_000_000) return `${(n / 1_000_000).toFixed(2)}M`;
  if (n >= 1_000) return `${(n / 1_000).toFixed(1)}K`;
  return String(Math.round(n));
}

function fmtCost(usd) {
  if (usd == null || !Number.isFinite(usd) || usd <= 0) return null;
  return usd >= 1 ? `$${usd.toFixed(2)}` : `$${usd.toFixed(3)}`;
}

function fmtDuration(ms) {
  if (ms == null || !Number.isFinite(ms) || ms <= 0) return '0s';
  const totalSec = Math.max(0, Math.floor(ms / 1000));
  const h = Math.floor(totalSec / 3600);
  const m = Math.floor((totalSec % 3600) / 60);
  const s = totalSec % 60;
  if (h > 0) return `${h}h${m}m`;
  if (m > 0) return `${m}m${s}s`;
  return `${s}s`;
}

function liveElapsedMs(s, nowMs) {
  const base = Number(s.durationMs) || 0;
  if (s.turnStartedAt && (s.state === 'working' || s.state === 'waiting' || s.isTurnActive)) {
    const delta = Math.max(0, nowMs - Number(s.turnStartedAt));
    return base + delta;
  }
  return base;
}

function stateBucket(s) {
  if (s.state === 'waiting' || s.pendingApproval) return 'waiting';
  if (s.state === 'error') return 'error';
  if (s.state === 'working' || s.state === 'connecting' || s.isTurnActive) return 'running';
  if (s.state === 'ready') return 'ready';
  return 'disconnected';
}

function attentionRank(s) {
  const b = stateBucket(s);
  if (b === 'waiting') return 0;
  if (b === 'error') return 1;
  if (b === 'running') return 2;
  if (b === 'ready') return 3;
  return 4;
}

function stateBadgeProps(s) {
  const b = stateBucket(s);
  if (b === 'waiting') return { text: t('等待审批', 'Waiting'), color: 'warning' };
  if (b === 'error') return { text: t('异常', 'Error'), color: 'danger' };
  if (b === 'running') return { text: s.state === 'connecting' ? t('连接中', 'Connecting') : t('运行中', 'Running'), color: 'accent' };
  if (b === 'ready') return { text: t('就绪', 'Ready'), color: 'success' };
  return { text: t('已断开', 'Disconnected'), color: 'default' };
}

function phaseText(phase, phaseLabel) {
  if (phaseLabel && typeof phaseLabel === 'string' && phaseLabel.trim().length > 0 && phase !== 'idle') {
    return phaseLabel;
  }
  switch (phase) {
    case 'research': return t('调研', 'Research');
    case 'plangate': return t('计划审批', 'Plan Gate');
    case 'executing': return t('执行中', 'Executing');
    case 'verifying': return t('验证中', 'Verifying');
    case 'completed': return t('已完成', 'Completed');
    default: return '';
  }
}

function computeSummary(list) {
  let running = 0;
  let waiting = 0;
  let errored = 0;
  let ready = 0;
  let totalTokens = 0;
  let totalCost = 0;
  let runningSubagents = 0;
  let runningShells = 0;
  for (const s of list) {
    const b = stateBucket(s);
    if (b === 'waiting') waiting++;
    else if (b === 'error') errored++;
    else if (b === 'running') running++;
    else ready++;
    totalTokens += Number(s.totalTokens) || 0;
    totalCost += Number(s.estimatedCostUsd) || 0;
    runningSubagents += Number(s.runningSubagentCount) || 0;
    runningShells += Number(s.runningBackgroundShellCount) || 0;
  }
  return {
    total: list.length,
    running,
    waiting,
    errored,
    ready,
    attention: waiting + errored,
    active: running + waiting + errored,
    totalTokens,
    totalCost,
    runningSubagents,
    runningShells,
  };
}

function syncElapsedTimer(summary) {
  const needTick = summary.running > 0 || summary.waiting > 0;
  if (needTick && elapsedTimer === null) {
    elapsedTimer = setInterval(() => {
      refreshStatusBar();
      invalidateAll();
    }, 1000);
  } else if (!needTick && elapsedTimer !== null) {
    clearInterval(elapsedTimer);
    elapsedTimer = null;
  }
}

function buildStatusTooltip(list, summary, nowMs) {
  if (list.length === 0) {
    return t('当前没有已打开的智能体会话，点击打开多 Agent 运行看板。', 'No open agent sessions. Click to open Multi-Agent Monitor.');
  }
  const lines = [
    t(
      `多 Agent 总览：${summary.running} 运行中 · ${summary.waiting} 待审批 · ${summary.errored} 异常 · ${summary.ready} 就绪`,
      `Multi-Agent Monitor: ${summary.running} running · ${summary.waiting} waiting · ${summary.errored} error · ${summary.ready} ready`
    ),
  ];
  const sorted = [...list].sort((a, b) => attentionRank(a) - attentionRank(b));
  for (const s of sorted.slice(0, 6)) {
    const badge = stateBadgeProps(s).text;
    const proj = s.projectName ? `${s.projectName} · ` : '';
    const extra = s.pendingApproval?.title
      ? ` — ${s.pendingApproval.title}`
      : s.activeTool
        ? ` — ${s.activeTool}`
        : s.phaseLabel
          ? ` — ${s.phaseLabel}`
          : '';
    const dur = fmtDuration(liveElapsedMs(s, nowMs));
    lines.push(`[${badge}] ${proj}${s.title || s.agentName} (${dur})${extra}`);
  }
  if (sorted.length > 6) {
    lines.push(t(`另有 ${sorted.length - 6} 个会话…`, `And ${sorted.length - 6} more…`));
  }
  return lines.join('\n');
}

function refreshStatusBar() {
  const summary = computeSummary(snapshot);
  syncElapsedTimer(summary);
  const nowMs = Date.now();

  if (summary.attention > 0) {
    panels.setBadge(PANEL_ID, String(summary.attention), {
      color: summary.errored > 0 && summary.waiting === 0 ? 'danger' : 'warning',
      tooltip: t(`${summary.attention} 个智能体需要关注`, `${summary.attention} agents need attention`),
    });
  } else if (summary.running > 0) {
    panels.setBadge(PANEL_ID, String(summary.running), {
      color: 'accent',
      tooltip: t(`${summary.running} 个智能体运行中`, `${summary.running} agents running`),
    });
  } else {
    panels.setBadge(PANEL_ID, null);
  }

  if (!barItem) return;
  const options = cfg();
  if (summary.active === 0 && !options.showBarWhenIdle) {
    barItem.update({ visible: false, text: '' });
    return;
  }

  const parts = [];
  if (summary.running > 0) parts.push(t(`${summary.running} 运行中`, `${summary.running} running`));
  if (summary.waiting > 0) parts.push(t(`${summary.waiting} 待审批`, `${summary.waiting} waiting`));
  if (summary.errored > 0) parts.push(t(`${summary.errored} 异常`, `${summary.errored} error`));
  if (parts.length === 0) {
    parts.push(
      summary.total > 0
        ? t(`${summary.total} 智能体就绪`, `${summary.total} agents ready`)
        : t('看板', 'Monitor')
    );
  }

  let level = 'default';
  if (summary.errored > 0) level = 'danger';
  else if (summary.waiting > 0) level = 'warning';
  else if (summary.running > 0) level = 'accent';

  barItem.update({
    visible: true,
    icon: 'lucide:activity',
    text: parts.join(' · '),
    level,
    tooltip: buildStatusTooltip(snapshot, summary, nowMs),
  });
}

async function refreshSessions() {
  if (refreshInFlight) {
    refreshQueued = true;
    return refreshInFlight;
  }
  loading = true;
  invalidateAll();
  refreshInFlight = (async () => {
    try {
      if (!permissions.has('agents.sessions.read')) {
        snapshot = [];
        lastError = t('缺少 agents.sessions.read 权限', 'Missing agents.sessions.read permission');
      } else {
        const list = await sessions.list();
        snapshot = Array.isArray(list) ? list : [];
        lastError = null;
      }
    } catch (e) {
      lastError = String(e?.message ?? e);
    } finally {
      loading = false;
      refreshInFlight = null;
      refreshStatusBar();
      invalidateAll();
      if (refreshQueued) {
        refreshQueued = false;
        void refreshSessions();
      }
    }
  })();
  return refreshInFlight;
}

async function jumpToSession(s) {
  try {
    await projects.activateItem(s.itemId);
  } catch (e) {
    ui.toast(String(e?.message ?? e), { kind: 'warning' });
  }
}

async function stopSession(s) {
  if (!permissions.has('agents.sessions.control')) {
    const granted = await permissions.request('agents.sessions.control', t('用于从总览看板中止运行中的智能体会话。', 'Stop a running agent session from the dashboard.'));
    if (!granted) return;
  }
  try {
    const ok = await sessions.cancel(s.itemId);
    if (!ok) ui.toast(t('当前会话没有可中止的运行轮次。', 'No active turn to cancel.'), { kind: 'info' });
    await refreshSessions();
  } catch (e) {
    ui.toast(String(e?.message ?? e), { kind: 'error' });
  }
}

async function sendPromptToSession(s) {
  if (!permissions.has('agents.sessions.control')) {
    const granted = await permissions.request('agents.sessions.control', t('用于从总览看板向智能体会话发送追问或指令。', 'Send a follow-up prompt to an agent session from the dashboard.'));
    if (!granted) return;
  }
  const text = await ui.prompt({
    title: t(`向「${s.title || s.agentName}」发送指令`, `Send prompt to ${s.title || s.agentName}`),
    placeholder: t('输入要派发给该智能体的消息…', 'Enter message to send to this session…'),
  });
  if (!text || !text.trim()) return;
  try {
    await sessions.sendPrompt(s.itemId, text.trim());
    ui.toast(t('已发送指令', 'Prompt sent'), { kind: 'success' });
    await refreshSessions();
  } catch (e) {
    ui.toast(String(e?.message ?? e), { kind: 'error' });
  }
}

function renderSessionCard(s, nowMs, { compact = false } = {}) {
  const badge = stateBadgeProps(s);
  const bucket = stateBucket(s);
  const phase = phaseText(s.phase, s.phaseLabel);
  const elapsed = fmtDuration(liveElapsedMs(s, nowMs));
  const cost = fmtCost(s.estimatedCostUsd);
  const canControl = permissions.has('agents.sessions.control');
  const isActiveTurn = bucket === 'running' || bucket === 'waiting';

  const headerBadges = [
    ui.badge(badge.text, { color: badge.color }),
  ];
  if (phase) {
    headerBadges.push(ui.badge(phase, { color: s.phase === 'plangate' ? 'warning' : 'default' }));
  }
  if (s.isActive) {
    headerBadges.push(ui.badge(t('当前标签', 'Active Tab'), { color: 'accent' }));
  }

  const metaParts = [];
  if (s.projectName) metaParts.push(s.projectName);
  if (s.branch) metaParts.push(s.branch);
  if (s.agentName) metaParts.push(s.agentName);
  if (s.modelId) metaParts.push(s.modelId);

  const children = [
    ui.row({ gap: 2, align: 'center', wrap: true }, [
      ui.text(s.title || s.agentName || s.itemId, { variant: 'body', grow: 1 }),
      ...headerBadges,
    ]),
  ];

  if (metaParts.length > 0) {
    children.push(ui.text(metaParts.join(' · '), { variant: 'caption', color: 'muted' }));
  }

  if (s.pendingApproval) {
    children.push(
      ui.alert({
        level: 'warning',
        title: s.pendingApproval.title || t('等待审批', 'Waiting for approval'),
        message: s.pendingApproval.detail || s.pendingApproval.warning || t('请在原会话标签页查看并确认权限或计划。', 'Open the session tab to review and approve.'),
      })
    );
  } else if (bucket === 'error' && s.statusDetail) {
    children.push(
      ui.alert({
        level: 'danger',
        title: t('会话错误', 'Session error'),
        message: s.statusDetail,
      })
    );
  }

  const runtimeFacts = [
    t(`耗时 ${elapsed}`, `Elapsed ${elapsed}`),
  ];
  if (s.activeTool) {
    runtimeFacts.push(t(`工具: ${s.activeTool}`, `Tool: ${s.activeTool}`));
  } else if (s.statusDetail && !s.pendingApproval && bucket !== 'error') {
    runtimeFacts.push(s.statusDetail);
  }
  if (s.workflowTotal > 0) {
    const wf = s.activeWorkflowTask
      ? `${s.workflowDone}/${s.workflowTotal} · ${s.activeWorkflowTask}`
      : `${s.workflowDone}/${s.workflowTotal}`;
    runtimeFacts.push(t(`步骤 ${wf}`, `Steps ${wf}`));
  }
  if (s.runningSubagentCount > 0 || s.subagentCount > 0) {
    runtimeFacts.push(
      s.runningSubagentCount > 0
        ? t(`子代理 ${s.runningSubagentCount}/${s.subagentCount} 运行中`, `Subagents ${s.runningSubagentCount}/${s.subagentCount} running`)
        : t(`子代理 ${s.subagentCount}`, `Subagents ${s.subagentCount}`)
    );
  }
  if (s.runningBackgroundShellCount > 0 || s.backgroundShellCount > 0) {
    runtimeFacts.push(
      s.runningBackgroundShellCount > 0
        ? t(`后台终端 ${s.runningBackgroundShellCount}/${s.backgroundShellCount}`, `Shells ${s.runningBackgroundShellCount}/${s.backgroundShellCount}`)
        : t(`后台终端 ${s.backgroundShellCount}`, `Shells ${s.backgroundShellCount}`)
    );
  }
  if (s.hasCollabTopology || s.collabTaskId) {
    runtimeFacts.push(t('协作任务链', 'Collab chain'));
  }

  children.push(ui.text(runtimeFacts.join(' · '), { variant: 'caption', color: 'default' }));

  const statParts = [];
  if (s.turnCount > 0) statParts.push(t(`${s.turnCount} 轮`, `${s.turnCount} turns`));
  if (s.totalTokens > 0) statParts.push(`${fmtTokens(s.totalTokens)} tok`);
  if (cost) statParts.push(cost);
  if (s.contextSize > 0) {
    const pct = Math.round((Number(s.contextUsed || 0) / Number(s.contextSize)) * 100);
    statParts.push(t(`上下文 ${pct}%`, `Ctx ${pct}%`));
  }
  if (s.toolCalls > 0) {
    statParts.push(
      s.failedToolCalls > 0
        ? t(`${s.toolCalls} 次工具 (${s.failedToolCalls} 失败)`, `${s.toolCalls} tools (${s.failedToolCalls} failed)`)
        : t(`${s.toolCalls} 次工具`, `${s.toolCalls} tools`)
    );
  }
  if (statParts.length > 0) {
    children.push(ui.text(statParts.join(' · '), { variant: 'caption', color: 'muted' }));
  }

  const actions = [
    ui.button({
      label: bucket === 'waiting' ? t('前往审批', 'Go Approve') : t('切换到会话', 'Open Tab'),
      icon: 'lucide:arrow-up-right',
      variant: bucket === 'waiting' ? 'primary' : 'secondary',
      size: 'sm',
      onClick: () => jumpToSession(s),
    }),
  ];
  if (!compact) {
    actions.push(
      ui.button({
        label: t('发送指令', 'Prompt'),
        icon: 'lucide:send',
        variant: 'ghost',
        size: 'sm',
        onClick: () => sendPromptToSession(s),
      })
    );
  }
  if (isActiveTurn && (canControl || permissions.has('agents.sessions.read'))) {
    actions.push(
      ui.button({
        label: t('停止', 'Stop'),
        icon: 'lucide:square',
        variant: 'ghost',
        size: 'sm',
        onClick: () => stopSession(s),
      })
    );
  }
  children.push(ui.row({ gap: 1.5, align: 'center', wrap: true }, actions));

  return ui.card({ key: s.itemId }, children);
}

function renderStatusBarPopover() {
  const tick = ui.state(0);
  const bump = () => tick.set(tick.get() + 1);
  openViews.add(bump);

  const summary = computeSummary(snapshot);
  const nowMs = Date.now();
  const sorted = [...snapshot].sort((a, b) => attentionRank(a) - attentionRank(b));

  const rows = [
    ui.row({ gap: 2, align: 'center' }, [
      ui.text(t('多 Agent 运行概览', 'Multi-Agent Overview'), { variant: 'heading', grow: 1 }),
      ui.button({
        label: t('打开完整看板', 'Open Board'),
        icon: 'lucide:maximize-2',
        variant: 'primary',
        size: 'sm',
        onClick: () => workspace.openView(BOARD_VIEW_ID),
      }),
    ]),
    ui.text(
      t(
        `${summary.running} 运行中 · ${summary.waiting} 待审批 · ${summary.errored} 异常 · ${summary.ready} 就绪`,
        `${summary.running} running · ${summary.waiting} waiting · ${summary.errored} error · ${summary.ready} ready`
      ),
      { variant: 'caption', color: 'muted' }
    ),
    ui.divider(),
  ];

  if (sorted.length === 0) {
    rows.push(
      ui.emptyState({
        icon: 'lucide:activity',
        title: t('当前无打开的智能体会话', 'No open agent sessions'),
        description: t('启动任意图形智能体会话后，这里会汇总显示运行状态。', 'Start an agent session to monitor its live status here.'),
      })
    );
  } else {
    for (const s of sorted.slice(0, 6)) {
      const badge = stateBadgeProps(s);
      const dur = fmtDuration(liveElapsedMs(s, nowMs));
      const subtitle = [s.projectName, s.activeTool || s.pendingApproval?.title || phaseText(s.phase, s.phaseLabel), dur]
        .filter(Boolean)
        .join(' · ');
      rows.push(
        ui.row({ key: s.itemId, gap: 2, align: 'center' }, [
          ui.column({ gap: 0.5, grow: 1 }, [
            ui.text(s.title || s.agentName || s.itemId, { variant: 'body' }),
            ui.text(subtitle, { variant: 'caption', color: 'muted' }),
          ]),
          ui.badge(badge.text, { color: badge.color }),
          ui.button({
            label: t('跳转', 'Open'),
            variant: 'ghost',
            size: 'sm',
            onClick: () => jumpToSession(s),
          }),
        ])
      );
    }
  }

  return ui.column({ gap: 1.5, width: 380 }, rows);
}

function createBoardView({ compact = false } = {}) {
  return {
    open(ctx) {
      const filterState = ui.state('all');
      const groupBy = ui.state('flat');
      const sortBy = ui.state('attention');
      const queryState = ui.state('');
      const rev = ui.state(0);
      const bump = () => rev.set(rev.get() + 1);
      openViews.add(bump);

      void refreshSessions();

      return {
        render() {
          rev.get();
          const nowMs = Date.now();
          const options = cfg();
          const summary = computeSummary(snapshot);
          const filter = filterState.get();
          const group = groupBy.get();
          const sort = sortBy.get();
          const query = queryState.get().trim().toLowerCase();

          let items = snapshot.filter(s => {
            const b = stateBucket(s);
            if (!options.showIdle && filter === 'all' && (b === 'ready' || b === 'disconnected')) return false;
            if (filter === 'active' && b !== 'running' && b !== 'waiting' && b !== 'error') return false;
            if (filter === 'waiting' && b !== 'waiting') return false;
            if (filter === 'running' && b !== 'running') return false;
            if (filter === 'error' && b !== 'error') return false;
            if (query) {
              const hay = [s.title, s.agentName, s.agentId, s.projectName, s.branch, s.activeTool, s.phaseLabel, s.pendingApproval?.title]
                .filter(Boolean)
                .join(' ')
                .toLowerCase();
              if (!hay.includes(query)) return false;
            }
            return true;
          });

          items = [...items].sort((a, b) => {
            if (sort === 'duration') return liveElapsedMs(b, nowMs) - liveElapsedMs(a, nowMs);
            if (sort === 'cost') return (Number(b.estimatedCostUsd) || 0) - (Number(a.estimatedCostUsd) || 0);
            const r = attentionRank(a) - attentionRank(b);
            if (r !== 0) return r;
            return liveElapsedMs(b, nowMs) - liveElapsedMs(a, nowMs);
          });

          const header = ui.row({ gap: 2, align: 'center', wrap: true }, [
            ui.column({ gap: 0.5, grow: 1 }, [
              ui.text(t('多 Agent 运行总览看板', 'Multi-Agent Running Dashboard'), { variant: compact ? 'subheading' : 'heading' }),
              ui.text(
                t(
                  `共 ${summary.total} 个会话 · ${summary.running} 运行中 · ${summary.waiting} 待审批 · ${summary.errored} 异常`,
                  `${summary.total} sessions · ${summary.running} running · ${summary.waiting} waiting · ${summary.errored} errors`
                ),
                { variant: 'caption', color: 'muted' }
              ),
            ]),
            ui.button({
              label: t('刷新', 'Refresh'),
              icon: 'lucide:refresh-cw',
              variant: 'secondary',
              size: 'sm',
              loading,
              onClick: () => refreshSessions(),
            }),
          ]);

          const kpis = compact
            ? ui.row({ gap: 1.5, wrap: true }, [
                ui.badge(t(`运行 ${summary.running}`, `Run ${summary.running}`), { color: 'accent' }),
                ui.badge(t(`待批 ${summary.waiting}`, `Wait ${summary.waiting}`), { color: summary.waiting > 0 ? 'warning' : 'default' }),
                ui.badge(t(`异常 ${summary.errored}`, `Err ${summary.errored}`), { color: summary.errored > 0 ? 'danger' : 'default' }),
                ui.badge(`${fmtTokens(summary.totalTokens)} tok`, { color: 'default' }),
              ])
            : ui.grid({ columns: 4, gap: 2 }, [
                ui.card({}, [
                  ui.stat({
                    label: t('运行中', 'Running'),
                    value: String(summary.running),
                    detail: t(
                      `${summary.runningSubagents} 子代理 · ${summary.runningShells} 后台终端`,
                      `${summary.runningSubagents} subagents · ${summary.runningShells} shells`
                    ),
                  }),
                ]),
                ui.card({}, [
                  ui.stat({
                    label: t('等待审批 / 异常', 'Waiting / Errors'),
                    value: `${summary.waiting} / ${summary.errored}`,
                    detail: summary.attention > 0 ? t('点击卡片即可跳转处理', 'Click Go Approve to jump in') : t('暂无阻塞', 'No blockers'),
                  }),
                ]),
                ui.card({}, [
                  ui.stat({
                    label: t('累计 Token', 'Session Tokens'),
                    value: fmtTokens(summary.totalTokens),
                    detail: t(`共 ${summary.total} 个打开会话`, `Across ${summary.total} open sessions`),
                  }),
                ]),
                ui.card({}, [
                  ui.stat({
                    label: t('累计估算费用', 'Estimated Cost'),
                    value: fmtCost(summary.totalCost) ?? '$0.00',
                    detail: t('实时统计自会话指标', 'Live across open tabs'),
                  }),
                ]),
              ]);

          const controls = [
            ui.segmented({
              value: filter,
              options: [
                { value: 'all', label: t('全部', 'All') },
                { value: 'active', label: t('进行中/关注', 'Active') },
                { value: 'waiting', label: t('待审批', 'Waiting') },
                { value: 'running', label: t('运行中', 'Running') },
                { value: 'error', label: t('异常', 'Error') },
              ],
              onChange: v => filterState.set(v),
            }),
          ];

          if (!compact) {
            controls.push(
              ui.segmented({
                value: group,
                options: [
                  { value: 'flat', label: t('平铺', 'List') },
                  { value: 'project', label: t('按项目分组', 'By Project') },
                ],
                onChange: v => groupBy.set(v),
              }),
              ui.segmented({
                value: sort,
                options: [
                  { value: 'attention', label: t('关注优先', 'Attention') },
                  { value: 'duration', label: t('耗时', 'Duration') },
                  { value: 'cost', label: t('费用', 'Cost') },
                ],
                onChange: v => sortBy.set(v),
              })
            );
          }

          const body = [
            header,
            kpis,
            ui.row({ gap: 2, align: 'center', wrap: true }, [
              ...controls,
              ui.search({
                value: queryState.get(),
                placeholder: t('搜索会话、项目、工具、阶段…', 'Filter sessions, project, tool, phase…'),
                onChange: v => queryState.set(v ?? ''),
              }),
            ]),
          ];

          if (lastError) {
            body.push(
              ui.alert({
                level: 'danger',
                title: t('刷新会话失败', 'Failed to refresh sessions'),
                message: lastError,
              })
            );
          }

          if (items.length === 0) {
            body.push(
              ui.emptyState({
                icon: 'lucide:activity',
                title: snapshot.length === 0 ? t('暂无打开的智能体会话', 'No open agent sessions') : t('没有匹配的会话', 'No matching sessions'),
                description: snapshot.length === 0
                  ? t('在任意项目打开智能体标签页后，这里会实时汇总运行进度。', 'Open any agent GUI tab in a project to see live progress here.')
                  : t('试试切换筛选条件或清空搜索关键词。', 'Try clearing the filter or search query.'),
              })
            );
          } else if (group === 'project' && !compact) {
            const byProject = new Map();
            for (const s of items) {
              const key = s.projectId || '__unassigned__';
              const title = s.projectName || t('未归属项目', 'Other');
              let bucket = byProject.get(key);
              if (!bucket) {
                bucket = { title, items: [] };
                byProject.set(key, bucket);
              }
              bucket.items.push(s);
            }
            for (const [key, grp] of byProject.entries()) {
              body.push(
                ui.section(
                  { key: `proj:${key}`, title: `${grp.title} (${grp.items.length})` },
                  [ui.column({ gap: 2 }, grp.items.map(s => renderSessionCard(s, nowMs, { compact })))]
                )
              );
            }
          } else {
            body.push(ui.column({ gap: 2 }, items.map(s => renderSessionCard(s, nowMs, { compact }))));
          }

          return ui.scroll({}, ui.column({ gap: compact ? 2 : 3, padding: compact ? 3 : 5 }, body));
        },
        dispose() {
          openViews.delete(bump);
        },
      };
    },
  };
}

export function activate(ctx) {
  barItem = statusBar.create(STATUS_ITEM_ID);
  barItem.popover = { render: renderStatusBarPopover };
  ctx.subscriptions.push(barItem);

  ctx.subscriptions.push(views.register(BOARD_VIEW_ID, createBoardView({ compact: false })));
  ctx.subscriptions.push(panels.register(PANEL_ID, createBoardView({ compact: true })));

  ctx.subscriptions.push(
    commands.register('octopus.agent-dashboard.open', () => workspace.openView(BOARD_VIEW_ID)),
    commands.register('octopus.agent-dashboard.refresh', () => refreshSessions())
  );

  const scheduleRefresh = () => { void refreshSessions(); };
  ctx.subscriptions.push(
    sessions.onDidStartSession(scheduleRefresh),
    sessions.onDidEndSession(scheduleRefresh),
    sessions.onDidChangeState(scheduleRefresh),
    sessions.onDidStartTurn(scheduleRefresh),
    sessions.onDidFinishTurn(scheduleRefresh),
    sessions.onDidToolCall(scheduleRefresh),
    projects.onDidChangeCurrent(scheduleRefresh),
    config.onDidChange(() => {
      refreshStatusBar();
      invalidateAll();
    }),
    env.onDidChangeLanguage(() => {
      refreshStatusBar();
      invalidateAll();
    }),
    permissions.onDidChange(scheduleRefresh)
  );

  void refreshSessions();
}

export function deactivate() {
  if (elapsedTimer !== null) {
    clearInterval(elapsedTimer);
    elapsedTimer = null;
  }
  openViews.clear();
}
