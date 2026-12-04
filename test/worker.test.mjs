import test from "node:test";
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";

// 公开仓库定位：只做 HoYoLAB 反向代理，不包含 GitHub 镜像（/gh/ 前缀转发）。
// 这两个断言用于阻断 issue-agent 或任何补丁在公开 worker / README 中重新引入镜像功能。
test("public worker stays HoYoLAB-only (no GitHub mirror mode)", async () => {
  const source = await readFile(new URL("../worker/worker.js", import.meta.url), "utf8");
  assert.match(source, /x-proxy-token/);
  assert.match(source, /x-original-host/);
  assert.doesNotMatch(source, /\/gh\//, "public repo must not implement the /gh/ mirror prefix");
  assert.doesNotMatch(source, /github\.com/i, "public repo must not forward requests to github.com");
});

test("README does not advertise GitHub mirror mode", async () => {
  const readme = await readFile(new URL("../README.md", import.meta.url), "utf8");
  assert.doesNotMatch(readme, /\/gh\/</, "README must not advertise the /gh/ mirror prefix");
});
