// Runs the Worker against an in-memory KV: `npm test`. No network, no login.
import { afterEach, beforeEach, mock, test } from "node:test";
import assert from "node:assert/strict";
import { createHash, randomBytes } from "node:crypto";
import worker from "../src/index.ts";
import { FakeKV } from "./fake-kv.mjs";

const BASE = "https://relay.example";
const START = 1_790_000_000_000;

// Only Date is mocked; the Worker's own one-second pause is real.
mock.method(console, "error", () => {});
beforeEach(() => mock.timers.enable({ apis: ["Date"], now: START }));
afterEach(() => mock.timers.reset());
const wait = (s) => mock.timers.setTime(Date.now() + s * 1000);

const newId = () => randomBytes(16).toString("hex");
const newKey = () => randomBytes(32).toString("base64");
function device() {
  const secret = randomBytes(32);
  return {
    key: newKey(),
    relayId: secret.toString("hex"),
    hash: createHash("sha256").update(secret).digest("hex"),
  };
}

const mailbox = (options) => ({ RELAY_STORE: new FakeKV(options) });

/** Exactly the body the shipped clients post. */
const record = (to, from, extra = {}) => ({
  relay_id_hash: to.hash,
  message_id: newId(),
  ciphertext_b64: randomBytes(40).toString("base64"),
  nonce_b64: randomBytes(12).toString("base64"),
  sender_username: "Alice",
  sender_public_key_b64: from.key,
  timestamp: Date.now() / 1000,
  ttl_s: 259200,
  ...extra,
});

const post = (env, body, ip = "203.0.113.5") =>
  worker.fetch(new Request(`${BASE}/store`, {
    method: "POST",
    headers: { "Content-Type": "application/json", "CF-Connecting-IP": ip },
    body: typeof body === "string" ? body : JSON.stringify(body),
  }), env);

async function pending(env, who) {
  const res = await worker.fetch(new Request(`${BASE}/pending?relay_id=${who.relayId}`), env);
  assert.equal(res.status, 200);
  const list = await res.json();
  // A shipped client decodes the array as a whole: one bad field loses it all.
  for (const m of list) {
    assert.match(m.message_id, /^[a-f0-9]{32}$/);
    for (const f of ["ciphertext_b64", "nonce_b64", "sender_username", "sender_public_key_b64"])
      assert.equal(typeof m[f], "string", f);
    assert.ok(Number.isFinite(m.timestamp));
    assert.ok(m.sender_username.isWellFormed());
  }
  return list;
}

const remove = (env, who, id, extra = "") =>
  worker.fetch(new Request(`${BASE}/message/${id}?relay_id=${who.relayId}${extra}`,
    { method: "DELETE" }), env);

const ids = (list) => list.map((m) => m.message_id);

// --- Overlapping requests ---------------------------------------------------

test("every one of many parallel stores is kept", async () => {
  const env = mailbox(), bob = device(), alice = device();
  const sent = Array.from({ length: 25 }, () => record(bob, alice));
  const answers = await Promise.all(sent.map((r) => post(env, r)));
  assert.deepEqual([...new Set(answers.map((a) => a.status))], [200]);
  assert.deepEqual(ids(await pending(env, bob)).sort(), ids(sent).sort());
});

test("a store during a delete is not lost", async () => {
  const env = mailbox(), bob = device(), alice = device();
  const first = record(bob, alice), second = record(bob, alice);
  await post(env, first);
  wait(2);
  await Promise.all([remove(env, bob, first.message_id), post(env, second)]);
  assert.deepEqual(ids(await pending(env, bob)), [second.message_id]);
});

test("records come back oldest first", async () => {
  const env = mailbox(), bob = device(), alice = device();
  const sent = [];
  for (let i = 0; i < 12; i++) {
    sent.push(record(bob, alice));
    await post(env, sent.at(-1));
    wait(1);
  }
  assert.deepEqual(ids(await pending(env, bob)), ids(sent));
});

// --- Never overwritten, never displaced -------------------------------------

test("re-posting an id does not replace the stored record", async () => {
  const env = mailbox(), bob = device(), alice = device(), mallory = device();
  const real = record(bob, alice);
  await post(env, real);
  wait(5);
  assert.equal((await post(env, record(bob, mallory, { message_id: real.message_id }))).status, 200);
  const got = await pending(env, bob);
  assert.ok(got.some((m) => m.ciphertext_b64 === real.ciphertext_b64));
});

test("an id planted first does not swallow the real message", async () => {
  const env = mailbox(), bob = device(), alice = device();
  const real = record(bob, alice);
  // Claims Alice's own key, which nothing stops.
  const junk = record(bob, alice, { message_id: real.message_id });
  await post(env, junk, "198.51.100.9");
  wait(5);
  await post(env, real);
  const got = await pending(env, bob);
  const mine = got.find((m) => m.ciphertext_b64 === real.ciphertext_b64);
  assert.ok(mine);
  // Acknowledging the junk by name leaves the real one in place.
  const bad = got.find((m) => m.ciphertext_b64 === junk.ciphertext_b64);
  await remove(env, bob, bad.message_id, `&record=${bad.record}&reject=1`);
  assert.deepEqual((await pending(env, bob)).map((m) => m.record), [mine.record]);
  // ...and does not make the relay think Bob has the real one.
  const again = await post(env, record(bob, alice, { message_id: real.message_id }));
  assert.equal((await again.json()).collected, undefined);
});

test("the same id in another mailbox is a separate record", async () => {
  const env = mailbox(), bob = device(), eve = device(), alice = device();
  const real = record(bob, alice);
  await post(env, real);
  await post(env, { ...record(eve, alice), message_id: real.message_id });
  assert.deepEqual((await pending(env, bob)).map((m) => m.ciphertext_b64), [real.ciphertext_b64]);
});

test("the identical post again is a duplicate", async () => {
  const env = mailbox(), bob = device(), alice = device();
  const real = record(bob, alice);
  await post(env, real);
  wait(5);
  assert.deepEqual(await (await post(env, real)).json(), { ok: true, tracked: true, duplicate: true });
  assert.equal((await pending(env, bob)).length, 1);
});

test("a collected message is not stored again when its sender re-posts it", async () => {
  const env = mailbox(), bob = device(), alice = device();
  const [viaId, viaRecord] = [record(bob, alice), record(bob, alice)];
  await post(env, viaId);
  await post(env, viaRecord);
  for (const m of await pending(env, bob)) {
    const extra = m.message_id === viaRecord.message_id ? `&record=${m.record}` : "";
    assert.equal((await remove(env, bob, m.message_id, extra)).status, 200);
  }
  wait(73 * 3600);
  for (const m of [viaId, viaRecord]) {
    const answer = await post(env, record(bob, alice, { message_id: m.message_id }));
    assert.deepEqual(await answer.json(), { ok: true, tracked: true, collected: true });
  }
  assert.deepEqual(await pending(env, bob), []);
});

test("a message that expired uncollected can be posted again", async () => {
  const env = mailbox(), bob = device(), alice = device();
  const m = record(bob, alice);
  assert.equal((await (await post(env, m)).json()).tracked, true);
  wait(73 * 3600);
  await post(env, record(bob, alice, { message_id: m.message_id }));
  assert.deepEqual(ids(await pending(env, bob)), [m.message_id]);
});

// --- Validation -------------------------------------------------------------

test("malformed records are refused and cannot reach a client", async () => {
  const env = mailbox(), bob = device(), alice = device();
  const good = record(bob, alice);
  await post(env, good);
  const bad = [
    { ciphertext_b64: "" }, { ciphertext_b64: "not base64!" }, { ciphertext_b64: "AAAA" },
    { ciphertext_b64: 7 }, { ciphertext_b64: "A".repeat(16388) },
    { nonce_b64: "AAAA" }, { nonce_b64: null }, { nonce_b64: "=".repeat(16) },
    { sender_public_key_b64: "k" }, { sender_public_key_b64: undefined },
    { timestamp: "now" }, { timestamp: -1 }, { timestamp: 1e15 },
    { message_id: "A".repeat(32) }, { message_id: 5 },
    { relay_id_hash: "xyz" },
  ];
  for (const b of bad)
    assert.equal((await post(env, record(bob, alice, b))).status, 400, JSON.stringify(b).slice(0, 60));
  const infinite = JSON.stringify(record(bob, alice, { timestamp: 1 }))
    .replace('"timestamp":1', '"timestamp":1e999');
  assert.equal((await post(env, infinite)).status, 400);
  for (const text of ["", "null", "[]", "{", '"x"'])
    assert.equal((await post(env, text)).status, 400, text);
  assert.equal((await post(env, "x".repeat(70000))).status, 413);
  assert.deepEqual(ids(await pending(env, bob)), [good.message_id]);
});

test("a name is always valid text, however it was sent", async () => {
  const env = mailbox(), bob = device(), alice = device();
  const names = ["\ud83d", "a".repeat(63) + "😀", "😀".repeat(40), 42, null];
  for (const sender_username of names)
    assert.equal((await post(env, record(bob, alice, { sender_username }))).status, 200);
  for (const m of await pending(env, bob)) assert.ok(m.sender_username.length <= 64);
});

test("a missing timestamp still means now", async () => {
  const env = mailbox(), bob = device(), alice = device();
  await post(env, record(bob, alice, { timestamp: undefined }));
  assert.equal((await pending(env, bob))[0].timestamp, START / 1000);
});

test("an encrypted quote travels with its message, and a bad one is left out", async () => {
  const env = mailbox(), bob = device(), alice = device();
  const quote = {
    reply_b64: randomBytes(60).toString("base64"),
    reply_nonce_b64: randomBytes(12).toString("base64"),
  };
  await post(env, record(bob, alice, quote));
  wait(1);
  for (const bad of [{ reply_b64: 5 }, { reply_nonce_b64: "AAAA" }, { reply_b64: "A".repeat(5000) }])
    assert.equal((await post(env, record(bob, alice, { ...quote, ...bad }))).status, 200);
  const [first, ...rest] = await pending(env, bob);
  assert.deepEqual({ reply_b64: first.reply_b64, reply_nonce_b64: first.reply_nonce_b64 }, quote);
  assert.equal(rest.length, 3);
  for (const m of rest) assert.ok(!("reply_b64" in m) && !("reply_nonce_b64" in m));
});

// --- Quotas -----------------------------------------------------------------

test("one address cannot fill a mailbox, nor use up somebody else's share", async () => {
  const env = mailbox(), bob = device(), alice = device();
  let refused = 0;
  for (let i = 0; i < 400; i++) {
    // A new claimed key every time, then Alice's own.
    const claimed = i < 250 ? device() : alice;
    if ((await post(env, record(bob, claimed), "198.51.100.9")).status === 429) refused++;
  }
  assert.equal(refused, 100);
  const real = record(bob, alice);
  assert.equal((await post(env, real)).status, 200);
});

test("one claimed sender at one address gets 100", async () => {
  const env = mailbox(), bob = device(), alice = device();
  for (let i = 0; i < 100; i++) assert.equal((await post(env, record(bob, alice))).status, 200);
  assert.equal((await post(env, record(bob, alice))).status, 429);
  assert.equal((await post(env, record(bob, device()))).status, 200, "a colleague behind the same address");
});

test("an IPv6 host cannot use its /64 as many addresses", async () => {
  const env = mailbox(), bob = device();
  let ok = 0;
  for (let i = 1; i <= 310; i++) {
    const ip = i % 2 ? `2001:db8:0:1::${i.toString(16)}` : `2001:0db8::1:0:0:0:${i.toString(16)}`;
    if ((await post(env, record(bob, device()), ip)).status === 200) ok++;
  }
  assert.equal(ok, 300);
  assert.equal((await post(env, record(bob, device()), "2001:db8:0:2::1")).status, 200);
});

test("junk nobody deletes cannot hide real messages for more than minutes", async () => {
  const env = mailbox(), bob = device(), alice = device();
  for (let i = 0; i < 300; i++) await post(env, record(bob, device()), "198.51.100.9");
  wait(1);
  const real = [record(bob, alice), record(bob, alice)];
  for (const r of real) { await post(env, r); wait(1); }
  const got = [];
  for (let polls = 0; polls < 10; polls++) {
    const reply = await pending(env, bob);
    assert.ok(reply.length <= 100);
    for (const id of ids(reply).filter((id) => ids(real).includes(id) && !got.includes(id))) {
      got.push(id);
      await remove(env, bob, id);
    }
    wait(30);
  }
  // Both, and in the order they were sent.
  assert.deepEqual(got, ids(real));
});

// --- Eventual consistency and the free plan's limits -------------------------

test("a record that shows up late in list is still delivered", async () => {
  const env = mailbox({ listLag: 90 }), bob = device(), alice = device();
  const sent = [record(bob, alice), record(bob, alice)];
  await post(env, sent[0]);
  wait(55);                       // inside the time the bell is not rung again
  await post(env, sent[1]);
  const got = new Set();
  for (let polls = 0; polls < 12; polls++) {
    for (const id of ids(await pending(env, bob))) {
      got.add(id);
      await remove(env, bob, id);
    }
    wait(30);
  }
  assert.deepEqual([...got].sort(), ids(sent).sort());
});

test("a quiet mailbox is polled without listing", async () => {
  const env = mailbox(), bob = device(), alice = device();
  for (let i = 0; i < 20; i++) { await pending(env, bob); wait(30); }
  assert.equal(env.RELAY_STORE.ops.list, 0);

  const m = record(bob, alice);
  await post(env, m);
  assert.deepEqual(ids(await pending(env, bob)), [m.message_id]);
  await remove(env, bob, m.message_id);
  for (let i = 0; i < 12; i++) { await pending(env, bob); wait(30); }
  const settled = env.RELAY_STORE.ops.list;
  for (let i = 0; i < 100; i++) { await pending(env, bob); wait(30); }
  assert.equal(env.RELAY_STORE.ops.list, settled);

  // And the next message wakes it up again.
  const next = record(bob, alice);
  await post(env, next);
  assert.deepEqual(ids(await pending(env, bob)), [next.message_id]);
});

test("a write KV refuses is reported, never answered ok", async () => {
  const env = mailbox(), bob = device(), alice = device();
  env.RELAY_STORE.failPuts = (key) => key.startsWith("rec:");
  assert.equal((await post(env, record(bob, alice))).status, 503);
});

test("a record whose bell failed is announced by the retry", async () => {
  const env = mailbox(), bob = device(), alice = device();
  const m = record(bob, alice);
  env.RELAY_STORE.failPuts = (key) => key.startsWith("bell:");
  assert.equal((await post(env, m)).status, 503);
  env.RELAY_STORE.failPuts = () => false;
  wait(30);
  assert.equal((await post(env, m)).status, 200);
  assert.deepEqual(ids(await pending(env, bob)), [m.message_id]);
});

test("records are found across list pages with holes in them", async () => {
  const env = mailbox({ pageSize: 3 }), bob = device(), alice = device();
  const sent = Array.from({ length: 10 }, () => record(bob, alice));
  for (const m of sent) await post(env, m);
  assert.equal((await pending(env, bob)).length, 10);
});

test("records expire after 72 hours at most", async () => {
  const env = mailbox(), bob = device(), alice = device();
  await post(env, record(bob, alice, { ttl_s: 1e9 }));
  wait(72 * 3600 + 1);
  assert.deepEqual(await pending(env, bob), []);
});

// --- Ownership --------------------------------------------------------------

test("only the recipient can read or delete", async () => {
  const env = mailbox(), bob = device(), alice = device();
  const m = record(bob, alice);
  await post(env, m);
  assert.deepEqual(await pending(env, alice), []);
  assert.equal((await remove(env, alice, m.message_id)).status, 404);
  const [stored] = await pending(env, bob);
  await remove(env, alice, m.message_id, `&record=${stored.record}`);
  assert.equal((await pending(env, bob)).length, 1);
  assert.equal((await remove(env, bob, m.message_id)).status, 200);
  assert.equal((await pending(env, bob)).length, 0);
});

// --- Records stored by the version before this one ---------------------------

async function seedOld(env, to, messages) {
  for (const m of messages) {
    const { ttl_s, ...stored } = m;
    await env.RELAY_STORE.put(`msg:${m.message_id}`,
      JSON.stringify({ ...stored, stored_at: Date.now() / 1000 }), { expirationTtl: 259200 });
  }
  await env.RELAY_STORE.put(`inbox:${to.hash}`,
    JSON.stringify(ids(messages)), { expirationTtl: 259200 });
}

test("a mailbox in the old format is drained, before the new records", async () => {
  const env = mailbox(), bob = device(), alice = device();
  const old = [record(bob, alice), record(bob, alice), record(bob, alice)];
  await seedOld(env, bob, old);
  wait(10);
  const fresh = record(bob, alice);
  await post(env, fresh);
  assert.deepEqual(ids(await pending(env, bob)), ids([...old, fresh]));
  for (const m of [...old, fresh]) {
    assert.equal((await remove(env, alice, m.message_id)).status >= 403, true);
    assert.equal((await remove(env, bob, m.message_id)).status, 200);
  }
  wait(10);
  assert.deepEqual(await pending(env, bob), []);
  assert.deepEqual(env.RELAY_STORE.keys("inbox:"), []);
  assert.deepEqual(env.RELAY_STORE.keys("msg:"), []);
  assert.equal((await (await post(env, old[0])).json()).collected, true);
});

test("junk in an old mailbox no longer blocks the rest of it", async () => {
  const env = mailbox(), bob = device(), alice = device();
  const good = record(bob, alice);
  await seedOld(env, bob, [
    record(bob, alice, { timestamp: null }),
    record(bob, alice, { nonce_b64: "A" }),
    good,
    record(bob, alice, { sender_username: "\ud83d" }),
  ]);
  assert.equal((await pending(env, bob)).length, 2);
  assert.ok(ids(await pending(env, bob)).includes(good.message_id));
});
