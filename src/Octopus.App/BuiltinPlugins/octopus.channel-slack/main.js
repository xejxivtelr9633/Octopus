import { channels, media, net, socket } from 'octopus';

const DEFAULT_API_BASE = 'https://slack.com';
const MAX_STREAM_CHARS = 11800; // Leave headroom under Slack's 12,000-char stream cap
const MAX_DOWNLOAD_BYTES = 50 * 1024 * 1024;

const sleep = (ms, signal) => new Promise(resolve => {
  if (signal?.aborted) { resolve(); return; }
  const t = setTimeout(resolve, Math.max(16, ms));
  signal?.addEventListener('abort', () => { clearTimeout(t); resolve(); });
});

function resolveApiBase(settings) {
  const custom = settings?.apiBaseUrl;
  return typeof custom === 'string' && custom.trim().length > 0 ? custom.trim().replace(/\/+$/, '') : DEFAULT_API_BASE;
}

function parseConversationTarget(conversationKey) {
  const raw = String(conversationKey ?? '').trim();
  if (raw.startsWith('thread:')) {
    const parts = raw.split(':');
    return { channel: parts[1] ?? raw, threadTs: parts[2] };
  }
  if (raw.startsWith('dm:') || raw.startsWith('group:')) {
    return { channel: raw.slice(raw.indexOf(':') + 1), threadTs: undefined };
  }
  return { channel: raw, threadTs: undefined };
}

function buildBlocks(text, buttons) {
  const blocks = [
    { type: 'section', text: { type: 'mrkdwn', text: String(text ?? ' ').slice(0, 3000) } },
  ];
  if (Array.isArray(buttons) && buttons.length > 0) {
    blocks.push({
      type: 'actions',
      elements: buttons.slice(0, 5).map((b, i) => ({
        type: 'button',
        action_id: `octo_act_${i}`,
        text: { type: 'plain_text', text: String(b.label ?? 'OK').slice(0, 75) },
        value: String(b.data ?? ''),
        ...(b.style === 'danger' ? { style: 'danger' } : { style: 'primary' }),
      })),
    });
  }
  return blocks;
}

const activeSessions = new Map();

function createSessionState(conn) {
  return {
    conn,
    appToken: String(conn.credentials?.appToken ?? '').trim(),
    botToken: String(conn.credentials?.botToken ?? '').trim(),
    apiBase: resolveApiBase(conn.settings),
    botUserId: null,
    ws: null,
    streams: new Map(), // streamId -> { channel, ts, totalChars, fallbackEdit }
  };
}

async function slackApi(apiBase, token, method, body, signal) {
  const res = await net.fetch(`${apiBase}/api/${method}`, {
    method: 'POST',
    headers: {
      'Authorization': `Bearer ${token}`,
      'Content-Type': 'application/json; charset=utf-8',
    },
    body: JSON.stringify(body ?? {}),
    signal,
    timeoutMs: 20000,
  });
  let payload = null;
  try { payload = await res.json(); } catch {}
  if (res.status === 429) {
    const retryAfter = Number(res.headers?.['retry-after'] ?? 1);
    return { ok: false, status: 429, retryAfterMs: retryAfter * 1000, error: 'rate_limited' };
  }
  if (!res.ok || payload?.ok === false) {
    return { ok: false, status: res.status, error: payload?.error ?? `HTTP ${res.status}`, payload };
  }
  return { ok: true, status: res.status, payload };
}

async function handleSlackEvent(session, ev, signal) {
  if (!ev || typeof ev !== 'object') return;
  const type = String(ev.type ?? '');
  if (type !== 'message' && type !== 'app_mention') return;
  if (ev.bot_id || ev.subtype === 'bot_message' || ev.subtype === 'message_changed' || ev.subtype === 'message_deleted') return;
  if (session.botUserId && ev.user === session.botUserId) return;

  const channel = String(ev.channel ?? '');
  const senderId = String(ev.user ?? 'unknown');
  const isDm = String(ev.channel_type ?? '') === 'im' || channel.startsWith('D');
  const threadTs = ev.thread_ts ? String(ev.thread_ts) : undefined;
  const conversationKey = threadTs
    ? `thread:${channel}:${threadTs}`
    : isDm ? `dm:${channel}` : `group:${channel}`;
  const conversationType = threadTs ? 'thread' : isDm ? 'dm' : 'group';

  let text = String(ev.text ?? '').trim();
  const mentioned = type === 'app_mention'
    || (session.botUserId ? text.includes(`<@${session.botUserId}>`) : false);
  if (session.botUserId) {
    text = text.replace(new RegExp(`<@${session.botUserId}>`, 'g'), '').trim();
  }

  const attachments = [];
  if (Array.isArray(ev.files)) {
    for (const f of ev.files) {
      const url = f?.url_private_download ?? f?.url_private;
      if (!url) continue;
      const mime = String(f?.mimetype ?? '');
      const kind = mime.startsWith('image/') ? 'image' : mime.startsWith('audio/') ? 'audio' : mime.startsWith('video/') ? 'video' : 'file';
      try {
        const downloaded = await media.download(url, {
          connId: session.conn.id,
          maxBytes: MAX_DOWNLOAD_BYTES,
          headers: { Authorization: `Bearer ${session.botToken}` },
          filename: f?.name ?? `${kind}.bin`,
          mimeType: mime || undefined,
          signal,
        });
        attachments.push({ ref: downloaded.ref, relativePath: downloaded.relativePath, kind });
      } catch (err) {
        session.conn.log('warn', `Slack file download failed: ${err?.message ?? err}`);
      }
    }
  }

  if (!text && attachments.length === 0) return;

  await session.conn.receive({
    kind: 'message',
    messageId: String(ev.ts ?? ev.client_msg_id ?? Date.now()),
    conversationKey,
    conversationTitle: isDm ? senderId : channel,
    conversationType,
    senderId,
    senderName: senderId,
    text,
    mentioned,
    timestamp: ev.ts ? Math.floor(Number(ev.ts) * 1000) : Date.now(),
    attachments,
  });
}

async function handleInteractivePayload(session, payload) {
  if (payload?.type !== 'block_actions' || !Array.isArray(payload.actions)) return;
  const action = payload.actions[0];
  const data = String(action?.value ?? '');
  if (!data) return;
  const channel = String(payload?.channel?.id ?? '');
  const senderId = String(payload?.user?.id ?? 'unknown');
  const isDm = channel.startsWith('D');
  await session.conn.receive({
    kind: 'callback',
    conversationKey: isDm ? `dm:${channel}` : `group:${channel}`,
    senderId,
    senderName: String(payload?.user?.username ?? senderId),
    data,
  });
}

async function runSocketModeLoop(session) {
  const { conn } = session;
  let attempt = 0;
  const backoffs = [1000, 3000, 10000, 30000];

  const auth = await slackApi(session.apiBase, session.botToken, 'auth.test', {}, conn.signal);
  if (!auth.ok) {
    conn.status('needs_login', `Slack botToken invalid: ${auth.error}`);
    return;
  }
  session.botUserId = auth.payload?.user_id ? String(auth.payload.user_id) : null;

  while (!conn.signal.aborted) {
    conn.status('connecting', attempt === 0 ? 'Opening Slack Socket Mode...' : `Reconnecting (#${attempt})...`);
    let ws = null;
    try {
      const opened = await slackApi(session.apiBase, session.appToken, 'apps.connections.open', {}, conn.signal);
      if (!opened.ok || !opened.payload?.url) {
        if (opened.error === 'invalid_auth' || opened.error === 'token_revoked') {
          conn.status('needs_login', `Slack appToken invalid: ${opened.error}`);
          return;
        }
        throw new Error(opened.error ?? 'apps.connections.open failed');
      }

      ws = await socket(opened.payload.url, { signal: conn.signal });
      session.ws = ws;
      attempt = 0;
      conn.status('online', 'Slack Socket Mode connected');

      while (!conn.signal.aborted && !ws.closed) {
        const next = await ws.receive();
        if (next.done || !next.value) break;
        if (next.value.kind !== 'text') continue;
        let envelope = null;
        try { envelope = JSON.parse(next.value.text); } catch { continue; }

        if (envelope?.envelope_id) {
          await ws.send(JSON.stringify({ envelope_id: envelope.envelope_id }));
        }
        if (envelope?.type === 'disconnect') {
          break;
        }
        if (envelope?.type === 'events_api' && envelope.payload?.event) {
          Promise.resolve()
            .then(() => handleSlackEvent(session, envelope.payload.event, conn.signal))
            .catch(err => conn.log('error', `Slack event error: ${err?.message ?? err}`));
        } else if (envelope?.type === 'interactive' && envelope.payload) {
          Promise.resolve()
            .then(() => handleInteractivePayload(session, envelope.payload))
            .catch(err => conn.log('error', `Slack interactive error: ${err?.message ?? err}`));
        }
      }
    } catch (err) {
      if (conn.signal.aborted) break;
      conn.log('warn', `Slack Socket Mode error: ${err?.message ?? err}`);
      conn.status('error', String(err?.message ?? err));
    } finally {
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
  if (!session) return { ok: false, error: 'Slack channel is not running.' };

  const op = String(req?.op ?? 'send');
  const target = parseConversationTarget(req?.conversationKey);
  const signal = session.conn.signal;

  if (op === 'send') {
    const text = String(req?.text ?? '');
    const buttons = Array.isArray(req?.buttons) ? req.buttons : [];
    const body = {
      channel: target.channel,
      text,
      ...(target.threadTs ? { thread_ts: target.threadTs } : req?.replyTo ? { thread_ts: String(req.replyTo) } : {}),
      ...(buttons.length > 0 ? { blocks: buildBlocks(text, buttons) } : {}),
    };
    const res = await slackApi(session.apiBase, session.botToken, 'chat.postMessage', body, signal);
    return res.ok
      ? { ok: true, messageId: String(res.payload?.ts ?? '') }
      : { ok: false, statusCode: res.status, retryAfterMs: res.retryAfterMs, error: res.error };
  }

  if (op === 'stream') {
    const phase = String(req?.phase ?? 'update');
    if (phase === 'begin') {
      const threadTs = target.threadTs ?? (req?.replyTo ? String(req.replyTo) : undefined);
      const text = String(req?.text ?? '…');
      // Slack native chat.startStream works in threads; fall back to chat.postMessage + chat.update otherwise.
      if (threadTs) {
        const res = await slackApi(session.apiBase, session.botToken, 'chat.startStream', {
          channel: target.channel,
          thread_ts: threadTs,
          markdown_text: text,
        }, signal);
        if (res.ok && res.payload?.ts) {
          const ts = String(res.payload.ts);
          session.streams.set(ts, { channel: target.channel, ts, totalChars: text.length, fallbackEdit: false });
          return { ok: true, streamId: ts, messageId: ts };
        }
      }
      const fallback = await slackApi(session.apiBase, session.botToken, 'chat.postMessage', {
        channel: target.channel,
        text,
        ...(threadTs ? { thread_ts: threadTs } : {}),
      }, signal);
      if (!fallback.ok) return { ok: false, statusCode: fallback.status, error: fallback.error };
      const ts = String(fallback.payload?.ts ?? '');
      session.streams.set(ts, { channel: target.channel, ts, totalChars: text.length, fallbackEdit: true });
      return { ok: true, streamId: ts, messageId: ts };
    }

    const streamId = String(req?.streamId ?? '');
    const st = session.streams.get(streamId);
    if (!st) return { ok: false, error: 'Unknown Slack streamId.' };

    if (phase === 'update') {
      if (st.fallbackEdit) {
        const res = await slackApi(session.apiBase, session.botToken, 'chat.update', {
          channel: st.channel,
          ts: st.ts,
          text: String(req?.text ?? ''),
        }, signal);
        return res.ok ? { ok: true, streamId } : { ok: false, statusCode: res.status, error: res.error };
      }
      const delta = String(req?.delta ?? '');
      if (!delta) return { ok: true, streamId };
      if (st.totalChars + delta.length > MAX_STREAM_CHARS) {
        return { ok: false, errorCode: 'stream_limit', error: 'Slack stream 12,000 char limit reached.' };
      }
      const res = await slackApi(session.apiBase, session.botToken, 'chat.appendStream', {
        channel: st.channel,
        ts: st.ts,
        markdown_text: delta,
      }, signal);
      if (res.ok) st.totalChars += delta.length;
      return res.ok ? { ok: true, streamId } : { ok: false, statusCode: res.status, error: res.error };
    }

    if (phase === 'end') {
      session.streams.delete(streamId);
      if (st.fallbackEdit) {
        const res = await slackApi(session.apiBase, session.botToken, 'chat.update', {
          channel: st.channel,
          ts: st.ts,
          text: String(req?.text ?? ''),
        }, signal);
        return res.ok ? { ok: true, streamId, messageId: st.ts } : { ok: false, statusCode: res.status, error: res.error };
      }
      const res = await slackApi(session.apiBase, session.botToken, 'chat.stopStream', {
        channel: st.channel,
        ts: st.ts,
      }, signal);
      return res.ok ? { ok: true, streamId, messageId: st.ts } : { ok: false, statusCode: res.status, error: res.error };
    }
  }

  if (op === 'edit') {
    const res = await slackApi(session.apiBase, session.botToken, 'chat.update', {
      channel: target.channel,
      ts: String(req?.messageId ?? ''),
      text: String(req?.text ?? ''),
      blocks: buildBlocks(String(req?.text ?? ''), Array.isArray(req?.buttons) ? req.buttons : []),
    }, signal);
    return res.ok ? { ok: true, messageId: String(req?.messageId ?? '') } : { ok: false, statusCode: res.status, error: res.error };
  }

  if (op === 'react') {
    const res = await slackApi(session.apiBase, session.botToken, 'reactions.add', {
      channel: target.channel,
      timestamp: String(req?.messageId ?? ''),
      name: 'eyes',
    }, signal);
    return { ok: res.ok };
  }

  if (op === 'sendFile') {
    const fileRef = String(req?.fileRef ?? '');
    const fileName = String(req?.fileName ?? 'file.bin');
    const info = await media.inspect(fileRef, { signal });
    const getUrl = await slackApi(session.apiBase, session.botToken, 'files.getUploadURLExternal', {
      filename: fileName,
      length: Number(info?.bytes ?? 0),
    }, signal);
    if (!getUrl.ok || !getUrl.payload?.upload_url || !getUrl.payload?.file_id) {
      return { ok: false, error: getUrl.error ?? 'files.getUploadURLExternal failed.' };
    }
    const upRes = await media.upload(fileRef, {
      url: String(getUrl.payload.upload_url),
      method: 'POST',
      rawBody: true,
      contentType: 'application/octet-stream',
      signal,
    });
    if (upRes.status < 200 || upRes.status >= 300) {
      return { ok: false, statusCode: upRes.status, error: `Slack upload HTTP ${upRes.status}` };
    }
    const comp = await slackApi(session.apiBase, session.botToken, 'files.completeUploadExternal', {
      files: [{ id: String(getUrl.payload.file_id), title: fileName }],
      channel_id: target.channel,
      ...(target.threadTs ? { thread_ts: target.threadTs } : {}),
      ...(req?.caption ? { initial_comment: String(req.caption) } : {}),
    }, signal);
    return comp.ok ? { ok: true, messageId: String(getUrl.payload.file_id) } : { ok: false, error: comp.error };
  }

  return { ok: true, degraded: 'unsupported' };
}

export function activate(ctx) {
  ctx.subscriptions.push(
    channels.register('slack', {
      async verify(input) {
        const appToken = String(input?.appToken ?? input?.credentials?.appToken ?? '').trim();
        const botToken = String(input?.botToken ?? input?.credentials?.botToken ?? '').trim();
        if (!appToken || !botToken) return { ok: false, error: 'App Token and Bot Token are required.' };
        const apiBase = resolveApiBase(input?.settings ?? input);
        const res = await slackApi(apiBase, botToken, 'auth.test', {});
        if (!res.ok) return { ok: false, error: res.error };
        return {
          ok: true,
          accountId: String(res.payload?.user_id ?? res.payload?.bot_id ?? 'slack'),
          displayName: String(res.payload?.user ?? res.payload?.team ?? 'Slack Bot'),
        };
      },

      async start(conn) {
        const session = createSessionState(conn);
        if (!session.appToken || !session.botToken) {
          conn.status('needs_login', 'Slack App Token / Bot Token missing.');
          return;
        }
        activeSessions.set(conn.id, session);
        try {
          await runSocketModeLoop(session);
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

      async webhook(req, conn) {
        let parsed = null;
        try { parsed = JSON.parse(String(req?.body ?? '{}')); } catch { return { status: 400, body: '{"error":"bad json"}' }; }
        if (parsed?.type === 'url_verification' && parsed.challenge) {
          return { status: 200, body: JSON.stringify({ challenge: parsed.challenge }) };
        }
        const session = activeSessions.get(String(req?.connId ?? conn?.id ?? ''));
        if (session && parsed?.type === 'event_callback' && parsed.event) {
          await handleSlackEvent(session, parsed.event, session.conn.signal);
        }
        return { status: 200, body: '{"ok":true}' };
      },

      send: handleSend,
    }),
  );
}
