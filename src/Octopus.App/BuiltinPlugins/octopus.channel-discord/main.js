import { channels, media, net, socket } from 'octopus';

const DEFAULT_API_BASE = 'https://discord.com';
const GATEWAY_INTENTS = (1 << 9) | (1 << 12) | (1 << 15); // GUILD_MESSAGES | DIRECT_MESSAGES | MESSAGE_CONTENT
const MAX_DOWNLOAD_BYTES = 25 * 1024 * 1024;

const sleep = (ms, signal) => new Promise(resolve => {
  if (signal?.aborted) { resolve(); return; }
  const t = setTimeout(resolve, Math.max(16, ms));
  signal?.addEventListener('abort', () => { clearTimeout(t); resolve(); });
});

function resolveApiBase(settings) {
  const custom = settings?.apiBaseUrl;
  return typeof custom === 'string' && custom.trim().length > 0 ? custom.trim().replace(/\/+$/, '') : DEFAULT_API_BASE;
}

function parseChannelId(conversationKey) {
  const raw = String(conversationKey ?? '').trim();
  if (raw.startsWith('dm:') || raw.startsWith('group:') || raw.startsWith('thread:')) {
    return raw.slice(raw.indexOf(':') + 1);
  }
  return raw;
}

function buildComponents(buttons) {
  if (!Array.isArray(buttons) || buttons.length === 0) return [];
  return [
    {
      type: 1,
      components: buttons.slice(0, 5).map(b => ({
        type: 2,
        style: b.style === 'danger' ? 4 : 1,
        label: String(b.label ?? 'OK').slice(0, 80),
        custom_id: String(b.data ?? '').slice(0, 100),
      })),
    },
  ];
}

const activeSessions = new Map();

function createSessionState(conn) {
  return {
    conn,
    token: String(conn.credentials?.token ?? '').trim(),
    apiBase: resolveApiBase(conn.settings),
    botUserId: null,
    seq: null,
    ws: null,
  };
}

async function discordApi(apiBase, token, method, path, body, signal) {
  const res = await net.fetch(`${apiBase}${path}`, {
    method,
    headers: {
      'Authorization': `Bot ${token}`,
      ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}),
    },
    body: body !== undefined ? JSON.stringify(body) : undefined,
    signal,
    timeoutMs: 20000,
  });
  let payload = null;
  try { payload = await res.json(); } catch {}
  if (res.status === 429) {
    const retryAfterSec = Number(payload?.retry_after ?? res.headers?.['retry-after'] ?? 1);
    return { ok: false, status: 429, retryAfterMs: Math.ceil(retryAfterSec * 1000), error: 'rate_limited' };
  }
  if (!res.ok) {
    return { ok: false, status: res.status, error: payload?.message ?? `HTTP ${res.status}`, payload };
  }
  return { ok: true, status: res.status, payload };
}

async function handleMessageCreate(session, d, signal) {
  if (!d || d.author?.bot) return;
  if (session.botUserId && d.author?.id === session.botUserId) return;

  const channelId = String(d.channel_id ?? '');
  const isGroup = Boolean(d.guild_id);
  const senderId = String(d.author?.id ?? 'unknown');
  const senderName = String(d.author?.global_name ?? d.author?.username ?? senderId);
  let text = String(d.content ?? '').trim();
  const mentioned = Array.isArray(d.mentions) && session.botUserId
    ? d.mentions.some(m => String(m?.id) === session.botUserId)
    : false;
  if (session.botUserId) {
    text = text.replace(new RegExp(`<@!?${session.botUserId}>`, 'g'), '').trim();
  }

  const attachments = [];
  if (Array.isArray(d.attachments)) {
    for (const att of d.attachments) {
      if (!att?.url) continue;
      const mime = String(att.content_type ?? '');
      const kind = mime.startsWith('image/') ? 'image' : mime.startsWith('audio/') ? 'audio' : mime.startsWith('video/') ? 'video' : 'file';
      try {
        const downloaded = await media.download(String(att.url), {
          connId: session.conn.id,
          maxBytes: MAX_DOWNLOAD_BYTES,
          filename: att.filename ?? `${kind}.bin`,
          mimeType: mime || undefined,
          signal,
        });
        attachments.push({ ref: downloaded.ref, relativePath: downloaded.relativePath, kind });
      } catch (err) {
        session.conn.log('warn', `Discord attachment download failed: ${err?.message ?? err}`);
      }
    }
  }

  if (!text && attachments.length === 0) return;

  await session.conn.receive({
    kind: 'message',
    messageId: String(d.id ?? Date.now()),
    conversationKey: isGroup ? `group:${channelId}` : `dm:${channelId}`,
    conversationTitle: isGroup ? channelId : senderName,
    conversationType: isGroup ? 'group' : 'dm',
    senderId,
    senderName,
    text,
    mentioned,
    timestamp: d.timestamp ? Date.parse(d.timestamp) : Date.now(),
    attachments,
  });
}

async function handleInteractionCreate(session, d, signal) {
  if (Number(d?.type) !== 3) return; // MESSAGE_COMPONENT
  const customId = String(d?.data?.custom_id ?? '');
  if (!customId) return;
  // Acknowledge within Discord's 3s deadline (type 6: DEFERRED_UPDATE_MESSAGE).
  await discordApi(session.apiBase, session.token, 'POST', `/api/v10/interactions/${d.id}/${d.token}/callback`, { type: 6 }, signal);

  const user = d.member?.user ?? d.user ?? {};
  const senderId = String(user.id ?? 'unknown');
  const channelId = String(d.channel_id ?? '');
  const isGroup = Boolean(d.guild_id);
  await session.conn.receive({
    kind: 'callback',
    conversationKey: isGroup ? `group:${channelId}` : `dm:${channelId}`,
    senderId,
    senderName: String(user.username ?? senderId),
    data: customId,
  });
}

async function runGatewayLoop(session) {
  const { conn } = session;
  let attempt = 0;
  const backoffs = [1000, 3000, 10000, 30000];

  while (!conn.signal.aborted) {
    conn.status('connecting', attempt === 0 ? 'Connecting to Discord Gateway...' : `Reconnecting (#${attempt})...`);
    let ws = null;
    let heartbeatTimer = null;

    try {
      const gw = await discordApi(session.apiBase, session.token, 'GET', '/api/v10/gateway/bot', undefined, conn.signal);
      if (!gw.ok || !gw.payload?.url) {
        if (gw.status === 401 || gw.status === 403) {
          conn.status('needs_login', `Discord Bot Token invalid: ${gw.error}`);
          return;
        }
        throw new Error(gw.error ?? 'gateway/bot failed');
      }

      const rawUrl = String(gw.payload.url);
      const sep = rawUrl.includes('?') ? '&' : (/^wss?:\/\/[^/]+$/.test(rawUrl) ? '/?' : '?');
      const wsUrl = rawUrl.includes('v=10') ? rawUrl : `${rawUrl}${sep}v=10&encoding=json`;
      ws = await socket(wsUrl, { signal: conn.signal });
      session.ws = ws;

      while (!conn.signal.aborted && !ws.closed) {
        const next = await ws.receive();
        if (next.done || !next.value) break;
        if (next.value.kind !== 'text') continue;
        let frame = null;
        try { frame = JSON.parse(next.value.text); } catch { continue; }

        if (typeof frame.s === 'number') session.seq = frame.s;
        const op = Number(frame.op);

        if (op === 10) {
          const intervalMs = Math.max(5000, Number(frame.d?.heartbeat_interval ?? 41250));
          heartbeatTimer = setInterval(() => {
            if (!ws.closed && !conn.signal.aborted) {
              ws.send(JSON.stringify({ op: 1, d: session.seq })).catch(() => {});
            }
          }, intervalMs);
          await ws.send(JSON.stringify({
            op: 2,
            d: {
              token: session.token,
              intents: GATEWAY_INTENTS,
              properties: { os: 'octopus', browser: 'octopus', device: 'octopus' },
            },
          }));
        } else if (op === 1) {
          await ws.send(JSON.stringify({ op: 1, d: session.seq }));
        } else if (op === 7 || op === 9) {
          break;
        } else if (op === 0) {
          const eventType = String(frame.t ?? '');
          if (eventType === 'READY') {
            session.botUserId = frame.d?.user?.id ? String(frame.d.user.id) : null;
            attempt = 0;
            conn.status('online', 'Discord Gateway ready');
          } else if (eventType === 'MESSAGE_CREATE') {
            Promise.resolve()
              .then(() => handleMessageCreate(session, frame.d, conn.signal))
              .catch(err => conn.log('error', `Discord message dispatch error: ${err?.message ?? err}`));
          } else if (eventType === 'INTERACTION_CREATE') {
            Promise.resolve()
              .then(() => handleInteractionCreate(session, frame.d, conn.signal))
              .catch(err => conn.log('error', `Discord interaction dispatch error: ${err?.message ?? err}`));
          }
        }
      }
    } catch (err) {
      if (conn.signal.aborted) break;
      conn.log('warn', `Discord Gateway error: ${err?.message ?? err}`);
      conn.status('error', String(err?.message ?? err));
    } finally {
      if (heartbeatTimer) clearInterval(heartbeatTimer);
      session.ws = null;
      if (ws && !ws.closed) {
        try { await ws.close(1000, 'reconnect'); } catch {}
      }
    }

    if (conn.signal.aborted) break;
    await sleep(backoffs[Math.min(attempt, backoffs.length - 1)], conn.signal);
    attempt++;
  }
}

async function handleSend(req, conn) {
  const session = activeSessions.get(String(req?.connId ?? conn?.id ?? ''));
  if (!session) return { ok: false, error: 'Discord channel is not running.' };

  const op = String(req?.op ?? 'send');
  const channelId = parseChannelId(req?.conversationKey);
  const signal = session.conn.signal;

  if (op === 'typing') {
    await discordApi(session.apiBase, session.token, 'POST', `/api/v10/channels/${channelId}/typing`, {}, signal);
    return { ok: true };
  }

  if (op === 'send') {
    const body = {
      content: String(req?.text ?? '').slice(0, 2000),
      ...(req?.replyTo ? { message_reference: { message_id: String(req.replyTo) } } : {}),
      ...(Array.isArray(req?.buttons) && req.buttons.length > 0 ? { components: buildComponents(req.buttons) } : {}),
    };
    const res = await discordApi(session.apiBase, session.token, 'POST', `/api/v10/channels/${channelId}/messages`, body, signal);
    return res.ok
      ? { ok: true, messageId: String(res.payload?.id ?? '') }
      : { ok: false, statusCode: res.status, retryAfterMs: res.retryAfterMs, error: res.error };
  }

  if (op === 'edit') {
    const messageId = String(req?.messageId ?? '');
    const body = {
      content: String(req?.text ?? '').slice(0, 2000),
      components: Array.isArray(req?.buttons) ? buildComponents(req.buttons) : [],
    };
    const res = await discordApi(session.apiBase, session.token, 'PATCH', `/api/v10/channels/${channelId}/messages/${messageId}`, body, signal);
    return res.ok
      ? { ok: true, messageId }
      : { ok: false, statusCode: res.status, retryAfterMs: res.retryAfterMs, error: res.error };
  }

  if (op === 'sendFile') {
    const fileRef = String(req?.fileRef ?? '');
    const fileName = String(req?.fileName ?? 'file.bin');
    const upRes = await media.upload(fileRef, {
      url: `${session.apiBase}/api/v10/channels/${channelId}/messages`,
      method: 'POST',
      headers: { Authorization: `Bot ${session.token}` },
      form: req?.caption ? { payload_json: JSON.stringify({ content: String(req.caption).slice(0, 2000) }) } : {},
      fileField: 'files[0]',
      fileName,
      signal,
    });
    let payload = null;
    try { payload = JSON.parse(upRes.body ?? '{}'); } catch {}
    return upRes.status >= 200 && upRes.status < 300
      ? { ok: true, messageId: String(payload?.id ?? '') }
      : { ok: false, statusCode: upRes.status, error: payload?.message ?? `HTTP ${upRes.status}` };
  }

  return { ok: true, degraded: 'unsupported' };
}

export function activate(ctx) {
  ctx.subscriptions.push(
    channels.register('discord', {
      async verify(input) {
        const token = String(input?.token ?? input?.credentials?.token ?? '').trim();
        if (!token) return { ok: false, error: 'Bot Token is required.' };
        const apiBase = resolveApiBase(input?.settings ?? input);
        const res = await discordApi(apiBase, token, 'GET', '/api/v10/users/@me', undefined);
        if (!res.ok) return { ok: false, error: res.error };
        return {
          ok: true,
          accountId: String(res.payload?.id ?? 'discord'),
          displayName: String(res.payload?.username ?? 'Discord Bot'),
        };
      },

      async start(conn) {
        const session = createSessionState(conn);
        if (!session.token) {
          conn.status('needs_login', 'Discord Bot Token missing.');
          return;
        }
        activeSessions.set(conn.id, session);
        try {
          await runGatewayLoop(session);
        } finally {
          if (activeSessions.get(conn.id) === session) activeSessions.delete(conn.id);
        }
      },

      async stop(conn) {
        const session = activeSessions.get(conn.id);
        activeSessions.delete(conn.id);
        if (session?.ws && !session.ws.closed) {
          try { await session.ws.close(1000, 'stopped'); } catch {}
        }
      },

      send: handleSend,
    }),
  );
}
