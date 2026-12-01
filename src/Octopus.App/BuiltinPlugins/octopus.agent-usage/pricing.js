// Model prices for the cost estimate of the usage history (design/plugins/12 §10), in USD per million tokens.
//
// The host syncs them from models.dev at most once a day and answers for the models we name (agents.modelPrices):
// the whole catalog is far more than a plugin turn can parse. Prices are cached here per sync; a new sync (another
// `syncedAt`) refreshes current prices without overwriting historical snapshots already recorded by history.js.
//
// A subscription is not billed per token: for one, the estimate is what the same work would cost through the API.

import { agents } from 'octopus';

const MAX_MODELS = 500;

/** model id → prices, or null when the host knows none. */
const cache = new Map();
/** { source: 'models.dev' | 'builtin', syncedAt?, count, syncing, error? } from the host's last answer. */
let info = { source: 'builtin', count: 0 };
let answered = false;

async function fetchBatch(models, refresh) {
  if (models.length === 0) return await agents.modelPrices([], { refresh });
  let lastAnswer;
  const merged = {};
  for (let i = 0; i < models.length; i += MAX_MODELS) {
    const slice = models.slice(i, i + MAX_MODELS);
    const ans = await agents.modelPrices(slice, { refresh: refresh && i === 0 });
    lastAnswer = ans;
    Object.assign(merged, ans.prices ?? {});
  }
  return { ...lastAnswer, prices: merged };
}

/**
 * Makes sure the current prices of these models are known, asking the host for missing ones (or refreshing all known
 * models when `refresh` or a sync change occurs). Returns true when the host's sync version changed since the last
 * answer. Historical snapshots in history.js stay preserved; callers can compare current prices against snapshots.
 */
export async function ensurePrices(models, { refresh = false, check = false } = {}) {
  const unique = [...new Set((models ?? []).filter(m => typeof m === 'string' && m.length > 0))];
  const missing = unique.filter(m => !cache.has(m));
  // `check`: ask even with nothing missing, to learn whether the host synced since.
  if (missing.length === 0 && !refresh && !check) return false;

  const prevKeys = [...cache.keys()];
  const toAsk = refresh ? [...new Set([...prevKeys, ...unique])] : missing;

  let answer;
  try {
    answer = await fetchBatch(toAsk, refresh);
  } catch (e) {
    info = { ...info, error: e?.message ?? String(e) };
    for (const m of missing) cache.set(m, null);
    return false;
  }

  const nextSyncedAt = answer.syncedAt ?? undefined;
  const nextSource = answer.source ?? 'builtin';
  // The first sync after answers from the built-in table is a change too.
  const changed = answered && (nextSyncedAt !== info.syncedAt || nextSource !== info.source);
  answered = true;
  info = {
    source: nextSource,
    syncedAt: nextSyncedAt,
    count: answer.count ?? 0,
    syncing: !!answer.syncing,
    error: answer.error ?? undefined,
  };

  if (changed) cache.clear();
  for (const [model, price] of Object.entries(answer.prices ?? {})) cache.set(model, price ?? null);

  // If the catalog version changed during a non-refresh check, repopulate previously known models with current prices.
  if (changed && !refresh && prevKeys.length > 0) {
    const needRefetch = prevKeys.filter(m => !cache.has(m));
    if (needRefetch.length > 0) {
      try {
        const refetched = await fetchBatch(needRefetch, false);
        for (const [model, price] of Object.entries(refetched.prices ?? {})) cache.set(model, price ?? null);
      } catch (e) {
        info = { ...info, error: e?.message ?? String(e) };
      }
    }
  }

  return changed;
}

/** Where the current prices come from, for the history tab's footnote and snapshot comparisons. */
export function priceSource() {
  return { ...info };
}

/** The currently cached price entry for `model`, `null` when unknown to the host, or `undefined` if not queried yet. */
export function priceOf(model) {
  return cache.get(model);
}

/**
 * The estimated cost in USD for an explicit price entry and token counts, or undefined when `price` is null/undefined.
 * A reply whose prompt (input and cache) passes the model's context tier is priced at the tier. The 1-hour cache write
 * costs twice the input price (Anthropic); the 5-minute one the listed cache write price.
 */
export function costAtPrice(price, { input = 0, output = 0, cacheRead = 0, cacheWrite5m = 0, cacheWrite1h = 0, promptSize } = {}) {
  if (!price) return undefined;
  const prompt = promptSize ?? (input + cacheRead + cacheWrite5m + cacheWrite1h);
  const p = price.tier && prompt > price.tier.size ? price.tier : price;
  return (input * p.input + output * p.output + cacheRead * p.cacheRead + cacheWrite5m * p.cacheWrite + cacheWrite1h * p.input * 2) / 1e6;
}

/** The estimated cost in USD of one reply at current cached prices, or undefined when its model has no price. */
export function costOf(model, tokens) {
  return costAtPrice(cache.get(model), tokens);
}

/** Deep structural comparison of two price entries (treating null and undefined as equal). */
export function samePrice(a, b) {
  if (!a && !b) return true;
  if (!a || !b) return false;
  if (a.input !== b.input || a.output !== b.output || a.cacheRead !== b.cacheRead || a.cacheWrite !== b.cacheWrite) return false;
  if (!a.tier && !b.tier) return true;
  if (!a.tier || !b.tier) return false;
  return a.tier.size === b.tier.size
    && a.tier.input === b.tier.input
    && a.tier.output === b.tier.output
    && a.tier.cacheRead === b.tier.cacheRead
    && a.tier.cacheWrite === b.tier.cacheWrite;
}
