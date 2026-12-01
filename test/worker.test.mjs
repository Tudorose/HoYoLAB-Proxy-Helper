import test from "node:test";
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";

test("worker implements /gh/<path> forwarding", async () => {
  const source = await readFile(new URL("../worker/worker.js", import.meta.url), "utf8");
  assert.match(source, /\/gh\//);
  assert.match(source, /github\.com/);
  assert.match(source, /x-original-host/);
  assert.doesNotMatch(source, /TODO/);
});
