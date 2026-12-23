import { afterEach, expect, it, vi } from "vitest";

afterEach(() => {
  vi.unstubAllGlobals();
  vi.unstubAllEnvs();
  vi.resetModules();
});

const abort = Object.assign(new Error("timeout"), { name: "AbortError" });

it("reconciles a write without reposting it, even with reordered keys", async () => {
  const fetch = vi.fn().mockRejectedValueOnce(abort)
    .mockResolvedValueOnce(new Response("", { status: 404 }))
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
    .toMatchObject({ ok: true, requestId: first.requestId, data: { id: 99 } });
  for (const [url, init] of fetch.mock.calls.slice(1)) {
    expect(url.endsWith("/operations/" + first.requestId)).toBe(true);
    expect(init.method).toBeUndefined();
  }
  expect((await write()).data).toEqual({ id: 100 });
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
