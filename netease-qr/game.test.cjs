'use strict';

const assert = require('node:assert/strict');
const http = require('node:http');
const { mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } = require('node:fs');
const { tmpdir } = require('node:os');
const { dirname, join } = require('node:path');
const test = require('node:test');
const { createRequestHandler, runSessionAction } = require('./login.cjs');
const { createSession } = require('./session.cjs');

const host = '127.0.0.1:18766';
const token = 'game_fixture_TOKEN-12345678901234567890';
const auth = { Authorization: `Bearer ${token}` };
const playlistId = '90071992547409931234';
const trackId = '90071992547409931235';
const otherPlaylistId = '90071992547409931236';
const url = 'https://m801.music.126.net/music.mp3?signature=fixture';
const trackRoute = `/game/tracks/${playlistId}`;
const resolveRoute = `/game/resolve/${playlistId}/${trackId}`;
const ok = (body) => ({ status: 200, body });

function assertTicket(res) {
  assert.equal(res.status, 200);
  assert.equal(res.headers['cache-control'], 'no-store');
  assert.deepEqual(Object.keys(res.body), ['streamPath']);
  assert.match(res.body.streamPath, /^\/game\/audio\/[a-f0-9]{8}-[a-f0-9]{4}-4[a-f0-9]{3}-[89ab][a-f0-9]{3}-[a-f0-9]{12}$/);
  return res.body.streamPath;
}

async function listen(t, server) {
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  t.after(() => new Promise((resolve, reject) => {
    server.close((error) => error ? reject(error) : resolve());
    server.closeAllConnections();
  }));
}

async function mockCdn(t, handler) {
  const server = http.createServer(handler);
  await listen(t, server);
  const calls = [];
  return {
    calls,
    requestCdn(target, options, callback) {
      calls.push(target.href);
      return http.request({ ...options, hostname: '127.0.0.1', port: server.address().port,
        path: target.pathname + target.search }, callback);
    },
  };
}

async function setup(t, bridgeToken = token, audioOptions, selectionPath) {
  if (!selectionPath) {
    const directory = mkdtempSync(join(tmpdir(), 'gmp-selection-'));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    selectionPath = join(directory, 'selection.json');
  }
  const state = {
    uid: 42, statusCalls: 0, playlistCalls: 0, trackCalls: 0, songCalls: 0, sessionCalls: 0,
    playlist: [{ id: playlistId, name: '歌单', private: 'not public' }],
    trackIds: [{ id: trackId }],
  };
  const session = createSession({
    login_qr_key: async () => ok({ code: 200, data: { unikey: 'test-key' } }),
    login_qr_create: async () => ok({ code: 200, data: { qrimg: 'data:image/png;base64,YQ==' } }),
    login_qr_check: async () => ok({ code: 803, cookie: 'MUSIC_U=fixture' }),
    login_status: async () => {
      state.statusCalls++;
      if (state.expired) return { status: 301 };
      return ok({ data: { code: 200, account: { id: state.uid } } });
    },
    user_playlist: async () => {
      state.playlistCalls++;
      if (state.failPlaylists) throw new Error('private upstream error');
      return ok({ code: 200, playlist: state.playlist });
    },
    playlist_detail: async () => {
      state.trackCalls++;
      return ok({ code: 200, playlist: { trackIds: state.trackIds } });
    },
    song_detail: async () => ok({ code: 200, songs: [{ id: trackId, name: state.trackName ?? '歌曲', ar: [{ name: '艺人' }] }] }),
    lyric: async () => state.lyrics?.(),
    song_url_v1: async () => {
      state.songCalls++;
      if (state.songGate) await state.songGate();
      return ok({ code: 200, data: [{ id: trackId, code: 200, url: state.url ?? url, freeTrialInfo: state.trial }] });
    },
  });
  const server = http.createServer(createRequestHandler({
    bridgeToken,
    audioOptions,
    selectionPath,
    startSession(resetLogin) {
      state.disconnectWorker = () => { session.logout(); resetLogin(); };
      return (message) => { state.sessionCalls++; return runSessionAction(session, message); };
    },
  }));
  // Exercise HTTP with a fake upstream on an ephemeral port; do not touch the live listener.
  await listen(t, server);

  function open(path, { method = 'GET', headers = {} } = {}) {
    return http.request({ host: '127.0.0.1', port: server.address().port, path, method, headers: { Host: host, ...headers } });
  }
  function request(path, options = {}) {
    return new Promise((resolve, reject) => {
      const req = open(path, options);
      req.on('response', (res) => {
        const chunks = [];
        res.on('data', (data) => chunks.push(data));
        res.on('error', reject);
        res.on('end', () => {
          try {
            const raw = Buffer.concat(chunks);
            const isJson = raw.length > 0 && res.headers['content-type']?.startsWith('application/json');
            const body = options.binary ? raw : isJson ? JSON.parse(raw) : raw.toString();
            resolve({ status: res.statusCode, headers: res.headers, body });
          } catch (error) { reject(error); }
        });
      });
      req.on('error', reject);
      req.end(options.body);
    });
  }
  const post = (path, headers, body) => request(path, { method: 'POST', body, headers: { Origin: `http://${host}`, ...headers } });
  const save = (attempt, playlistIds, headers) => post('/selection', {
    'X-QR-Attempt': attempt, 'Content-Type': 'application/json', ...headers,
  }, JSON.stringify({ playlistIds }));
  async function login() {
    const begin = await post('/begin');
    assert.equal(begin.status, 200);
    const attempt = begin.headers['x-qr-attempt'];
    assert.ok(attempt);
    const check = await post('/check', { 'X-QR-Attempt': attempt });
    assert.equal(check.status, 200);
    assert.equal(check.body.state, 'authorized');
    assert.equal(check.body.uid, undefined);
    return attempt;
  }
  async function authorize() {
    const attempt = await login();
    assert.equal((await save(attempt, [playlistId])).status, 200);
    return attempt;
  }
  const game = (path, id) => request(path, { headers: id === undefined ? auth : { ...auth, 'X-Game-Session': id } });
  async function resolveAudio() {
    const { body: { session: id } } = await game('/game/playlists');
    assert.ok(id);
    return assertTicket(await game(resolveRoute, id));
  }
  return { state, request, post, save, login, authorize, game, open, resolveAudio, selectionPath };
}

test('only entitled game resolves get optional timed original and translated lyrics', async t => {
  const { state, authorize, game } = await setup(t);
  await authorize();
  const id = (await game('/game/playlists')).body.session;
  let calls = 0;
  state.lyrics = () => {
    calls++;
    return ok({ code: 200, lrc: { lyric: '[00:01]a' }, tlyric: { lyric: '[00:01]b' } });
  };
  await game('/game/resolve/1/2', id);
  await game(`/game/resolve/${playlistId}/2`, id);
  assert.equal(calls, 0);
  const res = await game(resolveRoute, id);
  assert.equal(calls, 1);
  assert.equal(res.body.lrc, '[00:01]a');
  assert.equal(res.body.tlyric, '[00:01]b');
  state.lyrics = () => new Promise(() => {});
  assertTicket(await game(resolveRoute, id));
});

test('game HTTP rejects browser requests, unexpected host, invalid credentials, and non-GET methods', async (t) => {
  const { request, game, state } = await setup(t);
  const route = '/game/playlists';
  for (const headers of [{ Origin: `http://${host}` }, { Origin: '' }, { 'Sec-Fetch-Site': 'none' }, { 'Sec-Fetch-Test': '' }, { Host: 'localhost:18766' }]) {
    const res = await request(route, { headers: { ...auth, ...headers } });
    assert.equal(res.status, 403);
    assert.equal(res.headers['access-control-allow-origin'], undefined);
  }
  for (const headers of [{}, { Authorization: 'Bearer short' }, { Authorization: `Bearer ${token.toUpperCase()}` },
    { Authorization: [auth.Authorization, auth.Authorization] }]) {
    assert.equal((await request(route, { headers })).status, 401);
  }
  const rejected = await request(route, { headers: auth, method: 'POST' });
  assert.equal(rejected.status, 405);
  assert.equal(rejected.headers.allow, 'GET');
  assert.equal((await game('/game/resolve/1/2?extra=1')).status, 404);
  assert.equal((await game(route)).status, 401);
  assert.equal(state.sessionCalls, 0);
});

test('missing or invalid configuration leaves the original browser login and playback available', async (t) => {
  for (const disabled of [null, '', 'x'.repeat(31), 'x'.repeat(32) + '+']) {
    const { game, request, login, post, state } = await setup(t, disabled);
    const page = await request('/');
    assert.equal(page.status, 200);
    assert.match(page.body, /登录成功。/);
    assert.doesNotMatch(page.body, /__AUTHORIZED_HINT__|回到游戏内点歌台/);
    const attempt = await login();
    assert.equal((await game('/game/playlists')).status, 401);
    const res = await post('/play', { 'X-QR-Attempt': attempt, 'X-Playlist-Id': playlistId, 'X-Track-Id': trackId });
    assert.deepEqual(res.body, { url });
    assert.equal(state.songCalls, 1);
  }
});

test('only the current scanned account can save a fresh allowlist, and an empty selection denies game access', async (t) => {
  const { state, login, game, post, save, selectionPath } = await setup(t);
  state.playlist.push({ id: otherPlaylistId, name: '只供试听' });
  const pending = (await post('/begin')).headers['x-qr-attempt'];
  assert.equal((await save(pending, [playlistId])).status, 403);
  const attempt = await login();
  const headers = { 'X-QR-Attempt': attempt };
  const initial = (await game('/game/playlists')).body;
  assert.equal(typeof initial.revision, 'string');
  assert.deepEqual(initial.playlists, []);
  const calls = state.sessionCalls;
  assert.equal((await game(trackRoute, initial.session)).status, 404);
  assert.equal((await game(resolveRoute, initial.session)).status, 404);
  assert.equal(state.sessionCalls, calls);
  const denied = [
    [await save(attempt, [playlistId], { Origin: 'https://other.invalid' }), 403],
    [await save(attempt, [playlistId], { 'Sec-Fetch-Site': 'same-site' }), 403],
    [await save(attempt, [playlistId], { 'X-QR-Attempt': [attempt, attempt] }), 403],
    [await save('stale-attempt', [playlistId]), 403],
    [await post('/selection', headers, '{}'), 415],
    [await post('/selection', { ...headers, 'Content-Type': 'application/json' }, ' '.repeat(256 * 1024 + 1)), 413],
    [await post('/selection', { ...headers, 'Content-Type': 'application/json' }, '{"uid":"42","playlistIds":[]}'), 400],
    [await save(attempt, [playlistId, playlistId]), 400],
    [await save(attempt, ['123456']), 400],
  ];
  for (const [{ status }, expected] of denied) assert.equal(status, expected);
  assert.deepEqual((await game('/game/playlists')).body, initial);

  const saved = await save(attempt, [playlistId]);
  assert.equal(saved.status, 200);
  assert.deepEqual(saved.body, { state: 'authorized', playlists: state.playlist.map(({ id, name }) => ({ id, name })),
    allowedPlaylistIds: [playlistId] });
  const chosen = (await game('/game/playlists')).body;
  assert.equal(chosen.session, initial.session);
  assert.notEqual(chosen.revision, initial.revision);
  assert.deepEqual(chosen.playlists, [{ id: playlistId, name: '歌单' }]);
  assert.equal((await game(`/game/resolve/${otherPlaylistId}/${trackId}`, chosen.session)).status, 404);
  assert.equal((await post('/tracks', { ...headers, 'X-Playlist-Id': otherPlaylistId })).status, 200);
  await save(attempt, [playlistId]);
  const sameSelection = (await game('/game/playlists')).body;
  assert.notEqual(sameSelection.revision, chosen.revision);
  assert.equal(sameSelection.session, chosen.session);

  // Recreate the bridge with the same state file; another account with the same upstream playlist ID starts unselected.
  const restarted = await setup(t, token, undefined, selectionPath);
  restarted.state.uid = '90071992547409931239';
  const other = await restarted.login();
  assert.deepEqual((await restarted.game('/game/playlists')).body.playlists, []);
  assert.equal((await restarted.save(other, [playlistId])).status, 200);
  assert.equal((await restarted.save(other, [])).status, 200);
  restarted.state.uid = 42;
  assert.equal((await restarted.save(other, [playlistId])).status, 403);
  assert.equal((await restarted.game('/game/playlists')).status, 401);
  await restarted.login();
  assert.deepEqual((await restarted.game('/game/playlists')).body.playlists, chosen.playlists);
  const stored = readFileSync(selectionPath, 'utf8');
  assert.deepEqual(JSON.parse(stored), { version: 1, accounts: { 42: [playlistId] } });
  assert.deepEqual(readdirSync(dirname(selectionPath)), ['selection.json']);
  assert.doesNotMatch(stored, /MUSIC_U|credential|test-key|signature|歌单/);
});

test('refresh updates the admin snapshot and game revision immediately without replacing IDs or session', async (t) => {
  const { state, authorize, game, post, save, selectionPath } = await setup(t);
  const attempt = await authorize();
  const headers = { 'X-QR-Attempt': attempt };
  const before = (await game('/game/playlists')).body;
  state.playlist.push({ id: otherPlaylistId, name: '新增歌单' });
  state.trackName = '已更新歌曲';
  assert.equal((await post('/check', headers)).body.playlists.length, 1);
  const refreshed = await post('/refresh', headers);
  assert.equal(refreshed.status, 200);
  assert.deepEqual(refreshed.body.allowedPlaylistIds, [playlistId]);
  assert.equal(refreshed.body.playlists.length, 2);
  assert.equal((await post('/tracks', { ...headers, 'X-Playlist-Id': otherPlaylistId })).body.tracks[0].name, '已更新歌曲');
  const after = (await game('/game/playlists')).body;
  assert.equal(after.session, before.session);
  assert.deepEqual(after.playlists, before.playlists);
  assert.notEqual(after.revision, before.revision);
  assert.deepEqual((await game('/game/playlists')).body, after);

  state.failPlaylists = true;
  assert.equal((await post('/refresh', headers)).status, 502);
  assert.equal((await save(attempt, [])).status, 502);
  state.failPlaylists = false;
  const corrupted = 'private invalid file';
  writeFileSync(selectionPath, corrupted);
  const failure = await save(attempt, []);
  assert.equal(failure.status, 502);
  assert.doesNotMatch(JSON.stringify(failure), /private|selection\.json/);
  assert.equal(readFileSync(selectionPath, 'utf8'), corrupted);
  assert.deepEqual((await game('/game/playlists')).body, after);
  const restarted = await setup(t, token, undefined, selectionPath);
  await restarted.login();
  assert.deepEqual((await restarted.game('/game/playlists')).body.playlists, []);
});

test('saving a revocation closes that playlist’s open transfer and never resurrects its old ticket', { timeout: 5000 }, async (t) => {
  const closed = Promise.withResolvers();
  const cdn = await mockCdn(t, (req, res) => {
    res.writeHead(200, { 'Content-Type': 'audio/mpeg' });
    if (req.method === 'HEAD') return res.end();
    res.once('close', closed.resolve);
    res.write('first chunk');
  });
  const { state, login, save, game, request, post, open } = await setup(t, token, cdn);
  state.playlist.push({ id: otherPlaylistId, name: '保留' });
  const attempt = await login();
  const headers = { 'X-QR-Attempt': attempt };
  assert.equal((await save(attempt, [playlistId, otherPlaylistId])).status, 200);
  const { body: { session } } = await game('/game/playlists');
  const removedTicket = assertTicket(await game(resolveRoute, session));
  const keptTicket = assertTicket(await game(`/game/resolve/${otherPlaylistId}/${trackId}`, session));
  const client = open(removedTicket);
  const chunk = Promise.withResolvers();
  client.on('error', chunk.reject);
  client.on('response', (res) => {
    res.on('error', chunk.reject);
    res.once('data', chunk.resolve);
  });
  client.end();
  assert.equal((await chunk.promise).toString(), 'first chunk');
  assert.equal((await post('/refresh', headers)).status, 200);
  assert.equal((await request(removedTicket, { method: 'HEAD' })).status, 200);
  assert.equal((await save(attempt, [otherPlaylistId])).status, 200);
  await closed.promise;
  assert.equal((await request(removedTicket)).status, 404);
  assert.equal((await request(keptTicket, { method: 'HEAD' })).status, 200);
  assert.equal((await game(trackRoute, session)).status, 404);
  assert.equal((await game(resolveRoute, session)).status, 404);
  assert.equal((await save(attempt, [playlistId, otherPlaylistId])).status, 200);
  assert.equal((await request(removedTicket)).status, 404);
  assert.notEqual(assertTicket(await game(resolveRoute, session)), removedTicket);
});

test('returns fresh playlists and exact DTOs; revalidates account, playlist and song before resolving', async (t) => {
  const { state, request, authorize, game } = await setup(t);
  const page = await request('/');
  assert.match(page.body, /勾选并保存要共享到游戏的歌单/);
  assert.ok(!page.body.includes(token));
  const attempt = await authorize();
  state.playlist[0].name = '已更新的歌单';
  const res = await game('/game/playlists');
  const id = res.body.session;
  assert.equal(res.status, 200);
  assert.equal(res.headers['cache-control'], 'no-store');
  assert.ok(id);
  assert.notEqual(id, attempt);
  assert.equal(typeof res.body.revision, 'string');
  assert.deepEqual(res.body, { session: id, revision: res.body.revision, playlists: [{ id: playlistId, name: '已更新的歌单' }] });
  assert.equal((await game(trackRoute)).status, 401);
  assert.equal((await game(trackRoute, attempt)).status, 401);
  assert.deepEqual((await game(trackRoute, id)).body, { tracks: [{ id: trackId, name: '歌曲', artist: '艺人' }] });
  assertTicket(await game(resolveRoute, id));
  state.trackIds = [];
  assert.equal((await game(resolveRoute, id)).status, 404);
  assert.equal(state.songCalls, 1);
  state.trackIds = [{ id: trackId }];
  state.trial = { start: 0, end: 30 };
  const preview = await game(resolveRoute, id);
  assert.equal(preview.status, 502);
  assert.equal(preview.body.url, undefined);
  const trackCalls = state.trackCalls;
  state.playlist = [];
  assert.equal((await game(resolveRoute, id)).status, 404);
  assert.equal((await game(trackRoute, id)).status, 404);
  assert.equal(state.trackCalls, trackCalls);
  state.failPlaylists = true;
  assert.equal((await game('/game/playlists')).status, 502);
  state.failPlaylists = false;
  const removed = (await game('/game/playlists')).body;
  assert.notEqual(removed.revision, res.body.revision);
  assert.deepEqual(removed, { session: id, revision: removed.revision, playlists: [] });
  assert.equal(state.statusCalls, state.playlistCalls);
});

test('rejects expired or replaced game sessions; old QR attempt cannot revive authorization', async (t) => {
  const { state, authorize, login, game, post } = await setup(t);
  for (const invalidate of [() => { state.expired = true; }, () => { state.uid++; }, state.disconnectWorker]) {
    const attempt = await login();
    const { body: { session: old } } = await game('/game/playlists');
    invalidate();
    assert.equal((await game('/game/playlists')).status, 401);
    assert.equal((await game(resolveRoute, old)).status, 401);
    assert.deepEqual((await post('/check', { 'X-QR-Attempt': attempt })).body, { state: 'expired' });
    state.expired = false;
    await authorize();
    const { body: { session: fresh } } = await game('/game/playlists');
    assert.ok(fresh && fresh !== old);
    assert.equal((await game(trackRoute, old)).status, 401);
    assert.equal((await game(trackRoute, fresh)).status, 200);
  }
  const { body: { session: old } } = await game('/game/playlists');
  await login();
  assert.equal((await game(resolveRoute, old)).status, 401);
});

test('a second jukebox gets retryable 409 without invalidating the first preparation or either session', async (t) => {
  const { state, authorize, game, post, save } = await setup(t);
  const attempt = await authorize();
  const { body: { session: first } } = await game('/game/playlists');
  const { body: { session: second } } = await game('/game/playlists');
  assert.equal(second, first);
  const entered = Promise.withResolvers();
  const release = Promise.withResolvers();
  state.songGate = () => { entered.resolve(); return release.promise; };
  const preparing = game(resolveRoute, first);
  await entered.promise;
  try {
    const calls = state.sessionCalls;
    assert.equal((await game(resolveRoute, second)).status, 409);
    assert.equal((await game('/game/playlists')).status, 409);
    assert.equal((await post('/check', { 'X-QR-Attempt': attempt })).status, 409);
    assert.equal((await post('/begin')).status, 409);
    assert.equal((await save(attempt, [])).status, 409);
    assert.equal(state.sessionCalls, calls);
  } finally {
    release.resolve();
  }
  assert.notEqual(assertTicket(await preparing), assertTicket(await game(resolveRoute, second)));
  assert.equal(state.songCalls, 2);
});

test('audio tickets proxy only media bytes and permitted headers, including HEAD and single-byte ranges', async (t) => {
  const bytes = Buffer.from([0, 1, 2, 128, 254, 255]);
  const seen = [];
  const cdn = await mockCdn(t, (req, res) => {
    seen.push({ method: req.method, headers: req.headers });
    if (req.url === '/music.mp3?signature=fixture') {
      res.writeHead(307, { Location: 'https://music.126.net/full?signature=redirect' });
      return res.end();
    }
    const headers = { 'Content-Type': 'audio/mpeg', 'Accept-Ranges': 'bytes', 'Set-Cookie': 'upstream=private' };
    if (req.headers.range === 'bytes=99-') {
      res.writeHead(416, { ...headers, 'Content-Range': 'bytes */6' });
      return res.end('private request URL');
    }
    const partial = req.headers.range === 'bytes=2-';
    const body = partial ? bytes.subarray(2) : bytes;
    if (partial) headers['Content-Range'] = 'bytes 2-5/6';
    res.writeHead(partial ? 206 : 200, { ...headers, 'Content-Length': body.length });
    res.end(body);
  });
  const { request, authorize, resolveAudio, state } = await setup(t, token, cdn);
  await authorize();
  const path = await resolveAudio();
  const workerCalls = state.sessionCalls;
  const full = await request(path, { binary: true });
  assert.deepEqual(full.body, bytes);
  assert.equal(full.status, 200);
  assert.equal(full.headers['content-length'], '6');
  assert.equal(full.headers['accept-ranges'], 'bytes');
  assert.equal(full.headers['content-type'], 'audio/mpeg');
  assert.equal(full.headers['cache-control'], 'no-store');
  assert.equal(full.headers['set-cookie'], undefined);
  assert.equal(full.headers.location, undefined);
  assert.deepEqual(cdn.calls, [url, 'https://music.126.net/full?signature=redirect']);

  const headers = { Range: 'bytes=2-', ...auth, 'X-Game-Session': 'do-not-forward', Cookie: 'do-not-forward' };
  for (const method of ['HEAD', 'GET']) {
    const partial = await request(path, { method, headers, binary: true });
    assert.equal(partial.status, 206);
    assert.equal(partial.headers['content-range'], 'bytes 2-5/6');
    assert.equal(partial.headers['content-length'], '4');
    assert.deepEqual(partial.body, method === 'HEAD' ? Buffer.alloc(0) : bytes.subarray(2));
    for (const hop of seen.slice(-2)) {
      assert.equal(hop.method, method);
      assert.equal(hop.headers.range, 'bytes=2-');
      assert.equal(hop.headers['accept-encoding'], 'identity');
      for (const key of ['authorization', 'x-game-session', 'cookie', 'origin', 'referer']) assert.equal(hop.headers[key], undefined);
    }
  }
  const head = await request(path, { method: 'HEAD' });
  assert.equal(head.status, 200);
  assert.equal(head.headers['content-length'], '6');
  assert.equal(head.body, '');
  for (const method of ['HEAD', 'GET']) {
    const miss = await request(path, { method, headers: { Range: 'bytes=99-' } });
    assert.equal(miss.status, 416);
    assert.equal(miss.headers['content-range'], 'bytes */6');
    assert.equal(miss.body, '');
  }
  assert.equal(state.sessionCalls, workerCalls);
});

test('audio is restricted to exact host, non-browser requests, and bounded tickets for the current login', async (t) => {
  const cdn = await mockCdn(t, (_req, res) => res.end('audio'));
  let now = 100;
  const { request, authorize, login, resolveAudio, game, state } = await setup(t, token, { ...cdn, now: () => now, maxTickets: 1 });
  const guess = '/game/audio/c0ff1234-cafe-4afe-8bad-123456789abc';
  assert.equal((await request(guess)).status, 404);
  assert.equal((await game(resolveRoute)).status, 401);
  await authorize();
  const path = await resolveAudio();
  const { body: { session: id } } = await game('/game/playlists');
  assert.equal((await game(resolveRoute, id)).status, 503);
  for (const headers of [{ Origin: '' }, { 'Sec-Fetch-Mode': 'no-cors' }, { Host: 'localhost:18766' }]) {
    assert.equal((await request(path, { headers })).status, 403);
  }
  const post = await request(path, { method: 'POST' });
  assert.equal(post.status, 405);
  assert.equal(post.headers.allow, 'GET, HEAD');
  for (const Range of ['bytes=0-1,5-6', 'pages=1-2', ['bytes=0-1', 'bytes=2-3']]) {
    assert.equal((await request(path, { headers: { Range } })).status, 400);
  }
  const invalidVersion = path.replace(/^(\/game\/audio\/[\da-f]{8}-[\da-f]{4}-)4/, (_, prefix) => `${prefix}5`);
  for (const invalid of [guess, invalidVersion, `${path}?extra=1`]) {
    assert.equal((await request(invalid)).status, 404);
  }
  now += 120_000;
  assert.equal((await request(path)).status, 404);
  const old = assertTicket(await game(resolveRoute, id));
  await login();
  assert.equal((await game(resolveRoute, id)).status, 401);
  assert.equal((await request(old)).status, 404);
  const expired = await resolveAudio();
  state.expired = true;
  assert.equal((await game('/game/playlists')).status, 401);
  assert.equal((await request(expired)).status, 404);
  assert.deepEqual(cdn.calls, []);
});

test('audio refuses foreign CDN addresses and verifies every hop without disclosing upstream errors', async (t) => {
  let location;
  const cdn = await mockCdn(t, (_req, res) => {
    res.writeHead(302, location === undefined ? {} : { Location: location });
    res.end();
  });
  const { state, authorize, game, request, resolveAudio } = await setup(t, token, cdn);
  await authorize();
  const { body: { session: id } } = await game('/game/playlists');
  for (const invalid of ['https://music.126.net.invalid/secret', 'https://name:pass@music.126.net/secret',
    'https://music.126.net:444/secret']) {
    state.url = invalid;
    const res = await game(resolveRoute, id);
    assert.equal(res.status, 502);
    assert.doesNotMatch(JSON.stringify(res), /secret|name:pass/);
  }
  state.url = undefined;
  const path = await resolveAudio();
  for (const invalid of [undefined, 'http://music.126.net/secret', '//notmusic.126.net/secret',
    'https://music.126.net:444/secret', 'https://name@music.126.net/secret', 'https://@music.126.net/secret',
    'https://127.0.0.1/secret']) {
    location = invalid;
    const count = cdn.calls.length;
    const res = await request(path);
    assert.equal(res.status, 502);
    assert.doesNotMatch(JSON.stringify(res), /secret|signature|Location/i);
    assert.deepEqual(cdn.calls.slice(count), [url]);
  }
  const count = cdn.calls.length;
  location = '/loop?signature=redirect';
  assert.equal((await request(path)).status, 502);
  assert.deepEqual(cdn.calls.slice(count), [url, ...Array(3).fill('https://m801.music.126.net/loop?signature=redirect')]);
});

test('media transfers stream while the worker is busy, and close upstream on cancel, login reset or invalidation', { timeout: 5000 }, async (t) => {
  let closed;
  const cdn = await mockCdn(t, (_req, res) => {
    res.once('close', () => closed.resolve());
    res.writeHead(200, { 'Content-Type': 'audio/mpeg' });
    res.write('first chunk'); // Stay open until the relay releases the upstream socket.
  });
  const { authorize, login, resolveAudio, state, open, game, request, post } = await setup(t, token, { ...cdn, maxTransfers: 1 });
  await authorize();
  for (const why of ['client', 'new QR', 'expired', 'worker']) {
    const path = await resolveAudio();
    const entered = Promise.withResolvers();
    const release = Promise.withResolvers();
    state.songGate = () => { entered.resolve(); return release.promise; };
    const { body: { session: id } } = await game('/game/playlists');
    const pending = game(resolveRoute, id);
    await entered.promise;
    closed = Promise.withResolvers();
    const client = open(path);
    const chunk = Promise.withResolvers();
    client.on('error', chunk.reject);
    client.on('response', (res) => {
      res.on('error', chunk.reject);
      res.once('data', chunk.resolve);
    });
    client.end();
    try {
      assert.equal((await chunk.promise).toString(), 'first chunk');
      assert.equal((await request(path)).status, 503);
    } finally {
      release.resolve();
    }
    assertTicket(await pending);
    state.songGate = undefined;
    if (why === 'client') client.destroy();
    if (why === 'new QR') assert.equal((await post('/begin')).status, 200);
    if (why === 'expired') {
      state.expired = true;
      assert.equal((await game('/game/playlists')).status, 401);
      state.expired = false;
    }
    if (why === 'worker') state.disconnectWorker();
    await closed.promise;
    if (why !== 'client') {
      assert.equal((await request(path)).status, 404);
      await login();
    }
  }
});

test('media idle timeout and total deadline release stalled CDN requests and restore capacity', { timeout: 5000 }, async (t) => {
  for (const limits of [{ idleMs: 200, transferMs: 1000 }, { idleMs: 1000, transferMs: 200 }]) {
    const closed = Promise.withResolvers();
    let stall = true;
    const cdn = await mockCdn(t, (_req, res) => {
      if (!stall) return res.end('audio');
      res.once('close', closed.resolve);
    });
    const { authorize, resolveAudio, request } = await setup(t, token, { ...cdn, maxTransfers: 1, ...limits });
    await authorize();
    const path = await resolveAudio();
    const timeout = await request(path);
    assert.equal(timeout.status, 504);
    assert.doesNotMatch(JSON.stringify(timeout), /signature|music\.126\.net/);
    await closed.promise;
    stall = false;
    assert.equal((await request(path)).body, 'audio');
  }
});
