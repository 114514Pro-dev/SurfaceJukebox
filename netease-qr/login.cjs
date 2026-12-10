'use strict';

const { randomUUID, timingSafeEqual } = require('node:crypto');
const { readFileSync } = require('node:fs');
const { createServer } = require('node:http');
const { homedir } = require('node:os');
const { join } = require('node:path');
const { isMainThread, parentPort, Worker } = require('node:worker_threads');
const { AUDIO_PATH, createAudioRelay } = require('./media.cjs');
const { createSelectionStore, isId, isSelection } = require('./selection.cjs');

const ADDRESS = '127.0.0.1';
const portSetting = process.env.GMP_NETEASE_BRIDGE_PORT ?? '18766';
if (!/^\d{1,5}$/.test(portSetting) || Number(portSetting) < 1 || Number(portSetting) > 65535)
  throw new Error('网易云连接端口无效。');
const PORT = Number(portSetting);
const HOST = `${ADDRESS}:${PORT}`;
const ORIGIN = new URL(`http://${HOST}`).origin;
const STATES = new Set(['waiting', 'scanned', 'expired', 'authorized']);
const ACTIONS = new Set(['/begin', '/check', '/tracks', '/play', '/selection', '/refresh']);
const MAX_SELECTION_BYTES = 256 * 1024;
const MEDIA_DOMAIN = 'music.126.net';
const TOKEN = /^[A-Za-z0-9_-]{32,}$/;
const GAME_TRACKS = /^\/game\/tracks\/([1-9][0-9]{0,127})$/;
const GAME_RESOLVE = /^\/game\/resolve\/([1-9][0-9]{0,127})\/([1-9][0-9]{0,127})$/;

function publicId(value) {
  if (Number.isSafeInteger(value)) value = String(value);
  if (typeof value !== 'string' || !value || value.length > 128 || /\s|[\x00-\x1f\x7f]/.test(value)) throw new Error();
  return value;
}

function publicText(value) {
  if (typeof value !== 'string') throw new Error();
  return value;
}

function mediaUrl(value) {
  const url = new URL(publicText(value));
  if (url.protocol !== 'https:' || url.username || url.password || url.port ||
      (url.hostname !== MEDIA_DOMAIN && !url.hostname.endsWith(`.${MEDIA_DOMAIN}`))) throw new Error();
  return url.href;
}

function headerId(value) {
  if (typeof value !== 'string') throw new Error();
  return publicId(decodeURIComponent(value));
}

const publicPlaylists = (playlists) => playlists.map(({ id, name }) => ({ id: publicId(id), name: publicText(name) }));
const publicTracks = (tracks) => tracks.map(({ id, name, artist }) => ({
  id: publicId(id), name: publicText(name), artist: publicText(artist),
}));

async function runSessionAction(session, { action, playlistId, trackId }) {
  try {
    if (action.startsWith('game-')) {
      const result = await session.game(action.slice(5), playlistId, trackId);
      if (['expired', 'missing', 'playlist-missing'].includes(result.state)) return { state: result.state };
      if (action === 'game-playlists') return { playlists: publicPlaylists(result.playlists) };
      if (action === 'game-tracks') return { tracks: publicTracks(result.tracks) };
      if (action === 'game-resolve') return { url: mediaUrl(result.url), lrc: result.lrc, tlyric: result.tlyric };
      throw new Error();
    }
    if (action === 'begin') {
      const { image } = await session.begin();
      if (typeof image !== 'string' || !/^data:image\/png;base64,[A-Za-z0-9+/]+=*$/.test(image)) throw new Error();
      return { image };
    }
    if (action === 'tracks') {
      const { tracks } = await session.tracks(playlistId);
      return { tracks: publicTracks(tracks) };
    }
    if (action === 'play') {
      const { url } = await session.play(playlistId, trackId);
      return { url: mediaUrl(url) };
    }
    if (action === 'check' || action === 'refresh') {
      const { state, uid, playlists } = await session[action]();
      if (!STATES.has(state) || (state === 'authorized' && !isId(uid))) throw new Error();
      return state === 'authorized' ? { state, uid, playlists: publicPlaylists(playlists) } : { state };
    }
  } catch {
    if ((action === 'tracks' || action === 'play') && (await session.check().catch(() => null))?.state === 'expired') {
      return { state: 'expired' };
    }
  }
  return null;
}

function createWorkerSession(resetLogin) {
  let worker;
  let pending;

  return function callSession(message) {
    if (!worker) {
      // Upstream can log entire responses. Drain its output instead of forwarding it.
      const env = { ...process.env };
      delete env.GMP_NETEASE_BRIDGE_TOKEN;
      delete env.GMP_NETEASE_SELECTION_PATH;
      const instance = new Worker(__filename, { stdout: true, stderr: true, env });
      instance.stdout.resume();
      instance.stderr.resume();
      const disconnected = () => {
        if (worker !== instance) return;
        worker = undefined;
        resetLogin();
        pending?.(null);
      };
      instance.on('error', disconnected);
      instance.on('exit', disconnected);
      instance.on('message', (result) => {
        if (worker === instance) pending?.(result);
      });
      worker = instance;
    }

    const instance = worker;
    return new Promise((resolve) => {
      const timeout = setTimeout(() => {
        worker = undefined;
        resetLogin();
        void instance.terminate().then(() => finish(null), () => finish(null));
      }, message.action === 'tracks' || message.action === 'refresh' || message.action.startsWith('game-') ? 180_000 : 30_000);
      const finish = (result) => {
        clearTimeout(timeout);
        pending = undefined;
        resolve(result);
      };
      pending = finish;
      try {
        instance.postMessage(message);
      } catch {
        finish(null);
      }
    });
  };
}

function json(res, status, value) {
  res.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8' });
  res.end(JSON.stringify(value));
}

async function readSelection(req) {
  if (!/^application\/json(?:\s*;\s*charset=utf-8)?$/i.test(req.headers['content-type'] ?? '')) return { status: 415 };
  if (Number(req.headers['content-length']) > MAX_SELECTION_BYTES) return { status: 413 };
  const chunks = [];
  let size = 0;
  try {
    for await (const chunk of req.iterator({ destroyOnReturn: false })) {
      size += chunk.length;
      if (size > MAX_SELECTION_BYTES) return { status: 413 };
      chunks.push(chunk);
    }
    const body = JSON.parse(Buffer.concat(chunks).toString('utf8'));
    if (!body || Object.keys(body).length !== 1 || !isSelection(body.playlistIds)) return { status: 400 };
    return { ids: body.playlistIds };
  } catch {
    return { status: 400 };
  }
}

function createRequestHandler({ bridgeToken, startSession = createWorkerSession, audioOptions,
  selectionPath = process.env.GMP_NETEASE_SELECTION_PATH || join(homedir(), '.gmp-netease-qr', `allowed-playlists-${PORT}.json`),
} = {}) {
  const store = createSelectionStore(selectionPath);
  const token = typeof bridgeToken === 'string' && TOKEN.test(bridgeToken) ? Buffer.from(bridgeToken) : null;
  const page = readFileSync(join(__dirname, 'login.html'), 'utf8').replace('__AUTHORIZED_HINT__', token
    ? '登录成功。勾选并保存要共享到游戏的歌单；也可以在此试听。'
    : '登录成功。');
  const audio = createAudioRelay(audioOptions);
  let active;
  let busy = false;
  const resetLogin = () => {
    active = undefined;
    audio.reset();
  };
  const callSession = startSession(resetLogin);
  const busyError = { error: '上一项操作仍在进行，请稍后重试。' };
  const gameLoginError = { error: '请先扫码登录并重新读取歌单。' };
  const adminLoginError = { error: '本次登录已失效，请重新生成二维码。' };
  const missing = { error: '未在游戏可用歌单中找到此内容。' };

  function updateGameCatalog(playlists, forceRevision = false) {
    const visible = playlists.filter(({ id }) => active.selection.has(id));
    const previous = active.gamePlaylists;
    const visibleIds = new Set(visible.map(({ id }) => id));
    for (const id of active.selection) {
      if (!visibleIds.has(id)) audio.revoke(id);
    }
    if (forceRevision || visible.length !== previous.length ||
        visible.some(({ id, name }, index) => id !== previous[index].id || name !== previous[index].name)) {
      active.revision = randomUUID();
    }
    active.gamePlaylists = visible;
  }

  function adminCatalog() {
    const { playlists, selection } = active;
    return { state: 'authorized', playlists, allowedPlaylistIds: playlists.filter(({ id }) => selection.has(id)).map(({ id }) => id) };
  }

  async function handleGame(req, res) {
    if (Object.keys(req.headers).some((name) => name === 'origin' || name.startsWith('sec-fetch-'))) {
      return json(res, 403, { error: '此接口仅供本机游戏服务使用。' });
    }
    // FFmpeg only receives the single-track capability, never account credentials.
    if (req.url.startsWith(AUDIO_PATH)) return audio.serve(req, res, active?.gameId, active?.selection, json);
    const bearer = req.headersDistinct.authorization;
    const presented = bearer?.length === 1 && /^Bearer ([A-Za-z0-9_-]{32,})$/i.exec(bearer[0]);
    if (!token || !presented || presented[1].length !== token.length ||
        !timingSafeEqual(token, Buffer.from(presented[1]))) {
      res.setHeader('WWW-Authenticate', 'Bearer');
      return json(res, 401, { error: '游戏服务凭据无效。' });
    }
    if (req.method !== 'GET') {
      res.setHeader('Allow', 'GET');
      return json(res, 405, { error: '请求方式不受支持。' });
    }
    const playlists = req.url === '/game/playlists';
    const tracks = GAME_TRACKS.exec(req.url);
    const resolve = GAME_RESOLVE.exec(req.url);
    if (!playlists && !tracks && !resolve) return json(res, 404, { error: '页面不存在。' });
    const generation = active?.gameId;
    if (!generation || (!playlists && req.headers['x-game-session'] !== generation)) {
      return json(res, 401, gameLoginError);
    }
    const playlistId = (tracks ?? resolve)?.[1];
    if (playlistId && !active.selection.has(playlistId)) return json(res, 404, missing);
    if (busy) return json(res, 409, busyError);

    const action = playlists ? 'game-playlists' : tracks ? 'game-tracks' : 'game-resolve';
    const trackId = resolve?.[2];
    const error = { error: resolve ? '此歌曲暂时无法播放。' : '暂时无法读取网易云音乐。' };
    busy = true;
    try {
      const result = await callSession({ action, playlistId, trackId });
      if (!result) return json(res, 502, error);
      if (result.state === 'expired') {
        resetLogin();
        return json(res, 401, gameLoginError);
      }
      if (active?.gameId !== generation) return json(res, 401, gameLoginError);
      if (playlistId && !active.selection.has(playlistId)) return json(res, 404, missing);
      if (result.state === 'playlist-missing') {
        audio.revoke(playlistId);
        if (active.gamePlaylists.some(({ id }) => id === playlistId)) {
          active.gamePlaylists = active.gamePlaylists.filter(({ id }) => id !== playlistId);
          active.revision = randomUUID();
        }
        return json(res, 404, missing);
      }
      if (result.state === 'missing') return json(res, 404, missing);
      if (resolve) {
        if (res.destroyed) return;
        const streamPath = audio.issue(result.url, generation, playlistId);
        if (!streamPath) return json(res, 503, { error: '音频服务繁忙，请稍后重试。' });
        return json(res, 200, { streamPath, lrc: result.lrc, tlyric: result.tlyric });
      }
      if (playlists) {
        updateGameCatalog(result.playlists);
        return json(res, 200, { session: generation, revision: active.revision, playlists: active.gamePlaylists });
      }
      return json(res, 200, result);
    } catch {
      return json(res, 502, error);
    } finally {
      busy = false;
    }
  }

  return async (req, res) => {
    res.setHeader('Cache-Control', 'no-store');
    res.setHeader('X-Content-Type-Options', 'nosniff');
    res.setHeader('Referrer-Policy', 'no-referrer');

    const host = req.headersDistinct.host;
    if (host?.length !== 1 || (host[0] !== HOST && !(PORT === 80 && host[0] === ADDRESS)))
      return json(res, 403, { error: '访问地址不正确。' });
    if (req.url.startsWith('/game/')) {
      res.setHeader('Content-Security-Policy', "default-src 'none'; frame-ancestors 'none'; sandbox");
      return handleGame(req, res);
    }
    const nonce = randomUUID();
    res.setHeader('Content-Security-Policy', `default-src 'none'; script-src 'nonce-${nonce}'; style-src 'nonce-${nonce}'; img-src data:; connect-src 'self'; media-src https://${MEDIA_DOMAIN} https://*.${MEDIA_DOMAIN}; base-uri 'none'; form-action 'none'; frame-ancestors 'none'`);
    if (req.url === '/') {
      if (req.method !== 'GET') {
        res.setHeader('Allow', 'GET');
        return json(res, 405, { error: '请求方式不受支持。' });
      }
      if (req.headers['sec-fetch-site'] === 'cross-site' || req.headers['sec-fetch-site'] === 'same-site') {
        return json(res, 403, { error: '请直接打开本机管理页。' });
      }
      res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
      return res.end(page.replaceAll('__CSP_NONCE__', nonce));
    }
    if (!ACTIONS.has(req.url)) return json(res, 404, { error: '页面不存在。' });
    if (req.method !== 'POST') {
      res.setHeader('Allow', 'POST');
      return json(res, 405, { error: '请求方式不受支持。' });
    }
    const origin = req.headersDistinct.origin;
    const fetchSite = req.headersDistinct['sec-fetch-site'];
    if (origin?.length !== 1 || origin[0] !== ORIGIN || (fetchSite && (fetchSite.length !== 1 || fetchSite[0] !== 'same-origin'))) {
      return json(res, 403, { error: '请从本机管理页发起请求。' });
    }

    const action = req.url.slice(1);
    const media = action === 'tracks' || action === 'play';
    const begin = action === 'begin';
    const save = action === 'selection';
    const manage = save || action === 'refresh';
    const attempt = active;
    const attemptHeader = req.headersDistinct['x-qr-attempt'];
    if (!begin && (!attempt || attemptHeader?.length !== 1 || attemptHeader[0] !== attempt.id)) {
      return media || manage ? json(res, 403, adminLoginError) : json(res, 200, { state: 'expired' });
    }
    if (manage && !attempt.uid) return json(res, 403, adminLoginError);
    if (busy) return json(res, 409, busyError);

    let selection;
    if (save) {
      selection = await readSelection(req);
      if (res.destroyed) return;
      if (!selection.ids) {
        req.resume();
        return json(res, selection.status, { error: '请提交有效的歌单编号列表。' });
      }
      if (active !== attempt) return json(res, 403, adminLoginError);
      if (busy) return json(res, 409, busyError);
    }
    let playlistId;
    let trackId;
    if (media) {
      if (!attempt.uid) return json(res, 403, adminLoginError);
      try {
        playlistId = headerId(req.headers['x-playlist-id']);
        if (action === 'play') trackId = headerId(req.headers['x-track-id']);
      } catch {
        return json(res, 400, { error: '歌单或歌曲标识不正确。' });
      }
      if (!attempt.playlists.some(({ id }) => id === playlistId)) {
        return json(res, 403, { error: '此歌单不在你的账号歌单中。' });
      }
    }

    busy = true;
    if (begin) resetLogin();
    const error = { error: save ? '暂时无法保存游戏歌单。' : manage ? '暂时无法刷新歌单。' :
      action === 'tracks' ? '暂时无法读取歌曲。' : action === 'play' ? '此歌曲暂时无法播放。' : '暂时无法完成登录操作。' };
    try {
      const result = await callSession({ action: manage ? 'refresh' : action, playlistId, trackId });
      if (!result) return json(res, 502, error);
      if (result.state === 'expired' || (!begin && active !== attempt) ||
          (result.state === 'authorized' && attempt?.uid && result.uid !== attempt.uid)) {
        resetLogin();
        return media || manage ? json(res, 403, adminLoginError) : json(res, 200, { state: 'expired' });
      }
      if (begin) {
        active = { id: randomUUID() };
        res.setHeader('X-QR-Attempt', active.id);
      } else if (result.state === 'authorized') {
        if (!attempt.uid) {
          attempt.uid = result.uid;
          // Fail closed on an unreadable store; browser playback is independent.
          try { attempt.selection = store.load(result.uid); } catch { attempt.selection = new Set(); }
          attempt.gamePlaylists = [];
          attempt.revision = randomUUID();
          // Preserve the game generation while changing the selection or refreshing.
          if (token) attempt.gameId = randomUUID();
          updateGameCatalog(result.playlists);
        }
        attempt.playlists = result.playlists;
        if (manage) {
          updateGameCatalog(result.playlists, !save);
          if (save) {
            if (res.destroyed) return;
            const available = new Set(result.playlists.map(({ id }) => id));
            if (!selection.ids.every((id) => available.has(id))) {
              return json(res, 400, { error: '歌单已变化，请刷新后重新选择。' });
            }
            // Commit first. A failed write never changes the live selection.
            store.save(attempt.uid, selection.ids);
            const next = new Set(selection.ids);
            for (const id of attempt.selection) {
              if (!next.has(id)) audio.revoke(id);
            }
            attempt.selection = next;
            updateGameCatalog(result.playlists, true);
          }
        }
        return json(res, 200, adminCatalog());
      }
      return json(res, 200, result);
    } catch {
      return json(res, 502, error);
    } finally {
      busy = false;
    }
  };
}

if (!isMainThread) {
  const { createSession } = require('./session.cjs');
  const api = require('@neteasecloudmusicapienhanced/api');
  const session = createSession(api);
  parentPort.on('message', async (message) => parentPort.postMessage(await runSessionAction(session, message)));
} else if (require.main === module) {
  const server = createServer(createRequestHandler({ bridgeToken: process.env.GMP_NETEASE_BRIDGE_TOKEN }));
  server.on('error', () => {
    console.error(`无法启动本机管理页：${ORIGIN}`);
    process.exitCode = 1;
  });
  server.listen(PORT, ADDRESS, () => console.log(`网易云音乐扫码登录：${ORIGIN}/`));
}

module.exports = { createRequestHandler, runSessionAction };
