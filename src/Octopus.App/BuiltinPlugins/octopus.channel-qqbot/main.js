import { channels, media, net, socket } from 'octopus';

const DEFAULT_TOKEN_BASE = 'https://bots.qq.com';
const DEFAULT_API_BASE = 'https://api.sgroup.qq.com';
const QQ_INTENTS = (1 << 25); // GROUP_AND_C2C_EVENT
const PASSIVE_WINDOW_MS = 290 * 1000; // 5-minute passive reply window (10s headroom)
const MAX_DOWNLOAD_BYTES = 20 * 1024 * 1024;

const sleep = (ms, signal) => new Promise(resolve => {
  if (signal?.aborted) { resolve(); return; }
  const t = setTimeout(resolve, Math.max(16, ms));
  signal?.addEventListener('abort', () => { clearTimeout(t); resolve(); });
});

function resolveTokenBase(settings) {
  const custom = settings?.tokenBaseUrl ?? settings?.apiBaseUrl;
  return typeof custom === 'string' && custom.trim().length > 0 ? custom.trim().replace(/\/+$/, '') : DEFAULT_TOKEN_BASE;
}

function resolveApiBase(settings) {
  const custom = settings?.apiBaseUrl;
  return typeof custom === 'string' && custom.trim().length > 0 ? custom.trim().replace(/\/+$/, '') : DEFAULT_API_BASE;
}

function parseConversationTarget(conversationKey) {
  const raw = String(conversationKey ?? '').trim();
  if (raw.startsWith('group:')) return { isGroup: true, id: raw.slice(6) };
  if (raw.startsWith('dm:')) return { isGroup: false, id: raw.slice(3) };
  return { isGroup: false, id: raw };
}

const activeSessions = new Map();

function createSessionState(conn) {
  return {
    conn,
    appId: String(conn.credentials?.appId ?? '').trim(),
    clientSecret: String(conn.credentials?.clientSecret ?? '').trim(),
    tokenBase: resolveTokenBase(conn.settings),
    apiBase: resolveApiBase(conn.settings),
    accessToken: null,
    tokenExpiresAt: 0,
    seq: null,
    ws: null,
    passiveContext: new Map(), // conversationKey -> { msgId, seq, receivedAt }
    streams: new Map(), // streamId -> { conversationKey, index, msgId, qqStreamId }
  };
}

async function fetchAccessToken(tokenBase, appId, clientSecret, signal) {
  const res = await net.fetch(`${tokenBase}/app/getAppAccessToken`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ appId, clientSecret }),
    signal,
    timeoutMs: 15000,
  });
  let payload = null;
  try { payload = await res.json(); } catch {}
  if (!res.ok || !payload?.access_token) {
    return { ok: false, status: res.status, error: payload?.message ?? `HTTP ${res.status}` };
  }
  return { ok: true, accessToken: String(payload.access_token), expiresIn: Number(payload.expires_in ?? 7200) };
}

async function getAccessToken(session, signal, forceRefresh = false) {
  const now = Date.now();
  if (!forceRefresh && session.accessToken && now < session.tokenExpiresAt - 60000) {
    return session.accessToken;
  }
  const res = await fetchAccessToken(session.tokenBase, session.appId, session.clientSecret, signal);
  if (!res.ok) throw new Error(`QQ access token failed: ${res.error}`);
  session.accessToken = res.accessToken;
  session.tokenExpiresAt = now + res.expiresIn * 1000;
  return session.accessToken;
}

async function qqApi(session, method, path, body, signal, allowRetry = true) {
  const token = await getAccessToken(session, signal);
  const res = await net.fetch(`${session.apiBase}${path}`, {
    method,
    headers: {
      'Authorization': `QQBot ${token}`,
      ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}),
    },
    body: body !== undefined ? JSON.stringify(body) : undefined,
    signal,
    timeoutMs: 20000,
  });
  let payload = null;
  try { payload = await res.json(); } catch {}
  if (allowRetry && res.status === 401) {
    await getAccessToken(session, signal, true);
    return qqApi(session, method, path, body, signal, false);
  }
  if (!res.ok) {
    return { ok: false, status: res.status, error: payload?.message ?? `HTTP ${res.status}`, payload };
  }
  return { ok: true, status: res.status, payload };
}

function nextPassiveMeta(session, conversationKey) {
  const ctx = session.passiveContext.get(conversationKey);
  if (!ctx || Date.now() - ctx.receivedAt > PASSIVE_WINDOW_MS) return {};
  ctx.seq += 1;
  return { msg_id: ctx.msgId, msg_seq: ctx.seq };
}

async function handleInboundQqMessage(session, isGroup, d, signal) {
  const senderId = String(d?.author?.member_openid ?? d?.author?.user_openid ?? d?.author?.id ?? 'unknown');
  const convId = isGroup ? String(d?.group_openid ?? senderId) : senderId;
  const conversationKey = isGroup ? `group:${convId}` : `dm:${convId}`;
  const msgId = String(d?.id ?? Date.now());

  session.passiveContext.set(conversationKey, { msgId, seq: 0, receivedAt: Date.now() });

  const text = String(d?.content ?? '').trim();
  const attachments = [];
  if (Array.isArray(d?.attachments)) {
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
        session.conn.log('warn', `QQ attachment download failed: ${err?.message ?? err}`);
      }
    }
  }

  if (!text && attachments.length === 0) return;

  await session.conn.receive({
    kind: 'message',
    messageId: msgId,
    conversationKey,
    conversationTitle: isGroup ? convId : senderId,
    conversationType: isGroup ? 'group' : 'dm',
    senderId,
    senderName: senderId,
    text,
    mentioned: isGroup ? true : false, // GROUP_AT_MESSAGE_CREATE only fires on @mention
    timestamp: d?.timestamp ? Date.parse(d.timestamp) : Date.now(),
    attachments,
  });
}

async function runGatewayLoop(session) {
  const { conn } = session;
  let attempt = 0;
  const backoffs = [1000, 3000, 10000, 30000];

  while (!conn.signal.aborted) {
    conn.status('connecting', attempt === 0 ? 'Connecting to QQ Bot gateway...' : `Reconnecting (#${attempt})...`);
    let ws = null;
    let heartbeatTimer = null;

    try {
      const gw = await qqApi(session, 'GET', '/gateway', undefined, conn.signal);
      if (!gw.ok || !gw.payload?.url) {
        if (gw.status === 401 || gw.status === 403) {
          conn.status('needs_login', `QQ Bot authentication failed: ${gw.error}`);
          return;
        }
        throw new Error(gw.error ?? 'QQ /gateway failed');
      }

      ws = await socket(String(gw.payload.url), { signal: conn.signal });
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
          const token = await getAccessToken(session, conn.signal);
          await ws.send(JSON.stringify({
            op: 2,
            d: {
              token: `QQBot ${token}`,
              intents: QQ_INTENTS,
              shard: [0, 1],
            },
          }));
        } else if (op === 7 || op === 9) {
          break;
        } else if (op === 0) {
          const t = String(frame.t ?? '');
          if (t === 'READY') {
            attempt = 0;
            conn.status('online', 'QQ Bot gateway ready');
          } else if (t === 'C2C_MESSAGE_CREATE') {
            Promise.resolve()
              .then(() => handleInboundQqMessage(session, false, frame.d, conn.signal))
              .catch(err => conn.log('error', `QQ C2C error: ${err?.message ?? err}`));
          } else if (t === 'GROUP_AT_MESSAGE_CREATE') {
            Promise.resolve()
              .then(() => handleInboundQqMessage(session, true, frame.d, conn.signal))
              .catch(err => conn.log('error', `QQ group error: ${err?.message ?? err}`));
          }
        }
      }
    } catch (err) {
      if (conn.signal.aborted) break;
      conn.log('warn', `QQ gateway error: ${err?.message ?? err}`);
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
  if (!session) return { ok: false, error: 'QQ Bot channel is not running.' };

  const op = String(req?.op ?? 'send');
  const conversationKey = String(req?.conversationKey ?? '');
  const target = parseConversationTarget(conversationKey);
  const path = target.isGroup
    ? `/v2/groups/${encodeURIComponent(target.id)}/messages`
    : `/v2/users/${encodeURIComponent(target.id)}/messages`;
  const signal = session.conn.signal;

  if (op === 'send') {
    const passive = nextPassiveMeta(session, conversationKey);
    const res = await qqApi(session, 'POST', path, {
      content: String(req?.text ?? '').slice(0, 5000),
      msg_type: 0,
      ...passive,
    }, signal);
    return res.ok
      ? { ok: true, messageId: String(res.payload?.id ?? '') }
      : { ok: false, statusCode: res.status, error: res.error };
  }

  // C2C native streaming (state: 1 = streaming, state: 10 = final); groups degrade to final send.
  if (op === 'stream') {
    if (target.isGroup) {
      if (req?.phase === 'end') return handleSend({ ...req, op: 'send' }, conn);
      return { ok: true, streamId: 'qq_grp_deferred' };
    }

    const phase = String(req?.phase ?? 'update');
    if (phase === 'begin') {
      const passive = nextPassiveMeta(session, conversationKey);
      const res = await qqApi(session, 'POST', path, {
        content: String(req?.text ?? '…').slice(0, 5000),
        msg_type: 0,
        stream: { state: 1, index: 0 },
        ...passive,
      }, signal);
      if (!res.ok) return { ok: false, statusCode: res.status, error: res.error };
      const sid = String(res.payload?.id ?? `qqs_${Date.now()}`);
      session.streams.set(sid, { conversationKey, index: 0, qqStreamId: sid, msgId: passive.msg_id });
      return { ok: true, streamId: sid, messageId: sid };
    }

    const streamId = String(req?.streamId ?? '');
    const st = session.streams.get(streamId);
    if (!st) return phase === 'end' ? handleSend({ ...req, op: 'send' }, conn) : { ok: false, error: 'Unknown QQ streamId.' };

    st.index += 1;
    const isEnd = phase === 'end';
    if (isEnd) session.streams.delete(streamId);
    const res = await qqApi(session, 'POST', path, {
      content: String(req?.text ?? '').slice(0, 5000),
      msg_type: 0,
      stream: { state: isEnd ? 10 : 1, id: st.qqStreamId, index: st.index },
      ...(st.msgId ? { msg_id: st.msgId } : {}),
    }, signal);
    return res.ok ? { ok: true, streamId, messageId: st.qqStreamId } : { ok: false, statusCode: res.status, error: res.error };
  }

  return { ok: true, degraded: 'unsupported' };
}

export function activate(ctx) {
  ctx.subscriptions.push(
    channels.register('qqbot', {
      async verify(input) {
        const appId = String(input?.appId ?? input?.credentials?.appId ?? '').trim();
        const clientSecret = String(input?.clientSecret ?? input?.credentials?.clientSecret ?? '').trim();
        if (!appId || !clientSecret) return { ok: false, error: 'AppID and AppSecret are required.' };
        const tokenBase = resolveTokenBase(input?.settings ?? input);
        const res = await fetchAccessToken(tokenBase, appId, clientSecret);
        if (!res.ok) return { ok: false, error: res.error };
        return { ok: true, accountId: appId, displayName: `QQ Bot (${appId})` };
      },

      async start(conn) {
        const session = createSessionState(conn);
        if (!session.appId || !session.clientSecret) {
          conn.status('needs_login', 'QQ Bot AppID / AppSecret missing.');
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
