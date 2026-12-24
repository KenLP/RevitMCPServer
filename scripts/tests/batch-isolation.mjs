// Opt-in live regression. Creates a new disposable document, never accepts an existing RVT.
// node scripts/tests/batch-isolation.mjs 2026 <absolute path to Default_M_ENU.rte>
import assert from "node:assert/strict";
import { mkdtempSync, readFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

const [year, template] = process.argv.slice(2);
assert(["2025", "2026", "2027"].includes(year) && template?.endsWith(".rte"));
const base = "http://127.0.0.1:" + (7891 + Number(year) - 2026);
const path = join(mkdtempSync(join(tmpdir(), "batch-test-")), "scratch.rvt");
const token = readFileSync(join(process.env.APPDATA, "Autodesk", "Revit", "Addins", year, "revit-mcp-token.txt"), "utf8").trim();

async function post(body) {
  const res = await fetch(base + (body.steps ? "/mcp/batch" : "/mcp"), {
    method: "POST", headers: { authorization: "Bearer " + token, "content-type": "application/json" },
    body: JSON.stringify(body),
  });
  return res.json();
}
async function call(command, params = {}) {
  const result = await post({ command, params });
  assert(result.ok, JSON.stringify(result.error));
  return result.data;
}
const level = (name, elevation) => ({ command: "create_level", params: { name, elevation, units: "meters" } });
await call("new_document", { template, path });
const checkTarget = async () => assert.equal((await call("get_document_info")).pathName, path);
await checkTarget();
const { id } = await call("create_wall", {
  start: { x: 0, y: 0 }, end: { x: 5, y: 0 }, levelName: "Level 1", units: "meters",
});
const comment = { id, parameterName: "Comments" };
const original = (await call("get_parameter", comment)).value;
const steps = [
  { command: "set_parameter_batch", params: { ids: [id, 999999999], parameterName: "Comments", value: "unexpected", atomic: true } },
  { command: "get_parameter", params: comment },
  level("BAD{NAME}", 40),
  level("Independent", 30),
  level("Independent 2", 31),
];
for (const dryRun of [true, false]) {
  await checkTarget();
  const batch = await post({ steps, dryRun, stopOnError: false });
  assert(batch.ok && batch.hadFailures, JSON.stringify(batch.error));
  assert.equal(batch.committed, !dryRun);
  assert.deepEqual(batch.results.map(r => r.ok), [false, true, false, true, true]);
  assert.equal(batch.results[1].data.value, original);
  assert.equal(batch.results[2].error.code, "invalid_chars");
  assert.equal((await call("get_parameter", comment)).value, original);
  const { levels } = await call("list_levels");
  assert(!levels.some(l => Math.abs(l.elevationMeters - 40) < 0.001));
  assert.equal(levels.filter(l => l.name.startsWith("Independent")).length, dryRun ? 0 : 2);
}
console.log("Batch isolation passed. One Undo should remove both independent levels.", path);
