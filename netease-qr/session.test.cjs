'use strict';

const assert = require('node:assert/strict');
const test = require('node:test');
const { createSession } = require('./session.cjs');

// These are API doubles, not live NetEase calls.
const image = 'data:image/png;base64,iVBORw0KGgo=';
const cookie = 'MUSIC_U=unit-test-secret';
const ok = (body) => ({ status: 200, body });
const key = (unikey) => ok({ code: 200, data: { unikey } });
const qr = (qrimg = image) => ok({ code: 200, data: { qrimg } });
const makeApi = (overrides) => ({
  login_qr_key: async () => key('key-1'),
  login_qr_create: async () => qr(),
  ...overrides,
});

function deferred() {
  return Promise.withResolvers();
}

test('reports waiting, scanned and terminal expiry without leaking QR data', async () => {
  const codes = [801, 802, 800];
  const api = makeApi({
    login_qr_create: async (args) => {
      assert.deepEqual(args, { key: 'key-1', qrimg: true });
      return qr();
    },
    login_qr_check: async ({ key }) => {
      assert.equal(key, 'key-1');
      assert.ok(codes.length > 0);
      return ok({ code: codes.shift(), cookie });
    },
  });
  const session = createSession(api);
  assert.deepEqual(await session.check(), { state: 'expired' });
  assert.deepEqual(await session.begin(), { image });
  for (const state of ['waiting', 'scanned', 'expired', 'expired']) {
    assert.deepEqual(await session.check(), { state });
  }
  assert.equal(codes.length, 0);
});

test('coalesces authorization, reads every playlist page, and exposes only public results', async () => {
  const confirmation = deferred();
  let qrChecks = 0;
  let statusChecks = 0;
  const offsets = [];
  const session = createSession(makeApi({
    login_qr_check: () => { qrChecks++; return confirmation.promise; },
    login_status: async (args) => {
      statusChecks++;
      assert.equal(args.cookie, cookie);
      return ok({ data: { code: 200, profile: { userId: 42 } } });
    },
    user_playlist: async (args) => {
      assert.equal(args.cookie, cookie);
      assert.equal(args.uid, 42);
      offsets.push(args.offset);
      return args.offset === 0
        ? ok({ code: 200, playlist: [{ id: 1, name: '第一份', ignored: true }], more: true })
        : ok({ code: 200, playlist: [{ id: '2', name: '第二份' }], more: false });
    },
  }));
  await session.begin();
  const first = session.check();
  const second = session.check();
  confirmation.resolve(ok({ code: 803, cookie }));
  const expected = { state: 'authorized', uid: '42', playlists: [{ id: 1, name: '第一份' }, { id: '2', name: '第二份' }] };
  const result = await first;
  assert.deepEqual(result, expected);
  result.playlists[0].name = 'changed';
  assert.deepEqual(await second, expected);
  assert.deepEqual(await session.check(), expected);
  assert.equal(qrChecks, 1);
  assert.equal(statusChecks, 1);
  assert.deepEqual(offsets, [0, 1]);
});

test('redacts request errors and retries a failed playlist load without reauthorizing', async () => {
  let checks = 0;
  let statuses = 0;
  let pages = 0;
  const session = createSession(makeApi({
    login_qr_check: async () => { checks++; return ok({ code: 803, cookie }); },
    login_status: async () => { statuses++; return ok({ data: { code: 200, account: { id: 42 } } }); },
    user_playlist: async () => {
      if (++pages === 1) throw { body: { code: 502, msg: cookie }, cookie };
      return ok({ code: 200, playlist: [] });
    },
  }));
  await session.begin();
  await assert.rejects(session.check(), (error) => {
    assert.equal(error.message, '无法读取登录状态或歌单，请重试。');
    assert.equal(error.cause, undefined);
    assert.equal(error.cookie, undefined);
    return true;
  });
  assert.deepEqual(await session.check(), { state: 'authorized', uid: '42', playlists: [] });
  assert.deepEqual([checks, statuses, pages], [1, 1, 2]);
});

test('expires when the dependency rejects an authenticated request with 301', async () => {
  let statuses = 0;
  const session = createSession(makeApi({
    login_qr_check: async () => ok({ code: 803, cookie }),
    login_status: async () => { statuses++; throw { status: 301, body: { code: 301 }, cookie }; },
  }));
  await session.begin();
  assert.deepEqual(await session.check(), { state: 'expired' });
  assert.deepEqual(await session.check(), { state: 'expired' });
  assert.equal(statuses, 1);
});

test('invalid or failed QR initialization leaves no active challenge', async () => {
  for (const login_qr_create of [async () => qr('not a PNG'), async () => { throw new Error(cookie); }]) {
    const session = createSession(makeApi({ login_qr_create }));
    await assert.rejects(session.begin(), { message: '无法创建登录二维码，请重试。' });
    assert.deepEqual(await session.check(), { state: 'expired' });
  }
});

test('a slower begin cannot publish a QR after a newer begin', async () => {
  const slowImage = deferred();
  const seen = deferred();
  let begins = 0;
  const session = createSession(makeApi({
    login_qr_key: async () => key(`key-${++begins}`),
    login_qr_create: ({ key }) => {
      if (key !== 'key-1') return qr();
      seen.resolve();
      return slowImage.promise;
    },
    login_qr_check: async ({ key }) => {
      assert.equal(key, 'key-2');
      return ok({ code: 801 });
    },
  }));
  const stale = session.begin();
  await seen.promise;
  assert.deepEqual(await session.begin(), { image });
  slowImage.resolve(qr());
  await assert.rejects(stale, { message: '已有更新的二维码请求。' });
  assert.deepEqual(await session.check(), { state: 'waiting' });
});

test('a stale confirmation cannot start authenticated requests', async () => {
  const confirmation = deferred();
  let begins = 0;
  let statuses = 0;
  const session = createSession(makeApi({
    login_qr_key: async () => key(`key-${++begins}`),
    login_qr_check: async ({ key }) => key === 'key-1' ? confirmation.promise : ok({ code: 801 }),
    login_status: async () => { statuses++; return ok({ data: { code: 200, account: { id: 42 } } }); },
  }));
  await session.begin();
  const stale = session.check();
  await session.begin();
  confirmation.resolve(ok({ code: 803, cookie }));
  assert.deepEqual(await stale, { state: 'expired' });
  assert.deepEqual(await session.check(), { state: 'waiting' });
  assert.equal(statuses, 0);
});

const playlistId = '90071992547409931234';
const songId = '90071992547409931235';
const media = 'https://m801.music.126.net/a/song.mp3';
const song = { id: songId, name: '歌曲', ar: [{ name: '甲' }, { name: '乙' }] };
const trackPage = songs => ok({ code: 200, songs });
const songResult = (extra = {}) => ok({ code: 200, data: [{ id: songId, code: 200, url: media, ...extra }] });

async function loggedIn(overrides) {
  const session = createSession(makeApi({
    login_qr_check: async () => ok({ code: 803, cookie }),
    login_status: async () => ok({ data: { code: 200, account: { id: 42 } } }),
    user_playlist: async () => ok({ code: 200, playlist: [{ id: playlistId, name: '歌单' }] }),
    playlist_detail: async () => ok({ code: 200, playlist: { trackIds: [{ id: songId }] } }),
    song_detail: async () => trackPage([song]),
    ...overrides,
  }));
  await session.begin();
  assert.equal((await session.check()).state, 'authorized');
  return session;
}

test('reads track metadata in batches and preserves playlist order across missing songs', async () => {
  const entries = [song, ...Array.from({ length: 501 }, (_, i) => ({ id: i + 1, name: '其他' })), song];
  let batches = 0;
  const session = await loggedIn({
    playlist_detail: async ({ id, cookie: sentCookie }) => {
      assert.equal(id, playlistId);
      assert.equal(sentCookie, cookie);
      return ok({ code: 200, playlist: { trackIds: entries } });
    },
    song_detail: async ({ ids }) => {
      batches++;
      const requested = ids.split(',');
      // Simulate missing metadata, reordered results, and an unrelated result.
      const rows = entries.filter(s => requested.includes(String(s.id)) && s.id !== 7).reverse();
      return trackPage([...rows, { id: 999, name: '其他歌单' }]);
    },
  });
  await assert.rejects(session.tracks('42'));
  await assert.rejects(session.tracks(Number(playlistId)));
  const { tracks } = await session.tracks(playlistId);
  assert.equal(batches, 2);
  assert.equal(tracks.length, 501);
  assert.deepEqual(tracks[0], { id: songId, name: '歌曲', artist: '甲 / 乙' });
  assert.equal(tracks.at(-1).id, '501');
});

test('refuses rounded upstream IDs', async () => {
  const session = await loggedIn({ playlist_detail: async () => ok({ code: 200, playlist: { trackIds: [{ id: Number(songId) }] } }) });
  await assert.rejects(session.tracks(playlistId));
});

test('checks current membership before requesting a full standard stream', async () => {
  let calls = 0;
  let songs = [song];
  const session = await loggedIn({
    playlist_detail: async () => ok({ code: 200, playlist: { trackIds: songs } }),
    song_url_v1: async (args) => {
      calls++;
      assert.deepEqual(args, { id: songId, level: 'standard', cookie, timeout: 10_000 });
      return songResult({ cookie });
    },
  });
  await assert.rejects(session.play('42', songId));
  await assert.rejects(session.play(playlistId, '42'));
  assert.equal(calls, 0);
  assert.deepEqual(await session.play(playlistId, songId), { url: media });
  songs = [];
  await assert.rejects(session.play(playlistId, songId));
  assert.equal(calls, 1);
});

test('uses 128 kbps fallback only when v1 is missing or unsupported', async () => {
  for (const song_url_v1 of [undefined,
    async () => { throw new Error('xeapi public key is missing'); },
    async () => { throw { status: 502, body: { msg: 'Request failed with status code 404' }, cookie }; },
    async () => ({ status: 501, body: { code: 501 } }),
  ]) {
    const session = await loggedIn({ song_url_v1, song_url: async (args) => {
      assert.deepEqual(args, { id: songId, br: 128000, cookie, timeout: 10_000 });
      return songResult();
    } });
    assert.deepEqual(await session.play(playlistId, songId), { url: media });
  }
});

test('does not fall back on unavailable, preview, mismatched or foreign media', async () => {
  let fallbacks = 0;
  for (const extra of [
    { url: null }, { code: 404 }, { id: Number(songId) }, { id: '42' }, { freeTrialInfo: { start: 0, end: 30 } },
    { preview: true }, { freeTrialPrivilege: { listenType: 1 } },
    { url: 'http://unknown.example/song.mp3' }, { url: 'https://music.126.net.bad.example/song.mp3' },
    { url: 'https://badmusic.126.net/song.mp3' }, { url: 'https://person@m801.music.126.net/song.mp3' },
    { url: 'https://m801.music.126.net:8443/song.mp3' },
  ]) {
    const session = await loggedIn({
      song_url_v1: async () => songResult(extra),
      song_url: async () => { fallbacks++; return songResult(); },
    });
    await assert.rejects(session.play(playlistId, songId), { message: '无法播放此曲目的完整版。' });
  }
  assert.equal(fallbacks, 0);
});

test('upgrades legacy CDN addresses before handing them to the player', async () => {
  const session = await loggedIn({ song_url: async () => songResult({ url: media.replace('https:', 'http:') }) });
  assert.deepEqual(await session.play(playlistId, songId), { url: media });
});

test('sanitizes playback errors and clears expired credentials', async () => {
  let failCode = 502;
  let calls = 0;
  let fallbacks = 0;
  const session = await loggedIn({
    song_url_v1: async () => { calls++; throw { body: { code: failCode, msg: cookie }, cookie }; },
    song_url: async () => { fallbacks++; return songResult(); },
  });
  for (const code of [502, 301]) {
    failCode = code;
    await assert.rejects(session.play(playlistId, songId), (error) => {
      assert.equal(error.message, '无法播放此曲目的完整版。');
      assert.equal(error.cause, undefined);
      assert.equal(error.cookie, undefined);
      return true;
    });
  }
  assert.deepEqual(await session.check(), { state: 'expired' });
  await assert.rejects(session.play(playlistId, songId));
  assert.equal(calls, 2);
  assert.equal(fallbacks, 0);
});

test('logout or a new QR invalidates in-flight playback and removes prior access', async () => {
  for (const action of ['logout', 'begin']) {
    const response = deferred();
    const requested = deferred();
    const session = await loggedIn({ song_url_v1: () => { requested.resolve(); return response.promise; } });
    const playing = session.play(playlistId, songId);
    await requested.promise;
    await session[action]();
    response.resolve(songResult());
    await assert.rejects(playing);
    await assert.rejects(session.tracks(playlistId));
    if (action === 'logout') assert.deepEqual(await session.check(), { state: 'expired' });
  }
});

test('a stale playlist response cannot authorize a newer generation', async () => {
  const playlists = deferred();
  const requested = deferred();
  let begins = 0;
  const session = createSession(makeApi({
    login_qr_key: async () => key(`key-${++begins}`),
    login_qr_check: async ({ key }) => ok(key === 'key-1' ? { code: 803, cookie } : { code: 801 }),
    login_status: async () => ok({ data: { code: 200, account: { id: 42 } } }),
    user_playlist: () => { requested.resolve(); return playlists.promise; },
  }));
  await session.begin();
  const stale = session.check();
  await requested.promise;
  await session.begin();
  playlists.resolve(ok({ code: 200, playlist: [{ id: 3, name: '旧歌单' }] }));
  assert.deepEqual(await stale, { state: 'expired' });
  assert.deepEqual(await session.check(), { state: 'waiting' });
});
