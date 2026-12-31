/**
 * LAN Messenger Cloud Relay — Cloudflare Worker
 *
 * Provides a zero-account cloud mailbox for offline message delivery.
 * Messages are stored encrypted; the Worker never sees plaintext.
 *
 * Authentication (zero-knowledge):
 *   - Each device derives  relay_id  = SHA256(private_key_bytes || "relay-v1")  [private]
 *   - Devices publish      relay_id_hash = SHA256(relay_id)                     [in discovery]
 *   - To store: sender POSTs with target's relay_id_hash (learned from discovery)
 *   - To retrieve: recipient GETs with their own relay_id; the mailbox is the
 *     one named SHA256(relay_id), so nobody else can read or empty it.
 *   - Storing is NOT authenticated. Anybody who knows a relay_id_hash can post,
 *     and `sender_public_key_b64` is only a claim. The quotas below limit what
 *     that is worth; the recipient's AES-GCM check is what proves a sender.
 *
 * KV schema:
 *   rec:{relay_id_hash}:{message_id}:{digest} → StoredMessage JSON (72 h)
 *        One key per record. Nothing is ever read, changed and written back, so
 *        overlapping requests cannot lose each other's records. The digest covers
 *        the content, so a re-post of an id can never overwrite what is there.
 *        Metadata carries what listing needs: RecordMeta.
 *   done:{relay_id_hash}:{message_id} → "1" (30 days), once the recipient has
 *        deleted the message as delivered. A sender that gets no receipt re-posts
 *        after the 72 hours; this is how it learns there is nothing left to do,
 *        and why a message the recipient has since deleted does not come back.
 *   bell:{relay_id_hash} → token, changed when something was stored
 *   seen:{relay_id_hash} → the token a recipient has emptied the mailbox at
 *        `list` is limited to 1,000 a day on the free plan and clients poll every
 *        30 s, so a poll lists only while the bell says there may be something.
 *
 *   Written by earlier versions, still drained and deleted, never written:
 *   msg:{message_id}, inbox:{relay_id_hash} (one JSON array of message ids)
 *
 * Endpoints:
 *   POST   /store               Store an encrypted message
 *   GET    /pending?relay_id=…  Fetch pending messages for this device
 *   DELETE /message/:id?relay_id=…[&record=…][&reject=1] Delete a delivered message
 *
 * `tracked: true` in a /store answer says this version keeps `done:` keys. The
 * one before it did not, so a client may re-post an expired message only where
 * it has seen that.
 */

interface Env {
  RELAY_STORE: KVNamespace;
}

interface StoredMessage {
  relay_id_hash: string;         // SHA256(relay_id) hex — the recipient's mailbox address
  message_id: string;            // 32-char lowercase hex
  ciphertext_b64: string;        // AES-GCM ciphertext already encrypted by sender
  nonce_b64: string;             // 12-byte nonce, base64
  sender_username: string;
  sender_public_key_b64: string; // sender's X25519 public key, base64 (a claim)
  timestamp: number;             // original send timestamp (Unix seconds)
  stored_at: number;             // when we stored it (Unix seconds)
  // The quote of a reply, encrypted by the sender like the message itself.
  // Optional, and in fields of its own: clients that do not know them ignore
  // them and still show the message.
  reply_b64?: string;
  reply_nonce_b64?: string;
}

interface RecordMeta {
  t: number;   // stored_at
  s: string;   // tag of the claimed sender key
  a: string;   // tag of the address it was posted from, salted with the mailbox
}

interface RecordKey extends RecordMeta {
  name: string;
  id: string;
  digest: string;
}

const TTL_SECONDS = 72 * 60 * 60;   // 72 hours
// Base64-encoded ciphertext length limit. AES-GCM overhead is 16-byte tag → base64 of
// (plaintext + 16 bytes). A 4 KB text message base64-encodes to ~5.5 KB. Allow 16 KB
// to accommodate rich text with embedded data; well within KV value limits (25 MB).
const MAX_CT_LEN = 16384;
const MAX_REPLY_LEN = 4096;
const MAX_BODY_BYTES = 64 * 1024;
// Year 9999. .NET's DateTimeOffset throws beyond it.
const MAX_TIMESTAMP = 253402300799;

// Mailbox quotas. They nest so that filling one leaves room in the next: a sender
// is a claimed key *at an address*, so claiming somebody else's key from another
// network does not use up their share. An office is one address, hence the
// generous middle one. The total stays under one 1,000-key list page.
const MAX_PER_SENDER = 100;
const MAX_PER_ADDRESS = 300;
const MAX_INBOX = 900;
// A second record under an id that is already stored is normally a sender whose
// first answer got lost. It is kept, not refused: if the first was planted by
// somebody else, refusing would throw the real message away and say "ok".
const MAX_PER_ID = 3;

const MAX_PER_POLL = 100;

// As long as clients go on re-posting a message nobody has confirmed.
const DONE_TTL_SECONDS = 30 * 24 * 60 * 60;

// A bell younger than this is not rung again (KV allows one write a second per
// key), and one is only marked as seen when it is much older than this, so every
// record stored under a skipped ring has long become visible to `list`.
const BELL_REUSE_SECONDS = 60;
const BELL_SETTLED_SECONDS = 180;
// `seen` expires so that even a record KV was unusually slow to show is found.
const SEEN_TTL_SECONDS = 6 * 60 * 60;

// Per-isolate notes that save KV reads on quiet polls. Losing one costs a read.
const seenHere = new Map<string, { token: string; until: number }>();
const noLegacyInbox = new Map<string, number>();
const NOTE_SECONDS = 600;

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

function toHex(buf: ArrayBuffer): string {
  return Array.from(new Uint8Array(buf))
    .map((b) => b.toString(16).padStart(2, "0"))
    .join("");
}

async function sha256Hex(bytes: Uint8Array): Promise<string> {
  return toHex(await crypto.subtle.digest("SHA-256", bytes));
}

async function tag(text: string, length: number): Promise<string> {
  return (await sha256Hex(new TextEncoder().encode(text))).slice(0, length);
}

function fromHex(hex: string): Uint8Array {
  const out = new Uint8Array(hex.length / 2);
  for (let i = 0; i < hex.length; i += 2) {
    out[i >> 1] = parseInt(hex.slice(i, i + 2), 16);
  }
  return out;
}

/** Decoded length of canonical, padded base64 — or -1 if it is anything else. */
function base64Length(s: string): number {
  if (s.length % 4 !== 0 || !/^[A-Za-z0-9+/]*={0,2}$/.test(s)) return -1;
  const padding = s.endsWith("==") ? 2 : s.endsWith("=") ? 1 : 0;
  return (s.length / 4) * 3 - padding;
}

/**
 * At most 64 UTF-16 units, and always well-formed. Half an emoji is valid JSON
 * but not valid text, and it stops shipped clients from reading the *whole*
 * reply. Cutting at 64 used to be able to create one.
 */
function safeName(value: unknown): string {
  if (typeof value !== "string") return "";
  let out = "";
  for (const ch of value) {
    const code = ch.codePointAt(0)!;
    const next = code >= 0xd800 && code <= 0xdfff ? "\ufffd" : ch;
    if (out.length + next.length > 64) break;
    out += next;
  }
  return out;
}

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { "Content-Type": "application/json" },
  });
}

const now = () => Date.now() / 1000;
const isId = (v: unknown): v is string =>
  typeof v === "string" && /^[a-f0-9]{32}$/.test(v);

/** The body as text, or null once it passes the limit — read no further. */
async function readBody(req: Request): Promise<string | null> {
  if (Number(req.headers.get("content-length") ?? 0) > MAX_BODY_BYTES) return null;
  if (!req.body) return "";
  const reader = req.body.getReader();
  const chunks: Uint8Array[] = [];
  let size = 0;
  for (;;) {
    const { done, value } = await reader.read();
    if (done) break;
    size += value.byteLength;
    if (size > MAX_BODY_BYTES) {
      await reader.cancel();
      return null;
    }
    chunks.push(value);
  }
  const all = new Uint8Array(size);
  let at = 0;
  for (const c of chunks) {
    all.set(c, at);
    at += c.byteLength;
  }
  return new TextDecoder().decode(all);
}

/** One person's network: the IPv4 address, or the /64 an IPv6 host sits in. */
function network(address: string | null): string {
  if (!address) return "unknown";
  if (!address.includes(":")) return address;
  const [head, tail] = address.split("::");
  const groups = head ? head.split(":") : [];
  const after = tail ? tail.split(":").length : 0;
  while (address.includes("::") && groups.length + after < 8) groups.push("0");
  return groups.concat(tail ? tail.split(":") : []).slice(0, 4)
    .map((g) => g.toLowerCase().replace(/^0+(?=.)/, "")).join(":");
}

/** What `/pending` may return: anything else breaks a shipped client's decode. */
function isServable(m: unknown, hash: string): m is StoredMessage {
  if (typeof m !== "object" || m === null) return false;
  const r = m as Record<string, unknown>;
  return r.relay_id_hash === hash && isId(r.message_id) &&
    typeof r.ciphertext_b64 === "string" && base64Length(r.ciphertext_b64) >= 16 &&
    typeof r.nonce_b64 === "string" && base64Length(r.nonce_b64) === 12 &&
    typeof r.sender_public_key_b64 === "string" &&
    base64Length(r.sender_public_key_b64) === 32 &&
    typeof r.timestamp === "number" && r.timestamp >= 0 && r.timestamp <= MAX_TIMESTAMP;
}

/** The two reply fields if both are usable. Never a reason to refuse a message. */
function replyFields(r: Record<string, unknown>) {
  const { reply_b64, reply_nonce_b64 } = r;
  return typeof reply_b64 === "string" && reply_b64.length <= MAX_REPLY_LEN &&
    base64Length(reply_b64) >= 16 &&
    typeof reply_nonce_b64 === "string" && base64Length(reply_nonce_b64) === 12
    ? { reply_b64, reply_nonce_b64 } : {};
}

function parse(raw: string): unknown {
  try {
    return JSON.parse(raw);
  } catch {
    return null;
  }
}

/** Every record key under a prefix, with its metadata. */
async function listRecords(env: Env, prefix: string): Promise<RecordKey[]> {
  const out: RecordKey[] = [];
  let cursor: string | undefined;
  do {
    const page: KVNamespaceListResult<RecordMeta, string> =
      await env.RELAY_STORE.list<RecordMeta>({ prefix, cursor });
    for (const k of page.keys) {
      const [, , id, digest] = k.name.split(":");
      if (!isId(id) || !digest) continue;
      out.push({
        name: k.name, id, digest,
        t: k.metadata?.t ?? 0, s: k.metadata?.s ?? "", a: k.metadata?.a ?? "",
      });
    }
    cursor = page.list_complete ? undefined : page.cursor;
  } while (cursor);
  return out;
}

// ---------------------------------------------------------------------------
// Main
// ---------------------------------------------------------------------------

export default {
  async fetch(req: Request, env: Env): Promise<Response> {
    try {
      return await route(req, env);
    } catch (e) {
      // KV throws when a daily quota is used up or a write is rate limited. The
      // client must hear "not stored" and keep the message, never a bare "ok".
      console.error("relay request failed", e);
      return new Response("Temporarily unavailable", { status: 503 });
    }
  },
};

async function route(req: Request, env: Env): Promise<Response> {
  const url = new URL(req.url);
  const path = url.pathname;

  if (req.method === "POST" && path === "/store") {
    return handleStore(req, env);
  }
  if (req.method === "GET" && path === "/pending") {
    return handlePending(env, url);
  }
  const m = path.match(/^\/message\/([a-f0-9]{32})$/);
  if (req.method === "DELETE" && m) {
    return handleDelete(env, url, m[1]);
  }
  if (req.method === "GET" && path === "/health") {
    return new Response("ok", { status: 200 });
  }
  return new Response("Not found", { status: 404 });
}

// ---------------------------------------------------------------------------
// POST /store
// ---------------------------------------------------------------------------

async function handleStore(req: Request, env: Env): Promise<Response> {
  const text = await readBody(req);
  if (text === null) return new Response("Body too large", { status: 413 });
  const parsed = parse(text);
  if (typeof parsed !== "object" || parsed === null)
    return new Response("Bad JSON", { status: 400 });

  const fields = parsed as Record<string, unknown>;
  const {
    relay_id_hash,
    message_id,
    ciphertext_b64,
    nonce_b64,
    sender_username,
    sender_public_key_b64,
    timestamp,
    ttl_s,
  } = fields;

  if (
    typeof relay_id_hash !== "string" ||
    !/^[a-f0-9]{64}$/.test(relay_id_hash)
  )
    return new Response("Invalid relay_id_hash", { status: 400 });

  if (!isId(message_id))
    return new Response("Invalid message_id", { status: 400 });

  const msg: StoredMessage = {
    relay_id_hash,
    message_id,
    ciphertext_b64: ciphertext_b64 as string,
    nonce_b64: nonce_b64 as string,
    sender_username: safeName(sender_username),
    sender_public_key_b64: sender_public_key_b64 as string,
    // Absent has always meant "now". Present but impossible is refused: 1e999
    // parses to Infinity, which JSON writes back as null.
    timestamp: (timestamp ?? now()) as number,
    stored_at: now(),
    ...replyFields(fields),
  };
  if (typeof ciphertext_b64 === "string" && ciphertext_b64.length > MAX_CT_LEN)
    return new Response("Invalid or oversized ciphertext", { status: 400 });
  if (!isServable(msg, relay_id_hash))
    return new Response("Malformed record", { status: 400 });

  if (await env.RELAY_STORE.get(`done:${relay_id_hash}:${message_id}`))
    return json({ ok: true, tracked: true, collected: true });

  const digest = await tag(
    [msg.sender_public_key_b64, msg.nonce_b64, msg.ciphertext_b64].join("|"), 32);
  const meta: RecordMeta = {
    t: msg.stored_at,
    s: await tag(msg.sender_public_key_b64, 16),
    a: await tag(
      `${relay_id_hash}|${network(req.headers.get("cf-connecting-ip"))}`, 16),
  };

  const mailbox = await listRecords(env, `rec:${relay_id_hash}:`);
  const sameId = mailbox.filter((r) => r.id === message_id);
  if (sameId.some((r) => r.digest === digest) || sameId.length >= MAX_PER_ID) {
    // Ring again: the first attempt may have died between record and bell.
    await ringBell(env, relay_id_hash);
    return json({ ok: true, tracked: true, duplicate: true });
  }

  const fromAddress = mailbox.filter((r) => r.a === meta.a);
  if (
    mailbox.length >= MAX_INBOX ||
    fromAddress.length >= MAX_PER_ADDRESS ||
    fromAddress.filter((r) => r.s === meta.s).length >= MAX_PER_SENDER
  )
    return new Response("Inbox full", { status: 429 });

  const ttl = Math.floor(Math.min(
    Math.max(typeof ttl_s === "number" ? ttl_s : TTL_SECONDS, 300),
    TTL_SECONDS
  ));

  // Record first, bell second. A bell with nothing behind it costs a list; a
  // record with no bell would wait for the next one.
  await env.RELAY_STORE.put(
    `rec:${relay_id_hash}:${message_id}:${digest}`, JSON.stringify(msg),
    { expirationTtl: ttl, metadata: meta });
  await ringBell(env, relay_id_hash);

  return json({ ok: true, tracked: true });
}

const bellAge = (token: string) => now() - Number(token.split("-")[0]);

async function ringBell(env: Env, hash: string): Promise<void> {
  const key = `bell:${hash}`;
  const rangJustNow = async () => {
    const token = await env.RELAY_STORE.get(key);
    return token !== null && bellAge(token) < BELL_REUSE_SECONDS;
  };
  const ring = () => env.RELAY_STORE.put(
    key, `${now().toFixed(3)}-${crypto.randomUUID()}`,
    { expirationTtl: TTL_SECONDS + 3600 });

  if (await rangJustNow()) return;
  try {
    await ring();
  } catch {
    // Usually another sender in the same second, whose ring will do. If there
    // is none and a second try fails too, the caller answers 503 and the sender
    // keeps its copy.
    await new Promise((r) => setTimeout(r, 1100));
    if (!(await rangJustNow())) await ring();
  }
}

// ---------------------------------------------------------------------------
// GET /pending?relay_id=<64-hex>
// ---------------------------------------------------------------------------

async function handlePending(env: Env, url: URL): Promise<Response> {
  const relayId = url.searchParams.get("relay_id");
  if (!relayId || !/^[a-f0-9]{64}$/.test(relayId)) {
    return new Response("Missing or invalid relay_id", { status: 400 });
  }

  // Ownership proof: the mailbox is the one named SHA256(relay_id)
  const hash = await sha256Hex(fromHex(relayId));
  const legacy = await legacyMessages(env, hash);
  const current = await currentMessages(env, hash);

  return json([...legacy.map((m) => ({ m, digest: "" })), ...current]
    .map(({ m, digest }) => ({
      message_id: m.message_id,
      ciphertext_b64: m.ciphertext_b64,
      nonce_b64: m.nonce_b64,
      sender_username: safeName(m.sender_username),
      sender_public_key_b64: m.sender_public_key_b64,
      timestamp: m.timestamp,
      ...(m.reply_b64 ? { reply_b64: m.reply_b64, reply_nonce_b64: m.reply_nonce_b64 } : {}),
      // Optional. Echoed back as `record` on DELETE it removes exactly this
      // record, not another one posted under the same id in the meantime.
      ...(digest ? { record: digest } : {}),
    })));
}

async function currentMessages(
  env: Env, hash: string
): Promise<{ m: StoredMessage; digest: string }[]> {
  const bell = await env.RELAY_STORE.get(`bell:${hash}`);
  if (!bell) return [];

  const note = seenHere.get(hash);
  if (note && note.token === bell && note.until > now()) return [];
  if (await env.RELAY_STORE.get(`seen:${hash}`) === bell) {
    remember(seenHere, hash, { token: bell, until: now() + NOTE_SECONDS });
    return [];
  }

  const all = await listRecords(env, `rec:${hash}:`);
  if (all.length === 0) {
    if (bellAge(bell) >= BELL_SETTLED_SECONDS) {
      try {
        await env.RELAY_STORE.put(`seen:${hash}`, bell, { expirationTtl: SEEN_TTL_SECONDS });
      } catch { /* only means the next poll lists again */ }
    }
    return [];
  }

  const out: { m: StoredMessage; digest: string }[] = [];
  await Promise.all(takeTurns(all).map(async (r, i) => {
    const raw = await env.RELAY_STORE.get(r.name);
    const m = raw && parse(raw);   // null: expired or deleted since the list
    if (m && isServable(m, hash)) out[i] = { m, digest: r.digest };
  }));
  return out.filter(Boolean);
}

/**
 * The records for one reply, oldest first. When there are more than fit, senders
 * take turns so a flood cannot hide everybody else's messages behind it. Shipped
 * clients never delete a record they cannot decrypt, so who goes first moves on
 * with time; otherwise the same junk could fill every reply. Each sender's own
 * records always leave in order.
 */
function takeTurns(all: RecordKey[]): RecordKey[] {
  const oldestFirst = (a: RecordKey, b: RecordKey) => a.t - b.t;
  all.sort(oldestFirst);
  if (all.length <= MAX_PER_POLL) return all;

  const senders = new Map<string, RecordKey[]>();
  for (const r of all) {
    const key = `${r.a}|${r.s}`;
    const queue = senders.get(key);
    if (queue) queue.push(r); else senders.set(key, [r]);
  }
  const queues = [...senders.values()];
  const start = Math.floor(now() / 30) * MAX_PER_POLL % queues.length;
  const order = [...queues.slice(start), ...queues.slice(0, start)];
  const picked: RecordKey[] = [];
  for (let turn = 0; picked.length < MAX_PER_POLL; turn++) {
    for (const queue of order) {
      if (turn < queue.length && picked.length < MAX_PER_POLL) picked.push(queue[turn]);
    }
  }
  return picked.sort(oldestFirst);
}

function remember<T>(notes: Map<string, T>, key: string, value: T): void {
  if (notes.size >= 5000) notes.clear();
  notes.set(key, value);
}

/** Records an earlier version stored. Nothing adds to these any more. */
async function legacyMessages(env: Env, hash: string): Promise<StoredMessage[]> {
  if ((noLegacyInbox.get(hash) ?? 0) > now()) return [];

  const inboxKey = `inbox:${hash}`;
  const raw = await env.RELAY_STORE.get(inboxKey);
  if (!raw) {
    remember(noLegacyInbox, hash, now() + NOTE_SECONDS);
    return [];
  }

  const parsed = parse(raw);
  const listed = Array.isArray(parsed) ? parsed : [];
  const ids = [...new Set(listed.filter(isId))];
  const found = await Promise.all(ids.map(async (id) => {
    const value = await env.RELAY_STORE.get(`msg:${id}`);
    const m = value && parse(value);
    return m && isServable(m, hash) ? m : null;
  }));
  const live = found.filter((m): m is StoredMessage => m !== null);

  // Expired, delivered and malformed ones leave the index here. Only ever
  // removing ids makes this safe to race with itself.
  if (live.length < listed.length) {
    try {
      if (live.length > 0) {
        await env.RELAY_STORE.put(
          inboxKey, JSON.stringify(live.map((m) => m.message_id)),
          { expirationTtl: TTL_SECONDS });
      } else {
        await env.RELAY_STORE.delete(inboxKey);
      }
    } catch { /* tidying only; the next poll tries again */ }
  }
  return live;
}

// ---------------------------------------------------------------------------
// DELETE /message/:id?relay_id=<64-hex>[&record=<digest>][&reject=1]
// ---------------------------------------------------------------------------

async function handleDelete(
  env: Env,
  url: URL,
  messageId: string
): Promise<Response> {
  const relayId = url.searchParams.get("relay_id");
  if (!relayId || !/^[a-f0-9]{64}$/.test(relayId)) {
    return new Response("Missing or invalid relay_id", { status: 400 });
  }
  const hash = await sha256Hex(fromHex(relayId));

  const keys: string[] = [];
  const record = url.searchParams.get("record");
  if (record) {
    if (!isId(record)) return new Response("Invalid record", { status: 400 });
    const key = `rec:${hash}:${messageId}:${record}`;
    if (await env.RELAY_STORE.get(key)) keys.push(key);
  } else {
    // An older client, or a record an earlier version stored.
    keys.push(...(await listRecords(env, `rec:${hash}:${messageId}:`)).map((r) => r.name));
    const legacyKey = `msg:${messageId}`;
    const raw = await env.RELAY_STORE.get(legacyKey);
    if (raw) {
      const legacy = parse(raw) as Partial<StoredMessage> | null;
      // Its index entry is dropped by the next /pending. Rewriting that here for
      // every record would run into KV's one write a second.
      if (legacy?.relay_id_hash === hash) keys.push(legacyKey);
      else if (keys.length === 0) return new Response("Forbidden", { status: 403 });
    }
  }
  if (keys.length === 0) return new Response("Not found", { status: 404 });

  // `reject` is a record the recipient could not read. The real message may
  // still come under the same id, so that must not count as delivered.
  if (url.searchParams.get("reject") !== "1") {
    try {
      await env.RELAY_STORE.put(`done:${hash}:${messageId}`, "1",
        { expirationTtl: DONE_TTL_SECONDS });
    } catch { /* costs a re-post the recipient will recognise; deleting matters more */ }
  }
  await Promise.all(keys.map((key) => env.RELAY_STORE.delete(key)));
  return json({ ok: true });
}
