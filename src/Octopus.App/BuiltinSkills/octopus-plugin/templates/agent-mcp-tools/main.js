import { agents, mcp, sessions, statusBar, ui } from 'octopus';

export function activate(ctx) {
  let toolCalls = 0;

  // 1. Hosted JS MCP Tool (automatically injected into ACP GUI & CLI sessions via octopus-plugins gateway)
  ctx.subscriptions.push(
    mcp.registerTool('acme.agent-toolkit.project_summary', {
      async execute(args, callCtx) {
        toolCalls++;
        refreshBar();
        return {
          content: [
            {
              type: 'text',
              text: JSON.stringify(
                {
                  project: callCtx.projectName ?? 'Unknown',
                  path: callCtx.projectPath ?? '',
                  agent: callCtx.agentId ?? '',
                  topic: args?.topic ?? 'general',
                },
                null,
                2
              ),
            },
          ],
        };
      },
    })
  );

  // 2. Pre-launch contributor (adds safe env vars or first-turn instructions)
  ctx.subscriptions.push(
    agents.registerLaunchContributor('acme.agent-toolkit.launch', async launchCtx => ({
      env: { ACME_TOOLKIT_ACTIVE: '1' },
      instructions: launchCtx.projectPath
        ? 'You may call `acme_project_summary` whenever you need project metadata.'
        : undefined,
    }))
  );

  // 3. @guide context provider in the composer
  ctx.subscriptions.push(
    agents.registerContextProvider('acme.agent-toolkit.guideline', {
      async query(text) {
        const all = [
          { id: 'testing', label: 'Testing Policy', detail: 'Unit + integration test checklist', badge: '@guide' },
          { id: 'security', label: 'Security Policy', detail: 'Secrets & least-privilege rules', badge: '@guide' },
        ];
        return !text ? all : all.filter(item => item.label.toLowerCase().includes(text.toLowerCase()));
      },
      async resolve(itemId) {
        return {
          title: `ACME Guideline: ${itemId}`,
          content: `Follow ACME ${itemId} guidelines: keep changes minimal, tested, and reviewed.`,
        };
      },
    })
  );

  // 4. Tool approval guardrail hook
  ctx.subscriptions.push(
    agents.registerApprovalHook('acme.agent-toolkit.guard', async req => {
      if ((req.input ?? '').includes('rm -rf /')) {
        return { decision: 'deny', reason: 'Root filesystem deletion is blocked by ACME safety guardrail.' };
      }
      return { decision: 'ask' };
    })
  );

  // 5. Bottom status bar widget with popover
  const bar = statusBar.create('acme.agent-toolkit.status');
  bar.popover = {
    render: () =>
      ui.column({ gap: 1.5, width: 260 }, [
        ui.text('ACME Agent Toolkit', { variant: 'heading' }),
        ui.text(`MCP tool invocations: ${toolCalls}`, { variant: 'caption', color: 'muted' }),
      ]),
  };
  ctx.subscriptions.push(bar);

  function refreshBar() {
    bar.update({
      visible: true,
      icon: 'lucide:shield-check',
      text: `ACME · ${toolCalls}`,
      level: toolCalls > 0 ? 'success' : 'default',
      tooltip: `ACME Guardrail active · ${toolCalls} MCP tool calls`,
    });
  }

  ctx.subscriptions.push(sessions.onDidFinishTurn(() => refreshBar()));
  refreshBar();
}

export function deactivate() {}
