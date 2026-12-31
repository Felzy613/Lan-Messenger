// Workers KV as the relay has to live with it: writes to one key at most once a
// second, `list` that lags behind writes, pages with holes in them, and expiry.
// Time comes from Date.now(), which the tests drive.

const seconds = () => Date.now() / 1000;
const tick = () => new Promise((resolve) => setImmediate(resolve));

export class FakeKV {
  constructor({ listLag = 0, pageSize = 1000 } = {}) {
    this.data = new Map();
    this.listLag = listLag;
    this.pageSize = pageSize;
    this.ops = { get: 0, put: 0, delete: 0, list: 0 };
    this.failPuts = () => false;
  }

  alive(entry) {
    return entry !== undefined && entry.expires > seconds();
  }

  async get(key) {
    this.ops.get++;
    await tick();
    const entry = this.data.get(key);
    return this.alive(entry) ? entry.value : null;
  }

  async put(key, value, { expirationTtl, metadata } = {}) {
    this.ops.put++;
    await tick();
    if (this.failPuts(key)) throw new Error("KV PUT failed: 429 Too Many Requests");
    if (!Number.isInteger(expirationTtl) || expirationTtl < 60) throw new Error("bad expirationTtl");
    if (metadata && JSON.stringify(metadata).length > 1024) throw new Error("metadata too large");
    const before = this.data.get(key);
    if (before && seconds() - before.written < 1) throw new Error("KV PUT failed: 429 Too Many Requests");
    this.data.set(key, { value, metadata, written: seconds(), expires: seconds() + expirationTtl });
  }

  async delete(key) {
    this.ops.delete++;
    await tick();
    this.data.delete(key);
  }

  async list({ prefix = "", cursor } = {}) {
    this.ops.list++;
    await tick();
    const names = [...this.data.keys()].filter((k) => k.startsWith(prefix)).sort();
    const from = cursor ? Number(cursor) : 0;
    const keys = names.slice(from, from + this.pageSize)
      .map((name) => ({ name, entry: this.data.get(name) }))
      .filter(({ entry }) => this.alive(entry) && seconds() - entry.written >= this.listLag)
      .map(({ name, entry }) => ({ name, metadata: entry.metadata, expiration: entry.expires }));
    const next = from + this.pageSize;
    return next < names.length
      ? { keys, list_complete: false, cursor: String(next) }
      : { keys, list_complete: true };
  }

  keys(prefix) {
    return [...this.data.keys()].filter((k) => k.startsWith(prefix));
  }
}
