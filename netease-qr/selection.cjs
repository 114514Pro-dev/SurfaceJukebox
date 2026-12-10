'use strict';

const { randomUUID } = require('node:crypto');
const { closeSync, fsyncSync, mkdirSync, openSync, readFileSync, renameSync, rmSync, writeFileSync } = require('node:fs');
const { dirname } = require('node:path');

const isId = (value) => typeof value === 'string' && /^[1-9][0-9]{0,127}$/.test(value);
const isSelection = (ids) => Array.isArray(ids) && ids.every(isId) && new Set(ids).size === ids.length;

function createSelectionStore(path) {
  function read() {
    let data;
    try {
      data = JSON.parse(readFileSync(path, 'utf8'));
    } catch (error) {
      if (error.code === 'ENOENT') return {};
      throw error;
    }
    if (data?.version !== 1 || !data.accounts || typeof data.accounts !== 'object' || Array.isArray(data.accounts) ||
        Object.entries(data.accounts).some(([id, ids]) => !isId(id) || !isSelection(ids))) throw new Error();
    return data.accounts;
  }

  function load(uid) {
    if (!isId(uid)) throw new Error();
    return new Set(read()[uid]);
  }

  function save(uid, ids) {
    if (!isId(uid) || !isSelection(ids)) throw new Error();
    const accounts = read(); // Do not overwrite other accounts, including on a malformed file.
    if (ids.length) accounts[uid] = ids;
    else delete accounts[uid];
    mkdirSync(dirname(path), { recursive: true, mode: 0o700 });
    const temporary = `${path}.${randomUUID()}.tmp`;
    const fd = openSync(temporary, 'wx', 0o600);
    try {
      try {
        writeFileSync(fd, JSON.stringify({ version: 1, accounts }) + '\n');
        fsyncSync(fd);
      } finally {
        closeSync(fd);
      }
      renameSync(temporary, path);
    } catch (error) {
      try { rmSync(temporary, { force: true }); } catch { /* Keep the original write failure. */ }
      throw error;
    }
  }

  return { load, save };
}

module.exports = { createSelectionStore, isId, isSelection };
