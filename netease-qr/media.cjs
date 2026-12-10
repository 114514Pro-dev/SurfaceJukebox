'use strict';

const { randomUUID } = require('node:crypto');
const https = require('node:https');
const { pipeline } = require('node:stream/promises');

const AUDIO_PATH = '/game/audio/';
const AUDIO_ROUTE = /^\/game\/audio\/([a-f0-9]{8}-[a-f0-9]{4}-4[a-f0-9]{3}-[89ab][a-f0-9]{3}-[a-f0-9]{12})$/;
const CDN_HOST = /^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)*music\.126\.net$/;
const REDIRECT = new Set([301, 302, 303, 307, 308]);
const MAX_REDIRECTS = 3;
const RANGE = /^bytes=(?:\d{1,20}-\d{0,20}|-\d{1,20})$/i;

class MediaTimeout extends Error {}

function cdnUrl(value, base) {
  if (typeof value !== 'string' || !value || /[\s\x00-\x1f\x7f\\]/.test(value) ||
      ((!base || /^[a-z][a-z\d+.-]*:/i.test(value)) && !/^https:\/\/[^/]/i.test(value))) throw new Error();
  const authority = /^(?:https:)?\/\/([^/?#]*)/i.exec(value);
  if (authority && (!authority[1] || authority[1].includes('@'))) throw new Error();
  const url = new URL(value, base);
  if (url.protocol !== 'https:' || url.username || url.password || url.port || !CDN_HOST.test(url.hostname)) throw new Error();
  return url;
}

function requestHop(requestCdn, url, method, headers, signal, idleMs) {
  return new Promise((resolve, reject) => {
    const request = requestCdn(url, { method, headers, signal, agent: false }, resolve);
    request.on('error', reject);
    request.setTimeout(idleMs, () => request.destroy(new MediaTimeout()));
    request.end();
  });
}

async function openAudio(requestCdn, url, method, headers, signal, idleMs) {
  for (let hops = 0; ; hops++) {
    signal.throwIfAborted();
    const response = await requestHop(requestCdn, url, method, headers, signal, idleMs);
    if (!REDIRECT.has(response.statusCode)) return response;
    response.destroy();
    if (hops === MAX_REDIRECTS || response.headersDistinct.location?.length !== 1) throw new Error();
    url = cdnUrl(response.headers.location, url);
  }
}

function responseHeaders(upstream) {
  const status = upstream.statusCode;
  const { 'content-length': length, 'content-type': type, 'content-range': range,
    'accept-ranges': accept, 'content-encoding': encoding } = upstream.headers;
  const headers = {};
  if (accept === 'bytes' || accept === 'none') headers['Accept-Ranges'] = accept;
  if (status === 416) {
    if (!/^bytes \*\/\d+$/.test(range ?? '')) throw new Error();
    // Never relay CDN error bodies (they may include request details).
    return { ...headers, 'Content-Range': range, 'Content-Length': '0' };
  }
  if ((status !== 200 && status !== 206) || (encoding && encoding !== 'identity')) throw new Error();
  if (status === 206) {
    if (!/^bytes \d+-\d+\/(?:\d+|\*)$/.test(range ?? '')) throw new Error();
    headers['Content-Range'] = range;
  }
  if (length !== undefined) headers['Content-Length'] = length;
  headers['Content-Type'] = /^[\w.+-]+\/[\w.+-]+$/.test(type ?? '') ? type : 'application/octet-stream';
  return headers;
}

function createAudioRelay({ requestCdn = https.request, ticketMs = 120_000, maxTickets = 64,
  maxTransfers = 8, idleMs = 15_000, transferMs = 180_000, now = Date.now } = {}) {
  const tickets = new Map();
  const transfers = new Map();

  function forget(id) {
    clearTimeout(tickets.get(id)?.timer);
    tickets.delete(id);
  }

  function reset() {
    for (const id of tickets.keys()) forget(id);
    for (const transfer of transfers.keys()) transfer.abort();
  }

  function revoke(playlistId) {
    for (const [id, ticket] of tickets) {
      if (ticket.playlistId === playlistId) forget(id);
    }
    for (const [transfer, id] of transfers) {
      if (id === playlistId) transfer.abort();
    }
  }

  function issue(value, generation, playlistId) {
    const url = cdnUrl(value);
    const time = now();
    for (const [id, ticket] of tickets) {
      if (ticket.expires <= time) forget(id);
    }
    if (tickets.size >= maxTickets) return null;
    const id = randomUUID();
    const timer = setTimeout(() => forget(id), ticketMs);
    timer.unref();
    tickets.set(id, { url, generation, playlistId, expires: time + ticketMs, timer });
    return `${AUDIO_PATH}${id}`;
  }

  async function serve(req, res, generation, selection, json) {
    if (req.method !== 'GET' && req.method !== 'HEAD') {
      res.setHeader('Allow', 'GET, HEAD');
      return json(res, 405, { error: '请求方式不受支持。' });
    }
    const id = AUDIO_ROUTE.exec(req.url)?.[1];
    const ticket = tickets.get(id);
    const expired = ticket && ticket.expires <= now();
    if (expired) forget(id);
    if (!generation || !ticket || expired || ticket.generation !== generation || !selection?.has(ticket.playlistId)) {
      return json(res, 404, { error: '音频票据无效，请重新点播。' });
    }
    const ranges = req.headersDistinct.range;
    if (ranges && (ranges.length !== 1 || !RANGE.test(ranges[0]))) {
      return json(res, 400, { error: '只支持单一字节范围。' });
    }
    if (transfers.size >= maxTransfers) return json(res, 503, { error: '音频服务繁忙，请稍后重试。' });
    if (res.destroyed) return;

    const transfer = new AbortController();
    const deadline = AbortSignal.timeout(transferMs);
    const signal = AbortSignal.any([transfer.signal, deadline]);
    const cancel = () => transfer.abort();
    transfers.set(transfer, ticket.playlistId);
    res.once('close', cancel);
    const headers = { 'Accept-Encoding': 'identity' };
    if (ranges) headers.Range = ranges[0];
    let upstream;
    try {
      upstream = await openAudio(requestCdn, ticket.url, req.method, headers, signal, idleMs);
      signal.throwIfAborted();
      res.writeHead(upstream.statusCode, responseHeaders(upstream));
      if (req.method === 'HEAD' || upstream.statusCode === 416) return res.end();
      await pipeline(upstream, res, { signal });
    } catch (error) {
      // Never include upstream errors, headers or signed URLs in the response/logs.
      if (res.destroyed) return;
      if (transfer.signal.aborted || res.headersSent) return res.destroy();
      const timedOut = deadline.aborted || error instanceof MediaTimeout;
      return json(res, timedOut ? 504 : 502, { error: timedOut ? '音频读取超时。' : '暂时无法读取音频。' });
    } finally {
      upstream?.destroy();
      res.off('close', cancel);
      transfers.delete(transfer);
    }
  }

  return { issue, serve, revoke, reset };
}

module.exports = { AUDIO_PATH, createAudioRelay };
