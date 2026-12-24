import { afterEach, expect, it, vi } from "vitest";

afterEach(() => {
  vi.unstubAllGlobals();
  vi.unstubAllEnvs();
  vi.doUnmock("fs");
  vi.resetModules();
});

const abort = Object.assign(new Error("timeout"), { name: "AbortError" });

it("reconciles a write without reposting it, even with reordered keys", async () => {
  const fetch = vi.fn().mockRejectedValueOnce(abort)
    .mockResolvedValueOnce(Response.json({ status: "pending" }, { status: 202 }))
    .mockResolvedValueOnce(Response.json({ ok: true, data: { id: 99 } }))
    .mockResolvedValueOnce(Response.json({ ok: true, data: { id: 100 } }));
  vi.stubGlobal("fetch", fetch);
  const { callRevit } = await import("../revitClient.js");
  const write = () => callRevit("create_level", { name: "test", elevation: 5 });
  const first = await write();
  expect(first.outcome).toBe("unknown");
  expect(first.requestId).toBe(fetch.mock.calls[0][1].headers["x-request-id"]);
  expect(await write()).toEqual(first);
  expect(await callRevit("create_level", { elevation: 5, name: "test" }))
    .toMatchObject({ ok: true, requestId: first.requestId, reconciled: true, data: { id: 99 } });
  for (const [url, init] of fetch.mock.calls.slice(1)) {
    expect(url.endsWith("/operations/" + first.requestId)).toBe(true);
    expect(init.method).toBeUndefined();
  }
  expect((await write()).data).toEqual({ id: 100 });
});

it("warns once on a lost save result and only posts again on the next call", async () => {
  const fetch = vi.fn().mockRejectedValueOnce(abort)
    .mockResolvedValueOnce(Response.json({ error: { code: "not_found" } }, { status: 404 }))
    .mockResolvedValueOnce(Response.json({ ok: true }));
  vi.stubGlobal("fetch", fetch);
  const { callRevit } = await import("../revitClient.js");
  const save = () => callRevit("save_document", {});
  const first = await save();
  const lost = await save();
  expect(lost).toMatchObject({ outcome: "unknown", requestId: first.requestId });
  expect(lost.error?.message).toMatch(/check the original model/i);
  expect(fetch).toHaveBeenCalledTimes(2);
  expect((await save()).ok).toBe(true);
  expect(fetch.mock.calls.map(([, init]) => init.method ?? "GET")).toEqual(["POST", "GET", "POST"]);
});

it.each([200, 401, 404])("refreshes a rotated token only once, then handles %i", async status => {
  vi.stubEnv("REVIT_MCP_AUTH_TOKEN", "old");
  vi.doMock("fs", () => ({ readFileSync: () => "new" }));
  const fetch = vi.fn().mockRejectedValueOnce(abort)
    .mockResolvedValueOnce(new Response("", { status: 401 }))
    .mockResolvedValueOnce(Response.json({ ok: status === 200 }, { status }))
    .mockResolvedValueOnce(Response.json({ ok: true }));
  vi.stubGlobal("fetch", fetch);
  const { callRevit } = await import("../revitClient.js");
  const save = () => callRevit("save_document", {});
  const first = await save();
  const retry = await save();
  expect(fetch.mock.calls.map(([, init]) => init.headers.authorization))
    .toEqual(["Bearer old", "Bearer old", "Bearer new"]);
  expect(fetch.mock.calls[2][0]).toBe(fetch.mock.calls[1][0]);
  expect(retry.requestId).toBe(first.requestId);
  expect(retry.ok).toBe(status === 200);
  await save();
  expect(fetch.mock.calls[3][1].method ?? "GET").toBe(status === 401 ? "GET" : "POST");
});

it("sends independent batch and single deadlines and never replays reads", async () => {
  vi.stubEnv("REVIT_MCP_TIMEOUT_MS", "1234");
  vi.stubEnv("REVIT_MCP_BATCH_TIMEOUT_MS", "54321");
  const fetch = vi.fn().mockRejectedValueOnce(abort)
    .mockResolvedValueOnce(Response.json({ ok: true }))
    .mockResolvedValueOnce(Response.json({ ok: true }));
  vi.stubGlobal("fetch", fetch);
  const { callRevit, callRevitBatch } = await import("../revitClient.js");
  await callRevit("list_levels", {});
  await callRevit("list_levels", {});
  await callRevitBatch([{ command: "create_level" }]);
  expect(fetch.mock.calls.map(([, opts]) => opts.headers["x-mcp-timeout-ms"]))
    .toEqual(["1234", "1234", "54321"]);
});
