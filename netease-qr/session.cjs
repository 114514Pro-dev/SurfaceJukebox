'use strict';

const { isId } = require('./selection.cjs');

const requestTimeout = 10_000;
const pageSize = 100;
const detailBatch = 500;

function trackIdString(value) {
  if (typeof value === 'number' && !Number.isSafeInteger(value)) return undefined;
  if (typeof value !== 'number' && typeof value !== 'string') return undefined;
  const id = String(value);
  // The dependency embeds IDs into request payloads; only decimal IDs are valid.
  return /^[1-9][0-9]*$/.test(id) ? id : undefined;
}

const isUnauthorized = (response) => [response?.status, response?.body?.code, response?.body?.data?.code]
  .some((code) => code === 301 || code === 401);
const isUnsupported = (response) => [404, 405, 501].some((code) =>
  response?.status === code || response?.body?.code === code || response?.code === code)
  || /^(?:xeapi public key is missing|xeapi publicKeyState is required|request failed with status code (?:404|405|501)|not implemented|not supported|unsupported(?: endpoint| api)?)\.?$/i.test(
    response?.message ?? response?.body?.message ?? response?.body?.msg ?? '',
  );

function mediaUrl(value) {
  if (typeof value !== 'string' || /[\s\\]/.test(value) || !/^https?:\/\//i.test(value)) throw new Error();
  const url = new URL(value);
  if (url.username || url.password || url.port
    || !/(?:^|\.)music\.126\.net$/.test(url.hostname)) throw new Error();
  // Older endpoints can return an HTTP link for the same HTTPS-capable CDN.
  url.protocol = 'https:';
  return url.href;
}

function createSession(api) {
  let current;
  const expired = () => ({ state: 'expired' });
  const isOk = (response) => response?.status === 200;
  const authorized = (attempt) => ({
    state: 'authorized',
    uid: String(attempt.uid), // Internal to the bridge; never returned in an HTTP DTO.
    playlists: attempt.playlists.map((playlist) => ({ ...playlist })),
  });
  const forgetLogin = (attempt) => {
    attempt.key = undefined;
    attempt.cookie = undefined;
    attempt.uid = undefined;
    attempt.playlists = undefined;
    return expired();
  };

  function logout() {
    if (current) forgetLogin(current);
    current = undefined;
  }

  async function begin() {
    logout();
    const attempt = {};
    current = attempt;
    try {
      const result = await api.login_qr_key({ timeout: requestTimeout });
      if (current !== attempt) throw new Error();
      const key = result?.body?.data?.unikey;
      if (!isOk(result) || result.body.code !== 200 || typeof key !== 'string' || !key.trim()) throw new Error();

      const qr = await api.login_qr_create({ key, qrimg: true });
      if (current !== attempt) throw new Error();
      const image = qr?.body?.data?.qrimg;
      if (!isOk(qr) || qr.body.code !== 200 || typeof image !== 'string' || !/^data:image\/png;base64,[A-Za-z0-9+/]+=*$/.test(image)) {
        throw new Error();
      }
      attempt.key = key;
      return { image };
    } catch {
      if (current !== attempt) throw new Error('已有更新的二维码请求。');
      current = undefined;
      throw new Error('无法创建登录二维码，请重试。');
    }
  }

  async function poll(attempt) {
    try {
      if (!attempt.cookie) {
        const result = await api.login_qr_check({ key: attempt.key, timeout: requestTimeout });
        if (current !== attempt) return expired();
        if (!isOk(result)) throw new Error();
        switch (result.body?.code) {
          case 800:
            return forgetLogin(attempt);
          case 801:
            return { state: 'waiting' };
          case 802:
            return { state: 'scanned' };
          case 803:
            if (typeof result.body.cookie !== 'string' || !result.body.cookie.trim()) {
              return forgetLogin(attempt);
            }
            attempt.cookie = result.body.cookie;
            attempt.key = undefined;
            break;
          default:
            throw new Error();
        }
      }

      if (attempt.uid === undefined) {
        const uid = await readAccount(attempt);
        requireCookie(attempt);
        if (uid === undefined) return forgetLogin(attempt);
        attempt.uid = uid;
      }

      const playlists = await readPlaylists(attempt);
      requireCookie(attempt);
      attempt.playlists = playlists;
      return { state: 'authorized' };
    } catch {
      if (current !== attempt) return expired();
      // The dependency can reject with a response containing cookies. Never forward it.
      throw new Error('无法读取登录状态或歌单，请重试。');
    }
  }

  async function readAccount(attempt) {
    const status = await request(attempt, 'login_status', {});
    const data = status?.body?.data;
    const uid = data?.profile?.userId ?? data?.account?.id;
    if (!isOk(status) || data?.code !== 200) throw new Error();
    // A logged-out account may still report code 200 with an anonymous account.
    if (data.account?.anonimousUser || data.account?.anonymousUser || !isId(trackIdString(uid))) return undefined;
    return uid;
  }

  async function readPlaylists(attempt) {
    const playlists = [];
    const ids = new Set();
    for (let offset = 0; ; ) {
      const result = await request(attempt, 'user_playlist', { uid: attempt.uid, limit: pageSize, offset });
      if (!isOk(result) || result.body.code !== 200 || !Array.isArray(result.body.playlist)) throw new Error();
      const page = result.body.playlist;
      const previousSize = ids.size;
      for (const playlist of page) {
        if (!isId(trackIdString(playlist?.id)) || typeof playlist.name !== 'string') throw new Error();
        const id = String(playlist.id);
        if (ids.has(id)) continue;
        ids.add(id);
        playlists.push({ id: playlist.id, name: playlist.name });
      }
      if (!result.body.more) return playlists;
      if (ids.size === previousSize) throw new Error();
      offset += page.length;
    }
  }

  async function check() {
    const attempt = current;
    if (attempt?.playlists) return authorized(attempt);
    if (!attempt?.pending) {
      if (!attempt?.key && !attempt?.cookie) return expired();
      attempt.pending = poll(attempt).finally(() => { attempt.pending = undefined; });
    }
    try {
      const result = await attempt.pending;
      if (current !== attempt) return expired();
      return result.state === 'authorized' ? authorized(attempt) : result;
    } catch (error) {
      if (current !== attempt) return expired();
      throw error;
    }
  }

  function requireCookie(attempt) {
    if (!attempt?.cookie || current !== attempt) throw new Error();
  }

  function findPlaylist(playlists, value) {
    const id = trackIdString(value);
    return id && playlists?.some((playlist) => trackIdString(playlist.id) === id) ? id : undefined;
  }

  async function request(attempt, method, args) {
    requireCookie(attempt);
    try {
      const result = await api[method]({ ...args, cookie: attempt.cookie, timeout: requestTimeout });
      requireCookie(attempt);
      if (isUnauthorized(result)) throw result;
      return result;
    } catch (error) {
      if (current === attempt && isUnauthorized(error)) logout();
      throw error;
    }
  }

  async function trackIds(attempt, playlistId) {
    const result = await request(attempt, 'playlist_detail', { id: playlistId });
    const entries = result?.body?.playlist?.trackIds;
    if (!isOk(result) || result.body.code !== 200 || !Array.isArray(entries)) throw new Error();
    const ids = entries.map(entry => trackIdString(entry?.id));
    if (ids.includes(undefined)) throw new Error();
    return new Set(ids);
  }

  async function readTracks(attempt, playlistId) {
    const ids = [...await trackIds(attempt, playlistId)];
    const tracks = [];
    for (let offset = 0; offset < ids.length; offset += detailBatch) {
      const batch = ids.slice(offset, offset + detailBatch);
      const result = await request(attempt, 'song_detail', { ids: batch.join(',') });
      const songs = result?.body?.songs;
      if (!isOk(result) || result.body.code !== 200 || !Array.isArray(songs)) throw new Error();
      const details = new Map(songs.map(song => [trackIdString(song?.id), song]));
      for (const id of batch) {
        const song = details.get(id);
        if (!song) continue; // Removed tracks can still appear in playlist/detail.
        const artists = song.ar ?? song.artists ?? [];
        if (typeof song.name !== 'string' || !Array.isArray(artists)
          || artists.some(artist => typeof artist?.name !== 'string')) throw new Error();
        tracks.push({ id, name: song.name, artist: artists.map(artist => artist.name).join(' / ') });
      }
    }
    requireCookie(attempt);
    return { tracks };
  }

  async function tracks(playlistId) {
    const attempt = current;
    try {
      const playlist = findPlaylist(attempt?.playlists, playlistId);
      if (!playlist) throw new Error();
      return await readTracks(attempt, playlist);
    } catch {
      throw new Error('无法读取此歌单的曲目，请重试。');
    }
  }

  async function songUrl(attempt, id) {
    if (typeof api.song_url_v1 === 'function') {
      try {
        const result = await request(attempt, 'song_url_v1', { id, level: 'standard' });
        if (!isUnsupported(result)) return result;
      } catch (error) {
        if (!isUnsupported(error)) throw error;
      }
    }
    return request(attempt, 'song_url', { id, br: 128000 });
  }

  async function resolve(attempt, playlistId, trackId) {
    const id = trackIdString(trackId);
    if (!id || !(await trackIds(attempt, playlistId)).has(id)) return { state: 'missing' };
    const result = await songUrl(attempt, id);
    requireCookie(attempt);
    if (!isOk(result) || result.body?.code !== 200 || !Array.isArray(result.body.data)
      || result.body.data.length !== 1) throw new Error();
    const [song] = result.body.data;
    if (trackIdString(song?.id) !== id || song.code !== 200 || song.freeTrialInfo != null
      || song.freeTrialPrivilege?.listenType || song.preview || song.isPreview
      || ['trial', 'preview'].includes(song.level)) throw new Error();
    return { url: mediaUrl(song.url) };
  }

  async function play(playlistId, trackId) {
    const attempt = current;
    try {
      const playlist = findPlaylist(attempt?.playlists, playlistId);
      if (!playlist) throw new Error();
      const result = await resolve(attempt, playlist, trackId);
      if (!result.url) throw new Error();
      return result;
    } catch {
      throw new Error('无法播放此曲目的完整版。');
    }
  }

  async function livePlaylists(attempt) {
    const uid = await readAccount(attempt);
    requireCookie(attempt);
    if (uid === undefined || String(uid) !== String(attempt.uid)) {
      logout();
      return undefined;
    }
    const playlists = await readPlaylists(attempt);
    requireCookie(attempt);
    return playlists;
  }

  async function refresh() {
    const attempt = current;
    if (!attempt?.playlists || !attempt.cookie) return expired();
    try {
      const playlists = await livePlaylists(attempt);
      if (!playlists) return expired();
      attempt.playlists = playlists;
      return authorized(attempt);
    } catch {
      if (current !== attempt || !attempt.cookie) return expired();
      throw new Error('暂时无法刷新网易云歌单。');
    }
  }

  async function gameLyrics(attempt, id) {
    // The media entitlement has already been checked. Lyrics are optional.
    let timer;
    try {
      const reply = await Promise.race([
        api.lyric({ id, cookie: attempt.cookie, timeout: 1500 }),
        new Promise(resolve => { timer = setTimeout(resolve, 1500); }),
      ]);
      const body = reply?.body;
      if (!isOk(reply) || body?.code !== 200 || body.nolyric || body.uncollected) return {};
      const result = {};
      for (const key of ['lrc', 'tlyric']) {
        const value = body[key]?.lyric;
        if (typeof value === 'string' && value.length <= 65536 && /\[\d+:\d+/.test(value))
          result[key] = value;
      }
      return result;
    } catch {
      return {};
    } finally {
      clearTimeout(timer);
    }
  }

  async function game(action, playlistId, trackId) {
    const attempt = current;
    if (!attempt?.playlists || !attempt.cookie) return expired();
    try {
      // Every allowed game request still verifies upstream account and membership.
      const playlists = await livePlaylists(attempt);
      if (!playlists) return expired();
      if (action === 'playlists') return { playlists };
      const playlist = findPlaylist(playlists, playlistId);
      if (!playlist) return { state: 'playlist-missing' };
      if (action === 'tracks') return await readTracks(attempt, playlist);
      if (action === 'resolve') {
        const audio = await resolve(attempt, playlist, trackId);
        if (!audio.url) return audio;
        const lyrics = await gameLyrics(attempt, trackId);
        requireCookie(attempt);
        return { ...audio, ...lyrics };
      }
      throw new Error();
    } catch {
      if (current !== attempt || !attempt.cookie) return expired();
      throw new Error('暂时无法读取网易云音乐。');
    }
  }

  return { begin, check, logout, tracks, play, refresh, game };
}

module.exports = { createSession };
