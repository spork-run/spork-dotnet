#!/usr/bin/env node
// Compares the committed openapi.snapshot.json against the live Spork OpenAPI
// document and exits non-zero on drift.
//
//   node .github/scripts/schema-drift.mjs            check (what CI runs)
//   node .github/scripts/schema-drift.mjs --update   rewrite the snapshot from live
//
// openapi.snapshot.json is the full OpenAPI document exactly as served by
// https://api.spork.run/openapi.json. Documentation-only edits (description,
// summary, examples) are ignored; anything that changes the API surface fails.

import { readFileSync, writeFileSync } from "node:fs";

const SNAPSHOT = process.env.SPORK_OPENAPI_SNAPSHOT || "openapi.snapshot.json";
const LIVE_URL = process.env.SPORK_OPENAPI_URL || "https://api.spork.run/openapi.json";
const REGEN = "Regenerate it with: node .github/scripts/schema-drift.mjs --update";
const DOC_KEYS = new Set(["description", "summary", "example", "examples", "externalDocs"]);
const METHODS = ["get", "put", "post", "delete", "options", "head", "patch", "trace"];

function fail(message) {
  console.error(message);
  process.exit(1);
}

const isObject = (v) => v !== null && typeof v === "object" && !Array.isArray(v);

// Throws with a human-readable reason if `doc` is not a usable OpenAPI document.
function assertOpenApi(doc, label) {
  if (!isObject(doc)) throw new Error(`${label} is not a JSON object`);
  if (typeof doc.openapi !== "string") {
    throw new Error(`${label} has no top-level "openapi" version string (found keys: ${Object.keys(doc).join(", ") || "none"})`);
  }
  if (!isObject(doc.components?.schemas) || Object.keys(doc.components.schemas).length === 0) {
    throw new Error(`${label} has no "components.schemas" object`);
  }
  if (!isObject(doc.paths) || Object.keys(doc.paths).length === 0) {
    throw new Error(`${label} has no "paths" object`);
  }
}

// Canonical JSON with sorted keys and documentation-only fields removed.
// Keys directly under "properties" are property names, never doc fields.
function canonical(value, parentKey) {
  if (Array.isArray(value)) return `[${value.map((v) => canonical(v)).join(",")}]`;
  if (!isObject(value)) return JSON.stringify(value);
  const keys = Object.keys(value)
    .filter((k) => parentKey === "properties" || !DOC_KEYS.has(k))
    .sort();
  return `{${keys.map((k) => `${JSON.stringify(k)}:${canonical(value[k], k)}`).join(",")}}`;
}

function diffKeys(snapObj = {}, liveObj = {}, noun, out) {
  const shared = [];
  for (const k of Object.keys(snapObj)) {
    if (k in liveObj) shared.push(k);
    else out.push(`Removed from live ${noun}: ${k}`);
  }
  for (const k of Object.keys(liveObj)) {
    if (!(k in snapObj)) out.push(`New live ${noun} not in snapshot: ${k}`);
  }
  return shared;
}

function operations(doc) {
  const ops = {};
  for (const [path, item] of Object.entries(doc.paths ?? {})) {
    for (const m of METHODS) if (item?.[m]) ops[`${m.toUpperCase()} ${path}`] = { ...item[m], parameters: [...(item.parameters ?? []), ...(item[m].parameters ?? [])] };
  }
  return ops;
}

function compare(snap, live) {
  const out = [];
  if (snap.info?.version !== live.info?.version) {
    out.push(`API version changed: snapshot ${snap.info?.version} -> live ${live.info?.version}`);
  }
  for (const name of diffKeys(snap.components.schemas, live.components.schemas, "schema", out)) {
    const s = snap.components.schemas[name];
    const l = live.components.schemas[name];
    if (canonical(s) === canonical(l)) continue;
    const sp = Object.keys(s.properties ?? {}).sort();
    const lp = Object.keys(l.properties ?? {}).sort();
    if (sp.join() !== lp.join()) {
      const added = lp.filter((p) => !sp.includes(p));
      const removed = sp.filter((p) => !lp.includes(p));
      out.push(`Schema ${name} properties changed:${added.length ? ` added ${added.join(", ")};` : ""}${removed.length ? ` removed ${removed.join(", ")};` : ""}`.replace(/;$/, ""));
    } else {
      const changed = sp.filter((p) => canonical(s.properties[p]) !== canonical(l.properties[p]));
      out.push(`Schema ${name} definition changed${changed.length ? ` (properties: ${changed.join(", ")})` : ""}`);
    }
  }
  const snapOps = operations(snap);
  const liveOps = operations(live);
  for (const op of diffKeys(snapOps, liveOps, "operation", out)) {
    if (canonical(snapOps[op]) !== canonical(liveOps[op])) out.push(`Operation ${op} definition changed`);
  }
  for (const name of diffKeys(snap.webhooks, live.webhooks, "webhook", out)) {
    if (canonical(snap.webhooks[name]) !== canonical(live.webhooks[name])) out.push(`Webhook ${name} definition changed`);
  }
  for (const section of ["parameters", "responses", "requestBodies", "headers", "securitySchemes"]) {
    for (const name of diffKeys(snap.components[section], live.components[section], `components.${section} entry`, out)) {
      if (canonical(snap.components[section][name]) !== canonical(live.components[section][name])) {
        out.push(`components.${section}.${name} definition changed`);
      }
    }
  }
  return out;
}

const res = await fetch(LIVE_URL).catch((e) => fail(`Could not fetch ${LIVE_URL}: ${e.message}`));
if (!res.ok) fail(`Could not fetch ${LIVE_URL}: HTTP ${res.status}`);
const liveText = await res.text();
let live;
try {
  live = JSON.parse(liveText);
  assertOpenApi(live, `Live spec at ${LIVE_URL}`);
} catch (e) {
  fail(`${e.message}. Not touching ${SNAPSHOT}.`);
}

if (process.argv.includes("--update")) {
  writeFileSync(SNAPSHOT, liveText);
  console.log(`Wrote ${SNAPSHOT} from ${LIVE_URL} (API ${live.info?.version})`);
  process.exit(0);
}

let snap;
try {
  snap = JSON.parse(readFileSync(SNAPSHOT, "utf8"));
  assertOpenApi(snap, SNAPSHOT);
} catch (e) {
  const why = e.code === "ENOENT" ? `${SNAPSHOT} does not exist` : e instanceof SyntaxError ? `${SNAPSHOT} is not valid JSON (${e.message})` : e.message;
  fail(`Malformed snapshot: ${why}.\n${SNAPSHOT} must be the full OpenAPI document served by ${LIVE_URL}.\n${REGEN}`);
}

const drift = compare(snap, live);
if (drift.length) {
  fail(`OpenAPI drift between ${SNAPSHOT} and ${LIVE_URL}:\n${drift.map((d) => `  - ${d}`).join("\n")}\nUpdate the SDK for these changes, then: node .github/scripts/schema-drift.mjs --update`);
}
console.log(`OK: snapshot matches live OpenAPI ${live.info?.version}`);
