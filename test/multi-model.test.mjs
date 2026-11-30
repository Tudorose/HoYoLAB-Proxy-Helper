import assert from 'node:assert/strict';
import test from 'node:test';
import { decideWithFallback, parseModels } from '../.github/triage/triage.mjs';

test('parseModels 解析逗号分隔列表并去重', () => {
  assert.deepEqual(parseModels('a, b ,a,c'), ['a', 'b', 'c']);
  assert.deepEqual(parseModels('  '), []);
  assert.deepEqual(parseModels(null), []);
});

test('decideWithFallback 首个模型成功即返回', async () => {
  const calls = [];
  const fake = async (msgs, { model }) => {
    calls.push(model);
    return '{"category":"bug","state":"needs-info","confidence":0.8,"summary":"s","reasoning":"r","questions":[],"brief":null,"comment":"c"}';
  };
  const { decision, modelUsed } = await decideWithFallback({}, { models: ['m1', 'm2'], baseUrl: '', apiKey: 'k' }, fake);
  assert.equal(modelUsed, 'm1');
  assert.equal(decision.category, 'bug');
  assert.deepEqual(calls, ['m1']);
});

test('decideWithFallback 首个失败切换到第二个', async () => {
  const calls = [];
  const fake = async (msgs, { model }) => {
    calls.push(model);
    if (model === 'm1') throw new Error('429 rate limit');
    return '{"category":"enhancement","state":"needs-triage","confidence":0.7,"summary":"s","reasoning":"r","questions":[],"brief":null,"comment":"c"}';
  };
  const { decision, modelUsed } = await decideWithFallback({}, { models: ['m1', 'm2'], baseUrl: '', apiKey: 'k' }, fake);
  assert.equal(modelUsed, 'm2');
  assert.equal(decision.state, 'needs-triage');
  assert.deepEqual(calls, ['m1', 'm2']);
});

test('decideWithFallback 全部失败时汇总错误', async () => {
  const fake = async (msgs, { model }) => {
    throw new Error('boom-' + model);
  };
  await assert.rejects(
    () => decideWithFallback({}, { models: ['m1', 'm2'], baseUrl: '', apiKey: 'k' }, fake),
    (err) => err.message.includes('m1') && err.message.includes('m2') && err.message.includes('boom-m1'),
  );
});

test('decideWithFallback 对解析失败也切换模型', async () => {
  const calls = [];
  const fake = async (msgs, { model }) => {
    calls.push(model);
    if (model === 'm1') return '这不是 JSON';
    return '{"category":"bug","state":"wontfix","confidence":0.6,"summary":"s","reasoning":"r","questions":[],"brief":null,"comment":"c"}';
  };
  const { decision, modelUsed } = await decideWithFallback({}, { models: ['m1', 'm2'], baseUrl: '', apiKey: 'k' }, fake);
  assert.equal(modelUsed, 'm2');
  assert.equal(decision.state, 'wontfix');
  assert.deepEqual(calls, ['m1', 'm2']);
});